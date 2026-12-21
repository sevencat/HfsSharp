using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Foundation;
using HfsSharp.Http;

namespace HfsSharp.Accounts;

public enum WhoKind
{
    Anyone,      // true
    NoOne,       // false
    AnyAccount,  // "*"
    Admin,       // "admin"
    Users,       // ["frank", "peter"]
    Permission,  // reference to another permission key (VFS only)
    Object,      // { this, children } (VFS only)
    Invalid,
}

/// <summary>Parsed `Who` / `WhoVfs` descriptor used for permissions (see HFS cross.ts & vfs.ts).</summary>
public sealed class WhoValue
{
    public WhoKind Kind { get; private init; }
    public IReadOnlyList<string> Usernames { get; private init; } = [];
    public string? PermissionKey { get; private init; }
    public WhoValue? This { get; private init; }
    public WhoValue? Children { get; private init; }

    public static readonly WhoValue Anyone = new() { Kind = WhoKind.Anyone };
    public static readonly WhoValue NoOne = new() { Kind = WhoKind.NoOne };
    public static readonly WhoValue AnyAccount = new() { Kind = WhoKind.AnyAccount };
    public static readonly WhoValue Admin = new() { Kind = WhoKind.Admin };
    public static readonly WhoValue Invalid = new() { Kind = WhoKind.Invalid };

    public static WhoValue Users(IEnumerable<string> names)
    {
        var list = names.Select(AccountService.NormalizeUsername).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        return new WhoValue { Kind = WhoKind.Users, Usernames = list };
    }

    public static WhoValue Permission(string key) => new() { Kind = WhoKind.Permission, PermissionKey = key };

    public static WhoValue Object(WhoValue? self, WhoValue? children) =>
        new() { Kind = WhoKind.Object, This = self, Children = children };

    /// <summary>
    /// Parses a JSON who descriptor. Missing/null values return null (caller falls back to defaults).
    /// </summary>
    public static WhoValue? Parse(JsonElement? element, bool allowObject = true, bool allowPermission = true)
    {
        if (element is null)
            return null;
        var e = element.Value;
        switch (e.ValueKind)
        {
            case JsonValueKind.Undefined:
            case JsonValueKind.Null:
                return null;
            case JsonValueKind.True:
                return Anyone;
            case JsonValueKind.False:
                return NoOne;
            case JsonValueKind.String:
            {
                var s = e.GetString() ?? "";
                if (s == "*")
                    return AnyAccount;
                if (s.Equals("admin", StringComparison.OrdinalIgnoreCase))
                    return Admin;
                if (allowPermission && PermissionKeys.IsPermissionKey(s))
                    return Permission(s);
                return Invalid;
            }
            case JsonValueKind.Array:
            {
                var names = new List<string>();
                foreach (var item in e.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                        return Invalid;
                    var s = item.GetString();
                    if (!string.IsNullOrEmpty(s))
                        names.Add(s);
                }
                return Users(names);
            }
            case JsonValueKind.Object:
            {
                if (!allowObject)
                    return Invalid;
                WhoValue? self = null;
                WhoValue? children = null;
                foreach (var prop in e.EnumerateObject())
                {
                    if (prop.Name == "this")
                        self = Parse(prop.Value, allowObject: true, allowPermission: true);
                    else if (prop.Name == "children")
                        children = Parse(prop.Value, allowObject: true, allowPermission: true);
                }
                return Object(self, children);
            }
            default:
                return Invalid;
        }
    }

    public static WhoValue? ParseConfig(JsonElement? element) => Parse(element);
}

/// <summary>VFS permission keys and their defaults (cross.ts defaultPerms).</summary>
public static class PermissionKeys
{
    public const string CanRead = "can_read";
    public const string CanSee = "can_see";
    public const string CanList = "can_list";
    public const string CanArchive = "can_archive";
    public const string CanUpload = "can_upload";
    public const string CanDelete = "can_delete";

    public static readonly IReadOnlyList<string> All =
        [CanRead, CanSee, CanList, CanArchive, CanUpload, CanDelete];

