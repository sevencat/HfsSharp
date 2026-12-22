using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Plugins;
using HfsSharp.Vfs;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>HFS DirEntry wire format (short property names are intentional).</summary>
public sealed record FileListEntry(
    string Name,
    bool IsFolder,
    long? Size,
    DateTimeOffset? Modified,
    DateTimeOffset? Created,
    string Permissions,
    string? Comment,
    bool? Web,
    string? Url,
    string? Target,
    string? Icon,
    long? Order);

public sealed record FolderSize(long Bytes, long Files, long Folders);

public sealed record BasicListingResult(
    PermissionResult Status,
    VfsNode? Folder,
    JsonObject Props,
    IReadOnlyList<FileListEntry> Entries);

/// <summary>Metadata for one streaming ZIP entry; file contents are never buffered.</summary>
public sealed record ZipEntrySpec(string Path, bool IsFolder, long Size, DateTimeOffset Modified, string Source);

/// <summary>
/// Directory listing, folder-size and streaming ZIP endpoints from HFS
/// api.get_file_list.ts / frontEndApis.ts / zip.ts.
/// </summary>
public sealed class FileBrowserService
{
    private readonly HfsConfigService _config;
    private readonly AccountService _accounts;
    private readonly FileDownloadService.DownloadCoordinator _coordinator;
    private readonly EventBus? _events;
    private readonly ConcurrentDictionary<string, FolderSize> _partialSizes = new(StringComparer.Ordinal);

    /// <summary>Optional plugin-style hook to drop entries from a listing.</summary>
    public Func<HttpContext, FileListEntry, VfsNode, Task<bool>>? DirEntryFilter { get; set; }

    /// <summary>Optional plugin-style hook to drop entries from a ZIP.</summary>
    public Func<ZipEntrySpec, Task<bool>>? ZipEntryFilter { get; set; }

    /// <summary>Optional file-metadata service providing stored comments to listings.</summary>
    public FileOpsService? Ops { get; set; }

    public FileBrowserService(
        HfsConfigService config,
        AccountService accounts,
        FileDownloadService.DownloadCoordinator coordinator,
        EventBus? events = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _events = events;
    }

    public void Register(ApiDispatcher api)
    {
        ArgumentNullException.ThrowIfNull(api);
        api.RegisterJson("get_file_list", GetFileListAsync);
        api.RegisterJson("get_folder_size_partial", GetFolderSizePartialAsync);
        api.RegisterJson("calculate_folder_size", CalculateFolderSizeAsync);
    }

    private sealed record RequestContextData(HfsConfig Config, VfsTree Tree, VfsAccess Access);

    private RequestContextData CreateContext(HfsRequestState state)
    {
        var cfg = _config.Current;
        return new RequestContextData(cfg, new VfsTree(cfg.Vfs, _accounts, cfg), VfsAccess.FromState(state, _accounts, cfg));
    }

    private static VfsAccess Effective(RequestContextData ctx, bool admin) =>
        admin && ctx.Access.IsAdmin ? new VfsAccess(ctx.Access.Username, true) : ctx.Access;

    // ---------------------------------------------------------------- API

    private async Task<JsonNode?> GetFileListAsync(HttpContext context, HfsRequestState state, JsonObject p)
    {
        var ctx = CreateContext(state);
        var options = ParseListOptions(p);
        var access = Effective(ctx, options.Admin);
        var node = ctx.Tree.UrlToNode(options.Uri, access);
        if (node is null)
            throw new ApiException(HfsUris.HttpNotFound);
        if (ctx.Tree.NodeIsFolder(node) != true)
        {
            var read = ctx.Tree.CheckPermission(node, PermissionKeys.CanRead, access);
            if (!read.IsAllowed)
                throw new ApiException(read.Code);
            throw new ApiException(HfsUris.HttpMethodNotAllowed);
        }
        var listPerm = ctx.Tree.CheckPermission(node, PermissionKeys.CanList, access);
        if (!listPerm.IsAllowed)
            throw new ApiException(listPerm.Code);

        var props = BuildProps(ctx, node, access);
        var entries = await BuildEntriesAsync(context, ctx, node, access, options, context.RequestAborted).ConfigureAwait(false);
        var array = new JsonArray();
        foreach (var entry in entries)
            array.Add((JsonNode)BuildEntryJson(entry, !options.ExcludeCreated, options.Uri));
        props["list"] = array;
        return props;
    }

