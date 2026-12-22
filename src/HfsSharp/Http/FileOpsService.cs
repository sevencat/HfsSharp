using System.Text;
using System.Text.Json.Nodes;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Plugins;
using HfsSharp.Storage;
using HfsSharp.Vfs;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>descript.ion reader/writer matching HFS comments.ts encoding and quoting rules.</summary>
public static class DescriptIon
{
    public const string MainFile = "descript.ion";
    public const string AltFile = "DESCRIPT.ION";
    private static readonly byte[] MultilineSuffix = [4, 0xC2];

    private static byte[] SuffixFor(Encoding encoding) =>
        encoding.CodePage is 1200 or 1201 ? encoding.GetBytes("\u0004\u00C2") : MultilineSuffix;

    public static Encoding ResolveEncoding(string? name) => (name ?? "").Trim().ToLowerInvariant() switch
    {
        "" or "utf8" or "utf-8" => new UTF8Encoding(false),
        "unicode" or "utf16" or "utf-16" or "utf-16le" => Encoding.Unicode,
        "unicodebig" or "utf-16be" => Encoding.BigEndianUnicode,
        "latin1" or "iso-8859-1" or "iso8859-1" or "cp1252" or "windows-1252" => Encoding.Latin1,
        "ascii" or "us-ascii" => Encoding.ASCII,
        _ => new UTF8Encoding(false),
    };

    private static string FilePath(string folder)
    {
        var main = Path.Combine(folder, MainFile);
        var alt = Path.Combine(folder, AltFile);
        return File.Exists(alt) && !File.Exists(main) ? alt : main;
    }

    public static Dictionary<string, string> Read(string folder, Encoding encoding)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var path = FilePath(folder);
        if (!File.Exists(path))
            return result;
        var raw = File.ReadAllBytes(path);
        var suffix = SuffixFor(encoding);
        var newline = encoding.GetBytes("\n");
        var cleaned = new List<byte>(raw.Length);
        for (var i = 0; i < raw.Length;)
        {
            var matched = i + suffix.Length <= raw.Length
                && suffix.SequenceEqual(raw.Skip(i).Take(suffix.Length));
            if (matched && i + suffix.Length < raw.Length)
            {
                var nextLength = Math.Min(newline.Length, raw.Length - i - suffix.Length);
                var next = encoding.GetString(raw, i + suffix.Length, nextLength);
                matched = next is "\n" or "\r";
            }
            if (matched)
            {
                cleaned.AddRange(newline);
                i += suffix.Length;
                continue;
            }
            cleaned.Add(raw[i]);
            i++;
        }
        foreach (var line in encoding.GetString(cleaned.ToArray()).Split('\n'))
        {
            if (line.Length == 0)
                continue;
            var quoted = line[0] == '"';
            var separator = quoted ? line.IndexOf('"', 2) + 1 : line.IndexOf(' ');
            if (separator <= (quoted ? 1 : 0))
                continue;
            var name = quoted ? line[1..(separator - 1)] : line[..separator];
            if (name.Length == 0)
                continue;
            result[name] = line[(separator + 1)..].Replace("\\n", "\n", StringComparison.Ordinal);
        }
        return result;
    }

    public static void Write(string folder, Encoding encoding, Dictionary<string, string> comments)
    {
        var path = FilePath(folder);
        if (comments.Count == 0)
        {
            if (File.Exists(path))
                File.Delete(path);
            return;
        }
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        foreach (var (name, comment) in comments)
        {
            var line = (name.Contains(' ') ? $"\"{name}\"" : name) + " "
                + (comment.Contains('\n') ? comment.Replace("\n", "\\n", StringComparison.Ordinal) : comment);
            stream.Write(encoding.GetBytes(line));
            if (comment.Contains('\n'))
                stream.Write(SuffixFor(encoding));
            stream.Write(encoding.GetBytes("\n"));
        }
    }

    public static string? Get(string source, Encoding encoding)
    {
        var folder = Path.GetDirectoryName(source);
        return string.IsNullOrEmpty(folder)
            ? null
            : Read(folder, encoding).GetValueOrDefault(Path.GetFileName(source));
    }

    public static void Set(string source, string comment, Encoding encoding)
    {
        var folder = Path.GetDirectoryName(source);
        if (string.IsNullOrEmpty(folder))
            return;
        var comments = Read(folder, encoding);
        var name = Path.GetFileName(source);
        if (string.IsNullOrEmpty(comment))
            comments.Remove(name);
        else
            comments[name] = comment;
        Write(folder, encoding, comments);
    }
}

