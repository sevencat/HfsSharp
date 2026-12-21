using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Storage;
using HfsSharp.Vfs;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace HfsSharp.Http;

/// <summary>Upload metadata persisted alongside a file (HFS "uploader" file attribute).</summary>
public sealed record UploadMeta(string? Username, string? Ip, bool Approved, bool Completed);

/// <summary>Upload ownership record persisted in BLite (HFS uploadOwners.ts).</summary>
public sealed record UploadOwner(
    string? Username,
    string? SessionId,
    string? Ip,
    DateTimeOffset Created,
    long? UnfinishedUntil,
    string? UnfinishedSource);

/// <summary>
/// Streaming multipart upload pipeline ported from HFS upload.ts / multipartUpload.ts.
/// Request bodies are consumed section by section and written straight to
/// <c>upload-</c> temporary files; no whole-body buffering is performed.
/// </summary>
public sealed class UploadService
{
    public const string UploadTempPrefix = "upload-";
    private const long HourMs = 3_600_000L;

    private readonly HfsConfigService _config;
    private readonly AccountService _accounts;
    private readonly HfsStore _store;
    private readonly ConcurrentDictionary<string, UploadSlot> _active = new(StringComparer.OrdinalIgnoreCase);

    private sealed record UploadSlot(long Size, long Got)
    {
        public long Remaining => Math.Max(0, Size - Got);
    }

    private readonly record struct Outcome(string? Uri, string? Error, int Status);

    public UploadService(HfsConfigService config, AccountService accounts, HfsStore store)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <summary>Handles POST multipart uploads. Returns false for non-POST requests.</summary>
    public async Task<bool> HandleAsync(HttpContext context, HfsRequestState state)
    {
        if (!HttpMethods.IsPost(context.Request.Method))
            return false;

        var cfg = _config.Current;
        var contentType = context.Request.ContentType;
        if (string.IsNullOrEmpty(contentType)
            || !contentType.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = HfsUris.HttpBadRequest;
            return true;
        }
        if (IsCrossOriginBlocked(context, state, cfg))
        {
            context.Response.Headers.Connection = "close";
            context.Response.StatusCode = HfsUris.HttpFool;
            context.Response.ContentType = "text/plain; charset=utf-8";
            var bytes = Encoding.UTF8.GetBytes("Cross-origin multipart upload blocked");
            context.Response.ContentLength = bytes.Length;
            await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
            return true;
        }

        var boundary = ParseBoundary(contentType);
        if (string.IsNullOrEmpty(boundary))
        {
            context.Response.StatusCode = HfsUris.HttpBadRequest;
            return true;
        }

        var uris = new List<string>();
        var errors = new List<(string Message, int Status)>();
        MultipartReader reader;
        try
        {
            reader = new MultipartReader(boundary, context.Request.Body);
        }
        catch
        {
            context.Response.StatusCode = HfsUris.HttpBadRequest;
            return true;
        }

        try
        {
            while (true)
            {
                MultipartSection? section;
                try
                {
                    section = await reader.ReadNextSectionAsync().ConfigureAwait(false);
                }
                catch (InvalidDataException)
                {
                    errors.Add(("bad multipart", HfsUris.HttpBadRequest));
                    break;
                }
                catch (BadHttpRequestException)
                {
                    errors.Add(("bad multipart", HfsUris.HttpBadRequest));
                    break;
                }
                if (section is null)
                    break;

                var disposition = section.GetContentDispositionHeader();
                if (disposition is null)
                {
                    await DrainAsync(section.Body, context.RequestAborted).ConfigureAwait(false);
                    continue;
                }
                var field = disposition.Name.Value ?? "";
                var filename = GetFilename(disposition);
                if (string.IsNullOrEmpty(filename))
                {
                    if (string.Equals(field, "upload", StringComparison.OrdinalIgnoreCase))
                        errors.Add(("empty filename", HfsUris.HttpBadRequest));
                    await DrainAsync(section.Body, context.RequestAborted).ConfigureAwait(false);
                    continue;
                }

                var outcome = await HandleFileAsync(context, state, section.Body, filename, cfg).ConfigureAwait(false);
                if (outcome.Uri is not null)
                    uris.Add(outcome.Uri);
                if (outcome.Error is not null)
                    errors.Add((outcome.Error, outcome.Status));
            }
        }
        catch (InvalidDataException)
        {
            errors.Add(("bad multipart", HfsUris.HttpBadRequest));
        }
        catch (IOException)
        {
            errors.Add(("bad multipart", HfsUris.HttpBadRequest));
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }

        if (uris.Count == 0 && errors.Count == 0)
            errors.Add(("no files", HfsUris.HttpBadRequest));

        await WriteResponseAsync(context, uris, errors).ConfigureAwait(false);
        return true;
    }