    private Task<JsonNode?> GetFolderSizePartialAsync(HttpContext context, HfsRequestState state, JsonObject p)
    {
        var id = GetString(p, "id");
        if (string.IsNullOrEmpty(id))
            throw new ApiException(HfsUris.HttpBadRequest);
        return Task.FromResult<JsonNode?>(
            _partialSizes.TryGetValue(id, out var size) ? FolderSizeToJson(size) : throw new ApiException(HfsUris.HttpNotFound));
    }

    private async Task<JsonNode?> CalculateFolderSizeAsync(HttpContext context, HfsRequestState state, JsonObject p)
    {
        var uri = GetString(p, "uri") ?? "/";
        var id = GetString(p, "id");
        var ctx = CreateContext(state);
        var node = ctx.Tree.UrlToNode(uri, ctx.Access);
        if (node is null)
            throw new ApiException(HfsUris.HttpNotFound);
        if (ctx.Tree.NodeIsFolder(node) != true)
            throw new ApiException(HfsUris.HttpMethodNotAllowed);
        var listPerm = ctx.Tree.CheckPermission(node, PermissionKeys.CanList, ctx.Access);
        if (!listPerm.IsAllowed)
            throw new ApiException(listPerm.Code);

        if (!string.IsNullOrEmpty(id) && !_partialSizes.TryAdd(id, new FolderSize(0, 0, 0)))
            throw new ApiException(HfsUris.HttpConflict);

        long bytes = 0;
        long files = 0;
        long folders = 0;
        try
        {
            var entries = ctx.Tree.WalkNode(node, ctx.Access,
                new VfsWalkOptions(Depth: int.MaxValue));
            foreach (var entry in entries)
            {
                if (ctx.Tree.NodeIsFolder(entry) == true)
                {
                    folders++;
                }
                else
                {
                    var stat = await StatAsync(entry.Source, ctx.Config.FileTimeout, context.RequestAborted).ConfigureAwait(false);
                    bytes += stat.Size ?? 0;
                    files++;
                }
                if (!string.IsNullOrEmpty(id))
                    _partialSizes[id] = new FolderSize(bytes, files, folders);
            }
            return FolderSizeToJson(new FolderSize(bytes, files, folders));
        }
        finally
        {
            if (!string.IsNullOrEmpty(id))
                _partialSizes.TryRemove(id, out _);
        }
    }

    // ---------------------------------------------------------------- ?get=list and ?get=zip

    /// <summary>Builds a complete listing for server-rendered fallback pages.</summary>
    public async Task<BasicListingResult> GetBasicListingAsync(
        HttpContext context, HfsRequestState state, CancellationToken ct)
    {
        var ctx = CreateContext(state);
        var node = ctx.Tree.UrlToNode(state.Path, ctx.Access);
        if (node is null || ctx.Tree.NodeIsFolder(node) != true)
            return new BasicListingResult(new PermissionResult(HfsUris.HttpNotFound), null, new JsonObject(), []);

        var listPerm = ctx.Tree.CheckPermission(node, PermissionKeys.CanList, ctx.Access);
        if (!listPerm.IsAllowed)
            return new BasicListingResult(listPerm, null, new JsonObject(), []);

        var props = BuildProps(ctx, node, ctx.Access);
        var options = ParseListOptions(new JsonObject()) with { Uri = state.Path };
        var entries = await BuildEntriesAsync(context, ctx, node, ctx.Access, options, ct).ConfigureAwait(false);
        return new BasicListingResult(PermissionResult.Allowed, node, props, entries);
    }