/// <summary>Arguments of the cancellable HFS <c>deleting</c> event.</summary>
public sealed record DeleteEventArgs(VfsNode Node, HfsRequestState State)
{
    public HttpContext Ctx => State.Context;
}

/// <summary>
/// File operations and metadata APIs ported from HFS frontEndApis.ts, comments.ts,
/// fileAttr.ts and deletePermission.ts. Metadata follows physical moves; comments
/// are stored in descript.ion and/or BLite according to comments_storage.
/// </summary>
public sealed class FileOpsService
{
    private readonly HfsConfigService _config;
    private readonly AccountService _accounts;
    private readonly HfsStore _store;
    private readonly EventBus? _events;

    public FileOpsService(HfsConfigService config, AccountService accounts, HfsStore store, EventBus? events = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _events = events;
    }

    public void Register(ApiDispatcher api)
    {
        ArgumentNullException.ThrowIfNull(api);
        api.RegisterJson("create_folder", CreateFolderAsync);
        api.RegisterJson("rename", RenameAsync);
        api.RegisterJson("move_files", MoveFilesAsync);
        api.RegisterJson("copy_files", CopyFilesAsync);
        api.RegisterJson("delete", DeleteAsync);
        api.RegisterJson("comment", CommentAsync);
        api.RegisterJson("get_file_details", GetFileDetailsAsync);
        api.RegisterJson("set_upload_approved", SetUploadApprovedAsync);
        api.RegisterJson("get_file_attr", GetFileAttrAsync);
        api.RegisterJson("set_file_attr", SetFileAttrAsync);
    }

    /// <summary>Reads a persisted upload owner by VFS path.</summary>
    public UploadOwner? GetUploadOwner(string vfsPath) =>
        _store.Get(HfsKeys.UploadOwner(vfsPath), HfsJsonContext.Default.UploadOwner);

    /// <summary>Reads a comment for a physical path, from BLite and/or descript.ion.</summary>
    public string? GetComment(string source, HfsConfig cfg)
    {
        var fromAttribute = _store.GetString(CommentKey(source));
        if (!string.IsNullOrEmpty(fromAttribute))
            return fromAttribute;
        return UsesIon(cfg) ? DescriptIon.Get(source, DescriptIon.ResolveEncoding(cfg.DescriptIonEncoding)) : null;
    }

    private static string CommentKey(string source) => HfsKeys.FileAttr(source + "|comment");

    private void SetComment(string vfsPath, string source, string comment, HfsConfig cfg)
    {
        var key = CommentKey(source);
        if (UsesAttribute(cfg))
        {
            if (string.IsNullOrEmpty(comment))
                _store.Delete(key);
            else
                _store.SetString(key, comment);
        }
        if (UsesIon(cfg))
            DescriptIon.Set(source, comment, DescriptIon.ResolveEncoding(cfg.DescriptIonEncoding));
    }

    private static bool UsesAttribute(HfsConfig cfg) => cfg.CommentsStorage is "attr" or "attr+ion";

    private static bool UsesIon(HfsConfig cfg) => cfg.CommentsStorage is "" or "attr+ion";

    private static string AttrKey(string vfsPath, string attr) => HfsKeys.FileAttr(vfsPath + "|" + attr);

    private static string JoinVfs(string parent, string name) =>
        parent.TrimEnd('/') + "/" + name.TrimStart('/');

