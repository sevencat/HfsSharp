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

/// <summary>Result of a streaming PUT, reusable by WebDAV and the plain HTTP route.</summary>
public readonly record struct UploadResult(string? Uri, string? Error, int Status);

/// <summary>Mutable payload emitted with uploadStart/uploadFinished (HFS upload.ts events).</summary>
public sealed class UploadEventArgs
{
    public required HfsRequestState State { get; init; }
    public required string TempName { get; init; }
    public required string FullPath { get; set; }
    public required long Resume { get; init; }
    public required long FullSize { get; init; }
    public string Uri { get; set; } = "";
}

/// <summary>
/// Streaming upload pipeline ported from HFS upload.ts / multipartUpload.ts /
/// serveGuiAndSharedFiles.ts. Request bodies are consumed section by section and
/// written straight to <c>upload-</c> temporary files; no whole-body buffering.
/// </summary>
public sealed class UploadService
{
    public const string UploadTempPrefix = "upload-";
    private const long HourMs = 3_600_000L;
    private const string MtimeCheckHeader = "x-mtime-check";

    private readonly HfsConfigService _config;
    private readonly AccountService _accounts;
    private readonly HfsStore _store;
    private readonly EventBus? _events;
    private readonly ConcurrentDictionary<string, UploadSlot> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PendingDeletion> _pendingDeletes = new(StringComparer.OrdinalIgnoreCase);

    private sealed record UploadSlot(long Size, long Got, string? Username, string? SessionId, string? Id)
    {
        public long Remaining => Math.Max(0, Size - Got);
    }

    private sealed record PendingDeletion(
        string Path, string TempUri, string Identity, long? Mtime, DateTimeOffset Expires);

    private readonly record struct Outcome(string? Uri, string? Error, int Status);

    public UploadService(HfsConfigService config, AccountService accounts, HfsStore store, EventBus? events = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _events = events;
    }

    /// <summary>
    /// Handles POST multipart, PUT streaming and GET <c>?get=upload-temp-hash</c>.
    /// Returns false for unrelated requests so the next pipeline stage can handle them.
    /// </summary>
    public async Task<bool> HandleAsync(HttpContext context, HfsRequestState state)
    {
        var get = state.GetQueryValue("get");
        if (string.Equals(get, HfsUris.UploadTempHash, StringComparison.Ordinal))
            return await HandleTempHashAsync(context, state).ConfigureAwait(false);

        if (HttpMethods.IsPut(context.Request.Method))
            return await HandlePutAsync(context, state).ConfigureAwait(false);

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
                CancelDeletion(source);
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

        var tree = new VfsTree(cfg.Vfs, _accounts, cfg, _events);
        var access = VfsAccess.FromState(state, _accounts, cfg);
        var node = tree.UrlToNode(state.Path, access);
        if (node is null || string.IsNullOrEmpty(node.Source))
            return Fail("not found", HfsUris.HttpNotFound);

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

        return await WriteUploadAsync(context, state, tree, node, state.Path, filename, body, cfg).ConfigureAwait(false);
    }