    /// <summary>Streams the same contract as get_file_list as one JSON document.</summary>
    public async Task ServeListAsync(HttpContext context, HfsRequestState state, VfsNode folder)
    {
        var ctx = CreateContext(state);
        var options = ParseListOptions(state.Query ?? new JsonObject());
        options = options with { Uri = state.Path };
        var access = Effective(ctx, options.Admin);
        var listPerm = ctx.Tree.CheckPermission(folder, PermissionKeys.CanList, access);
        if (!listPerm.IsAllowed)
        {
            await HfsErrorPages.SendAsync(context, listPerm.Code, state.RevProxyPath).ConfigureAwait(false);
            return;
        }

        var props = BuildProps(ctx, folder, access);
        var entries = await BuildEntriesAsync(context, ctx, folder, access, options, context.RequestAborted).ConfigureAwait(false);

        context.Response.StatusCode = HfsUris.HttpOk;
        context.Response.ContentType = "application/json; charset=utf-8";
        var sb = new StringBuilder(512);
        sb.Append('{');
        var first = true;
        foreach (var kv in props)
        {
            if (!first)
                sb.Append(',');
            first = false;
            sb.Append(JsonValue.Create(kv.Key)!.ToJsonString()).Append(':')
                .Append(kv.Value?.ToJsonString() ?? "null");
        }
        if (!first)
            sb.Append(',');
        sb.Append("\"list\":[");
        await WriteChunkAsync(context, sb.ToString()).ConfigureAwait(false);

        for (var i = 0; i < entries.Count; i++)
        {
            if (i > 0)
                await WriteChunkAsync(context, ",").ConfigureAwait(false);
            await WriteChunkAsync(context, BuildEntryJson(entries[i], !options.ExcludeCreated, options.Uri).ToJsonString()).ConfigureAwait(false);
        }
        await WriteChunkAsync(context, "]}").ConfigureAwait(false);
    }

    /// <summary>Streams a ZIP archive without buffering file contents in memory.</summary>
    public async Task ServeZipAsync(HttpContext context, HfsRequestState state, VfsNode folder)
    {
        var ctx = CreateContext(state);
        var zipPerm = ctx.Tree.CheckPermission(folder, PermissionKeys.CanArchive, ctx.Access);
        if (!zipPerm.IsAllowed)
        {
            await HfsErrorPages.SendAsync(context, zipPerm.Code, state.RevProxyPath).ConfigureAwait(false);
            return;
        }

        var specs = await BuildZipSpecsAsync(ctx, folder, state.Query ?? new JsonObject(), context.RequestAborted).ConfigureAwait(false);
        var acquire = _coordinator.TryAcquire(state, ctx.Config, out var release);
        if (acquire == DownloadAcquireResult.Limited)
        {
            context.Response.Headers.RetryAfter = "60";
            await HfsErrorPages.SendAsync(context, HfsUris.HttpTooManyRequests, state.RevProxyPath).ConfigureAwait(false);
            return;
        }

        try
        {
            var estimate = EstimateZipSize(specs, ctx.Config.ZipCalculateSizeForSeconds);
            var baseName = !string.IsNullOrEmpty(folder.Name) ? folder.Name : VfsNode.DeriveName(folder.Source);
            if (string.IsNullOrEmpty(baseName))
                baseName = "archive";
            var name = baseName + ".zip";
            context.Response.StatusCode = HfsUris.HttpOk;
            context.Response.ContentType = "application/zip";
            context.Response.Headers.ContentDisposition = FileDownloadService.BuildContentDisposition(name, true);
            context.Response.Headers["X-HFS-Zip-Estimated-Size"] = estimate.ToString(CultureInfo.InvariantCulture);
            state.MarkDontLog();
            state.Length = estimate;
            state.CompressionDisabled = true;

            var group = _coordinator.GetThrottleGroup(state, ctx.Config);
            await using var throttledBody = new ThrottledStream(context.Response.Body, group, leaveOpen: true);
            await using var archive = new ZipArchive(throttledBody, ZipArchiveMode.Create, leaveOpen: true);
            var used = new HashSet<string>(StringComparer.Ordinal);
            var writtenFiles = new List<string>();
            foreach (var spec in specs)
            {
                if (!used.Add(spec.Path))
                    continue;
                if (ZipEntryFilter is not null && !await ZipEntryFilter(spec).ConfigureAwait(false))
                    continue;
                var entry = archive.CreateEntry(spec.Path, CompressionLevel.Fastest);
                if (!spec.IsFolder)
                {
                    entry.LastWriteTime = ClampZipTime(spec.Modified);
                    await using var source = new FileStream(spec.Source, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
                        FileOptions.SequentialScan | FileOptions.Asynchronous);
                    await using var target = entry.Open();
                    await source.CopyToAsync(target, 64 * 1024, context.RequestAborted).ConfigureAwait(false);
                    writtenFiles.Add(spec.Path);
                }
            }
            state.ArchiveEntryPaths = writtenFiles;
            state.IncludesLastByte = true;
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // client aborted; ZipArchive and throttled stream are disposed above
        }
        finally
        {
            release?.Dispose();
        }
    }

