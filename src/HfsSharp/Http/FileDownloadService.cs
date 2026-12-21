using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Vfs;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>A single satisfiable byte range, inclusive at both ends.</summary>
public readonly record struct DownloadRange(long Start, long End)
{
    public long Length => End - Start + 1;
}

/// <summary>Result of parsing a Range header (status 200 means no range requested).</summary>
public sealed record RangeParseResult(
    DownloadRange? Range,
    int Status = HfsUris.HttpOk,
    string? Message = null,
    string? ContentRange = null);

public enum DownloadAcquireResult
{
    Acquired,
    Skipped,
    Limited,
}

/// <summary>
/// GET/HEAD file serving for VFS nodes, ported from HFS serveFile.ts and throttler.ts.
/// Keeps large files streaming and never buffers the whole file in memory.
/// </summary>
public sealed class FileDownloadService
{
    private readonly HfsConfigService _config;
    private readonly AccountService _accounts;
    private readonly DownloadCoordinator _coordinator = new();

    /// <summary>Hook for upload metadata checks on active content; set by later upload phases.</summary>
    public Func<string, Task<bool>>? ActiveContentBlocked { get; set; }

    /// <summary>Optional directory listing/ZIP handler for ?get=list and ?get=zip.</summary>
    public FileBrowserService? Browser { get; set; }

