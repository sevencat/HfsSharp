using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Storage;

namespace HfsSharp.Accounts;

public sealed class AccountException : Exception
{
    public AccountException(string message) : base(message) { }
}

/// <summary>
/// Manages HFS accounts: the `accounts` configuration map, normalization
/// (username case, plaintext password → SRP verifier, belongs hygiene, cycle
/// removal), permission helpers and session revocation stamps.
/// </summary>
public sealed class AccountService
{
    public const int PrototypeKeyCount = 2;

    private static readonly string[] ApiAllowedKeys =
    [
        "admin", "allow_net", "auto_login_net", "belongs", "days_to_live", "disable_password_change",
        "disabled", "expire", "ignore_limits", "notes", "password", "redirect", "require_password_change", "username",
    ];

    private readonly HfsConfigService _config;
    private readonly EventBus _events;
    private readonly SessionStampStore _stamps;
    private readonly object _sync = new();
    private Dictionary<string, Account> _accounts = new(StringComparer.Ordinal);
    private string _lastSerialized = "{}";
    private bool _suppressConfigCallback;

    public AccountService(HfsConfigService config, EventBus events, SessionStampStore? stamps = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _stamps = stamps ?? new SessionStampStore();

        // Initial load, normalize and persist if needed (before subscribing to avoid re-entrancy).
        lock (_sync)
        {
            var parsed = ParseAccounts(config.Current.Accounts);
            NormalizeAllLocked(parsed, hashPasswords: true);
            _accounts = parsed;
            _lastSerialized = SerializeAccounts(parsed);
            var configJson = SerializeConfigAccounts(config.Current.Accounts);
            if (configJson != _lastSerialized)
                WriteConfigLocked(_lastSerialized);
        }

        config.Subscribe("accounts", _ => OnAccountsConfigChanged());
        config.Subscribe("create-admin", change =>
        {
            var value = change.NewValue is { ValueKind: JsonValueKind.String } e ? e.GetString() : null;
            if (!string.IsNullOrEmpty(value))
                HandleCreateAdmin(value);
        });
        var initialCreateAdmin = config.Current.CreateAdmin;
        if (!string.IsNullOrEmpty(initialCreateAdmin))
            HandleCreateAdmin(initialCreateAdmin);
    }

    public SessionStampStore Stamps => _stamps;

    /// <summary>Read-only view of live account objects (copy-on-write dictionary).</summary>
    public IReadOnlyDictionary<string, Account> Accounts => _accounts;

    public static string NormalizeUsername(string? username) => (username ?? "").ToLowerInvariant();

    public static bool IsPrototypeKey(string username) => username is "__proto__" or "constructor";

    public static bool IsUsername(string username) => !IsPrototypeKey(username);

    // ------------------------------------------------------------------ lookups

    public IReadOnlyList<string> GetUsernames()
    {
        lock (_sync)
            return [.. _accounts.Keys];
    }

    public Account? GetAccount(string? username, bool normalize = true)
    {
        if (string.IsNullOrEmpty(username))
            return null;
        var key = normalize ? NormalizeUsername(username) : username;
        lock (_sync)
            return _accounts.TryGetValue(key, out var account) ? account : null;
    }

    public IReadOnlyList<Account> GetAccounts()
    {
        lock (_sync)
            return [.. _accounts.Values];
    }

    public IReadOnlyList<string> GetAdmins()
    {
        lock (_sync)
            return _accounts.Values.Where(AccountCanLoginAdmin).Select(a => a.Username).ToList();
    }

    public bool AnyAccountCanLoginAdmin()
    {
        lock (_sync)
            return _accounts.Values.Any(AccountCanLoginAdmin);
    }

    // ------------------------------------------------------------------ mutations