    private static DateTimeOffset ClampZipTime(DateTimeOffset value)
    {
        var utc = DateTime.SpecifyKind(value.UtcDateTime, DateTimeKind.Local);
        utc = new DateTime(Math.Clamp(utc.Ticks,
            new DateTime(1980, 1, 1, 0, 0, 0, DateTimeKind.Local).Ticks,
            new DateTime(2107, 12, 31, 23, 59, 58, DateTimeKind.Local).Ticks), DateTimeKind.Local);
        return new DateTimeOffset(utc);
    }

    public static long EstimateZipSize(IReadOnlyList<ZipEntrySpec> entries, int seconds)
    {
        if (entries.Count == 0)
            return 22;
        var budget = TimeSpan.FromSeconds(Math.Max(1, seconds));
        var sw = Stopwatch.StartNew();
        long sampled = 0;
        var count = 0;
        foreach (var spec in entries)
        {
            sampled += spec.IsFolder ? 96 : Math.Max(128, spec.Size + spec.Path.Length * 2);
            count++;
            if (sw.Elapsed >= budget)
                break;
        }
        var average = count == 0 ? 128 : sampled / (double)count;
        var estimate = Math.Ceiling(average * entries.Count) + 22;
        return estimate >= long.MaxValue ? long.MaxValue : (long)estimate;
    }

    private async Task<List<ZipEntrySpec>> BuildZipSpecsAsync(
        RequestContextData ctx, VfsNode folder, JsonObject query, CancellationToken ct)
    {
        var options = ParseListOptions(query);
        var nameFilter = BuildFilter(options.Search, options.Wild);
        var maskFilter = BuildFilter(options.FileMask, options.Wild);
        var specs = new List<ZipEntrySpec>();
        var nodes = ctx.Tree.WalkNode(folder, ctx.Access,
            new VfsWalkOptions(Depth: int.MaxValue, RequiredPerm: PermissionKeys.CanArchive));
        foreach (var node in nodes)
        {
            if (node.IsLink)
                continue;
            var isFolder = ctx.Tree.NodeIsFolder(node) == true;
            var name = node.Name.TrimStart('/').Replace('\\', '/');
            if (name.Length == 0)
                continue;
            var basename = isFolder ? name.TrimEnd('/')[(name.TrimEnd('/').LastIndexOf('/') + 1)..] : name[(name.LastIndexOf('/') + 1)..];
            if (!nameFilter(basename) || !isFolder && !maskFilter(basename))
                continue;
            if (isFolder)
            {
                if (!name.EndsWith('/'))
                    name += "/";
                specs.Add(new ZipEntrySpec(name, true, 0, DateTimeOffset.UnixEpoch, ""));
                continue;
            }
            if (string.IsNullOrEmpty(node.Source))
                continue;
            var stat = await StatAsync(node.Source, ctx.Config.FileTimeout, ct).ConfigureAwait(false);
            specs.Add(new ZipEntrySpec(name, false, stat.Size ?? 0,
                stat.Modified ?? DateTimeOffset.UnixEpoch, node.Source));
        }
        return specs;
    }

    // ---------------------------------------------------------------- listing helpers

    private sealed record ListOptions(
        string Uri,
        int Offset,
        int Limit,
        bool OnlyFolders,
        bool OnlyFiles,
        bool Admin,
        bool ExcludeCreated,
        string? Search,
        string? SearchComment,
        string? FileMask,
        string Wild);

    private static ListOptions ParseListOptions(JsonObject p) => new(
        GetString(p, "uri") ?? "/",
        Math.Max(0, GetInt(p, "offset", 0)),
        Math.Max(0, GetInt(p, "limit", 0)),
        GetBool(p, "onlyFolders"),
        GetBool(p, "onlyFiles"),
        GetBool(p, "admin"),
        string.Equals(GetString(p, "c"), "no", StringComparison.OrdinalIgnoreCase),
        NullIfEmpty(GetString(p, "search")),
        NullIfEmpty(GetString(p, "searchComment")),
        NullIfEmpty(GetString(p, "fileMask")),
        GetString(p, "wild") ?? "");