    /// <summary>Deletes expired unfinished upload temporary files and their owner records.</summary>
    public int CleanupUnfinishedUploads()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var hours = _config.Current.OwnUploadDeleteHours;
        var removed = 0;
        foreach (var key in _store.ScanKeys(HfsKeys.UploadOwnerPrefix).ToList())
        {
            var owner = GetOwnerByKey(key);
            if (owner is null)
                continue;
            var expired = owner.UnfinishedUntil is { } until
                ? until <= now
                : hours <= 0 || owner.Created.ToUnixTimeMilliseconds() + hours * HourMs <= now;
            if (!expired)
                continue;
            if (owner.UnfinishedSource is { Length: > 0 } source)
            {
                try
                {
                    var full = Path.GetFullPath(source);
                    if (Path.GetFileName(full).StartsWith(UploadTempPrefix, StringComparison.OrdinalIgnoreCase)
                        && File.Exists(full))
                        File.Delete(full);
                }
                catch
                {
                }
            }
            _store.Delete(key);
            removed++;
        }
        return removed;
    }

    /// <summary>Reads persisted upload metadata by VFS path (survives a process restart).</summary>
    public UploadMeta? GetUploadMeta(string vfsPath) =>
        _store.Get(MetaKey(vfsPath), HfsJsonContext.Default.UploadMeta);

    /// <summary>Reads a persisted upload owner by VFS path.</summary>
    public UploadOwner? GetUploadOwner(string vfsPath) => GetOwner(vfsPath);

    /// <summary>HFS getUploadTempFor(): upload- prefix plus at most the last 200 name characters.</summary>
    public static string GetUploadTempFor(string fullPath)
    {
        var directory = Path.GetDirectoryName(fullPath)!;
        var name = Path.GetFileName(fullPath);
        return Path.Combine(directory, UploadTempPrefix + name[..Math.Min(200, name.Length)]);
    }

    private async Task<Outcome> HandleFileAsync(
        HttpContext context, HfsRequestState state, Stream body, string filename, HfsConfig cfg)
    {
        var parts = filename.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(part => !VfsNode.IsValidFileName(part)))
            return Fail("invalid filename", HfsUris.HttpFool);

        var tree = new VfsTree(cfg.Vfs, _accounts, cfg);
        var access = VfsAccess.FromState(state, _accounts, cfg);
        var node = tree.UrlToNode(state.Path, access);
        if (node is null || string.IsNullOrEmpty(node.Source))
            return Fail("not found", HfsUris.HttpNotFound);

        var uploadPerm = tree.CheckPermission(node, PermissionKeys.CanUpload, access);
        if (!uploadPerm.IsAllowed)
            return Fail("forbidden", uploadPerm.Code == 0 ? HfsUris.HttpForbidden : uploadPerm.Code);

        if (parts.Length > 1)
        {
            var prefix = string.Join('/', parts[..^1]);
            var subPath = PathUtil.Join(state.Path, prefix);
            if (!subPath.EndsWith('/'))
                subPath += '/';
            var sub = tree.UrlToNode(subPath, access, options: new VfsLookupOptions(AllowMissing: true));
            if (sub is not null && !tree.CheckPermission(sub, PermissionKeys.CanUpload, access).IsAllowed)
                return Fail("forbidden", HfsUris.HttpForbidden);
        }

        var rootPhysical = Path.GetFullPath(node.Source);
        var fullPath = Path.GetFullPath(Path.Combine(rootPhysical, Path.Combine(parts)));
        if (!IsInside(rootPhysical, fullPath))
            return Fail("invalid filename", HfsUris.HttpFool);

        var tempName = GetUploadTempFor(fullPath);
        var tempUri = BuildVfsUri(state.Path, Path.GetFileName(tempName));

        var simulate = state.GetQueryValue("simulate");
        var expectedHeader = state.GetHeader("x-expected-entity-length");
        var lengthText = simulate ?? expectedHeader ?? context.Request.ContentLength?.ToString(CultureInfo.InvariantCulture);
        var declared = long.TryParse(lengthText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLength)
            ? parsedLength
            : -1;

        var partialText = state.GetQueryValue("partial");
        var partial = long.TryParse(partialText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPartial)
            && parsedPartial > 0 ? parsedPartial : 0;
        var stillToWrite = Math.Max(declared, partial);
        if (declared < 0 && cfg.MinAvailableMb > 0)
            return Fail("length required", HfsUris.HttpLengthRequired);
        if (stillToWrite >= 0 && !HasEnoughSpace(rootPhysical, stillToWrite, cfg))
            return Fail("insufficient storage", HfsUris.HttpInsufficientStorage);

        var existingMode = state.GetQueryValue("existing") ?? "";
        if (string.Equals(existingMode, "skip", StringComparison.OrdinalIgnoreCase) && File.Exists(fullPath))
            return Fail("exists", HfsUris.HttpConflict);

        var resumeText = state.GetQueryValue("resume") ?? "";
        var strictResume = resumeText.EndsWith('!', StringComparison.Ordinal);
        var numericResume = strictResume ? resumeText[..^1] : resumeText;
        var resume = long.TryParse(numericResume, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedResume)
            && parsedResume > 0 ? parsedResume : 0;

        var resumableSize = File.Exists(tempName) ? new FileInfo(tempName).Length : 0;
        if (resume > resumableSize)
            return Fail("range not satisfiable", HfsUris.HttpRangeNotSatisfiable);
        if (strictResume && resumableSize > resume)
        {
            context.Response.Headers["x-size"] = resumableSize.ToString(CultureInfo.InvariantCulture);
            if (!OwnsTemp(tempUri, state))
                context.Response.Headers["x-hfs-mtime-check"] = "not-available";
        }
        if (File.Exists(tempName) && resume == 0)
        {
            if (!IsAdmin(state, cfg) && !OwnsTemp(tempUri, state))
                return Fail("not found", HfsUris.HttpNotFound);
            DeleteOwner(tempUri);
            TryDelete(tempName);
        }

        var sessionId = EnsureSessionId(state);
        var username = state.Username;
        var approved = IsAdmin(state, cfg);
        var parentDir = Path.GetDirectoryName(fullPath)!;
        var parentExisted = Directory.Exists(parentDir);
        Directory.CreateDirectory(parentDir);
        if (!parentExisted && parts.Length > 1)
            SetOwner(BuildVfsUri(state.Path, string.Join('/', parts[..^1])), NewOwner(state, sessionId, null));

        var slot = new UploadSlot(Math.Max(0, stillToWrite), resume);
        _active[tempName] = slot;
        try
        {
            using var file = new FileStream(
                tempName,
                resume > 0 ? FileMode.Open : FileMode.Create,
                FileAccess.Write,
                FileShare.Read,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (resume > 0)
                file.Seek(resume, SeekOrigin.Begin);

            var buffer = new byte[64 * 1024];
            long written = 0;
            while (true)
            {
                var read = await body.ReadAsync(buffer, context.RequestAborted).ConfigureAwait(false);
                if (read == 0)
                    break;
                if (declared >= 0 && written + read > declared)
                    return Fail("payload too large", HfsUris.HttpPayloadTooLarge);
                await file.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted).ConfigureAwait(false);
                written += read;
                _active[tempName] = slot with { Got = resume + written };
            }
            await file.FlushAsync(context.RequestAborted).ConfigureAwait(false);
        }
        finally
        {
            _active.TryRemove(tempName, out _);
        }

        if (context.RequestAborted.IsCancellationRequested)
        {
            MarkUnfinished(tempUri, tempName, state, cfg, sessionId);
            return Fail("aborted", HfsUris.HttpBadRequest);
        }

        SetMeta(tempUri, new UploadMeta(username, state.ClientIp, approved, Completed: false));

        if (partialText is not null)
        {
            MarkUnfinished(tempUri, tempName, state, cfg, sessionId);
            return new Outcome("", null, HfsUris.HttpNoContent);
        }

        var overwriteForbidden = false;
        var destination = fullPath;
        if (string.Equals(existingMode, "overwrite", StringComparison.OrdinalIgnoreCase))
        {
            var deletePerm = tree.CheckPermission(node, PermissionKeys.CanDelete, access);
            if (!deletePerm.IsAllowed)
                overwriteForbidden = true;
        }
        else if (cfg.DontOverwriteUploading && File.Exists(destination))
        {
            destination = GetFreePath(fullPath);
        }
        if (overwriteForbidden)
        {
            TryDelete(tempName);
            return Fail("forbidden", HfsUris.HttpForbidden);
        }

        try
        {
            File.Move(tempName, destination, overwrite: true);
            MoveMeta(tempUri, BuildVfsUri(state.Path, Path.GetFileName(destination)));
            DeleteOwner(tempUri);
            if (long.TryParse(state.GetQueryValue("mtime"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mtime)
                && mtime > 0)
                File.SetLastWriteTimeUtc(destination, DateTimeOffset.FromUnixTimeMilliseconds(mtime).UtcDateTime);

            var finalUri = BuildVfsUri(state.Path, Path.GetFileName(destination));
            SetMeta(finalUri, new UploadMeta(username, state.ClientIp, approved, Completed: true));
            SetOwner(finalUri, NewOwner(state, sessionId, null));
            return new Outcome(finalUri, null, HfsUris.HttpOk);
        }
        catch
        {
            TryDelete(tempName);
            return Fail("server error", HfsUris.HttpServerError);
        }
    }

    private void MarkUnfinished(string tempUri, string tempName, HfsRequestState state, HfsConfig cfg, string? sessionId)
    {
        var seconds = cfg.DeleteUnfinishedUploadsAfter;
        long? until = seconds.HasValue
            ? DateTimeOffset.UtcNow.AddSeconds(seconds.Value).ToUnixTimeMilliseconds()
            : null;
        SetOwner(tempUri, NewOwner(state, sessionId, until, Path.GetFullPath(tempName)));
    }

    private bool OwnsTemp(string tempUri, HfsRequestState state)
    {
        if (IsAdmin(state, _config.Current))
            return true;
        var owner = GetOwner(tempUri);
        return owner is not null && MatchesOwner(owner, state);
    }

    private static bool MatchesOwner(UploadOwner owner, HfsRequestState state)
    {
        var sessionId = state.SessionHolder?.GetSession()?.GetString("sessionId");
        return sessionId is not null && string.Equals(owner.SessionId, sessionId, StringComparison.Ordinal)
            || state.Username is { Length: > 0 } username
                && string.Equals(owner.Username, username, StringComparison.Ordinal);
    }

    private bool HasEnoughSpace(string directory, long needed, HfsConfig cfg)
    {
        if (cfg.MinAvailableMb <= 0 || needed < 0)
            return true;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (string.IsNullOrEmpty(root))
                return true;
            var minimum = (long)cfg.MinAvailableMb * HfsUris.Mb;
            long reserved = 0;
            foreach (var slot in _active.Values)
                reserved += slot.Remaining;
            return needed <= new DriveInfo(root).AvailableFreeSpace - minimum - reserved;
        }
        catch
        {
            // HFS lets the upload through when free space cannot be determined.
            return true;
        }
    }

    private static bool IsCrossOriginBlocked(HttpContext context, HfsRequestState state, HfsConfig cfg)
    {
        if (!string.IsNullOrEmpty(context.Request.Headers["x-hfs-anti-csrf"].ToString()))
            return false;
        var origin = state.GetHeader("origin");
        if (!string.IsNullOrEmpty(origin)
            && !string.Equals(origin, "null", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(cfg.AllowedUploadOrigin)
            && GlobMatcher.Compile(cfg.AllowedUploadOrigin).IsMatch(origin))
            return false;
        var fetchSite = state.GetHeader("sec-fetch-site");
        if (!string.IsNullOrEmpty(fetchSite))
            return !string.Equals(fetchSite, "same-origin", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(fetchSite, "none", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(origin))
            return false;
        try
        {
            return !string.Equals(new Uri(origin, UriKind.Absolute).Authority, state.Host,
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
    }

    private static string? ParseBoundary(string contentType)
    {
        try
        {
            var parsed = MediaTypeHeaderValue.Parse(contentType);
            var boundary = HeaderUtilities.RemoveQuotes(parsed.Boundary).Value;
            return string.IsNullOrEmpty(boundary) ? null : boundary;
        }
        catch
        {
            return null;
        }
    }

    private static string? GetFilename(ContentDispositionHeaderValue disposition)
    {
        var star = disposition.FileNameStar.Value;
        var value = string.IsNullOrEmpty(star) ? disposition.FileName.Value : star;
        if (string.IsNullOrEmpty(value))
            return null;
        try
        {
            return Uri.UnescapeDataString(value.Replace('+', ' '));
        }
        catch
        {
            return value;
        }
    }

    private bool IsAdmin(HfsRequestState state, HfsConfig cfg) =>
        AdminAccessPolicy.CtxAdminAccess(state, cfg, _accounts, state.Account);

    public static string? EnsureSessionId(HfsRequestState state)
    {
        var session = state.SessionHolder?.GetSession() ?? state.SessionHolder?.EnsureSession();
        if (session is null)
            return null;
        var id = session.GetString("sessionId");
        if (string.IsNullOrEmpty(id))
        {
            id = Guid.NewGuid().ToString("N");
            session.SetString("sessionId", id);
        }
        return id;
    }

    private static UploadOwner NewOwner(HfsRequestState state, string? sessionId, long? unfinishedUntil,
        string? unfinishedSource = null) =>
        new(state.Username, state.Username is null ? sessionId : null, state.ClientIp,
            DateTimeOffset.UtcNow, unfinishedUntil, unfinishedSource);

    private UploadOwner? GetOwner(string vfsPath) => GetOwnerByKey(HfsKeys.UploadOwner(vfsPath));

    private UploadOwner? GetOwnerByKey(string key) =>
        _store.Get(key, HfsJsonContext.Default.UploadOwner);

    private void SetOwner(string vfsPath, UploadOwner owner) =>
        _store.Set(HfsKeys.UploadOwner(vfsPath), owner, HfsJsonContext.Default.UploadOwner);

    private void DeleteOwner(string vfsPath) => _store.Delete(HfsKeys.UploadOwner(vfsPath));

    private static string MetaKey(string vfsPath) => HfsKeys.FileAttr(vfsPath + ":uploader");

    private void SetMeta(string vfsPath, UploadMeta meta) =>
        _store.Set(MetaKey(vfsPath), meta, HfsJsonContext.Default.UploadMeta);

    private void MoveMeta(string from, string to)
    {
        var meta = _store.Get(MetaKey(from), HfsJsonContext.Default.UploadMeta);
        if (meta is null)
            return;
        _store.Delete(MetaKey(from));
        SetMeta(to, meta);
    }

    private static string BuildVfsUri(string basePath, string filename)
    {
        var normalized = PathUtil.NormalizeVfsPath(basePath);
        if (!normalized.StartsWith('/'))
            normalized = "/" + normalized;
        if (!normalized.EndsWith('/'))
            normalized += "/";
        var segments = filename.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return normalized + string.Join('/', segments.Select(VfsNode.EncodeName));
    }

    private static bool IsInside(string root, string path)
    {
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string GetFreePath(string fullPath)
    {
        var extension = Path.GetExtension(fullPath);
        var stem = fullPath[..^extension.Length];
        for (var i = 1; ; i++)
        {
            var candidate = $"{stem} ({i}){extension}";
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
                return candidate;
        }
    }

    private static async Task DrainAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        try
        {
            while (await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false) > 0)
            {
            }
        }
        catch
        {
        }
    }

    private static async Task WriteResponseAsync(
        HttpContext context, List<string> uris, List<(string Message, int Status)> errors)
    {
        var result = new JsonObject();
        var uriArray = new JsonArray();
        foreach (var uri in uris)
            uriArray.Add((JsonNode?)JsonValue.Create(uri));
        result["uris"] = uriArray;
        if (errors.Count > 0)
        {
            var errorArray = new JsonArray();
            foreach (var (message, _) in errors)
                errorArray.Add((JsonNode?)JsonValue.Create(message));
            result["errors"] = errorArray;
        }
        var bytes = Encoding.UTF8.GetBytes(result.ToJsonString());
        context.Response.StatusCode = errors.Count > 0 ? errors[0].Status : HfsUris.HttpOk;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength = bytes.Length;
        await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    private static Outcome Fail(string message, int status) => new(null, message, status);

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