    /// <summary>Adds an account; with <paramref name="updateExisting"/> an existing one is updated instead.</summary>
    public Account? AddAccount(string username, AccountChanges? props = null, bool updateExisting = false)
    {
        username = NormalizeUsername(username);
        if (string.IsNullOrEmpty(username) || IsPrototypeKey(username))
            return null;

        Account account;
        lock (_sync)
        {
            if (_accounts.TryGetValue(username, out var existing))
            {
                if (!updateExisting)
                    return null;
                account = existing;
            }
            else
            {
                account = new Account { Username = username };
                var next = new Dictionary<string, Account>(_accounts, StringComparer.Ordinal) { [username] = account };
                _accounts = next;
                var serialized = SerializeAccountsLocked();
                if (serialized != _lastSerialized)
                {
                    _lastSerialized = serialized;
                    WriteConfigLocked(serialized);
                }
            }
        }

        // HFS addAccount filters props with pickBy(Boolean): falsy values are ignored on creation.
        var update = props?.WithoutFalsy() ?? new AccountChanges();
        UpdateAccount(account, update);
        return account;
    }

    /// <summary>
    /// Applies changes to an account following HFS's updateAccount semantics.
    /// Throws <see cref="AccountException"/> when renaming to an existing username.
    /// </summary>
    public Account UpdateAccount(Account account, AccountChanges changes)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(changes);

        List<(string Event, JsonObject Payload)>? eventsToEmit = null;

        lock (_sync)
        {
            var before = SerializeAccountsLocked();
            var oldUsername = account.Username;
            string? targetUsername = null;

            if (changes.Values.TryGetValue("username", out var usernameValue))
            {
                var u = NormalizeUsername(Account.GetString(usernameValue ?? default));
                if (string.IsNullOrEmpty(u) || IsPrototypeKey(u))
                {
                    // delete change.username — ignored; keep current name
                }
                else
                {
                    if (u != oldUsername && _accounts.TryGetValue(u, out var other) && !ReferenceEquals(other, account))
                        throw new AccountException("username already exists");
                    targetUsername = u;
                }
            }

            foreach (var (key, value) in changes.Values)
            {
                if (key == "username")
                    continue;
                ApplyChange(account, key, value);
            }

            account.CleanFalsy();

            if (!string.IsNullOrEmpty(account.Password))
            {
                var password = account.Password;
                account.Password = null;
                var (salt, verifier) = Srp.CreateVerifierAndSalt(account.Username, password);
                account.Srp = salt + "|" + verifier;
            }

            if (account.Belongs is not null)
            {
                account.Belongs.RemoveAll(b =>
                {
                    if (_accounts.ContainsKey(b))
                        return false;
                    Console.Error.WriteLine($"Account {account.Username} belongs to non-existing {b}");
                    return true;
                });
                if (account.Belongs.Count == 0)
                    account.Belongs = null;
                else
                    account.Belongs = [.. account.Belongs.Distinct(StringComparer.Ordinal)];
            }

            if (targetUsername is not null && targetUsername != oldUsername && !_accounts.ContainsKey(targetUsername))
            {
                RenameInPlaceLocked(account, oldUsername, targetUsername);
                eventsToEmit ??= [];
                eventsToEmit.Add(("accountRenamed", new JsonObject { ["from"] = oldUsername, ["to"] = targetUsername }));
            }

            RemoveBelongCyclesLocked();
            _stamps.Sync(_accounts);

            var after = SerializeAccountsLocked();
            if (after != before)
            {
                _lastSerialized = after;
                WriteConfigLocked(after);
            }
            else
            {
                _lastSerialized = after;
            }
        }

