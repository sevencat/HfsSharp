using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HfsSharp.Accounts;

/// <summary>
/// Account model mirroring the fields processed by HFS's src/perm.ts.
/// Falsy/empty values are equivalent to "not set" and are omitted when serialized.
/// <see cref="Username"/> is the normalized (lower-case) map key and is not persisted inside the object.
/// </summary>
public sealed class Account
{
    public static readonly string[] KnownKeys =
    [
        "username", "password", "srp", "belongs", "ignore_limits", "disable_password_change", "admin",
        "redirect", "disabled", "expire", "days_to_live", "allow_net", "auto_login_net",
        "require_password_change", "notes", "plugin",
    ];

    public string Username { get; set; } = "";
    public string? Password { get; set; }
    public string? Srp { get; set; }
    public List<string>? Belongs { get; set; }
    public bool IgnoreLimits { get; set; }
    public bool DisablePasswordChange { get; set; }
    public bool Admin { get; set; }
    public string? Redirect { get; set; }
    public bool Disabled { get; set; }
    public DateTimeOffset? Expire { get; set; }
    public int? DaysToLive { get; set; }
    public string? AllowNet { get; set; }
    public string? AutoLoginNet { get; set; }
    public bool RequirePasswordChange { get; set; }
    public string? Notes { get; set; }
    public JsonObject? Plugin { get; set; }
    /// <summary>Unknown properties preserved across config round trips.</summary>
    public JsonObject? Extra { get; set; }

    public bool PluginAuth => Plugin is not null
        && Plugin.TryGetPropertyValue("auth", out var auth)
        && auth is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    public Account Clone()
    {
        var clone = (Account)MemberwiseClone();
        clone.Belongs = Belongs?.ToList();
        clone.Plugin = Plugin?.DeepClone().AsObject();
        clone.Extra = Extra?.DeepClone().AsObject();
        return clone;
    }

    /// <summary>Parses an account object; null/empty config entries yield an account with just a username.</summary>
    public static Account FromJson(string username, JsonElement element)
    {
        var account = new Account { Username = AccountService.NormalizeUsername(username) };
        if (element.ValueKind != JsonValueKind.Object)
            return account;

        foreach (var prop in element.EnumerateObject())
        {
            var value = prop.Value;
            switch (prop.Name)
            {
                case "username":
                    break; // keyed by map key; ignore any embedded username
                case "password":
                    account.Password = GetString(value);
                    break;
                case "srp":
                    account.Srp = GetString(value);
                    break;
                case "belongs":
                    account.Belongs = ParseStringList(value);
                    break;
                case "ignore_limits":
                    account.IgnoreLimits = GetBool(value);
                    break;
                case "disable_password_change":
                    account.DisablePasswordChange = GetBool(value);
                    break;
                case "admin":
                    account.Admin = GetBool(value);
                    break;
                case "redirect":
                    account.Redirect = GetString(value);
                    break;
                case "disabled":
                    account.Disabled = GetBool(value);
                    break;
                case "expire":
                    account.Expire = ParseDate(value);
                    break;
                case "days_to_live":
                    account.DaysToLive = GetInt(value);
                    break;
                case "allow_net":
                    account.AllowNet = GetString(value);
                    break;
                case "auto_login_net":
                    account.AutoLoginNet = GetString(value);
                    break;
                case "require_password_change":
                    account.RequirePasswordChange = GetBool(value);
                    break;
                case "notes":
                    account.Notes = GetString(value);
                    break;
                case "plugin":
                    account.Plugin = value.ValueKind == JsonValueKind.Object
                        ? JsonNode.Parse(value.GetRawText()) as JsonObject
                        : null;
                    break;
                default:
                    account.Extra ??= new JsonObject();
                    account.Extra[prop.Name] = JsonNode.Parse(value.GetRawText());
                    break;
            }
        }
        return account;
    }

    public static Account FromJson(string username, JsonElement? element) =>
        element is { } e ? FromJson(username, e) : new Account { Username = AccountService.NormalizeUsername(username) };

    /// <summary>Serializes the account, omitting falsy values and never writing plaintext password or username.</summary>
    public JsonObject ToJson()
    {
        var obj = new JsonObject();
        if (!string.IsNullOrEmpty(Srp)) obj["srp"] = Srp;
        if (Belongs is { Count: > 0 }) obj["belongs"] = new JsonArray(Belongs.Select(b => (JsonNode?)JsonValue.Create(b)).ToArray());
        if (IgnoreLimits) obj["ignore_limits"] = true;
        if (DisablePasswordChange) obj["disable_password_change"] = true;
        if (Admin) obj["admin"] = true;
        if (!string.IsNullOrEmpty(Redirect)) obj["redirect"] = Redirect;
        if (Disabled) obj["disabled"] = true;
        if (Expire is { } expire) obj["expire"] = FormatDate(expire);
        if (DaysToLive is { } days and > 0) obj["days_to_live"] = days;
        if (!string.IsNullOrEmpty(AllowNet)) obj["allow_net"] = AllowNet;
        if (!string.IsNullOrEmpty(AutoLoginNet)) obj["auto_login_net"] = AutoLoginNet;
        if (RequirePasswordChange) obj["require_password_change"] = true;
        if (!string.IsNullOrEmpty(Notes)) obj["notes"] = Notes;
        if (Plugin is { Count: > 0 }) obj["plugin"] = Plugin.DeepClone();
        if (Extra is not null)
        {
            foreach (var (key, value) in Extra)
            {
                if (KnownKeys.Contains(key, StringComparer.Ordinal))
                    continue;
                obj[key] = value?.DeepClone();
            }
        }
        return obj;
    }

