using System.Text.Json;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;

namespace HfsSharp.Vfs;

/// <summary>Identity used when evaluating VFS Who permissions.</summary>
public sealed record VfsAccess(string Username, bool IsAdmin)
{
    public static readonly VfsAccess Anonymous = new("", false);

    public static VfsAccess FromState(HfsRequestState state, AccountService accounts, HfsConfig cfg) =>
        new(state.Account?.Username ?? "",
            AdminAccessPolicy.CtxAdminAccess(state, cfg, accounts, state.Account));
}

public sealed record VfsLookupOptions(bool AllowMissing = false, bool IncludeHidden = false);

public sealed record VfsWalkOptions(
    int Depth = int.MaxValue,
    string PrefixPath = "",
    string? RequiredPerm = null,
    bool OnlyFolders = false,
    bool OnlyFiles = false);

/// <summary>
/// Compiled HFS virtual file system: config parsing, URL resolution, directory
/// walking, masks and Who permission checks. Mirrors ref/hfs-3.4.3code/src/vfs.ts.
/// </summary>
public sealed class VfsTree
{
    private readonly HfsConfig _config;
    private readonly WhoEvaluator _who;

    public VfsNode Root { get; }

    public VfsTree(HfsConfig config, AccountService accounts, EventBus? events = null)
        : this(config.Vfs, accounts, config, events)
    {
    }

    public VfsTree(JsonElement vfsConfig, AccountService accounts, HfsConfig? config = null, EventBus? events = null)
    {
        _config = config ?? new HfsConfig();
        _who = new WhoEvaluator(accounts ?? throw new ArgumentNullException(nameof(accounts)), events);
        Root = VfsNode.ParseConfig(vfsConfig, isRoot: true);
        ReviewVfs(Root);
        BuildPaths(Root, "/");
    }