    /// <summary>PUT /path/file: resolves the parent folder and streams the request body.</summary>
    private async Task<bool> HandlePutAsync(HttpContext context, HfsRequestState state)
    {
        var result = await HandlePutCoreAsync(context, state).ConfigureAwait(false);
        await WritePutResponseAsync(context, result).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Shared PUT implementation: callers own the HTTP response so WebDAV can map
    /// success to 201/204 while the plain HTTP route emits <c>{"uri": ...}</c>.
    /// </summary>
    public async Task<UploadResult> HandlePutCoreAsync(
        HttpContext context, HfsRequestState state, string? path = null)
    {
        var cfg = _config.Current;
        var requestPath = path ?? state.Path;
        var (folderPath, filename) = SplitDecodedPath(requestPath);
        if (string.IsNullOrEmpty(filename) || !VfsNode.IsValidFileName(filename))
            return new UploadResult(null, "invalid filename", HfsUris.HttpFool);

        var tree = new VfsTree(cfg.Vfs, _accounts, cfg, _events);
        var access = VfsAccess.FromState(state, _accounts, cfg);
        var folder = tree.UrlToNode(folderPath, access, options: new VfsLookupOptions(AllowMissing: true));
        if (folder is null || string.IsNullOrEmpty(folder.Source))
            return new UploadResult(null, "not found", HfsUris.HttpNotFound);
        if (!tree.CheckPermission(folder, PermissionKeys.CanUpload, access).IsAllowed)
            return new UploadResult(null, "forbidden", HfsUris.HttpForbidden);

        state.UploadPath = requestPath;
        var outcome = await WriteUploadAsync(
            context, state, tree, folder, folderPath, filename, context.Request.Body, cfg).ConfigureAwait(false);
        return new UploadResult(outcome.Uri, outcome.Error, outcome.Status);
    }

    /// <summary>GET ?get=upload-temp-hash: xxHash32 of the unfinished temporary file.</summary>
    private async Task<bool> HandleTempHashAsync(HttpContext context, HfsRequestState state)
    {
        var cfg = _config.Current;
        var (folderPath, filename) = SplitDecodedPath(state.Path);
        if (string.IsNullOrEmpty(filename) || !VfsNode.IsValidFileName(filename))
        {
            context.Response.StatusCode = HfsUris.HttpNotFound;
            return true;
        }

        var tree = new VfsTree(cfg.Vfs, _accounts, cfg, _events);
        var access = VfsAccess.FromState(state, _accounts, cfg);
        var folder = tree.UrlToNode(folderPath, access, options: new VfsLookupOptions(AllowMissing: true));
        if (folder is null || string.IsNullOrEmpty(folder.Source))
        {
            context.Response.StatusCode = HfsUris.HttpNotFound;
            return true;
        }
        if (!tree.CheckPermission(folder, PermissionKeys.CanUpload, access).IsAllowed)
        {
            context.Response.StatusCode = HfsUris.HttpForbidden;
            return true;
        }

        var fullPath = Path.GetFullPath(Path.Combine(Path.GetFullPath(folder.Source), filename));
        if (!IsInside(Path.GetFullPath(folder.Source), fullPath))
        {
            context.Response.StatusCode = HfsUris.HttpNotFound;
            return true;
        }
        var tempName = GetUploadTempFor(fullPath);
        var tempUri = BuildVfsUri(folderPath, Path.GetFileName(tempName));
        if (!File.Exists(tempName) || !OwnsTemp(tempUri, state))
        {
            context.Response.StatusCode = HfsUris.HttpNotFound;
            return true;
        }

        try
        {
            var hash = new XxHash32();
            using var stream = new FileStream(tempName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                64 * 1024, FileOptions.SequentialScan);
            hash.Update(stream);
            var bytes = Encoding.ASCII.GetBytes(hash.DigestHex());
            context.Response.StatusCode = HfsUris.HttpOk;
            context.Response.ContentType = "text/plain; charset=utf-8";
            context.Response.ContentLength = bytes.Length;
            await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
        }
        catch (IOException)
        {
            context.Response.StatusCode = HfsUris.HttpNotFound;
        }
        return true;
    }

    /// <summary>Shared streaming upload writer used by both POST multipart and PUT.</summary>
    private async Task<Outcome> WriteUploadAsync(
        HttpContext context,
        HfsRequestState state,
        VfsTree tree,
        VfsNode folder,
        string folderUri,
        string filename,
        Stream body,
        HfsConfig cfg)
    {
        var access = VfsAccess.FromState(state, _accounts, cfg);
        var admin = IsAdmin(state, cfg);
        var parts = filename.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(part => !VfsNode.IsValidFileName(part)) || string.IsNullOrEmpty(folder.Source))
            return Fail("invalid filename", HfsUris.HttpFool);
        if (!tree.CheckPermission(folder, PermissionKeys.CanUpload, access).IsAllowed)
            return Fail("forbidden", HfsUris.HttpForbidden);

        var rootPhysical = Path.GetFullPath(folder.Source);
        var fullPath = Path.GetFullPath(Path.Combine(rootPhysical, Path.Combine(parts)));
        if (!IsInside(rootPhysical, fullPath))
            return Fail("invalid filename", HfsUris.HttpFool);

        var tempName = GetUploadTempFor(fullPath);
        var tempUri = BuildVfsUri(folderUri, Path.GetFileName(tempName));
        var requestId = state.GetQueryValue("id");

        // HFS registers the active upload before any await: a second request to the
        // same temporary name must see the lock immediately.
        if (_active.TryGetValue(tempName, out var already))
        {
            if (!admin && !MatchesSlotOwner(already, state))
                return Fail("not found", HfsUris.HttpNotFound);
            var message = requestId is { Length: > 0 } id && string.Equals(id, already.Id, StringComparison.Ordinal)
                ? "retry"
                : "already uploading";
            return Fail(message, HfsUris.HttpConflict);
        }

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
        var mtime = long.TryParse(state.GetQueryValue("mtime"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMtime)
            ? parsedMtime
            : 0;

        if (File.Exists(tempName) && resume == 0 && !admin && !OwnsTemp(tempUri, state))
            return Fail("not found", HfsUris.HttpNotFound);

        var resumableSize = File.Exists(tempName) ? new FileInfo(tempName).Length : 0;
        if (resume > resumableSize || resume < 0)
            return Fail("range not satisfiable", HfsUris.HttpRangeNotSatisfiable);
        if (strictResume && resumableSize > resume)
        {
            var pending = FindPendingDeletion(tempName);
            if (pending is null || pending.Mtime == mtime)
            {
                context.Response.Headers["x-size"] = resumableSize.ToString(CultureInfo.InvariantCulture);
                if (pending is null)
                    context.Response.Headers[MtimeCheckHeader] = "not-available";
                return new Outcome(null, null, HfsUris.HttpPreconditionFailed);
            }
        }
        if (resume == 0)
        {
            CancelDeletion(tempName);
            DeleteOwner(tempUri);
            TryDelete(tempName);
        }
        else
        {
            CancelDeletion(tempName);
        }

        var sessionId = EnsureSessionId(state);
        var username = state.Username;
        var approved = admin;
        var parentDir = Path.GetDirectoryName(fullPath)!;
        var parentExisted = Directory.Exists(parentDir);
        Directory.CreateDirectory(parentDir);
        if (!parentExisted && parts.Length > 1)
            SetOwner(BuildVfsUri(folderUri, string.Join('/', parts[..^1])), NewOwner(state, sessionId, null));

        var startArgs = new UploadEventArgs
        {
            State = state,
            TempName = tempName,
            FullPath = fullPath,
            Resume = resume,
            FullSize = stillToWrite + resume,
        };
        var started = _events?.Emit("uploadStart", startArgs);
        if (started?.IsDefaultPrevented == true)
            return Fail("forbidden", HfsUris.HttpForbidden);

        var slot = new UploadSlot(Math.Max(0, stillToWrite), resume, username, sessionId, requestId);
        _active[tempName] = slot;
        try
        {
            if (simulate is not null)
            {
                // `simulate` requests only exercise the protocol/error path.
                CancelDeletion(tempName);
                TryDelete(tempName);
                return new Outcome(null, null, HfsUris.HttpOk);
            }

            using (var file = new FileStream(
                tempName,
                resume > 0 ? FileMode.Open : FileMode.Create,
                FileAccess.Write,
                FileShare.Read,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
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
        }
        catch (BadHttpRequestException)
        {
            // Multipart parsing errors are reported by the POST caller as 400.
            throw;
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            MarkUnfinished(tempUri, tempName, state, cfg, sessionId);
            return Fail("aborted", HfsUris.HttpBadRequest);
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
            var targetNode = tree.GetNodeByName(Path.GetFileName(fullPath), folder);
            if (targetNode is null || !tree.CheckPermission(targetNode, PermissionKeys.CanDelete, access).IsAllowed)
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
            MoveMeta(tempUri, BuildVfsUri(folderUri, Path.GetFileName(destination)));
            DeleteOwner(tempUri);
            CancelDeletion(tempName);
            if (mtime > 0)
                File.SetLastWriteTimeUtc(destination, DateTimeOffset.FromUnixTimeMilliseconds(mtime).UtcDateTime);

            var finalUri = BuildVfsUri(folderUri, Path.GetFileName(destination));
            SetMeta(finalUri, new UploadMeta(username, state.ClientIp, approved, Completed: true));
            SetOwner(finalUri, NewOwner(state, sessionId, null));

            var comment = state.GetQueryValue("comment");
            if (!string.IsNullOrEmpty(comment))
                SetComment(destination, comment, cfg);

            startArgs.FullPath = destination;
            startArgs.Uri = finalUri;
            _events?.Emit("uploadFinished", startArgs);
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
        if (seconds is > 0)
            ScheduleDelayedDelete(tempName, tempUri, state.GetQueryValue("mtime"), seconds.Value);
    }

    private void ScheduleDelayedDelete(string tempName, string tempUri, string? mtimeText, long seconds)
    {
        var identity = FileIdentity(tempName);
        if (identity is null)
            return;
        var mtime = long.TryParse(mtimeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : (long?)null;
        var entry = new PendingDeletion(
            Path.GetFullPath(tempName), tempUri, identity, mtime,
            DateTimeOffset.UtcNow.AddSeconds(seconds));
        _pendingDeletes[entry.Path] = entry;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds)).ConfigureAwait(false);
                RemoveIfExpired(entry);
            }
            catch
            {
            }
        });
    }