    private static string ParentVfs(string vfsPath)
    {
        var index = vfsPath.LastIndexOf('/');
        return index <= 0 ? "/" : vfsPath[..index];
    }

    private static string VfsPathOf(VfsNode node, HfsRequestState? state)
    {
        if (!string.IsNullOrEmpty(node.VfsPath))
            return node.VfsPath;
        return JoinVfs(state?.Path ?? "/", VfsNode.EncodeName(node.Name.TrimEnd('/')));
    }

    private (VfsTree Tree, VfsAccess Access) Context(HfsRequestState state, HfsConfig cfg)
    {
        var tree = new VfsTree(cfg.Vfs, _accounts, cfg);
        return (tree, VfsAccess.FromState(state, _accounts, cfg));
    }

    private static void Check(VfsTree tree, VfsNode node, string permission, VfsAccess access)
    {
        var result = tree.CheckPermission(node, permission, access);
        if (!result.IsAllowed)
            throw new ApiException(result.Code == 0 ? HfsUris.HttpForbidden : result.Code);
    }

    private static string String(JsonObject parameters, string name) =>
        SessionJson.AssertString(parameters, name);

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private Task<JsonNode?> CreateFolderAsync(HttpContext context, HfsRequestState state, JsonObject p)
    {
        var cfg = _config.Current;
        var uri = String(p, "uri");
        var name = String(p, "name");
        if (!VfsNode.IsValidFileName(name))
            throw new ApiException(HfsUris.HttpBadRequest, "bad name");
        var (tree, access) = Context(state, cfg);
        var parent = tree.UrlToNode(uri, access) ?? throw new ApiException(HfsUris.HttpNotFound, "parent not found");
        Check(tree, parent, PermissionKeys.CanUpload, access);
        if (string.IsNullOrEmpty(parent.Source))
            throw new ApiException(HfsUris.HttpBadRequest);
        var destination = Path.Combine(parent.Source, name);
        if (Exists(destination))
            throw new ApiException(HfsUris.HttpConflict);
        Directory.CreateDirectory(destination);
        var vfsPath = JoinVfs(VfsPathOf(parent, state), VfsNode.EncodeName(name));
        var sessionId = UploadService.EnsureSessionId(state);
        _store.Set(HfsKeys.UploadOwner(vfsPath), NewOwner(state, sessionId, destination),
            HfsJsonContext.Default.UploadOwner);
        return Task.FromResult<JsonNode?>(new JsonObject());
    }

    private Task<JsonNode?> RenameAsync(HttpContext context, HfsRequestState state, JsonObject p)
    {
        var cfg = _config.Current;
        var uri = String(p, "uri");
        var newName = String(p, "dest");
        var (tree, access) = Context(state, cfg);
        var node = tree.UrlToNode(uri, access) ?? throw new ApiException(HfsUris.HttpNotFound);
        if (node.IsRoot || !VfsNode.IsValidFileName(newName))
            throw new ApiException(HfsUris.HttpForbidden);
        Check(tree, node, PermissionKeys.CanDelete, access);
        if (string.IsNullOrEmpty(node.Source))
            throw new ApiException(HfsUris.HttpFailedDependency);

        var source = node.Source;
        var destination = Path.Combine(Path.GetDirectoryName(source)!, newName);
        var oldVfs = VfsPathOf(node, state);
        var newVfs = JoinVfs(ParentVfs(oldVfs), VfsNode.EncodeName(newName));
        if (Exists(destination) && !SamePath(destination, source))
            CheckDestinationOverwrite(tree, access, newVfs);

        var backup = Capture(oldVfs);
        var commentBackup = CaptureComment(source);
        var physicalMoved = false;
        try
        {
            MovePhysical(source, destination);
            physicalMoved = true;
            MoveMetadata(oldVfs, newVfs, source, destination, cfg);
        }
        catch
        {
            if (physicalMoved)
            {
                try { if (Exists(destination) && !Exists(source)) MovePhysical(destination, source); }
                catch { }
            }
            Restore(oldVfs, newVfs, backup);
            RestoreComment(source, commentBackup);
            throw new ApiException(HfsUris.HttpServerError);
        }
        return Task.FromResult<JsonNode?>(new JsonObject());
    }