    private async Task<List<FileListEntry>> BuildEntriesAsync(
        HttpContext context,
        RequestContextData ctx,
        VfsNode folder,
        VfsAccess access,
        ListOptions options,
        CancellationToken ct)
    {
        var hasSearch = !string.IsNullOrEmpty(options.Search) || !string.IsNullOrEmpty(options.SearchComment);
        var filterName = BuildFilter(options.Search, options.Wild);
        var filterComment = BuildFilter(options.SearchComment, options.Wild);
        var fileMask = BuildFilter(options.FileMask, options.Wild);
        var nodes = ctx.Tree.WalkNode(folder, access, new VfsWalkOptions(
            Depth: hasSearch ? int.MaxValue : 0,
            OnlyFolders: options.OnlyFolders,
            OnlyFiles: options.OnlyFiles));

        var props = BuildProps(ctx, folder, access);
        var canArchive = GetBoolProp(props, "can_archive");
        var canDeleteChildren = GetBoolProp(props, "can_delete_children");
        var canUpload = GetBoolProp(props, "can_upload");

        var result = new List<FileListEntry>();
        foreach (var node in nodes)
        {
            var name = node.Name;
            var basename = name.TrimEnd('/');
            basename = basename[(basename.LastIndexOf('/') + 1)..];
            var comment = node.Comment;
            if (string.IsNullOrEmpty(comment) && Ops is not null && !string.IsNullOrEmpty(node.Source))
                comment = Ops.GetComment(node.Source, ctx.Config);
            if (!filterName(basename) || !filterComment(comment ?? ""))
                continue;
            var isFolder = ctx.Tree.NodeIsFolder(node) == true;
            if (!isFolder && !fileMask(basename))
                continue;

            var stat = await StatAsync(node.Source, ctx.Config.FileTimeout, ct).ConfigureAwait(false);
            var modified = stat.Modified;
            if (modified.HasValue && stat.Created.HasValue
                && Math.Abs((modified.Value - stat.Created.Value).TotalMilliseconds) < 1000)
                modified = null;

            var entry = new FileListEntry(
                Name: name + (isFolder ? "/" : ""),
                IsFolder: isFolder,
                Size: isFolder ? null : stat.Size,
                Modified: modified,
                Created: stat.Created,
                Permissions: BuildPermissions(ctx.Tree, node, access, isFolder, canArchive, canDeleteChildren, canUpload),
                Comment: string.IsNullOrEmpty(comment) ? null : comment,
                Web: ctx.Tree.GetDefaultFile(node, access) is not null,
                Url: node.Url,
                Target: node.Target,
                Icon: node.Icon,
                Order: node.Order);
            if (DirEntryFilter is not null && !await DirEntryFilter(context, entry, node).ConfigureAwait(false))
                continue;
            result.Add(entry);
        }

        var comparer = BuildComparer(ctx.Config);
        return result.OrderBy(x => x, comparer).Skip(options.Offset).Take(options.Limit > 0 ? options.Limit : int.MaxValue).ToList();
    }

    private static JsonObject BuildProps(RequestContextData ctx, VfsNode node, VfsAccess access)
    {
        var canArchive = ctx.Tree.HasPermission(node, PermissionKeys.CanArchive, access);
        var canUpload = ctx.Tree.HasPermission(node, PermissionKeys.CanUpload, access);
        var canDelete = ctx.Tree.HasPermission(node, PermissionKeys.CanDelete, access);
        var canDeleteChildren = canDelete;
        var canOverwrite = canUpload && (canDeleteChildren || !ctx.Config.DontOverwriteUploading);
        var canComment = canUpload;
        JsonNode? icon = null;
        if (!string.IsNullOrEmpty(node.Icon))
            icon = node.Icon.Contains('.') ? JsonValue.Create(true) : JsonValue.Create(node.Icon);
        return new JsonObject
        {
            ["can_archive"] = canArchive,
            ["can_upload"] = canUpload,
            ["can_delete"] = canDelete,
            ["can_delete_children"] = canDeleteChildren,
            ["can_overwrite"] = canOverwrite,
            ["can_comment"] = canComment,
            ["comment"] = node.Comment is null ? null : JsonValue.Create(node.Comment),
            ["accept"] = node.Accept is null ? null : JsonValue.Create(node.Accept),
            ["icon"] = icon,
        };
    }