    public FileDownloadService(HfsConfigService config, AccountService accounts)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
    }

    public DownloadCoordinator Coordinator => _coordinator;

    /// <summary>PipelineHooks.SharedFiles implementation.</summary>
    public async Task<bool> ServeSharedFilesAsync(HttpContext context, HfsRequestState state)
    {
        var cfg = _config.Current;
        _coordinator.ApplyConfig(cfg);
        var tree = new VfsTree(cfg.Vfs, _accounts, cfg);
        var access = VfsAccess.FromState(state, _accounts, cfg);
        var node = tree.UrlToNode(state.Path, access);
        if (node is null)
        {
            await HfsErrorPages.SendAsync(context, HfsUris.HttpNotFound, state.RevProxyPath).ConfigureAwait(false);
            return true;
        }

        var isFolder = tree.NodeIsFolder(node) == true;
        if (isFolder)
        {
            if (!state.Path.EndsWith('/'))
            {
                var target = state.RevProxyPath + state.Path + "/" + context.Request.QueryString.Value;
                await HfsErrorPages.RedirectAsync(context, target, HfsUris.HttpTemporaryRedirect).ConfigureAwait(false);
                return true;
            }
            var get = state.GetQueryValue("get");
            if (Browser is not null && string.Equals(get, "zip", StringComparison.OrdinalIgnoreCase))
            {
                await Browser.ServeZipAsync(context, state, node).ConfigureAwait(false);
                return true;
            }
            if (Browser is not null && string.Equals(get, "list", StringComparison.OrdinalIgnoreCase))
            {
                await Browser.ServeListAsync(context, state, node).ConfigureAwait(false);
                return true;
            }
            var defaultFile = tree.GetDefaultFile(node, access);
            if (defaultFile is null || tree.NodeIsFolder(defaultFile) == true)
            {
                await HfsErrorPages.SendAsync(context, HfsUris.HttpNotFound, state.RevProxyPath).ConfigureAwait(false);
                return true;
            }
            node = defaultFile;
        }

        if (node.IsLink)
        {
            await HfsErrorPages.RedirectAsync(context, node.Url!, HfsUris.HttpTemporaryRedirect).ConfigureAwait(false);
            return true;
        }

        if (string.IsNullOrEmpty(node.Source))
        {
            context.Response.StatusCode = HfsUris.HttpMethodNotAllowed;
            return true;
        }

        var perm = tree.CheckPermission(node, PermissionKeys.CanRead, access);
        if (!perm.IsAllowed)
        {
            if (perm.Code == HfsUris.HttpUnauthorized)
                context.Response.Headers.WWWAuthenticate = HfsUris.BasicAuthenticateHeader;
            await HfsErrorPages.SendAsync(context, perm.Code, state.RevProxyPath).ConfigureAwait(false);
            return true;
        }

        if (node.GuiAsset == true)
            state.MarkConsiderAsGui();

        if (!AllowedReferer(state, cfg))
        {
            await HfsErrorPages.SendAsync(context, HfsUris.HttpForbidden, state.RevProxyPath).ConfigureAwait(false);
            return true;
        }

        var download = state.Query?.ContainsKey("dl") == true;
        var name = node.Name.Length > 0 ? node.Name : VfsNode.DeriveName(node.Source);
        context.Response.Headers.ContentDisposition = BuildContentDisposition(name, download);

        var mime = ResolveMime(node.Source, node.Mime, MimeConfig.FromConfig(cfg));
        if (!download && MimeTypes.IsActiveContentMime(mime))
        {
            var blocked = ActiveContentBlocked is not null && await ActiveContentBlocked(node.Source).ConfigureAwait(false);
            if (blocked || cfg.RequireUploadApprovalForActiveContent && IsUnapprovedUploadName(node.Source))
            {
                await HfsErrorPages.SendAsync(context, HfsUris.HttpForbidden, state.RevProxyPath).ConfigureAwait(false);
                return true;
            }
        }

        await ServeFileAsync(context, state, node.Source, mime).ConfigureAwait(false);
        return true;
    }

    private static bool AllowedReferer(HfsRequestState state, HfsConfig cfg)
    {
        if (string.IsNullOrEmpty(cfg.AllowedReferer))
            return true;
        var referer = state.GetHeader("referer");
        if (string.IsNullOrEmpty(referer) || !Uri.TryCreate(referer, UriKind.Absolute, out var uri))
            return true;
        var host = uri.Authority;
        if (string.IsNullOrEmpty(host) || string.Equals(host, state.Host, StringComparison.OrdinalIgnoreCase))
            return true;
        return GlobMatcher.Compile(cfg.AllowedReferer).IsMatch(host);
    }

    private static bool IsUnapprovedUploadName(string source)
    {
        var name = Path.GetFileName(source);
        return name.StartsWith(UploadService.UploadTempPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private async Task ServeFileAsync(HttpContext context, HfsRequestState state, string source, string? explicitMime)
    {
        var response = context.Response;
        var mime = ResolveMime(source, explicitMime, MimeConfig.FromConfig(_config.Current));
        if (mime.Length > 0)
            response.ContentType = mime;

        if (HttpMethods.IsOptions(context.Request.Method))
        {
            response.StatusCode = HfsUris.HttpNoContent;
            response.Headers.Allow = "OPTIONS, GET, HEAD";
            return;
        }
        if (!state.GetOrHead)
        {
            response.StatusCode = HfsUris.HttpMethodNotAllowed;
            return;
        }

        var cfg = _config.Current;
        var stat = await StatAsync(source, cfg.FileTimeout, context.RequestAborted).ConfigureAwait(false);
        if (stat.Status != HfsUris.HttpOk)
        {
            await HfsErrorPages.SendAsync(context, stat.Status, state.RevProxyPath).ConfigureAwait(false);
            return;
        }
        var info = stat.Info!;
        var lastModified = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
        var modifiedText = lastModified.ToString("r", CultureInfo.InvariantCulture);
        var etag = ComputeETag(source, modifiedText);

        response.Headers.LastModified = modifiedText;
        response.Headers.ETag = etag;
        state.FileSource = source;

        if (IsFresh(state.GetHeader("if-none-match"), state.GetHeader("if-modified-since"), etag, lastModified))
        {
            response.StatusCode = HfsUris.HttpNotModified;
            response.ContentLength = 0;
            return;
        }

        response.Headers.CacheControl = "max-age=" + cfg.CacheControlDiskFiles.ToString(CultureInfo.InvariantCulture);
        response.Headers.AcceptRanges = "bytes";

        var parsed = ParseRange(state.GetHeader("range"), info.Length);
        if (parsed.Status >= 400)
        {
            if (parsed.ContentRange is not null)
                response.Headers.ContentRange = parsed.ContentRange;
            await SendTextAsync(context, parsed.Status, parsed.Message ?? "").ConfigureAwait(false);
            return;
        }

        var offset = 0L;
        var length = info.Length;
        if (parsed.Range is { } range)
        {
            offset = range.Start;
            length = range.Length;
            response.StatusCode = HfsUris.HttpPartialContent;
            response.Headers.ContentRange = $"bytes {range.Start}-{range.End}/{info.Length}";
            state.IncludesLastByte = range.End == info.Length - 1;
        }
        else
        {
            response.StatusCode = HfsUris.HttpOk;
            state.IncludesLastByte = true;
        }
        response.ContentLength = length;
        state.Length = length;

        if (HttpMethods.IsHead(context.Request.Method))
            return;

        var acquire = _coordinator.TryAcquire(state, cfg, out var release);
        if (acquire == DownloadAcquireResult.Limited)
        {
            response.Headers.RetryAfter = "60";
            await HfsErrorPages.SendAsync(context, HfsUris.HttpTooManyRequests, state.RevProxyPath).ConfigureAwait(false);
            return;
        }
        if (length == 0)
            return;

        try
        {
            var group = _coordinator.GetThrottleGroup(state, cfg);
            var file = new FileStream(source, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
                FileOptions.SequentialScan | FileOptions.Asynchronous);
            var limited = new LimitedReadStream(file, length);
            await using var throttled = new ThrottledStream(limited, group);
            if (offset > 0)
                file.Seek(offset, SeekOrigin.Begin);
            await throttled.CopyToAsync(response.Body, 64 * 1024, context.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // client disconnected: streams are disposed by await using
        }
        catch (IOException)
        {
            if (!response.HasStarted)
                await HfsErrorPages.SendAsync(context, HfsUris.HttpNotFound, state.RevProxyPath).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            if (!response.HasStarted)
                await HfsErrorPages.SendAsync(context, HfsUris.HttpForbidden, state.RevProxyPath).ConfigureAwait(false);
        }
        finally
        {
            release?.Dispose();
        }
    }

    private static async Task SendTextAsync(HttpContext context, int status, string text)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/plain; charset=utf-8";
        var bytes = Encoding.UTF8.GetBytes(text);
        context.Response.ContentLength = bytes.Length;
        await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task<(FileInfo? Info, int Status)> StatAsync(string path, int timeoutSeconds, CancellationToken ct)
    {
        try
        {
            var work = Task.Run(() =>
            {
                var info = new FileInfo(path);
                info.Refresh();
                return info.Exists ? info : null;
            }, ct);
            var info = await work.WaitAsync(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)), ct).ConfigureAwait(false);
            return info is null ? (null, HfsUris.HttpNotFound) : (info, HfsUris.HttpOk);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            return (null, HfsUris.HttpForbidden);
        }
        catch (TimeoutException)
        {
            return (null, HfsUris.HttpServerError);
        }
        catch (IOException)
        {
            return (null, HfsUris.HttpNotFound);
        }
        catch (NotSupportedException)
        {
            return (null, HfsUris.HttpNotFound);
        }
        catch (ArgumentException)
        {
            return (null, HfsUris.HttpNotFound);
        }
    }

    private static string ComputeETag(string path, string modifiedText)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(path + modifiedText));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string ResolveMime(string filePath, string? explicitMime, MimeConfig? config = null)
    {
        if (!string.IsNullOrEmpty(explicitMime) && !string.Equals(explicitMime, HfsUris.MimeAuto, StringComparison.Ordinal))
            return explicitMime;
        var cfgMime = config?.Lookup(Path.GetFileName(filePath));
        if (!string.IsNullOrEmpty(cfgMime) && !string.Equals(cfgMime, HfsUris.MimeAuto, StringComparison.Ordinal))
            return cfgMime;
        return MimeTypes.Lookup(filePath);
    }

    public static bool IsFresh(string? ifNoneMatch, string? ifModifiedSince, string etag, DateTimeOffset lastModified)
    {
        if (!string.IsNullOrEmpty(ifNoneMatch))
        {
            if (ifNoneMatch.Trim() == "*")
                return true;
            foreach (var token in ifNoneMatch.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = token.StartsWith("W/", StringComparison.OrdinalIgnoreCase) ? token[2..] : token;
                candidate = candidate.Trim('"');
                if (string.Equals(candidate, etag.Trim('"'), StringComparison.Ordinal))
                    return true;
            }
            // If-None-Match takes precedence over If-Modified-Since.
            return false;
        }
        if (string.IsNullOrEmpty(ifModifiedSince))
            return false;
        if (!DateTimeOffset.TryParse(ifModifiedSince, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var since))
            return false;
        return lastModified.UtcDateTime <= since.UtcDateTime;
    }

    public static RangeParseResult ParseRange(string? header, long totalSize)
    {
        if (string.IsNullOrEmpty(header))
            return new RangeParseResult(null);

        var eq = header.IndexOf('=');
        if (eq < 0 || !string.Equals(header[..eq], "bytes", StringComparison.OrdinalIgnoreCase))
            return new RangeParseResult(null, HfsUris.HttpBadRequest, "bad range unit");
        var ranges = header[(eq + 1)..];
        if (ranges.Contains(','))
            return new RangeParseResult(null, HfsUris.HttpBadRequest, "multi-range not supported");
        var parts = ranges.Split('-');
        if (parts.Length != 2)
            return new RangeParseResult(null, HfsUris.HttpBadRequest, "bad range");

        var max = totalSize - 1;
        long start;
        long end;
        if (parts[0].Length > 0)
        {
            if (!long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out start))
                return new RangeParseResult(null, HfsUris.HttpBadRequest, "bad range");
            end = parts[1].Length > 0
                ? Math.Min(max, ParseEnd(parts[1]))
                : max;
        }
        else
        {
            if (parts[1].Length == 0 || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var suffix))
                return new RangeParseResult(null, HfsUris.HttpBadRequest, "bad range");
            start = Math.Max(0, totalSize - suffix);
            end = max;
        }

        if (start < 0 || end > max || start > max || start > end)
        {
            var contentRange = $"bytes */{totalSize}";
            return new RangeParseResult(null, HfsUris.HttpRangeNotSatisfiable,
                "Requested Range Not Satisfiable", contentRange);
        }
        return new RangeParseResult(new DownloadRange(start, end));
    }

    private static long ParseEnd(string text) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var end) ? end : long.MaxValue;

    public static string ToAsciiEquivalent(string name)
    {
        var sb = new StringBuilder(name.Length);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsHighSurrogate(c) && i + 1 < name.Length && char.IsLowSurrogate(name[i + 1]))
            {
                i++;
                continue;
            }
            if (c < 128 && c != '?')
                sb.Append(c);
        }
        return sb.ToString();
    }

    public static string BuildContentDisposition(string name, bool attachment)
    {
        var fallback = ToAsciiEquivalent(name);
        if (fallback.Length == 0)
            fallback = "download";
        fallback = fallback.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
        var encoded = Uri.EscapeDataString(name);
        return $"{(attachment ? "attachment" : "inline")}; filename=\"{fallback}\"; filename*=UTF-8''{encoded}";
    }

    /// <summary>Bandwidth and concurrent-download state shared across requests.</summary>
    public sealed class DownloadCoordinator
    {
        private readonly KeyedConcurrencyLimiter<string> _limiter = new();
        private readonly ThrottleGroup _main = new(double.PositiveInfinity);
        private readonly ThrottleGroup _unlimited = new(double.PositiveInfinity);
        private readonly ConcurrentDictionary<string, ThrottleGroup> _byIp = new(StringComparer.Ordinal);

        public void ApplyConfig(HfsConfig cfg)
        {
            _main.UpdateLimit(cfg.MaxKbps);
            foreach (var group in _byIp.Values)
                group.UpdateLimit(cfg.MaxKbpsPerIp);
        }

        public DownloadAcquireResult TryAcquire(HfsRequestState state, HfsConfig cfg, out IDisposable? release)
        {
            release = null;
            if (state.ConsiderAsGui || state.IsAborted || IsExempt(state))
                return DownloadAcquireResult.Skipped;

            var leases = new List<IDisposable>(2);
            if (!string.IsNullOrEmpty(state.Username) && cfg.MaxDownloadsPerAccount > 0)
            {
                var accountLease = _limiter.Acquire("account:" + state.Username, cfg.MaxDownloadsPerAccount);
                if (accountLease is null)
                    return DownloadAcquireResult.Limited;
                leases.Add(accountLease);
            }
            else
            {
                var globalLease = _limiter.Acquire("global", cfg.MaxDownloads);
                if (globalLease is null)
                    return DownloadAcquireResult.Limited;
                leases.Add(globalLease);
                var ipLease = _limiter.Acquire("ip:" + state.ClientIp, cfg.MaxDownloadsPerIp);
                if (ipLease is null)
                {
                    globalLease.Dispose();
                    return DownloadAcquireResult.Limited;
                }
                leases.Add(ipLease);
            }
            release = new CompositeRelease(leases);
            return DownloadAcquireResult.Acquired;
        }

        public ThrottleGroup GetThrottleGroup(HfsRequestState state, HfsConfig cfg)
        {
            ApplyConfig(cfg);
            if (state.ConsiderAsGui || IsExempt(state))
                return _unlimited;
            var key = string.IsNullOrEmpty(state.ClientIp) ? "" : state.ClientIp;
            var group = _byIp.GetOrAdd(key, _ => new ThrottleGroup(cfg.MaxKbpsPerIp, _main));
            group.UpdateLimit(cfg.MaxKbpsPerIp);
            return group;
        }

        private static bool IsExempt(HfsRequestState state) =>
            state.Account?.IgnoreLimits == true || PathUtil.IsIpLocalHost(state.ClientIp);

        private sealed class CompositeRelease(List<IDisposable> leases) : IDisposable
        {
            private int _released;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) != 0)
                    return;
                for (var i = leases.Count - 1; i >= 0; i--)
                    leases[i].Dispose();
            }
        }
    }
}