    private Task<JsonNode?> MoveFilesAsync(HttpContext context, HfsRequestState state, JsonObject p) =>
        TransferAsync(state, p, copy: false);

    private Task<JsonNode?> CopyFilesAsync(HttpContext context, HfsRequestState state, JsonObject p) =>
        TransferAsync(state, p, copy: true);

    private Task<JsonNode?> TransferAsync(HfsRequestState state, JsonObject p, bool copy)
    {
        var cfg = _config.Current;
        if (p["uri_from"] is not JsonArray fromArray)
            throw new ApiException(HfsUris.HttpBadRequest);
        var uriTo = String(p, "uri_to");
        var (tree, access) = Context(state, cfg);
        var destinationNode = tree.UrlToNode(uriTo, access) ?? throw new ApiException(HfsUris.HttpNotFound);
        if (tree.NodeIsFolder(destinationNode) != true)
            throw new ApiException(HfsUris.HttpMethodNotAllowed);
        Check(tree, destinationNode, PermissionKeys.CanUpload, access);

        var errors = new JsonArray();
        foreach (var item in fromArray)
        {
            var status = HfsUris.HttpOk;
            if (item is not JsonValue value || !value.TryGetValue<string>(out var from) || string.IsNullOrEmpty(from))
            {
                status = HfsUris.HttpBadRequest;
            }
            else
            {
                try
                {
                    status = TransferOne(tree, access, destinationNode, from, state, cfg, copy);
                }
                catch (ApiException ex)
                {
                    status = ex.StatusCode;
                }
                catch
                {
                    status = HfsUris.HttpServerError;
                }
            }
            errors.Add((JsonNode?)JsonValue.Create(status));
        }
        return Task.FromResult<JsonNode?>(new JsonObject { ["errors"] = errors });
    }

    private int TransferOne(VfsTree tree, VfsAccess access, VfsNode destinationNode, string from,
        HfsRequestState state, HfsConfig cfg, bool copy)
    {
        var sourceNode = tree.UrlToNode(from, access) ?? throw new ApiException(HfsUris.HttpNotFound);
        if (string.IsNullOrEmpty(sourceNode.Source))
            throw new ApiException(HfsUris.HttpNotFound);
        Check(tree, sourceNode, copy ? PermissionKeys.CanRead : PermissionKeys.CanDelete, access);
        var source = sourceNode.Source;
        var name = Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var destination = Path.Combine(destinationNode.Source!, name);
        var sourceVfs = VfsPathOf(sourceNode, state);
        var destinationVfs = JoinVfs(VfsPathOf(destinationNode, state), VfsNode.EncodeName(name));
        if (Exists(destination) && !SamePath(destination, source))
            CheckDestinationOverwrite(tree, access, destinationVfs);

        if (copy)
        {
            var backup = Capture(destinationVfs);
            try
            {
                CopyPhysical(source, destination);
                CopyMetadata(sourceVfs, destinationVfs, source, destination, cfg, state);
            }
            catch
            {
                Restore(destinationVfs, "", backup);
                throw;
            }
            return HfsUris.HttpOk;
        }

        var sourceBackup = Capture(sourceVfs);
        var destinationBackup = Capture(destinationVfs);
        var commentBackup = CaptureComment(source);
        var moved = false;
        try
        {
            MovePhysical(source, destination);
            moved = true;
            MoveMetadata(sourceVfs, destinationVfs, source, destination, cfg);
        }
        catch
        {
            if (moved)
            {
                try { if (Exists(destination) && !Exists(source)) MovePhysical(destination, source); }
                catch { }
            }
            Restore(sourceVfs, sourceVfs, sourceBackup);
            Restore(destinationVfs, destinationVfs, destinationBackup);
            RestoreComment(source, commentBackup);
            throw;
        }
        return HfsUris.HttpOk;
    }