    private static void ReviewVfs(VfsNode node)
    {
        if (node.Children is not { Count: > 0 })
            return;
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var child in node.Children)
        {
            var normalized = VfsNode.NormalizeName(child.Name);
            if (used.Contains(normalized))
                child.Name = VfsNode.GetFreeName(node.Children, child.Name);
            used.Add(VfsNode.NormalizeName(child.Name));
        }
        foreach (var child in node.Children)
            ReviewVfs(child);
    }

    private static void BuildPaths(VfsNode node, string parentPath)
    {
        node.VfsPath = node.IsRoot ? "/" : VfsNode.EncodeName(node.Name);
        if (!node.IsRoot && parentPath != "/")
            node.VfsPath = parentPath + "/" + node.VfsPath;
        else if (!node.IsRoot)
            node.VfsPath = "/" + node.VfsPath;
        node.Parent = node.IsRoot ? null : node.Parent;
        if (node.Children is null)
            return;
        foreach (var child in node.Children)
        {
            child.Parent = node;
            BuildPaths(child, node.IsRoot ? "/" : node.VfsPath);
        }
    }

    // ---------------------------------------------------------------- URL resolution

    /// <summary>urlToNode from vfs.ts. Multiple leading slashes collapse; bad % escapes mean not found.</summary>
    public VfsNode? UrlToNode(string url, VfsAccess? access = null, VfsNode? parent = null, VfsLookupOptions? options = null)
    {
        parent ??= Root;
        options ??= new VfsLookupOptions();
        var initialSlashes = 0;
        while (initialSlashes < url.Length && url[initialSlashes] == '/')
            initialSlashes++;
        var nextSlash = url.IndexOf('/', initialSlashes);
        var slice = nextSlash < 0 ? url[initialSlashes..] : url[initialSlashes..nextSlash];
        if (slice.Length == 0)
            return parent;
        var name = PathUtil.SafeDecodeUriComponent(slice, "");
        if (name.Length == 0)
            return null;
        var hasTrailingSlash = url.EndsWith('/');
        var rest = nextSlash < 0 || nextSlash + 1 >= url.Length
            ? ""
            : url[(nextSlash + 1)..^(hasTrailingSlash ? 1 : 0)];
        var assumeFolder = options.AllowMissing && (rest.Length > 0 || hasTrailingSlash);
        var node = GetNodeByName(name, parent, assumeFolder);
        if (node is null)
            return null;
        if (node.IsDiskDerived && !options.IncludeHidden && !_config.ShowHiddenFiles && IsHiddenFile(node.Source))
            return null;
        if (rest.Length > 0 || node.Original is not null)
            return UrlToNode(rest, access, node, options);
        if (!node.IsVirtual && !options.AllowMissing && SetIsFolder(node) is null)
            return null;
        return node;
    }

    /// <summary>getNodeByName from vfs.ts: VFS child wins, rename is reversed, disk children are synthesized.</summary>
    public VfsNode? GetNodeByName(string name, VfsNode parent, bool assumeMissingToBeFolder = false)
    {
        var child = parent.Children?.FirstOrDefault(x => VfsNode.IsSameName(x.Name, name));
        var sourceName = name;
        if (parent.Rename is not null)
        {
            var reverse = parent.Rename.FirstOrDefault(kv => VfsNode.IsSameName(kv.Value, name));
            if (reverse.Key is not null)
                sourceName = reverse.Key;
        }
        if (child is null)
        {
            child = parent.Children?.FirstOrDefault(x => x.Source is not null
                && VfsNode.IsSameName(VfsNode.DeriveName(x.Source), sourceName));
            if (child is not null)
            {
                SetIsFolder(child);
                return ApplyParentToChild(child, parent, child.Name);
            }
            if (parent.IsVirtual)
                return null;

            var onDisk = sourceName;
            var displayName = name;
            if (parent.Rename is not null)
            {
                var asDisplay = parent.Rename.FirstOrDefault(kv => VfsNode.IsSameName(kv.Value, name));
                if (asDisplay.Key is not null)
                {
                    onDisk = asDisplay.Key;
                    displayName = asDisplay.Value;
                }
                else if (parent.Rename.Keys.Any(k => VfsNode.IsSameName(k, name)))
                {
                    // a VFS rename replaces the original public name
                    return null;
                }
            }
            if (!VfsNode.IsValidFileName(onDisk))
                return null;
            var disk = new VfsNode
            {
                Name = displayName,
                Source = Path.Combine(parent.Source!, onDisk),
                IsDiskDerived = true,
                Rename = VfsNode.RenameUnderPath(parent.Rename, onDisk),
            };
            disk.IsFolder = SetIsFolder(disk);
            if (assumeMissingToBeFolder && disk.IsFolder is null)
                disk.IsFolder = true;
            return ApplyParentToChild(disk, parent, displayName);
        }

        SetIsFolder(child);
        return ApplyParentToChild(child, parent, child.Name);
    }

    private VfsNode ApplyParentToChild(VfsNode child, VfsNode parent, string? name = null, string? maskName = null)
    {
        name ??= child.Name;
        maskName ??= name;
        var ret = child.Clone();
        ret.Name = name;
        ret.Parent = parent;
        ret.Original = child.Original ?? child;
        ret.IsTemp = true;
        if (ret.IsFolder is null)
            ret.IsFolder = child.IsLink ? false
                : child.Children is { Count: > 0 } || child.IsVirtual ? true : null;
        ret.VfsPath = (parent.VfsPath.EndsWith('/') ? parent.VfsPath : parent.VfsPath + "/") + VfsNode.EncodeName(maskName);
        ApplyMasks(ret, parent, maskName);
        InheritFromParent(ret);
        return ret;
    }

    /// <summary>HFS smart_unc_folder_detection heuristic: UNC shares without a dot in the final name are folders.</summary>
    public static bool IsSmartUncFolderCandidate(string? source) =>
        source is not null && source.StartsWith(@"\\", StringComparison.Ordinal)
        && !VfsNode.DeriveName(source).Contains('.');

    /// <summary>True for folders, false for files, null when the disk path does not exist.</summary>
    public bool? SetIsFolder(VfsNode node)
    {
        if (node.Source is null)
            return null;
        if (PathUtil.HasFinalSlash(node.Source))
            return true;
        if (_config.SmartUncFolderDetection && IsSmartUncFolderCandidate(node.Source))
            return true;
        try
        {
            if (Directory.Exists(node.Source))
                return true;
            if (File.Exists(node.Source))
                return false;
        }
        catch
        {
            // unreachable UNC share or invalid path
        }
        return null;
    }

    /// <summary>nodeIsFolder from vfs.ts: runtime folder test for stored nodes.</summary>
    public bool? NodeIsFolder(VfsNode node)
    {
        if (node.IsFolder.HasValue)
            return node.IsFolder;
        if (node.Original?.IsFolder.HasValue == true)
            return node.Original.IsFolder;
        if (node.IsLink)
            return false;
        if (node.Children is { Count: > 0 } || node.IsVirtual)
            return true;
        return SetIsFolder(node);
    }

    private bool IsHiddenFile(string? source)
    {
        if (string.IsNullOrEmpty(source))
            return false;
        var name = VfsNode.DeriveName(source);
        if (OperatingSystem.IsWindows())
        {
            try
            {
                return (File.GetAttributes(source) & FileAttributes.Hidden) != 0;
            }
            catch
            {
                return name.StartsWith('.');
            }
        }
        return name.StartsWith('.');
    }

    /// <summary>getDefaultFile from vfs.ts: default is a VFS path and applies only to folders.</summary>
    public VfsNode? GetDefaultFile(VfsNode node, VfsAccess? access = null)
    {
        if (node.Default is null || node.DefaultCleared || node.IsFolder != true)
            return null;
        return UrlToNode(node.Default, access, node);
    }

    // ---------------------------------------------------------------- directory listing

    /// <summary>walkNode from vfs.ts: virtual children override disk entries of the same name.</summary>
    public IReadOnlyList<VfsNode> WalkNode(VfsNode parent, VfsAccess? access = null, VfsWalkOptions? options = null)
    {
        options ??= new VfsWalkOptions();
        var result = new List<VfsNode>();
        if (options.Depth < 0)
            return result;
        var prefix = options.PrefixPath;
        var taken = new HashSet<string>(StringComparer.Ordinal);
        if (parent.Children is { Count: > 0 })
            foreach (var child in parent.Children)
                taken.Add(VfsNode.NormalizeName(prefix + child.Name));

        // virtual children first
        if (parent.Children is not null)
        {
            foreach (var child in parent.Children)
            {
                var virtualName = child.Name;
                var displayName = prefix + virtualName;
                var item = ApplyParentToChild(child, parent, displayName, virtualName);
                if (!CanSee(item, access, options.RequiredPerm, options.OnlyFolders, options.OnlyFiles))
                    continue;
                if (!item.IsVirtual && item.Children is not { Count: > 0 } && !item.SeeWithoutProbing
                    && !File.Exists(item.Source) && !Directory.Exists(item.Source))
                    continue;
                result.Add(item);
                if (options.Depth > 0 && item.IsFolder == true && (access is null || HasPermission(item, PermissionKeys.CanList, access)))
                    result.AddRange(WalkNode(item, access, options with
                    {
                        Depth = options.Depth - 1,
                        PrefixPath = displayName + "/",
                    }));
            }
        }

        // disk children, unless a virtual node already took the name
        if (!parent.IsVirtual)
        {
            if (access is not null && options.RequiredPerm is { } required
                && !HasPermission(parent, required, access)
                && !MasksCouldGivePermission(parent.Masks, required)
                && !HasNegatedPathMasks(parent))
                return Sort(result);

            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(parent.Source!))
                {
                    var physicalName = Path.GetFileName(entry.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (physicalName.Length == 0)
                        continue;
                    var isFolder = Directory.Exists(entry);
                    if (!_config.ShowHiddenFiles && IsHiddenFile(entry))
                        continue;
                    var virtualName = parent.Rename is not null && parent.Rename.TryGetValue(physicalName, out var renamed)
                        ? renamed
                        : physicalName;
                    if (taken.Contains(VfsNode.NormalizeName(prefix + virtualName)))
                        continue;
                    var disk = new VfsNode
                    {
                        Name = virtualName,
                        Source = entry,
                        IsFolder = isFolder,
                        IsDiskDerived = true,
                        Rename = VfsNode.RenameUnderPath(parent.Rename, physicalName),
                    };
                    var displayName = prefix + virtualName;
                    var item = ApplyParentToChild(disk, parent, displayName, virtualName);
                    if (!CanSee(item, access, options.RequiredPerm, options.OnlyFolders, options.OnlyFiles))
                        continue;
                    result.Add(item);
                    if (options.Depth > 0 && isFolder && (access is null || HasPermission(item, PermissionKeys.CanList, access)))
                        result.AddRange(WalkNode(item, access, options with
                        {
                            Depth = options.Depth - 1,
                            PrefixPath = displayName + "/",
                        }));
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return Sort(result);
    }

    private bool CanSee(VfsNode item, VfsAccess? access, string? requiredPerm, bool onlyFolders, bool onlyFiles)
    {
        if (access is not null)
        {
            if (!HasPermission(item, PermissionKeys.CanSee, access))
                return false;
            if (requiredPerm is not null && !HasPermission(item, requiredPerm, access))
                return false;
        }
        if (onlyFiles && item.IsFolder == true)
            return false;
        if (onlyFolders && item.IsFolder != true)
            return false;
        return true;
    }

    /// <summary>HFS frontend ordering: higher 'order' first, then folders, then name.</summary>
    public static IReadOnlyList<VfsNode> Sort(IEnumerable<VfsNode> nodes) =>
        nodes.OrderByDescending(n => n.Order ?? 0)
            .ThenByDescending(n => n.IsFolder == true)
            .ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    // ---------------------------------------------------------------- permissions

    public bool HasPermission(VfsNode node, string permission, VfsAccess access) =>
        CheckPermission(node, permission, access).IsAllowed;

    public PermissionResult CheckPermission(VfsNode node, string permission, VfsAccess access)
    {
        if ((node.IsRoot || node.IsVfsNode) && permission == PermissionKeys.CanDelete
            || node.IsVirtual && permission == PermissionKeys.CanUpload)
            return PermissionResult.Forbidden;

        return _who.CheckVfs(
            key => node.Permissions.TryGetValue(key, out var who) ? who : null,
            permission,
            access.Username,
            access.IsAdmin);
    }

    private void InheritFromParent(VfsNode node)
    {
        if (node.Parent is null)
            return;
        foreach (var key in PermissionKeys.All)
        {
            if (node.Permissions.ContainsKey(key))
                continue;
            for (var ancestor = node.Parent; ancestor is not null; ancestor = ancestor.Parent)
            {
                if (!ancestor.Permissions.TryGetValue(key, out var who) || who is null)
                    continue;
                if (who.Kind == WhoKind.Object)
                {
                    // object without 'children' defers to the parent's parent
                    if (who.Children is null)
                        continue;
                    node.Permissions[key] = who.Children;
                }
                else
                {
                    node.Permissions[key] = who;
                }
                break;
            }
        }
        for (var ancestor = node.Parent; ancestor is not null; ancestor = ancestor.Parent)
        {
            node.Mime ??= ancestor.Mime;
            node.Accept ??= ancestor.Accept;
            if (node.Default is null && !node.DefaultCleared)
                node.Default = ancestor.Default;
            node.GuiAsset ??= ancestor.GuiAsset;
            if (node.Mime is not null && node.Accept is not null && node.Default is not null && node.GuiAsset is not null)
                break;
        }
    }

    // ---------------------------------------------------------------- masks

    private static void ApplyMasks(VfsNode item, VfsNode parent, string name)
    {
        var ancestors = new List<VfsNode>();
        for (var p = parent; p is not null; p = p.Parent)
            ancestors.Add(p);
        ancestors.Reverse();
        var parentNames = ancestors.Where(x => !x.IsRoot)
            .Select(x => PathUtil.SafeDecodeUriComponent(x.VfsPath[(x.VfsPath.LastIndexOf('/') + 1)..]))
            .ToList();
        var relative = item.VfsPath.TrimStart('/');

        for (var i = 0; i < ancestors.Count; i++)
        {
            var masks = ancestors[i].Masks;
            if (masks is null)
                continue;
            Dictionary<string, VfsNode> effective = new(masks, StringComparer.Ordinal);
            for (var j = i; j < parentNames.Count; j++)
                effective = InheritMasks(effective, parentNames[j]);
            foreach (var (mask, mods) in effective)
                ApplyOneMask(item, mask, mods, name, relative);
        }
    }

    /// <summary>inheritMasks from vfs.ts: strip the matched path prefix when descending.</summary>
    private static Dictionary<string, VfsNode> InheritMasks(Dictionary<string, VfsNode> masks, string basename)
    {
        var result = new Dictionary<string, VfsNode>(StringComparer.Ordinal);
        foreach (var (key, value) in masks)
        {
            if (key.StartsWith('!') && key.Contains('/'))
                continue;
            if (key.StartsWith("!**", StringComparison.Ordinal) || key.StartsWith("**", StringComparison.Ordinal))
            {
                result[key] = value;
                continue;
            }
            var slash = key.IndexOf('/');
            if (slash < 0 || !VfsNode.IsSameName(key[..slash], basename))
                continue;
            result[key[(slash + 1)..]] = value;
        }
        return result;
    }

    private static void ApplyOneMask(VfsNode item, string mask, VfsNode mods, string name, string relativePath)
    {
        var negated = mask.StartsWith('!');
        var pattern = negated ? mask[1..] : mask;
        bool? mustBeFolder = null;
        if (pattern.EndsWith('|') && !negated)
        {
            var pipe = pattern.LastIndexOf('|', pattern.Length - 2);
            if (pipe >= 0)
            {
                mustBeFolder = string.Equals(pattern[(pipe + 1)..^1], "folders", StringComparison.OrdinalIgnoreCase);
                pattern = pattern[..pipe];
            }
        }
        if (mustBeFolder.HasValue && mustBeFolder.Value != (item.IsFolder == true))
            return;
        if (pattern.Length == 0)
            return;

        var matcher = GlobMatcher.Cached(pattern);
        var matched = pattern.Contains('/') ? matcher.IsMatch(relativePath) : matcher.IsMatch(name);
        if (negated)
            matched = !matched;
        if (!matched)
            return;

        foreach (var (key, who) in mods.Permissions)
            if (who is not null && !item.Permissions.ContainsKey(key))
                item.Permissions[key] = who;
        if (mods.Masks is { Count: > 0 })
        {
            item.Masks ??= new Dictionary<string, VfsNode>(StringComparer.Ordinal);
            foreach (var (key, value) in mods.Masks)
                if (!item.Masks.ContainsKey(key))
                    item.Masks[key] = value;
        }
        if (item.Mime is null)
            item.Mime = mods.Mime;
        if (item.Comment is null)
            item.Comment = mods.Comment;
        if (item.Icon is null)
            item.Icon = mods.Icon;
        if (item.Order is null)
            item.Order = mods.Order;
        if (item.GuiAsset is null)
            item.GuiAsset = mods.GuiAsset;
    }

    /// <summary>masksCouldGivePermission from vfs.ts, used to skip disk walks early.</summary>
    public static bool MasksCouldGivePermission(Dictionary<string, VfsNode>? masks, string permission)
    {
        if (masks is null)
            return false;
        foreach (var mods in masks.Values)
        {
            if (mods.Permissions.TryGetValue(permission, out var who) && who is not null && who != WhoValue.NoOne)
                return true;
            if (MasksCouldGivePermission(mods.Masks, permission))
                return true;
        }
        return false;
    }

    /// <summary>HFS hasNegatedPathMasks: negated path rules can restore permissions below an otherwise denied node.</summary>
    public static bool HasNegatedPathMasks(VfsNode? node)
    {
        for (var scope = node; scope is not null; scope = scope.Parent)
            if (scope.Masks is { } masks && masks.Keys.Any(k => k.StartsWith('!', StringComparison.Ordinal) && k.Contains('/')))
                return true;
        return false;
    }
}
