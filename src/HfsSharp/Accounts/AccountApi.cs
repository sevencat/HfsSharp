using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Http;

namespace HfsSharp.Accounts;

/// <summary>
/// Service layer for the account management API (HFS api.accounts.ts):
/// get_usernames, get_account, get_accounts, get_admins, set_account,
/// add_account, del_account, invalidate_sessions.
/// </summary>
public sealed class AccountApi
{
    private readonly AccountService _accounts;

    public AccountApi(AccountService accounts)
    {
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
    }

    public JsonObject GetUsernames()
    {
        var list = new JsonArray(_accounts.GetUsernames().Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());
        return new JsonObject { ["list"] = list };
    }

    public JsonObject GetAccount(string? username, string? currentUsername)
    {
        var target = string.IsNullOrEmpty(username) ? currentUsername : username;
        var account = _accounts.GetAccount(target);
        if (account is null)
            throw new ApiException(HfsUris.HttpNotFound);
        return _accounts.SerializeAccountForApi(account);
    }

    public JsonObject GetAccounts()
    {
        var list = new JsonArray();
        foreach (var account in _accounts.GetAccounts())
            list.Add((JsonNode)_accounts.SerializeAccountForApi(account));
        return new JsonObject { ["list"] = list };
    }

    public JsonObject GetAdmins()
    {
        var list = new JsonArray(_accounts.GetAdmins().Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());
        return new JsonObject { ["list"] = list };
    }

    public JsonObject SetAccount(string username, JsonObject? changes)
    {
        var account = _accounts.SetAccountFromApi(username, changes);
        if (account is null)
            throw new ApiException(HfsUris.HttpBadRequest);
        return new JsonObject { ["username"] = account.Username };
    }

    public JsonObject AddAccount(string username, bool overwrite, JsonObject? rest)
    {
        if (string.IsNullOrEmpty(username))
            throw new ApiException(HfsUris.HttpBadRequest);
        var existing = _accounts.GetAccount(username);
        if (existing is not null)
        {
            if (!overwrite)
                throw new ApiException(HfsUris.HttpConflict);
            var changes = new AccountChanges(rest, AllowedKeys);
            _accounts.UpdateAccount(existing, changes);
            return new JsonObject { ["username"] = existing.Username };
        }

        var props = new AccountChanges(rest, AllowedKeys);
        var account = _accounts.AddAccount(username, props);
        if (account is null)
            throw new ApiException(HfsUris.HttpBadRequest);
        return new JsonObject { ["username"] = account.Username };
    }

    public JsonObject DelAccount(JsonElement username)
    {
        if (username.ValueKind == JsonValueKind.Array)
        {
            var names = new List<string>();
            foreach (var item in username.EnumerateArray())
            {
                var name = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                if (name is null)
                    throw new ApiException(HfsUris.HttpBadRequest, "bad username");
                names.Add(name);
            }
            var errors = new JsonObject();
            foreach (var name in names)
            {
                if (!_accounts.DelAccount(name))
                    errors[name] = HfsUris.HttpNotFound;
            }
            return errors.Count == 0
                ? new JsonObject()
                : new JsonObject { ["errors"] = errors };
        }
        if (username.ValueKind != JsonValueKind.String)
            throw new ApiException(HfsUris.HttpBadRequest, "bad username");
        var single = username.GetString()!;
        if (!_accounts.DelAccount(single))
            throw new ApiException(HfsUris.HttpNotFound);
        return new JsonObject();
    }

    public JsonObject InvalidateSessions(string username)
    {
        _accounts.InvalidateAccountSessions(username);
        return new JsonObject();
    }

    private static readonly string[] AllowedKeys =
    [
        "admin", "allow_net", "auto_login_net", "belongs", "days_to_live", "disable_password_change",
        "disabled", "expire", "ignore_limits", "notes", "password", "redirect", "require_password_change", "username",
    ];
}