    private static void CheckDestinationOverwrite(VfsTree tree, VfsAccess access, string destinationVfs)
    {
        var existing = tree.UrlToNode(destinationVfs, access,
            options: new VfsLookupOptions(IncludeHidden: true, AllowMissing: true));
        if (existing is not null)
            Check(tree, existing, PermissionKeys.CanDelete, access);
    }

    /// <summary>Deletes a shared file/folder and returns the HFS status code without writing a response.</summary>
    public async Task<int> DeleteSharedAsync(HttpContext context, HfsRequestState state, string uri)
    {
        try
        {
            await DeleteCoreAsync(context, state, uri).ConfigureAwait(false);
            return HfsUris.HttpOk;
        }
        catch (ApiException ex)
        {
            return ex.StatusCode;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return HfsUris.HttpServerError;
        }
    }

    /// <summary>Handles plain HTTP DELETE on a shared file/folder (serveGuiAndSharedFiles.ts).</summary>
    public async Task<bool> HandleHttpDeleteAsync(HttpContext context, HfsRequestState state)
    {
        if (!HttpMethods.IsDelete(context.Request.Method))
            return false;
        context.Response.StatusCode = await DeleteSharedAsync(context, state, state.Path).ConfigureAwait(false);
        return true;
    }

    private async Task<JsonNode?> DeleteAsync(HttpContext context, HfsRequestState state, JsonObject p)
    {
        await DeleteCoreAsync(context, state, String(p, "uri"), HfsUris.HttpFailedDependency).ConfigureAwait(false);
        return new JsonObject();
    }

    private async Task DeleteCoreAsync(
        HttpContext context, HfsRequestState state, string uri,
        int missingSourceStatus = HfsUris.HttpMethodNotAllowed)
    {
        var cfg = _config.Current;
        var (tree, access) = Context(state, cfg);
        var node = tree.UrlToNode(uri, access) ?? throw new ApiException(HfsUris.HttpNotFound);
        if (string.IsNullOrEmpty(node.Source))
            throw new ApiException(missingSourceStatus);
        if (!File.Exists(node.Source) && !Directory.Exists(node.Source))
            throw new ApiException(HfsUris.HttpNotFound);
        CheckDeleteTree(tree, node, node.Source, access);
        if (_events is not null)
        {
            var result = await _events.EmitAsync("deleting", new DeleteEventArgs(node, state)).ConfigureAwait(false);
            if (result.IsDefaultPrevented)
                throw new ApiException(HfsUris.HttpFailedDependency);
        }
        DeletePhysical(node.Source);
        DeleteMetadata(VfsPathOf(node, state), node.Source, cfg);
    }

    private void CheckDeleteTree(VfsTree tree, VfsNode node, string source, VfsAccess access)
    {
        Check(tree, node, PermissionKeys.CanDelete, access);
        if (!Directory.Exists(source))
            return;
        var baseVfs = VfsPathOf(node, null);
        foreach (var entry in Directory.EnumerateFileSystemEntries(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, entry).Replace('\\', '/');
            var childVfs = baseVfs.TrimEnd('/') + "/"
                + string.Join('/', relative.Split('/').Select(VfsNode.EncodeName));
            var child = tree.UrlToNode(childVfs, access,
                options: new VfsLookupOptions(IncludeHidden: true, AllowMissing: true));
            if (child is null || !tree.CheckPermission(child, PermissionKeys.CanDelete, access).IsAllowed)
                throw new ApiException(HfsUris.HttpForbidden);
        }
    }

    private Task<JsonNode?> CommentAsync(HttpContext context, HfsRequestState state, JsonObject p)
    {
        var cfg = _config.Current;
        var uri = String(p, "uri");
        var comment = String(p, "comment");
        var (tree, access) = Context(state, cfg);
        var node = tree.UrlToNode(uri, access) ?? throw new ApiException(HfsUris.HttpNotFound);
        Check(tree, node, PermissionKeys.CanUpload, access);
        if (string.IsNullOrEmpty(node.Source))
            throw new ApiException(HfsUris.HttpFailedDependency);
        SetComment(VfsPathOf(node, state), node.Source, comment, cfg);
        return Task.FromResult<JsonNode?>(new JsonObject());
    }