    private static string BuildPermissions(
        VfsTree tree, VfsNode node, VfsAccess access, bool isFolder,
        bool parentArchive, bool parentDeleteChildren, bool parentUpload)
    {
        var sb = new StringBuilder();
        var explicitNoRead = node.Permissions.TryGetValue(PermissionKeys.CanRead, out var readWho)
            && ReferenceEquals(readWho, WhoValue.NoOne);
        if (explicitNoRead && !FilesInsideCould(node))
            sb.Append('r');
        else if (!tree.HasPermission(node, PermissionKeys.CanRead, access))
            sb.Append('R');
        if (!tree.HasPermission(node, PermissionKeys.CanList, access))
            sb.Append(node.Permissions.TryGetValue(PermissionKeys.CanList, out var listWho)
                && ReferenceEquals(listWho, WhoValue.NoOne) ? 'l' : 'L');
        if (tree.HasPermission(node, PermissionKeys.CanDelete, access) != parentDeleteChildren)
            sb.Append(parentDeleteChildren ? 'd' : 'D');
        if (tree.HasPermission(node, PermissionKeys.CanArchive, access) != parentArchive)
            sb.Append(parentArchive ? 'a' : 'A');
        if (isFolder && tree.HasPermission(node, PermissionKeys.CanUpload, access) != parentUpload)
            sb.Append(parentUpload ? 'u' : 'U');
        return sb.ToString();
    }

    private static bool FilesInsideCould(VfsNode node) =>
        VfsTree.MasksCouldGivePermission(node.Masks, PermissionKeys.CanRead)
        || node.Children?.Any(c => c.Permissions.TryGetValue(PermissionKeys.CanRead, out var who)
            && who is not null && !ReferenceEquals(who, WhoValue.NoOne)) == true;

    private JsonObject BuildEntryJson(FileListEntry entry, bool includeCreated, string listUri)
    {
        var obj = EntryToJson(entry, includeCreated);
        if (_events is not null)
            _events.Emit(PluginEventNames.VfsDirEntry, new PluginDirEntryEventArgs(obj, listUri, entry.Name));
        return obj;
    }

    private static JsonObject EntryToJson(FileListEntry entry, bool includeCreated)
    {
        var obj = new JsonObject { ["n"] = entry.Name };
        if (entry.Size.HasValue)
            obj["s"] = entry.Size.Value;
        if (entry.Modified.HasValue)
            obj["m"] = entry.Modified.Value.ToString("o", CultureInfo.InvariantCulture);
        if (includeCreated && entry.Created.HasValue)
            obj["c"] = entry.Created.Value.ToString("o", CultureInfo.InvariantCulture);
        if (entry.Permissions.Length > 0)
            obj["p"] = entry.Permissions;
        if (!string.IsNullOrEmpty(entry.Comment))
            obj["comment"] = entry.Comment;
        if (entry.Web == true)
            obj["web"] = true;
        if (!string.IsNullOrEmpty(entry.Url))
            obj["url"] = entry.Url;
        if (!string.IsNullOrEmpty(entry.Target))
            obj["target"] = entry.Target;
        if (!string.IsNullOrEmpty(entry.Icon))
            obj["icon"] = entry.Icon.Contains('.') ? JsonValue.Create(true) : JsonValue.Create(entry.Icon);
        if (entry.Order.HasValue)
            obj["order"] = entry.Order.Value;
        return obj;
    }

    private static JsonObject FolderSizeToJson(FolderSize size) => new()
    {
        ["bytes"] = size.Bytes,
        ["files"] = size.Files,
        ["folders"] = size.Folders,
    };