    /// <summary>Removes falsy/empty values so that presence implies a meaningful value.</summary>
    internal void CleanFalsy()
    {
        if (Password is { Length: 0 }) Password = null;
        if (string.IsNullOrEmpty(Srp)) Srp = null;
        if (string.IsNullOrEmpty(Redirect)) Redirect = null;
        if (string.IsNullOrEmpty(AllowNet)) AllowNet = null;
        if (string.IsNullOrEmpty(AutoLoginNet)) AutoLoginNet = null;
        if (string.IsNullOrEmpty(Notes)) Notes = null;
        if (DaysToLive is <= 0) DaysToLive = null;
        if (Belongs is { Count: 0 }) Belongs = null;
        if (Plugin is { Count: 0 }) Plugin = null;
        if (Extra is { Count: 0 }) Extra = null;
    }

    public static string? GetString(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
        _ => null,
    };

    public static bool GetBool(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.String => bool.TryParse(value.GetString(), out var b) && b,
        JsonValueKind.Number => value.TryGetInt64(out var n) && n != 0,
        _ => false,
    };

    public static int? GetInt(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (value.TryGetInt32(out var i)) return i;
            if (value.TryGetDouble(out var d)) return (int)d;
        }
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }

    public static List<string>? ParseStringList(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Array:
            {
                var list = new List<string>();
                foreach (var item in value.EnumerateArray())
                {
                    var s = GetString(item);
                    if (!string.IsNullOrEmpty(s))
                        list.Add(s);
                }
                return list.Count > 0 ? list : null;
            }
            case JsonValueKind.String:
            {
                var s = value.GetString();
                return string.IsNullOrEmpty(s) ? null : [s];
            }
            default:
                return null;
        }
    }

    public static DateTimeOffset? ParseDate(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                if (DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
                    return parsed;
                return null;
            case JsonValueKind.Number:
                if (value.TryGetDouble(out var ms) && ms > 0)
                {
                    try { return DateTimeOffset.FromUnixTimeMilliseconds((long)ms); }
                    catch { return null; }
                }
                return null;
            default:
                return null;
        }
    }

    public static string FormatDate(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
}

/// <summary>
/// Pending changes for <see cref="AccountService.UpdateAccount"/>. Mirrors the JS
/// `Object.assign(account, mapValues(change, x => x || undefined))` semantics:
/// a key present with a falsy value clears the field; absent keys are untouched.
/// </summary>
public sealed class AccountChanges
{
    private readonly Dictionary<string, JsonElement?> _values = new(StringComparer.Ordinal);

    public AccountChanges() { }

    public AccountChanges(JsonObject? source, IEnumerable<string>? allowedKeys = null)
    {
        if (source is null)
            return;
        var allow = allowedKeys?.ToHashSet(StringComparer.Ordinal);
        foreach (var (key, node) in source)
        {
            if (allow is not null && !allow.Contains(key))
                continue;
            SetNode(key, node);
        }
    }

    public IReadOnlyDictionary<string, JsonElement?> Values => _values;

    public bool IsEmpty => _values.Count == 0;

    /// <summary>Copy without falsy entries (JS pickBy(props, Boolean) semantics for addAccount).</summary>
    public AccountChanges WithoutFalsy()
    {
        var copy = new AccountChanges();
        foreach (var (key, value) in _values)
        {
            if (value is null)
                continue;
            var v = value.Value;
            if (v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.False)
                continue;
            if (v.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(v.GetString()))
                continue;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && d == 0)
                continue;
            copy._values[key] = value;
        }
        return copy;
    }

    public AccountChanges Set(string key, JsonElement? value)
    {
        _values[key] = value;
        return this;
    }

    public AccountChanges SetNode(string key, JsonNode? node)
    {
        if (node is null)
            _values[key] = null;
        else
        {
            using var doc = JsonDocument.Parse(node.ToJsonString());
            _values[key] = doc.RootElement.Clone();
        }
        return this;
    }

    public AccountChanges SetBool(string key, bool value) =>
        Set(key, JsonDocument.Parse(value ? "true" : "false").RootElement.Clone());

    public AccountChanges SetString(string key, string? value)
    {
        if (string.IsNullOrEmpty(value))
            return Set(key, null);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(value, HfsJsonContext.Default.String));
        return Set(key, doc.RootElement.Clone());
    }

    public AccountChanges SetNumber(string key, long value) =>
        Set(key, JsonDocument.Parse(value.ToString(CultureInfo.InvariantCulture)).RootElement.Clone());

    public AccountChanges SetNames(string key, IEnumerable<string>? names)
    {
        var list = names?.Where(n => !string.IsNullOrEmpty(n)).ToList();
        if (list is null || list.Count == 0)
            return Set(key, null);
        var array = new JsonArray(list.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());
        return SetNode(key, array);
    }

    public AccountChanges SetDate(string key, DateTimeOffset? value)
    {
        if (value is null)
            return Set(key, null);
        return SetString(key, Account.FormatDate(value.Value));
    }

    public AccountChanges SetPassword(string? password) => SetString("password", password);
    public AccountChanges SetAdmin(bool admin) => SetBool("admin", admin);
    public AccountChanges SetDisabled(bool disabled) => SetBool("disabled", disabled);
    public AccountChanges SetUsername(string username) => SetString("username", username);
    public AccountChanges SetBelongs(IEnumerable<string>? names) => SetNames("belongs", names);
    public AccountChanges SetExpire(DateTimeOffset? expire) => SetDate("expire", expire);
    public AccountChanges SetDaysToLive(int? days) => days is null or <= 0 ? Set("days_to_live", null) : SetNumber("days_to_live", days.Value);
    public AccountChanges SetSrp(string? srp) => SetString("srp", srp);
}