    private void RemoveIfExpired(PendingDeletion entry)
    {
        if (!_pendingDeletes.TryGetValue(entry.Path, out var current) || !ReferenceEquals(current, entry))
            return;
        var remaining = entry.Expires - DateTimeOffset.UtcNow;
        if (remaining > TimeSpan.Zero)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(remaining).ConfigureAwait(false);
                    RemoveIfExpired(entry);
                }
                catch
                {
                }
            });
            return;
        }
        _pendingDeletes.TryRemove(entry.Path, out _);
        if (!string.Equals(FileIdentity(entry.Path), entry.Identity, StringComparison.Ordinal))
            return;
        TryDelete(entry.Path);
        DeleteOwner(entry.TempUri);
    }

    private PendingDeletion? FindPendingDeletion(string tempName) =>
        _pendingDeletes.TryGetValue(Path.GetFullPath(tempName), out var entry) ? entry : null;

    private void CancelDeletion(string tempName) =>
        _pendingDeletes.TryRemove(Path.GetFullPath(tempName), out _);

    private static string? FileIdentity(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? $"{file.Length}:{file.LastWriteTimeUtc.Ticks}:{file.CreationTimeUtc.Ticks}" : null;
        }
        catch
        {
            return null;
        }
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

    private static bool MatchesSlotOwner(UploadSlot slot, HfsRequestState state)
    {
        var sessionId = state.SessionHolder?.GetSession()?.GetString("sessionId");
        return sessionId is not null && string.Equals(slot.SessionId, sessionId, StringComparison.Ordinal)
            || state.Username is { Length: > 0 } username
                && string.Equals(slot.Username, username, StringComparison.Ordinal);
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

    private static (string Folder, string? Filename) SplitDecodedPath(string path)
    {
        var decoded = PathUtil.SafeDecodeUriComponent(path, null);
        if (decoded is null)
            return ("/", null);
        decoded = decoded.Replace('\\', '/');
        var slash = decoded.LastIndexOf('/');
        var filename = slash < 0 ? decoded : decoded[(slash + 1)..];
        var folder = slash <= 0 ? "/" : decoded[..slash];
        return (folder, filename.Length == 0 ? null : filename);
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

    private void SetComment(string source, string comment, HfsConfig cfg)
    {
        var key = HfsKeys.FileAttr(source + "|comment");
        if (cfg.CommentsStorage is "attr" or "attr+ion")
        {
            _store.SetString(key, comment);
        }
        if (cfg.CommentsStorage is "" or "attr+ion")
        {
            DescriptIon.Set(source, comment, DescriptIon.ResolveEncoding(cfg.DescriptIonEncoding));
        }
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

    private static async Task WritePutResponseAsync(HttpContext context, UploadResult outcome)
    {
        context.Response.StatusCode = outcome.Status == 0 ? HfsUris.HttpOk : outcome.Status;
        byte[]? bytes = null;
        if (outcome.Uri is not null)
        {
            var result = new JsonObject();
            result["uri"] = outcome.Uri;
            context.Response.ContentType = "application/json; charset=utf-8";
            bytes = Encoding.UTF8.GetBytes(result.ToJsonString());
        }
        else if (outcome.Error is not null)
        {
            context.Response.ContentType = "text/plain; charset=utf-8";
            bytes = Encoding.UTF8.GetBytes(outcome.Error);
        }
        if (bytes is null || context.Response.StatusCode == HfsUris.HttpNoContent)
            return;
        context.Response.ContentLength = bytes.Length;
        await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    private static Outcome Fail(string message, int status) => new(null, message, status);

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