    private static readonly HashSet<string> Set = new(All, StringComparer.Ordinal);

    public static bool IsPermissionKey(string? key) => key is not null && Set.Contains(key);

    public static readonly IReadOnlyDictionary<string, WhoValue> Defaults = new Dictionary<string, WhoValue>(StringComparer.Ordinal)
    {
        [CanRead] = WhoValue.Anyone,
        [CanSee] = WhoValue.Permission(CanRead),
        [CanList] = WhoValue.Permission(CanRead),
        [CanArchive] = WhoValue.Permission(CanRead),
        [CanUpload] = WhoValue.Admin,
        [CanDelete] = WhoValue.Admin,
    };
}

/// <summary>Result code of a permission check: 0 allowed, 401 unauthorized, 403 forbidden, 500 config error, -1 invalid.</summary>
public readonly record struct PermissionResult(int Code)
{
    public bool IsAllowed => Code == 0;
    public static readonly PermissionResult Allowed = new(0);
    public static readonly PermissionResult Unauthorized = new(HfsUris.HttpUnauthorized);
    public static readonly PermissionResult Forbidden = new(HfsUris.HttpForbidden);
    public static readonly PermissionResult ServerError = new(HfsUris.HttpServerError);
    public static readonly PermissionResult Invalid = new(-1);
}

public sealed record VfsPermissionEvent(WhoValue Who, string Permission, string? Username, bool IsAdmin);

/// <summary>Evaluates Who descriptors against the current identity (HFS simpleWhoToError / statusCodeForMissingPerm).</summary>
public sealed class WhoEvaluator
{
    private readonly AccountService _accounts;
    private readonly EventBus? _events;

    public WhoEvaluator(AccountService accounts, EventBus? events = null)
    {
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _events = events;
    }

    public PermissionResult CheckSimple(WhoValue? who, string? currentUsername, bool isAdmin)
    {
        if (who is null)
            return PermissionResult.Invalid;
        return who.Kind switch
        {
            WhoKind.Anyone => PermissionResult.Allowed,
            WhoKind.NoOne => PermissionResult.Forbidden,
            WhoKind.AnyAccount => string.IsNullOrEmpty(currentUsername) ? PermissionResult.Unauthorized : PermissionResult.Allowed,
            WhoKind.Admin => isAdmin ? PermissionResult.Allowed : PermissionResult.Unauthorized,
            WhoKind.Users => _accounts.CtxBelongsTo(currentUsername, who.Usernames)
                ? PermissionResult.Allowed
                : PermissionResult.Unauthorized,
            _ => PermissionResult.Invalid,
        };
    }

    /// <summary>
    /// Resolves a VFS permission, following permission-key references and { this }
    /// wrappers with loop protection (HFS statusCodeForMissingPerm.getCode).
    /// </summary>
    public PermissionResult CheckVfs(
        Func<string, WhoValue?> getNodePermission,
        string permission,
        string? currentUsername,
        bool isAdmin)
    {
        var max = PermissionKeys.All.Count;
        var current = permission;
        while (true)
        {
            var who = getNodePermission(current);
            if (who is { Kind: WhoKind.Object } obj)
                who = obj.This;
            if (who is null)
                PermissionKeys.Defaults.TryGetValue(current, out who);
            if (who is null)
                return PermissionResult.Invalid;

            if (who.Kind != WhoKind.Permission)
            {
                if (_events is not null && _events.AnyListener("checkVfsPermission"))
                {
                    var payload = new VfsPermissionEvent(who, permission, currentUsername, isAdmin);
                    var emitted = _events.Emit("checkVfsPermission", payload);
                    int? first = null;
                    foreach (var output in emitted.Output)
                    {
                        if (output is int code && (first is null || code > first))
                            first = code;
                    }
                    if (first.HasValue)
                        return new PermissionResult(first.Value);
                }
                return CheckSimple(who, currentUsername, isAdmin);
            }

            if (max-- <= 0)
            {
                Console.Error.WriteLine($"Endless loop in permission {permission}");
                return PermissionResult.ServerError;
            }
            current = who.PermissionKey!;
        }
    }
}