    private async Task<JsonNode?> GetFileDetailsAsync(HttpContext context, HfsRequestState state, JsonObject p)
    {
        var cfg = _config.Current;
        if (p["uris"] is not JsonArray uris || uris.Count == 0
            || uris[0] is not JsonValue first || !first.TryGetValue<string>(out _))
            throw new ApiException(HfsUris.HttpBadRequest, "bad uris");
        var (tree, access) = Context(state, cfg);
        var isAdmin = AdminAccessPolicy.CtxAdminAccess(state, cfg, _accounts, state.Account);
        var showUploader = new WhoEvaluator(_accounts)
            .CheckSimple(WhoValue.ParseConfig(cfg.ShowUploader), state.Username, isAdmin).IsAllowed;
        var details = new JsonArray();
        if (!showUploader)
            return new JsonObject { ["details"] = details };
        foreach (var item in uris)
        {
            if (item is not JsonValue value || !value.TryGetValue<string>(out var uri))
            {
                details.Add((JsonNode?)JsonValue.Create(false));
                continue;
            }
            var node = tree.UrlToNode(uri, access);
            if (node is null || !tree.CheckPermission(node, PermissionKeys.CanSee, access).IsAllowed)
            {
                details.Add((JsonNode?)JsonValue.Create(false));
                continue;
            }
            var vfsPath = VfsPathOf(node, state);
            var meta = _store.Get(HfsKeys.FileAttr(vfsPath + ":uploader"),
                HfsJsonContext.Default.UploadMeta);
            var owner = _store.Get(HfsKeys.UploadOwner(vfsPath), HfsJsonContext.Default.UploadOwner);
            if (meta is null && owner is null)
            {
                details.Add((JsonNode?)JsonValue.Create(false));
                continue;
            }
            var mime = FileDownloadService.ResolveMime(node.Source ?? node.Name, node.Mime,
                MimeConfig.FromConfig(cfg));
            var detail = new JsonObject
            {
                ["upload"] = new JsonObject
                {
                    ["username"] = meta?.Username ?? owner?.Username,
                    ["ip"] = isAdmin ? meta?.Ip ?? owner?.Ip : null,
                    ["approved"] = meta?.Approved ?? true,
                    ["completed"] = meta?.Completed ?? true,
                },
                ["activeContent"] = isAdmin && MimeTypes.IsActiveContentMime(mime),
            };
            details.Add((JsonNode?)detail);
            if (_events is not null)
                await _events.EmitAsync(PluginEventNames.FileDetails,
                    new PluginFileDetailsEventArgs(detail, uri, isAdmin, meta, owner)).ConfigureAwait(false);
        }
        return new JsonObject { ["details"] = details };
    }

    private Task<JsonNode?> SetUploadApprovedAsync(HttpContext context, HfsRequestState state, JsonObject p)
    {
        var cfg = _config.Current;
        ApiParams.AssertTypes(p, "string", "uri");
        ApiParams.AssertTypes(p, "boolean", "approved");
        if (!AdminAccessPolicy.CtxAdminAccess(state, cfg, _accounts, state.Account))
            throw new ApiException(HfsUris.HttpUnauthorized);
        var (tree, access) = Context(state, cfg);
        var node = tree.UrlToNode(ApiParams.String(p, "uri"), access)
            ?? throw new ApiException(HfsUris.HttpNotFound);
        if (string.IsNullOrEmpty(node.Source) || !Exists(node.Source))
            throw new ApiException(HfsUris.HttpNotFound);
        var mime = FileDownloadService.ResolveMime(node.Source, node.Mime, MimeConfig.FromConfig(cfg));
        if (!MimeTypes.IsActiveContentMime(mime))
            throw new ApiException(HfsUris.HttpBadRequest);
        var key = HfsKeys.FileAttr(VfsPathOf(node, state) + ":uploader");
        var meta = _store.Get(key, HfsJsonContext.Default.UploadMeta)
            ?? throw new ApiException(HfsUris.HttpFailedDependency);
        _store.Set(key, meta with { Approved = ApiParams.Bool(p, "approved") },
            HfsJsonContext.Default.UploadMeta);
        return Task.FromResult<JsonNode?>(new JsonObject());
    }