        if (eventsToEmit is not null)
        {
            foreach (var (name, payload) in eventsToEmit)
                _events.Emit(name, payload);
        }
        return account;
    }

    public bool RenameAccount(string from, string to)
    {
        from = NormalizeUsername(from);
        to = NormalizeUsername(to);
        if (string.IsNullOrEmpty(to) || IsPrototypeKey(to))
            return false;

        lock (_sync)
        {
            if (!_accounts.TryGetValue(from, out var account) || _accounts.ContainsKey(to))
                return false;
            if (to == from)
                return true;

            var before = SerializeAccountsLocked();
            RenameInPlaceLocked(account, from, to);
            RemoveBelongCyclesLocked();
            _stamps.Sync(_accounts);
            var after = SerializeAccountsLocked();
            if (after != before)
            {
                _lastSerialized = after;
                WriteConfigLocked(after);
            }
            _events.Emit("accountRenamed", new JsonObject { ["from"] = from, ["to"] = to });
            return true;
        }
    }

    public bool DelAccount(string username)
    {
        var key = NormalizeUsername(username);
        lock (_sync)
        {
            if (!_accounts.TryGetValue(key, out _))
                return false;
            var before = SerializeAccountsLocked();
            var next = new Dictionary<string, Account>(_accounts, StringComparer.Ordinal);
            next.Remove(key);
            foreach (var account in next.Values)
            {
                if (account.Belongs?.Contains(key) == true)
                {
                    account.Belongs.RemoveAll(b => b == key);
                    if (account.Belongs.Count == 0)
                        account.Belongs = null;
                }
            }
            NormalizeAllLocked(next, hashPasswords: false);
            _accounts = next;
            var after = SerializeAccountsLocked();
            if (after != before)
            {
                _lastSerialized = after;
                WriteConfigLocked(after);
            }
            return true;
        }
    }

    /// <summary>API set_account: updates allowed keys of an existing account.</summary>
    public Account? SetAccountFromApi(string username, JsonObject? changes)
    {
        var account = GetAccount(username);
        if (account is null)
            return null;
        var filtered = new AccountChanges(changes, ApiAllowedKeys);
        UpdateAccount(account, filtered);
        return account;
    }

    public bool InvalidateAccountSessions(Account? account) => account is not null && _stamps.Renew(account.Username);

    public bool InvalidateAccountSessions(string username)
    {
        var account = GetAccount(username);
        return account is not null && _stamps.Renew(account.Username);
    }

    /// <summary>Creates/updates the built-in admin account from the create-admin config value.</summary>
    public void HandleCreateAdmin(string password, string username = "admin")
    {
        // Clear the trigger first so the config change does not re-enter.
        _config.SetValue("create-admin", JsonDocument.Parse("\"\"").RootElement.Clone());
        var props = new AccountChanges()
            .SetAdmin(true)
            .SetPassword(password);
        var account = AddAccount(username, props, updateExisting: true);
        Console.WriteLine(account is not null ? "Account admin set" : "Something went wrong");
    }

    // ------------------------------------------------------------------ permission helpers

    public HashSet<string> ExpandUsername(string? username)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(username))
            return result;
        foreach (var account in WalkActiveAccounts([NormalizeUsername(username)]))
            result.Add(account.Username);
        return result;
    }

    public bool CtxBelongsTo(string? currentUsername, IEnumerable<string> usernames)
    {
        var expanded = ExpandUsername(currentUsername);
        if (expanded.Count == 0)
            return false;
        foreach (var u in usernames)
            if (expanded.Contains(u))
                return true;
        return false;
    }

    public static bool AccountHasPassword(Account account) =>
        !string.IsNullOrEmpty(account.Password) || !string.IsNullOrEmpty(account.Srp);

    public static bool AccountHasLoginMethod(Account account) =>
        AccountHasPassword(account) || account.PluginAuth || !string.IsNullOrEmpty(account.AutoLoginNet);

    public bool AccountIsDisabled(Account account) =>
        CheckDisabled(account, new HashSet<string>(StringComparer.Ordinal));

    private bool CheckDisabled(Account account, HashSet<string> visiting)
    {
        if (account.Disabled)
            return true;
        if (account.Expire is { } expire && expire < DateTimeOffset.UtcNow)
            return true;
        if (account.Belongs is not { Count: > 0 })
            return false;
        if (!visiting.Add(account.Username))
            return true;
        var ret = true;
        foreach (var parentName in account.Belongs)
        {
            var parent = GetAccount(parentName, normalize: false);
            if (parent is null || !CheckDisabled(parent, visiting))
            {
                ret = false;
                break;
            }
        }
        visiting.Remove(account.Username);
        return ret;
    }

    public bool AccountCanLogin(Account account) => AccountHasLoginMethod(account) && !AccountIsDisabled(account);

    public bool AccountCanLoginAdmin(Account account) =>
        AccountCanLogin(account) && GetBoolFromAccount(account, a => a.Admin ? true : null);

    public bool AccountCanChangePassword(Account? account) =>
        account is not null && !GetBoolFromAccount(account, a => a.DisablePasswordChange ? true : null);

    /// <summary>
    /// Breadth-first inheritance lookup: the account's own property first (even if the
    /// account is disabled), then active ancestor accounts in order.
    /// </summary>
    public bool GetBoolFromAccount(Account? root, Func<Account, bool?> getter)
    {
        if (root is null)
            return false;
        var direct = getter(root);
        if (direct.HasValue)
            return direct.Value;
        foreach (var account in WalkActiveAccounts(root.Belongs ?? []))
        {
            var value = getter(account);
            if (value.HasValue)
                return value.Value;
        }
        return false;
    }

    public string? GetStringFromAccount(Account? root, Func<Account, string?> getter)
    {
        if (root is null)
            return null;
        var direct = getter(root);
        if (direct is not null)
            return direct;
        foreach (var account in WalkActiveAccounts(root.Belongs ?? []))
        {
            var value = getter(account);
            if (value is not null)
                return value;
        }
        return null;
    }

    private IEnumerable<Account> WalkActiveAccounts(IEnumerable<string> roots)
    {
        var queue = new Queue<Account>();
        foreach (var name in roots)
        {
            var account = GetAccount(name);
            if (account is not null)
                queue.Enqueue(account);
        }
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (queue.Count > 0)
        {
            var account = queue.Dequeue();
            if (!visited.Add(account.Username))
                continue;
            if (AccountIsDisabled(account))
                continue;
            yield return account;
            if (account.Belongs is { Count: > 0 })
            {
                foreach (var parentName in account.Belongs)
                {
                    var parent = GetAccount(parentName);
                    if (parent is not null)
                        queue.Enqueue(parent);
                }
            }
        }
    }

    // ------------------------------------------------------------------ serialization / api helpers

    public JsonNode? GetSessionInvalidatedValue(string username)
    {
        var stamp = _stamps.GetStamp(username);
        if (stamp is null)
            return null;
        var dot = stamp.IndexOf('.');
        var prefix = dot >= 0 ? stamp[..dot] : stamp;
        return long.TryParse(prefix, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0
            ? JsonValue.Create(n)
            : null;
    }

    public JsonObject SerializeAccountForApi(Account account)
    {
        var obj = account.ToJson();
        // credentials are never exposed to the API
        obj.Remove("srp");
        obj.Remove("password");
        obj.Remove("hashed_password");
        obj["username"] = account.Username;
        obj["hasPassword"] = AccountHasPassword(account);
        var hasLogin = AccountHasLoginMethod(account);
        obj["isGroup"] = !hasLogin;
        obj["adminActualAccess"] = AccountCanLoginAdmin(account);
        if (hasLogin)
            obj["canLogin"] = AccountCanLogin(account);
        obj["canChangePassword"] = AccountCanChangePassword(account);
        if (GetSessionInvalidatedValue(account.Username) is { } invalidated)
            obj["invalidated"] = invalidated;

        var snapshot = GetAccounts();
        var directMembers = snapshot.Where(a => a.Belongs?.Contains(account.Username) == true)
            .Select(a => a.Username).ToList();
        obj["directMembers"] = new JsonArray(directMembers.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());

        var members = new List<string>();
        var news = new List<string> { account.Username };
        while (news.Count > 0)
        {
            var next = snapshot
                .Where(a => !members.Contains(a.Username) && a.Belongs?.Any(x => news.Contains(x)) == true)
                .Select(a => a.Username)
                .ToList();
            news = next;
            members.AddRange(news);
        }
        members.Sort(StringComparer.Ordinal);
        obj["members"] = new JsonArray(members.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
        return obj;
    }

    // ------------------------------------------------------------------ internals

    private static void ApplyChange(Account account, string key, JsonElement? value)
    {
        switch (key)
        {
            case "password":
                account.Password = Falsy(value) ? null : Account.GetString(value!.Value);
                break;
            case "srp":
                account.Srp = Falsy(value) ? null : Account.GetString(value!.Value);
                break;
            case "belongs":
                account.Belongs = Falsy(value) ? null : Account.ParseStringList(value!.Value);
                break;
            case "ignore_limits":
                account.IgnoreLimits = !Falsy(value) && Account.GetBool(value!.Value);
                break;
            case "disable_password_change":
                account.DisablePasswordChange = !Falsy(value) && Account.GetBool(value!.Value);
                break;
            case "admin":
                account.Admin = !Falsy(value) && Account.GetBool(value!.Value);
                break;
            case "disabled":
                account.Disabled = !Falsy(value) && Account.GetBool(value!.Value);
                break;
            case "require_password_change":
                account.RequirePasswordChange = !Falsy(value) && Account.GetBool(value!.Value);
                break;
            case "redirect":
                account.Redirect = Falsy(value) ? null : Account.GetString(value!.Value);
                break;
            case "allow_net":
                account.AllowNet = Falsy(value) ? null : Account.GetString(value!.Value);
                break;
            case "auto_login_net":
                account.AutoLoginNet = Falsy(value) ? null : Account.GetString(value!.Value);
                break;
            case "notes":
                account.Notes = Falsy(value) ? null : Account.GetString(value!.Value);
                break;
            case "expire":
                account.Expire = Falsy(value) ? null : Account.ParseDate(value!.Value);
                break;
            case "days_to_live":
                account.DaysToLive = Falsy(value) ? null : Account.GetInt(value!.Value);
                break;
            case "plugin":
                account.Plugin = value is { ValueKind: JsonValueKind.Object } e
                    ? JsonNode.Parse(e.GetRawText()) as JsonObject
                    : null;
                break;
        }
    }

    private static bool Falsy(JsonElement? value)
    {
        if (value is null)
            return true;
        var v = value.Value;
        return v.ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null => true,
            JsonValueKind.False => true,
            JsonValueKind.String => string.IsNullOrEmpty(v.GetString()),
            JsonValueKind.Number => v.TryGetDouble(out var d) && d == 0,
            JsonValueKind.Array => false, // [] is truthy in JS; handled by parsers (empty -> cleared for belongs)
            _ => false,
        };
    }

    private void RenameInPlaceLocked(Account account, string from, string to)
    {
        var next = new Dictionary<string, Account>(StringComparer.Ordinal);
        foreach (var (key, value) in _accounts)
        {
            if (key == from)
                continue;
            next[key] = value;
        }
        account.Username = to;
        next[to] = account;
        foreach (var other in next.Values)
        {
            if (other.Belongs is null)
                continue;
            for (var i = 0; i < other.Belongs.Count; i++)
            {
                if (other.Belongs[i] == from)
                    other.Belongs[i] = to;
            }
        }
        _accounts = next;
    }

    private void RemoveBelongCyclesLocked()
    {
        var keys = _accounts.Keys.ToList();
        foreach (var key in keys)
        {
            var visiting = new HashSet<string>(StringComparer.Ordinal);
            RemoveLoops(key, visiting);
        }

        void RemoveLoops(string normalizedUsername, HashSet<string> visiting)
        {
            if (!visiting.Add(normalizedUsername))
                return;
            if (_accounts.TryGetValue(normalizedUsername, out var account))
            {
                if (account.Belongs is { Count: > 0 })
                {
                    account.Belongs.RemoveAll(parent =>
                    {
                        var k = NormalizeUsername(parent);
                        return _accounts.ContainsKey(k) && visiting.Contains(k);
                    });
                    if (account.Belongs.Count == 0)
                        account.Belongs = null;
                    else
                    {
                        foreach (var parent in account.Belongs.ToList())
                        {
                            var k = NormalizeUsername(parent);
                            if (_accounts.ContainsKey(k))
                                RemoveLoops(k, visiting);
                        }
                        if (account.Belongs.Count == 0)
                            account.Belongs = null;
                    }
                }
            }
            visiting.Remove(normalizedUsername);
        }
    }

    private Dictionary<string, Account> ParseAccounts(IReadOnlyDictionary<string, JsonElement> map)
    {
        var result = new Dictionary<string, Account>(StringComparer.Ordinal);
        foreach (var (rawKey, element) in map)
        {
            var norm = NormalizeUsername(rawKey);
            if (IsPrototypeKey(norm))
                continue;
            result[norm] = Account.FromJson(norm, element);
        }
        return result;
    }

    private void NormalizeAllLocked(Dictionary<string, Account> accounts, bool hashPasswords)
    {
        var swap = _accounts;
        _accounts = accounts;
        try
        {
            foreach (var account in accounts.Values)
            {
                account.CleanFalsy();
                if (hashPasswords && !string.IsNullOrEmpty(account.Password))
                {
                    var password = account.Password;
                    account.Password = null;
                    var (salt, verifier) = Srp.CreateVerifierAndSalt(account.Username, password);
                    account.Srp = salt + "|" + verifier;
                }
                if (account.Belongs is not null)
                {
                    account.Belongs.RemoveAll(b =>
                    {
                        if (accounts.ContainsKey(b))
                            return false;
                        Console.Error.WriteLine($"Account {account.Username} belongs to non-existing {b}");
                        return true;
                    });
                    if (account.Belongs.Count == 0)
                        account.Belongs = null;
                    else
                        account.Belongs = [.. account.Belongs.Distinct(StringComparer.Ordinal)];
                }
            }
            RemoveBelongCyclesLocked();
            _stamps.Sync(accounts);
        }
        finally
        {
            _accounts = swap;
        }
    }

    private string SerializeAccountsLocked()
    {
        var obj = new JsonObject();
        foreach (var (username, account) in _accounts)
            obj[username] = account.ToJson();
        return obj.ToJsonString();
    }

    private static string SerializeAccounts(Dictionary<string, Account> accounts)
    {
        var obj = new JsonObject();
        foreach (var (username, account) in accounts)
            obj[username] = account.ToJson();
        return obj.ToJsonString();
    }

    private static string SerializeConfigAccounts(IReadOnlyDictionary<string, JsonElement> map)
    {
        var obj = new JsonObject();
        foreach (var (key, element) in map)
        {
            var norm = NormalizeUsername(key);
            if (IsPrototypeKey(norm))
                continue;
            obj[norm] = element.ValueKind == JsonValueKind.Object
                ? JsonNode.Parse(element.GetRawText())
                : new JsonObject();
        }
        return obj.ToJsonString();
    }

    private void WriteConfigLocked(string serialized)
    {
        using var doc = JsonDocument.Parse(serialized);
        _suppressConfigCallback = true;
        try
        {
            _config.SetValue("accounts", doc.RootElement.Clone());
        }
        finally
        {
            _suppressConfigCallback = false;
        }
    }

    private void OnAccountsConfigChanged()
    {
        if (_suppressConfigCallback)
            return;
        lock (_sync)
        {
            var currentAccounts = _config.Current.Accounts;
            var parsed = ParseAccounts(currentAccounts);
            NormalizeAllLocked(parsed, hashPasswords: true);
            _accounts = parsed;
            var normalized = SerializeAccounts(parsed);
            var incoming = SerializeConfigAccounts(currentAccounts);
            if (normalized != incoming)
            {
                _lastSerialized = normalized;
                WriteConfigLocked(normalized);
            }
            else
            {
                _lastSerialized = normalized;
            }
        }
    }
}