    private static IComparer<FileListEntry> BuildComparer(HfsConfig cfg)
    {
        var field = (cfg.SortBy ?? "name").ToLowerInvariant();
        return Comparer<FileListEntry>.Create((a, b) =>
        {
            int cmp;
            if (cfg.FoldersFirst && a.IsFolder != b.IsFolder)
                cmp = a.IsFolder ? -1 : 1;
            else
                cmp = field switch
                {
                    "size" or "s" => Comparer<long>.Default.Compare(a.Size ?? 0, b.Size ?? 0),
                    "time" or "mtime" or "date" or "m" => Comparer<long>.Default.Compare(a.Modified?.Ticks ?? 0, b.Modified?.Ticks ?? 0),
                    "extension" or "ext" => NaturalCompare(Path.GetExtension(a.Name), Path.GetExtension(b.Name), cfg.SortNumerics),
                    _ => NaturalCompare(a.Name, b.Name, cfg.SortNumerics),
                };
            if (cmp == 0)
                cmp = string.Compare(a.Name, b.Name, StringComparison.Ordinal);
            return cfg.InvertOrder ? -cmp : cmp;
        });
    }

    private static int NaturalCompare(string a, string b, bool numeric)
    {
        if (!numeric)
            return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        var i = 0;
        var j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsAsciiDigit(a[i]) && char.IsAsciiDigit(b[j]))
            {
                var si = i;
                var sj = j;
                while (i < a.Length && char.IsAsciiDigit(a[i])) i++;
                while (j < b.Length && char.IsAsciiDigit(b[j])) j++;
                var na = double.Parse(a[si..i], CultureInfo.InvariantCulture);
                var nb = double.Parse(b[sj..j], CultureInfo.InvariantCulture);
                var cmp = na.CompareTo(nb);
                if (cmp != 0)
                    return cmp < 0 ? -1 : 1;
                continue;
            }
            var c = char.ToLowerInvariant(a[i]).CompareTo(char.ToLowerInvariant(b[j]));
            if (c != 0)
                return c < 0 ? -1 : 1;
            i++;
            j++;
        }
        return (a.Length - i).CompareTo(b.Length - j);
    }

    private static Func<string, bool> BuildFilter(string? pattern, string wild)
    {
        if (string.IsNullOrEmpty(pattern))
            return _ => true;
        if (string.Equals(wild, "no", StringComparison.OrdinalIgnoreCase) || !(pattern.Contains('*') || pattern.Contains('?')))
            return value => value.Contains(pattern, StringComparison.OrdinalIgnoreCase);
        return GlobMatcher.Compile(pattern).IsMatch;
    }

    private static async Task<(long? Size, DateTimeOffset? Modified, DateTimeOffset? Created)> StatAsync(
        string? source, int timeoutSeconds, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(source))
            return (null, null, null);
        try
        {
            var info = await SlowFileStat.ProbeAsync(source, timeoutSeconds, ct).ConfigureAwait(false);
            if (info is null)
                return (null, null, null);
            return (info is FileInfo file ? file.Length : null,
                new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                new DateTimeOffset(info.CreationTimeUtc, TimeSpan.Zero));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (null, null, null);
        }
    }

    private static async Task WriteChunkAsync(HttpContext context, string chunk)
    {
        var bytes = Encoding.UTF8.GetBytes(chunk);
        await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static string? GetString(JsonObject p, string key)
    {
        if (!p.TryGetPropertyValue(key, out var node) || node is null)
            return null;
        return node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : node.ToJsonString().Trim('"');
    }

    private static int GetInt(JsonObject p, string key, int fallback)
    {
        if (!p.TryGetPropertyValue(key, out var node) || node is not JsonValue value)
            return fallback;
        if (value.TryGetValue<int>(out var i))
            return i;
        if (value.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue)
            return (int)l;
        if (value.TryGetValue<string>(out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return fallback;
    }

    private static bool GetBool(JsonObject p, string key)
    {
        if (!p.TryGetPropertyValue(key, out var node) || node is not JsonValue value)
            return false;
        if (value.TryGetValue<bool>(out var b))
            return b;
        if (value.TryGetValue<string>(out var s))
            return !string.IsNullOrEmpty(s) && !string.Equals(s, "false", StringComparison.OrdinalIgnoreCase) && s != "0";
        return false;
    }

    private static bool GetBoolProp(JsonObject props, string key) =>
        props.TryGetPropertyValue(key, out var node) && node is JsonValue value && value.TryGetValue<bool>(out var b) && b;
}