    private Task<JsonNode?> GetFileAttrAsync(HttpContext context, HfsRequestState state, JsonObject p)
    {
        var cfg = _config.Current;
        var uri = String(p, "uri");
        var (tree, access) = Context(state, cfg);
        var node = tree.UrlToNode(uri, access) ?? throw new ApiException(HfsUris.HttpNotFound);
        var vfsPath = VfsPathOf(node, state);
        var attributes = new JsonArray();
        if (!string.IsNullOrEmpty(node.Source) && Exists(node.Source))
        {
            foreach (var name in Win32FileAttributes.Get(node.Source))
                attributes.Add((JsonNode?)JsonValue.Create(name));
        }
        return Task.FromResult<JsonNode?>(new JsonObject
        {
            ["attributes"] = attributes,
            ["comment"] = string.IsNullOrEmpty(node.Source) ? null : GetComment(node.Source, cfg),
            ["uploader"] = _store.Get(HfsKeys.FileAttr(vfsPath + ":uploader"),
                HfsJsonContext.Default.UploadMeta) is { } meta
                ? new JsonObject
                {
                    ["username"] = meta.Username,
                    ["approved"] = meta.Approved,
                    ["completed"] = meta.Completed,
                }
                : null,
        });
    }

    private Task<JsonNode?> SetFileAttrAsync(HttpContext context, HfsRequestState state, JsonObject p)
    {
        var cfg = _config.Current;
        var uri = String(p, "uri");
        var (tree, access) = Context(state, cfg);
        var node = tree.UrlToNode(uri, access) ?? throw new ApiException(HfsUris.HttpNotFound);
        Check(tree, node, PermissionKeys.CanUpload, access);
        if (string.IsNullOrEmpty(node.Source) || !Exists(node.Source))
            throw new ApiException(HfsUris.HttpNotFound);
        if (p["attributes"] is not JsonArray list)
            throw new ApiException(HfsUris.HttpBadRequest);
        var names = new List<string>();
        foreach (var item in list)
        {
            if (item is not JsonValue value || !value.TryGetValue<string>(out var text)
                || !Win32FileAttributes.IsSettable(text))
                throw new ApiException(HfsUris.HttpBadRequest);
            names.Add(text);
        }
        try
        {
            Win32FileAttributes.Set(node.Source, names);
        }
        catch (ArgumentException)
        {
            throw new ApiException(HfsUris.HttpBadRequest);
        }
        return Task.FromResult<JsonNode?>(new JsonObject());
    }

    private void MoveMetadata(string oldVfs, string newVfs, string oldSource, string newSource, HfsConfig cfg)
    {
        var comment = GetComment(oldSource, cfg);
        SetComment(oldVfs, oldSource, "", cfg);
        if (!string.IsNullOrEmpty(comment))
            SetComment(newVfs, newSource, comment, cfg);
        RemapPrefix(oldVfs, newVfs);
    }

    private void CopyMetadata(string oldVfs, string newVfs, string oldSource, string newSource,
        HfsConfig cfg, HfsRequestState state)
    {
        var comment = GetComment(oldSource, cfg);
        if (!string.IsNullOrEmpty(comment))
            SetComment(newVfs, newSource, comment, cfg);
        var meta = _store.Get(HfsKeys.FileAttr(oldVfs + ":uploader"), HfsJsonContext.Default.UploadMeta);
        if (meta is not null)
            _store.Set(HfsKeys.FileAttr(newVfs + ":uploader"), meta, HfsJsonContext.Default.UploadMeta);
        var sessionId = UploadService.EnsureSessionId(state);
        _store.Set(HfsKeys.UploadOwner(newVfs), NewOwner(state, sessionId, newSource),
            HfsJsonContext.Default.UploadOwner);
    }

