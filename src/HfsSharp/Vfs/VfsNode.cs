using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using HfsSharp.Accounts;
using HfsSharp.Foundation;

namespace HfsSharp.Vfs;

/// <summary>
/// A node of HFS's virtual file system. Fields correspond to VfsNodeStored in
/// ref/hfs-3.4.3code/src/vfs.ts; runtime-only fields (Parent, VfsPath, IsTemp,
/// Original, IsFolder) mirror the non-enumerable properties HFS sets on nodes.
/// </summary>
public sealed class VfsNode
{
    private static readonly Regex DriveRootRegex = new(@"^[a-zA-Z]:\\?$", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> DosDevices = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public bool IsRoot { get; set; }
    public string Name { get; set; } = "";
    public string? Source { get; set; }
    public string? Url { get; set; }
    public string? Target { get; set; }
    public string? Default { get; set; }
    public bool DefaultCleared { get; set; }
    public string? Mime { get; set; }
    public string? Accept { get; set; }
    public string? Comment { get; set; }
    public string? Icon { get; set; }
    public long? Order { get; set; }
    public bool? GuiAsset { get; set; }
    public bool SeeWithoutProbing { get; set; }

    /// <summary>Display-name overrides, in configuration order (disk name -&gt; public name).</summary>
    public Dictionary<string, string>? Rename { get; set; }

    /// <summary>Glob -&gt; property overrides for descendants (HFS 'masks').</summary>
    public Dictionary<string, VfsNode>? Masks { get; set; }

    public List<VfsNode>? Children { get; set; }

    /// <summary>Permission values only for keys explicitly present in the configuration.
    /// Absence means 'unset' (inherit/default); WhoValue.NoOne keeps an explicit false.</summary>
    public Dictionary<string, WhoValue?> Permissions { get; private set; } = new(StringComparer.Ordinal);

    // runtime-only
    public VfsNode? Parent { get; set; }
    public VfsNode? Original { get; set; }
    public bool IsTemp { get; set; }
    public bool IsDiskDerived { get; set; }
    public bool? IsFolder { get; set; }
    public string VfsPath { get; set; } = "/";

    public bool IsVirtual => string.IsNullOrEmpty(Source);
    public bool IsLink => !string.IsNullOrEmpty(Url);
    public bool IsVfsNode => IsRoot || (Original is not null && !IsDiskDerived);

    public VfsNode Clone()
    {
        var ret = new VfsNode
        {
            IsRoot = IsRoot,
            Name = Name,
            Source = Source,
            Url = Url,
            Target = Target,
            Default = Default,
            DefaultCleared = DefaultCleared,
            Mime = Mime,
            Accept = Accept,
            Comment = Comment,
            Icon = Icon,
            Order = Order,
            GuiAsset = GuiAsset,
            SeeWithoutProbing = SeeWithoutProbing,
            Rename = Rename is null ? null : new Dictionary<string, string>(Rename, StringComparer.Ordinal),
            Masks = Masks is null ? null : new Dictionary<string, VfsNode>(Masks, StringComparer.Ordinal),
            Children = Children,
            Parent = Parent,
            Original = Original,
            IsTemp = IsTemp,
            IsDiskDerived = IsDiskDerived,
            IsFolder = IsFolder,
            VfsPath = VfsPath,
        };
        foreach (var (key, value) in Permissions)
            ret.Permissions[key] = value;
        return ret;
    }

    public static VfsNode ParseConfig(JsonElement element, bool isRoot = false)
    {
        var node = new VfsNode { IsRoot = isRoot };
        if (element.ValueKind != JsonValueKind.Object)
            return node;

        foreach (var prop in element.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "name":
                    node.Name = GetString(prop.Value) ?? "";
                    break;
                case "source":
                    node.Source = GetString(prop.Value);
                    break;
                case "url":
                    node.Url = GetString(prop.Value);
                    break;
                case "target":
                    node.Target = GetString(prop.Value);
                    break;
                case "default":
                    if (prop.Value.ValueKind == JsonValueKind.String)
                        node.Default = prop.Value.GetString();
                    else if (prop.Value.ValueKind == JsonValueKind.False)
                        node.DefaultCleared = true;
                    break;
                case "mime":
                    node.Mime = GetString(prop.Value);
                    break;
                case "accept":
                    node.Accept = GetString(prop.Value);
                    break;
                case "comment":
                    node.Comment = GetString(prop.Value);
                    break;
                case "icon":
                    node.Icon = GetString(prop.Value);
                    break;
                case "order":
                    if (prop.Value.ValueKind == JsonValueKind.Number)
                    {
                        if (prop.Value.TryGetInt64(out var l))
                            node.Order = l;
                        else if (prop.Value.TryGetDouble(out var d))
                            node.Order = (long)d;
                    }
                    break;
                case "gui_asset":
                    if (prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        node.GuiAsset = prop.Value.GetBoolean();
                    break;
                case "see_without_probing":
                    node.SeeWithoutProbing = prop.Value.ValueKind == JsonValueKind.True;
                    break;
                case "rename":
                    if (prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        node.Rename = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (var entry in prop.Value.EnumerateObject())
                            if (GetString(entry.Value) is { } to && to.Length > 0)
                                node.Rename[entry.Name] = to;
                    }
                    break;
                case "masks":
                    if (prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        node.Masks = new Dictionary<string, VfsNode>(StringComparer.Ordinal);
                        foreach (var entry in prop.Value.EnumerateObject())
                            if (entry.Value.ValueKind == JsonValueKind.Object)
                                node.Masks[entry.Name] = ParseConfig(entry.Value);
                    }
                    break;
                case "children":
                    if (prop.Value.ValueKind == JsonValueKind.Array)
                    {
                        node.Children = [];
                        foreach (var child in prop.Value.EnumerateArray())
                            node.Children.Add(ParseConfig(child));
                    }
                    break;
                default:
                    if (PermissionKeys.IsPermissionKey(prop.Name))
                        node.Permissions[prop.Name] = WhoValue.Parse(prop.Value);
                    break;
            }
        }

        if (!isRoot && node.Name.Length == 0)
            node.Name = DeriveName(node.Source);
        return node;
    }

    public static string? GetString(JsonElement element) =>
        element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    /// <summary>getNodeName from vfs.ts: explicit name, else derive from source.</summary>
    public static string DeriveName(string? source)
    {
        if (string.IsNullOrEmpty(source))
            return "";
        if (source == "/")
            return "root";
        if (DriveRootRegex.IsMatch(source))
            return source[..2];

        var trimmed = source.TrimEnd('/', '\\');
        var baseName = trimmed.Length == 0
            ? source
            : trimmed[(Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\')) + 1)..];
        if (baseName.Length == 0 || baseName.All(c => c is '.' or '/' or '\\'))
        {
            try
            {
                var full = Path.GetFullPath(source);
                baseName = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
            catch
            {
                baseName = "";
            }
        }
        return baseName;
    }

    public static string NormalizeName(string name) =>
        PathUtil.NormalizeFilenameForPlatform(name, "win32");

    public static bool IsSameName(string a, string b) =>
        string.Equals(NormalizeName(a), NormalizeName(b), StringComparison.Ordinal);

    /// <summary>isValidFileName + hasDirTraversal from util-files.ts.</summary>
    public static bool IsValidFileName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name == ".")
            return false;
        if (name.Contains('/') || name.Contains('\\'))
            return false;
        if (name.IndexOf("..", StringComparison.Ordinal) >= 0)
            return false;
        foreach (var c in name)
        {
            if (char.IsControl(c) || c is ':' or '"' or '*' or '?' or '<' or '>' or '|')
                return false;
        }
        if (name.EndsWith('.') || name.EndsWith(' '))
            return false;
        var stem = name.Split('.')[0];
        return !DosDevices.Contains(stem);
    }

    /// <summary>renameUnderPath from vfs.ts: keep only entries below the given directory.</summary>
    public static Dictionary<string, string>? RenameUnderPath(Dictionary<string, string>? rename, string path)
    {
        if (rename is null)
            return null;
        Dictionary<string, string>? ret = null;
        foreach (var (key, value) in rename)
        {
            var slash = key.IndexOf('/');
            if (slash < 0 || !IsSameName(key[..slash], path))
                continue;
            ret ??= new Dictionary<string, string>(StringComparer.Ordinal);
            ret[key[(slash + 1)..]] = value;
        }
        return ret;
    }

    /// <summary>PathEncode of a name as used by HFS when building vfsPath.</summary>
    public static string EncodeName(string name) => PathUtil.PathEncode(name);

    public static string GetFreeName(IEnumerable<VfsNode> siblings, string name)
    {
        var used = siblings.Select(x => NormalizeName(x.Name)).ToHashSet(StringComparer.Ordinal);
        var ext = Path.GetExtension(name);
        var stem = ext.Length > 0 ? name[..^ext.Length] : name;
        var candidate = name;
        for (var i = 2; used.Contains(NormalizeName(candidate)); i++)
            candidate = stem.ToString(CultureInfo.InvariantCulture) + " " + i.ToString(CultureInfo.InvariantCulture) + ext;
        return candidate;
    }
}
