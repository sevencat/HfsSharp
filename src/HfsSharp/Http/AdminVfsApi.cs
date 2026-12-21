using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Vfs;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>
/// Admin APIs for editing the virtual file system and browsing the host disk.
/// Mirrors HFS src/api.vfs.ts.
/// </summary>
public sealed class AdminVfsApi
{
    private readonly HfsConfigService _config;
    private readonly AccountService _accounts;

    public AdminVfsApi(HfsConfigService config, AccountService accounts)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
    }

    public void Register(ApiDispatcher api)
    {
        ArgumentNullException.ThrowIfNull(api);
        api.RegisterAdminJson("get_vfs", GetVfsAsync);
        api.RegisterAdminJson("set_vfs", SetVfsAsync);
        api.RegisterAdminJson("move_vfs", MoveVfsAsync);
        api.RegisterAdminJson("add_vfs", AddVfsAsync);
        api.RegisterAdminJson("del_vfs", DelVfsAsync);
        api.RegisterAdminJson("get_cwd", GetCwdAsync);
        api.RegisterAdminJson("resolve_path", ResolvePathAsync);
        api.RegisterAdminJson("mkdir", MkdirAsync);
        api.RegisterAdminJson("get_disk_spaces", GetDiskSpacesAsync);
        api.RegisterSse<JsonObject>("get_ls", GetLs, admin: true);
    }

    private VfsTree CreateTree() => new(_config.Current, _accounts);

    private async Task<JsonNode?> GetVfsAsync(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        var tree = CreateTree();
        var root = await BuildAdminNodeAsync(tree, tree.Root, context.RequestAborted).ConfigureAwait(false);
        return new JsonObject { ["root"] = root };
    }

    private async Task<JsonNode?> SetVfsAsync(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        ApiParams.AssertTypes(parameters, "string", "uri");
        ApiParams.AssertTypes(parameters, "object", "props");
        ApiParams.AssertTypes(parameters, "object_undefined", "uriRemaps");

        var uri = NormalizeVfsUri(ApiParams.RequireString(parameters, "uri"));
        var props = parameters["props"] as JsonObject ?? throw new ApiException(HfsUris.HttpBadRequest, "bad props");
        var tree = CreateTree();
        var node = FindStored(tree, uri, out var parent)
            ?? throw new ApiException(HfsUris.HttpNotFound, "path not found");

        if (props.TryGetPropertyValue("name", out var nameNode) && nameNode is not null)
        {
            var name = GetString(nameNode) ?? "";
            if (!VfsNode.IsValidFileName(name))
                throw new ApiException(HfsUris.HttpBadRequest, "bad name");
            if (!string.Equals(name, GetNodeName(node), StringComparison.Ordinal)
                && parent?.Children?.Any(x => !ReferenceEquals(x, node) && VfsNode.IsSameName(GetNodeName(x), name)) == true)
                throw new ApiException(HfsUris.HttpConflict, "name already present");
        }

        ApplyProps(node, props);
        SimplifyName(node);
        SaveTree(tree);
        return NodeToJson(node);
    }

    private Task<JsonNode?> MoveVfsAsync(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        ApiParams.AssertTypes(parameters, "string", "from");
        ApiParams.AssertTypes(parameters, "string", "parent");
        var from = NormalizeVfsUri(ApiParams.RequireString(parameters, "from"));
        var parentUri = NormalizeVfsUri(ApiParams.RequireString(parameters, "parent"));
        if (string.Equals(from, "/", StringComparison.Ordinal)
            || parentUri.Equals(from, StringComparison.OrdinalIgnoreCase)
            || parentUri.StartsWith(from.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(HfsUris.HttpBadRequest, "incompatible parent");

        var tree = CreateTree();
        var node = FindStored(tree, from, out var oldParent)
            ?? throw new ApiException(HfsUris.HttpNotFound, "from not found");
        if (node.IsRoot)
            throw new ApiException(HfsUris.HttpBadRequest, "from is root");
        var parent = FindStored(tree, parentUri, out _)
            ?? throw new ApiException(HfsUris.HttpNotFound, "parent not found");
        if (tree.NodeIsFolder(parent) != true)
            throw new ApiException(HfsUris.HttpNotAcceptable, "parent not a folder");
        var name = GetNodeName(node);
        if (parent.Children?.Any(x => VfsNode.IsSameName(GetNodeName(x), name)) == true)
            throw new ApiException(HfsUris.HttpConflict, "item with same name already present in destination");

        oldParent?.Children?.Remove(node);
        if (oldParent?.Children is { Count: 0 })
            oldParent.Children = null;
        parent.Children ??= [];
        parent.Children.Add(node);
        SaveTree(tree);
        return Task.FromResult<JsonNode?>(new JsonObject());
    }

    private Task<JsonNode?> AddVfsAsync(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        ApiParams.AssertTypes(parameters, "string_undefined", "parent", "name", "source");
        ApiParams.AssertTypes(parameters, "boolean_undefined", "skip_source_check");
        var parentUri = NormalizeVfsUri(ApiParams.String(parameters, "parent", "/"));
        var source = NullIfEmpty(ApiParams.String(parameters, "source"));
        var name = NullIfEmpty(ApiParams.String(parameters, "name"));
        if (string.IsNullOrEmpty(source) && string.IsNullOrEmpty(name))
            throw new ApiException(HfsUris.HttpBadRequest, "name or source required");
        if (!string.IsNullOrEmpty(name) && !VfsNode.IsValidFileName(name))
            throw new ApiException(HfsUris.HttpBadRequest, "bad name");

        var tree = CreateTree();
        var parent = FindStored(tree, parentUri, out _)
            ?? throw new ApiException(HfsUris.HttpNotFound, "parent not found");
        if (tree.NodeIsFolder(parent) != true)
            throw new ApiException(HfsUris.HttpNotAcceptable, "parent not a folder");

        var skipCheck = ApiParams.Bool(parameters, "skip_source_check");
        if (!string.IsNullOrEmpty(source) && IsWindowsDrive(source) && !source.EndsWith('\\'))
            source += "\\";
        bool? isFolder = null;
        if (!string.IsNullOrEmpty(source))
        {
            if (skipCheck)
                isFolder = PathUtil.HasFinalSlash(source);
            else if (Directory.Exists(source))
                isFolder = true;
            else if (!File.Exists(source))
                throw new ApiException(HfsUris.HttpNotFound, "source not found");
            else
                isFolder = false;
        }

        var child = new VfsNode { Source = source, Name = name ?? "", IsFolder = isFolder };
        var rest = new JsonObject();
        foreach (var kv in parameters)
        {
            if (kv.Key is "parent" or "source" or "name" or "skip_source_check")
                continue;
            rest[kv.Key] = kv.Value?.DeepClone();
        }
        ApplyProps(child, rest);
        name = VfsNode.GetFreeName(parent.Children ?? [], GetNodeName(child));
        child.Name = name;
        SimplifyName(child);
        parent.Children ??= [];
        parent.Children.Insert(0, child);
        SaveTree(tree);
        var link = parentUri == "/"
            ? "/" + VfsNode.EncodeName(name)
            : parentUri.TrimEnd('/') + "/" + VfsNode.EncodeName(name);
        if (isFolder == true)
            link += "/";
        return Task.FromResult<JsonNode?>(new JsonObject
        {
            ["name"] = name,
            ["link"] = link,
        });
    }

    private Task<JsonNode?> DelVfsAsync(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        var uris = ApiParams.StringArray(parameters, "uris");
        var tree = CreateTree();
        var errors = new JsonArray();
        try
        {
            foreach (var uri in uris)
            {
                var node = FindStored(tree, NormalizeVfsUri(uri), out var parent);
                if (node is null)
                {
                    errors.Add((JsonNode?)HfsUris.HttpNotFound);
                    continue;
                }
                if (node.IsRoot)
                {
                    errors.Add((JsonNode?)HfsUris.HttpNotAcceptable);
                    continue;
                }
                if (parent?.Children is null || !parent.Children.Remove(node))
                {
                    errors.Add((JsonNode?)HfsUris.HttpServerError);
                    continue;
                }
                if (parent.Children.Count == 0)
                    parent.Children = null;
                errors.Add((JsonNode?)0);
            }
        }
        finally
        {
            SaveTree(tree);
        }
        return Task.FromResult<JsonNode?>(new JsonObject { ["errors"] = errors });
    }

    private static Task<JsonNode?> GetCwdAsync(HttpContext context, HfsRequestState state, JsonObject parameters) =>
        Task.FromResult<JsonNode?>(new JsonObject { ["path"] = Directory.GetCurrentDirectory() });

    private static Task<JsonNode?> ResolvePathAsync(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        ApiParams.AssertTypes(parameters, "string", "path");
        ApiParams.AssertTypes(parameters, "boolean_undefined", "closestFolder");
        var requested = ApiParams.RequireString(parameters, "path");
        var path = Path.GetFullPath(string.IsNullOrEmpty(requested) ? Directory.GetCurrentDirectory() : requested);
        if (ApiParams.Bool(parameters, "closestFolder"))
        {
            while (!string.IsNullOrEmpty(path) && !Directory.Exists(path))
            {
                var parent = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(parent) || parent == path)
                    break;
                path = parent;
            }
        }
        return Task.FromResult<JsonNode?>(new JsonObject
        {
            ["path"] = path,
            ["isFolder"] = Directory.Exists(path),
        });
    }

    private static Task<JsonNode?> MkdirAsync(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        ApiParams.AssertTypes(parameters, "string", "path");
        Directory.CreateDirectory(Path.GetFullPath(ApiParams.RequireString(parameters, "path")));
        return Task.FromResult<JsonNode?>(new JsonObject());
    }

    private static Task<JsonNode?> GetDiskSpacesAsync(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        var result = new JsonArray();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady)
                    continue;
                result.Add((JsonNode)new JsonObject
                {
                    ["name"] = drive.Name,
                    ["free"] = drive.AvailableFreeSpace,
                    ["total"] = drive.TotalSize,
                    ["description"] = string.IsNullOrEmpty(drive.VolumeLabel) ? null : JsonValue.Create(drive.VolumeLabel),
                });
            }
            catch
            {
                // a drive can disappear between enumeration and inspection
            }
        }
        return Task.FromResult<JsonNode?>(result);
    }

    private static SendList<JsonObject> GetLs(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        ApiParams.AssertTypes(parameters, "string_undefined", "path", "fileMask");
        ApiParams.AssertTypes(parameters, "boolean_undefined", "files");
        var path = ApiParams.String(parameters, "path", "");
        var fileMask = NullIfEmpty(ApiParams.String(parameters, "fileMask", ""));
        var files = !parameters.TryGetPropertyValue("files", out var filesNode) || filesNode is null
            || filesNode is not JsonValue fileValue || !fileValue.TryGetValue<bool>(out var filesFlag) || filesFlag;
        var ct = context.RequestAborted;

        return new SendList<JsonObject>(new SendListOptions<JsonObject>
        {
            BufferTime = TimeSpan.FromMilliseconds(10),
            DoAtStart = list => _ = Task.Run(async () =>
            {
                try
                {
                    if (string.IsNullOrEmpty(path) && OperatingSystem.IsWindows())
                    {
                        foreach (var drive in DriveInfo.GetDrives())
                        {
                            ct.ThrowIfCancellationRequested();
                            list.Add(new JsonObject { ["n"] = drive.Name, ["k"] = "d" });
                        }
                        list.Ready();
                        list.Close();
                        return;
                    }

                    var full = string.IsNullOrEmpty(path) ? Directory.GetCurrentDirectory() : Path.GetFullPath(path);
                    if (GetDiskSpace(full) is { } space)
                        list.Props(space);
                    var matcher = string.IsNullOrEmpty(fileMask) ? null : GlobMatcher.Compile(fileMask);
                    foreach (var entry in Directory.EnumerateFileSystemEntries(full))
                    {
                        ct.ThrowIfCancellationRequested();
                        var name = Path.GetFileName(entry.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        if (name.Length == 0)
                            continue;
                        var isFolder = Directory.Exists(entry);
                        if (!isFolder)
                        {
                            if (!files || matcher is not null && !matcher.IsMatch(name))
                                continue;
                        }
                        var stat = Stat(entry);
                        var record = new JsonObject { ["n"] = name };
                        if (stat.Size.HasValue)
                            record["s"] = stat.Size.Value;
                        if (stat.Created.HasValue)
                            record["c"] = stat.Created.Value.ToString("o", CultureInfo.InvariantCulture);
                        if (stat.Modified.HasValue)
                            record["m"] = stat.Modified.Value.ToString("o", CultureInfo.InvariantCulture);
                        if (isFolder)
                            record["k"] = "d";
                        list.Add(record);
                    }
                    list.Ready();
                    list.Close();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    list.Close();
                }
                catch (Exception ex)
                {
                    list.Error(ex.Message, close: true);
                }
            }, ct),
        });
    }

    // ---------------------------------------------------------------- VFS tree helpers

    private void SaveTree(VfsTree tree)
    {
        var obj = NodeToJson(tree.Root);
        using var doc = JsonDocument.Parse(obj.ToJsonString());
        _config.SetValue("vfs", doc.RootElement.Clone());
    }

    private static VfsNode? FindStored(VfsTree tree, string uri, out VfsNode? parent)
    {
        parent = null;
        if (string.IsNullOrEmpty(uri))
            return null;
        var current = tree.UrlToNode(uri);
        if (current is null)
            return null;
        if (!current.IsRoot)
        {
            var parentNode = tree.UrlToNode(ParentUri(uri));
            parent = parentNode?.Original ?? parentNode;
        }
        return current.Original ?? current;
    }

    private static string NormalizeVfsUri(string uri) =>
        uri.StartsWith('/') ? uri : "/" + uri;

    private static string ParentUri(string uri)
    {
        var trimmed = uri.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash <= 0 ? "/" : trimmed[..slash];
    }

    private static string GetNodeName(VfsNode node)
    {
        if (node.IsRoot)
            return string.IsNullOrEmpty(node.Name) ? "root" : node.Name;
        return string.IsNullOrEmpty(node.Name) ? VfsNode.DeriveName(node.Source) : node.Name;
    }

    private static void SimplifyName(VfsNode node)
    {
        if (node.IsRoot)
            return;
        if (string.Equals(node.Name, VfsNode.DeriveName(node.Source), StringComparison.Ordinal))
            node.Name = "";
    }

    private static bool IsWindowsDrive(string path) =>
        path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':';

    private static JsonObject NodeToJson(VfsNode node)
    {
        var result = new JsonObject();
        if (!string.IsNullOrEmpty(node.Name))
            result["name"] = node.Name;
        SetString(result, "source", node.Source);
        SetString(result, "url", node.Url);
        SetString(result, "target", node.Target);
        SetString(result, "mime", node.Mime);
        SetString(result, "accept", node.Accept);
        SetString(result, "comment", node.Comment);
        SetString(result, "icon", node.Icon);
        if (node.Order.HasValue)
            result["order"] = node.Order.Value;
        if (node.GuiAsset.HasValue)
            result["gui_asset"] = node.GuiAsset.Value;
        if (node.SeeWithoutProbing)
            result["see_without_probing"] = true;
        if (node.DefaultCleared)
            result["default"] = false;
        else
            SetString(result, "default", node.Default);
        if (node.Rename is { Count: > 0 })
        {
            var rename = new JsonObject();
            foreach (var (key, value) in node.Rename)
                rename[key] = value;
            result["rename"] = rename;
        }
        if (node.Masks is { Count: > 0 })
        {
            var masks = new JsonObject();
            foreach (var (key, value) in node.Masks)
                masks[key] = NodeToJson(value);
            result["masks"] = masks;
        }
        if (node.Children is { Count: > 0 })
        {
            var children = new JsonArray();
            foreach (var child in node.Children)
                children.Add((JsonNode)NodeToJson(child));
            result["children"] = children;
        }
        foreach (var key in PermissionKeys.All)
        {
            if (node.Permissions.TryGetValue(key, out var who) && who is not null)
                result[key] = WhoToJson(who);
        }
        return result;
    }

    private static void ApplyProps(VfsNode node, JsonObject props)
    {
        foreach (var (key, value) in props)
        {
            switch (key)
            {
                case "name":
                    node.Name = GetString(value) ?? "";
                    break;
                case "source":
                    node.Source = NullIfEmpty(GetString(value));
                    break;
                case "url":
                    node.Url = NullIfEmpty(GetString(value));
                    break;
                case "target":
                    node.Target = NullIfEmpty(GetString(value));
                    break;
                case "mime":
                    node.Mime = NullIfEmpty(GetString(value));
                    break;
                case "accept":
                    node.Accept = NullIfEmpty(GetString(value));
                    break;
                case "comment":
                    node.Comment = NullIfEmpty(GetString(value));
                    break;
                case "icon":
                    node.Icon = NullIfEmpty(GetString(value));
                    break;
                case "order":
                    node.Order = value is JsonValue orderValue && orderValue.TryGetValue<long>(out var order) ? order : null;
                    break;
                case "gui_asset":
                    node.GuiAsset = value is JsonValue guiValue && guiValue.TryGetValue<bool>(out var gui) ? gui : null;
                    break;
                case "see_without_probing":
                    node.SeeWithoutProbing = value is JsonValue seeValue && seeValue.TryGetValue<bool>(out var see) && see;
                    break;
                case "default":
                    if (value is JsonValue flag && flag.TryGetValue<bool>(out var cleared) && !cleared)
                    {
                        node.Default = null;
                        node.DefaultCleared = true;
                    }
                    else
                    {
                        node.Default = NullIfEmpty(GetString(value));
                        node.DefaultCleared = false;
                    }
                    break;
                case "rename":
                    node.Rename = ParseRename(value);
                    break;
                case "masks":
                    node.Masks = ParseNodes(value);
                    break;
                case "children":
                    node.Children = ParseNodeList(value);
                    break;
                default:
                    if (!PermissionKeys.IsPermissionKey(key))
                        break;
                    var who = WhoValue.Parse(ToElement(value));
                    if (who is null || who.Kind == WhoKind.Invalid)
                        node.Permissions.Remove(key);
                    else
                        node.Permissions[key] = who;
                    break;
            }
        }
    }

    private static Dictionary<string, string>? ParseRename(JsonNode? node)
    {
        if (node is not JsonObject obj || obj.Count == 0)
            return null;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in obj)
            if (!string.IsNullOrEmpty(GetString(value)))
                result[key] = GetString(value)!;
        return result.Count == 0 ? null : result;
    }

    private static Dictionary<string, VfsNode>? ParseNodes(JsonNode? node)
    {
        if (node is not JsonObject obj || obj.Count == 0)
            return null;
        var result = new Dictionary<string, VfsNode>(StringComparer.Ordinal);
        foreach (var (key, value) in obj)
            if (value is JsonObject entry)
                result[key] = ParseNode(entry);
        return result.Count == 0 ? null : result;
    }

    private static List<VfsNode>? ParseNodeList(JsonNode? node)
    {
        if (node is not JsonArray array || array.Count == 0)
            return null;
        var result = new List<VfsNode>();
        foreach (var item in array)
            if (item is JsonObject entry)
                result.Add(ParseNode(entry));
        return result.Count == 0 ? null : result;
    }

    private static VfsNode ParseNode(JsonObject obj)
    {
        var node = new VfsNode();
        ApplyProps(node, obj);
        if (string.IsNullOrEmpty(node.Name))
            node.Name = VfsNode.DeriveName(node.Source);
        return node;
    }

    private static JsonNode? WhoToJson(WhoValue who) => who.Kind switch
    {
        WhoKind.Anyone => JsonValue.Create(true),
        WhoKind.NoOne => JsonValue.Create(false),
        WhoKind.AnyAccount => JsonValue.Create("*"),
        WhoKind.Admin => JsonValue.Create("admin"),
        WhoKind.Permission => JsonValue.Create(who.PermissionKey ?? ""),
        WhoKind.Users => BuildArray(who.Usernames),
        WhoKind.Object => BuildObject(who),
        _ => null,
    };

    private static JsonArray BuildArray(IEnumerable<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values)
            array.Add((JsonNode?)JsonValue.Create(value));
        return array;
    }

    private static JsonObject BuildObject(WhoValue who)
    {
        var obj = new JsonObject();
        if (who.This is not null)
            obj["this"] = WhoToJson(who.This);
        if (who.Children is not null)
            obj["children"] = WhoToJson(who.Children);
        return obj;
    }

    private static JsonElement? ToElement(JsonNode? node)
    {
        if (node is null)
            return null;
        using var doc = JsonDocument.Parse(node.ToJsonString());
        return doc.RootElement.Clone();
    }

    private static void SetString(JsonObject obj, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value))
            obj[key] = value;
    }

    private static string? GetString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    // ---------------------------------------------------------------- admin serialization

    private async Task<JsonObject> BuildAdminNodeAsync(VfsTree tree, VfsNode runtime, CancellationToken ct)
    {
        var stored = runtime.Original ?? runtime;
        var result = NodeToJson(stored);
        result["name"] = GetNodeName(runtime);

        var stats = await StatAsync(stored.Source, ct).ConfigureAwait(false);
        if (stats.Size.HasValue)
            result["size"] = stats.Size.Value;
        else if (!string.IsNullOrEmpty(stored.Source))
            result["size"] = -1;
        if (stats.Created.HasValue)
            result["birthtime"] = stats.Created.Value.ToString("o", CultureInfo.InvariantCulture);
        if (stats.Modified.HasValue
            && (!stats.Created.HasValue || (stats.Modified.Value - stats.Created.Value).TotalMilliseconds >= 1000))
            result["mtime"] = stats.Modified.Value.ToString("o", CultureInfo.InvariantCulture);

        if (tree.NodeIsFolder(runtime) == true)
            result["type"] = "folder";
        if (HasIndex(stored, tree))
            result["website"] = true;

        var inherited = new JsonObject();
        var byMasks = new JsonObject();
        if (runtime.Parent is not null)
        {
            foreach (var key in PermissionKeys.All)
            {
                var explicitWho = stored.Permissions.TryGetValue(key, out var own) ? own : null;
                runtime.Permissions.TryGetValue(key, out var effective);
                if (explicitWho is null && effective is not null)
                    inherited[key] = WhoToJson(effective);
                else if (explicitWho is not null && effective is not null && !SameWho(explicitWho, effective))
                    byMasks[key] = WhoToJson(effective);
            }
        }
        if (inherited.Count > 0)
            result["inherited"] = inherited;
        if (byMasks.Count > 0)
            result["byMasks"] = byMasks;

        if (runtime.Children is { Count: > 0 })
        {
            var children = new JsonArray();
            foreach (var child in runtime.Children)
                children.Add((JsonNode)await BuildAdminNodeAsync(tree, child, ct).ConfigureAwait(false));
            result["children"] = children;
        }
        return result;
    }

    private static bool HasIndex(VfsNode stored, VfsTree tree)
    {
        if (stored.Children?.Any(x => VfsNode.IsSameName(GetNodeName(x), "index.html")) == true)
            return true;
        if (!string.IsNullOrEmpty(stored.Source) && tree.NodeIsFolder(stored) == true)
            return File.Exists(Path.Combine(stored.Source, "index.html"));
        return false;
    }

    private static bool SameWho(WhoValue a, WhoValue b) =>
        a.Kind == b.Kind && string.Equals(WhoKey(a), WhoKey(b), StringComparison.Ordinal);

    private static string WhoKey(WhoValue who) => who.Kind switch
    {
        WhoKind.Permission => who.PermissionKey ?? "",
        WhoKind.Users => string.Join(",", who.Usernames),
        WhoKind.Object => WhoKey(who.This ?? WhoValue.Invalid) + "|" + WhoKey(who.Children ?? WhoValue.Invalid),
        _ => "",
    };

    // ---------------------------------------------------------------- disk helpers

    private static async Task<(long? Size, DateTimeOffset? Created, DateTimeOffset? Modified)> StatAsync(string? source, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(source))
            return (null, null, null);
        try
        {
            return await Task.Run(() =>
            {
                FileSystemInfo? info = Directory.Exists(source) ? new DirectoryInfo(source) : new FileInfo(source);
                info?.Refresh();
                if (info is null || !info.Exists)
                    return ((long?)null, (DateTimeOffset?)null, (DateTimeOffset?)null);
                return (
                    info is FileInfo file ? file.Length : (long?)null,
                    new DateTimeOffset(info.CreationTimeUtc, TimeSpan.Zero),
                    new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            return (null, null, null);
        }
    }

    private static (long? Size, DateTimeOffset? Created, DateTimeOffset? Modified) Stat(string source)
    {
        try
        {
            FileSystemInfo? info = Directory.Exists(source) ? new DirectoryInfo(source) : new FileInfo(source);
            info?.Refresh();
            if (info is null || !info.Exists)
                return (null, null, null);
            return (
                info is FileInfo file ? file.Length : (long?)null,
                new DateTimeOffset(info.CreationTimeUtc, TimeSpan.Zero),
                new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
        }
        catch
        {
            return (null, null, null);
        }
    }

    private static JsonObject? GetDiskSpace(string path)
    {
        var candidate = path;
        while (!string.IsNullOrEmpty(candidate)
               && !File.Exists(candidate)
               && !Directory.Exists(candidate)
               && !IsWindowsDrive(candidate))
        {
            var parent = Path.GetDirectoryName(candidate);
            if (string.IsNullOrEmpty(parent) || parent == candidate)
                break;
            candidate = parent;
        }
        if (string.IsNullOrEmpty(candidate))
            return null;
        long free = 0;
        long total = 0;
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(candidate) ?? candidate);
            if (drive.IsReady)
            {
                free = drive.AvailableFreeSpace;
                total = drive.TotalSize;
            }
        }
        catch
        {
            // Disk information is optional; still report the resolved path.
        }
        return new JsonObject
        {
            ["name"] = candidate,
            ["free"] = free,
            ["total"] = total,
        };
    }
}