    private byte[]? CaptureComment(string source) => _store.GetBytes(CommentKey(source));

    private void RestoreComment(string source, byte[]? data)
    {
        var key = CommentKey(source);
        if (data is null)
            _store.Delete(key);
        else
            _store.SetBytes(key, data);
    }

    private void DeleteMetadata(string vfsPath, string source, HfsConfig cfg)
    {
        SetComment(vfsPath, source, "", cfg);
        DeletePrefix(vfsPath);
    }

    private List<(string Key, byte[]? Value)> Capture(string vfsPath)
    {
        var result = new List<(string, byte[]?)>();
        foreach (var prefix in new[] { HfsKeys.FileAttrPrefix, HfsKeys.UploadOwnerPrefix })
        {
            var baseKey = prefix + vfsPath;
            foreach (var key in _store.ScanKeys(prefix))
            {
                if (key == baseKey || key.StartsWith(baseKey + "/", StringComparison.Ordinal)
                    || key.StartsWith(baseKey + ":", StringComparison.Ordinal)
                    || key.StartsWith(baseKey + "|", StringComparison.Ordinal))
                    result.Add((key, _store.GetBytes(key)));
            }
        }
        return result;
    }

    private void Restore(string vfsPath, string otherVfs, List<(string Key, byte[]? Value)> backup)
    {
        DeletePrefix(vfsPath);
        if (!string.IsNullOrEmpty(otherVfs) && otherVfs != vfsPath)
            DeletePrefix(otherVfs);
        foreach (var (key, value) in backup)
            if (value is not null)
                _store.SetBytes(key, value);
    }

    private void RemapPrefix(string from, string to)
    {
        var entries = Capture(from);
        DeletePrefix(from);
        DeletePrefix(to);
        foreach (var (key, value) in entries)
        {
            if (value is null)
                continue;
            var suffix = key[(key.IndexOf(':') + 1)..];
            var relative = suffix[from.Length..];
            var prefix = key[..(key.IndexOf(':') + 1)];
            _store.SetBytes(prefix + to + relative, value);
        }
    }

    private void DeletePrefix(string vfsPath)
    {
        foreach (var prefix in new[] { HfsKeys.FileAttrPrefix, HfsKeys.UploadOwnerPrefix })
        {
            var baseKey = prefix + vfsPath;
            foreach (var key in _store.ScanKeys(prefix).ToList())
            {
                if (key == baseKey || key.StartsWith(baseKey + "/", StringComparison.Ordinal)
                    || key.StartsWith(baseKey + ":", StringComparison.Ordinal)
                    || key.StartsWith(baseKey + "|", StringComparison.Ordinal))
                    _store.Delete(key);
            }
        }
    }

    private static UploadOwner NewOwner(HfsRequestState state, string? sessionId, string source) =>
        new(state.Username, state.Username is null ? sessionId : null, state.ClientIp,
            DateTimeOffset.UtcNow, null, source);

    private static void MovePhysical(string from, string to)
    {
        try
        {
            if (Directory.Exists(from))
                Directory.Move(from, to);
            else
                File.Move(from, to, overwrite: true);
        }
        catch (IOException) when (Path.GetPathRoot(Path.GetFullPath(from)) != Path.GetPathRoot(Path.GetFullPath(to)))
        {
            CopyPhysical(from, to);
            DeletePhysical(from);
        }
    }

    private static void CopyPhysical(string from, string to)
    {
        if (Directory.Exists(from))
        {
            Directory.CreateDirectory(to);
            foreach (var entry in Directory.EnumerateFileSystemEntries(from))
                CopyPhysical(entry, Path.Combine(to, Path.GetFileName(entry)));
        }
        else
        {
            File.Copy(from, to, overwrite: true);
        }
    }

    private static void DeletePhysical(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
        else if (File.Exists(path))
            File.Delete(path);
    }
}
