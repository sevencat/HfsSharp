using System.Text.Json.Nodes;
using HfsSharp.Accounts;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>
/// Admin APIs for account listing, editing, deletion and session invalidation.
/// Mirrors HFS src/api.accounts.ts while delegating mutations to AccountService.
/// </summary>
public sealed class AdminAccountApi
{
    private static readonly string[] AllowedKeys =
    [
        "admin", "allow_net", "auto_login_net", "belongs", "days_to_live", "disable_password_change",
        "disabled", "expire", "ignore_limits", "notes", "password", "redirect", "require_password_change",
        "username",
    ];

    private readonly AccountService _accounts;

    /// <summary>Hook returning the current session, used to preserve the caller's own account change.</summary>
    public Func<HfsRequestState, SessionState?>? Session { get; set; }

    public AdminAccountApi(AccountService accounts) =>
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));

    public void Register(ApiDispatcher api)
    {
        ArgumentNullException.ThrowIfNull(api);
        api.RegisterAdminJson("get_usernames", GetUsernamesAsync);
        api.RegisterAdminJson("get_account", GetAccountAsync);
        api.RegisterAdminJson("get_accounts", GetAccountsAsync);
        api.RegisterAdminJson("get_admins", GetAdminsAsync);
        api.RegisterAdminJson("set_account", SetAccountAsync);
        api.RegisterAdminJson("add_account", AddAccountAsync);
        api.RegisterAdminJson("del_account", DelAccountAsync);
        api.RegisterAdminJson("invalidate_sessions", InvalidateSessionsAsync);
    }

    private Task<JsonNode?> GetUsernamesAsync(HttpContext context, HfsRequestState state, JsonObject parameters) =>
        Task.FromResult<JsonNode?>(new JsonObject { ["list"] = ToArray(_accounts.GetUsernames()) });

    private Task<JsonNode?> GetAccountAsync(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        ApiParams.AssertTypes(parameters, "string_undefined", "username");
        var username = ApiParams.String(parameters, "username", "");
        if (string.IsNullOrEmpty(username))
            username = state.Username ?? "";
        var account = _accounts.GetAccount(username);
        if (account is null)
            throw new ApiException(HfsUris.HttpNotFound);
        return Task.FromResult<JsonNode?>(_accounts.SerializeAccountForApi(account));
    }

    private Task<JsonNode?> GetAccountsAsync(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        var list = new JsonArray();
        foreach (var account in _accounts.GetAccounts())
            list.Add((JsonNode)_accounts.SerializeAccountForApi(account));
        return Task.FromResult<JsonNode?>(new JsonObject { ["list"] = list });
    }

    private Task<JsonNode?> GetAdminsAsync(HttpContext context, HfsRequestState state, JsonObject parameters) =>
        Task.FromResult<JsonNode?>(new JsonObject { ["list"] = ToArray(_accounts.GetAdmins()) });

    private Task<JsonNode?> SetAccountAsync(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        ApiParams.AssertTypes(parameters, "string", "username");
        ApiParams.AssertTypes(parameters, "object", "changes");
        var username = ApiParams.RequireString(parameters, "username");
        var changes = parameters["changes"] as JsonObject
            ?? throw new ApiException(HfsUris.HttpBadRequest, "bad changes");
        Account account;
        try
        {
            account = _accounts.SetAccountFromApi(username, changes)
                ?? throw new ApiException(HfsUris.HttpBadRequest);
        }
        catch (AccountException ex)
        {
            throw new ApiException(HfsUris.HttpConflict, ex.Message);
        }
        PreserveSession(state, username, account);
        return Task.FromResult<JsonNode?>(new JsonObject { ["username"] = account.Username });
    }

    private Task<JsonNode?> AddAccountAsync(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        ApiParams.AssertTypes(parameters, "string", "username");
        ApiParams.AssertTypes(parameters, "boolean_undefined", "overwrite");
        var username = ApiParams.RequireString(parameters, "username");
        var overwrite = ApiParams.Bool(parameters, "overwrite");
        var changes = new JsonObject();
        foreach (var (key, value) in parameters)
        {
            if (key is "username" or "overwrite")
                continue;
            changes[key] = value?.DeepClone();
        }

        try
        {
            var existing = _accounts.GetAccount(username);
            if (existing is not null)
            {
                if (!overwrite)
                    throw new ApiException(HfsUris.HttpConflict);
                var updated = _accounts.SetAccountFromApi(username, changes)
                    ?? throw new ApiException(HfsUris.HttpBadRequest);
                PreserveSession(state, username, updated);
                return Task.FromResult<JsonNode?>(new JsonObject { ["username"] = updated.Username });
            }

            var added = _accounts.AddAccount(username, new AccountChanges(changes, AllowedKeys))
                ?? throw new ApiException(HfsUris.HttpBadRequest);
            PreserveSession(state, username, added);
            return Task.FromResult<JsonNode?>(new JsonObject { ["username"] = added.Username });
        }
        catch (AccountException ex)
        {
            throw new ApiException(HfsUris.HttpConflict, ex.Message);
        }
    }

    private Task<JsonNode?> DelAccountAsync(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        var usernames = ReadUsernames(parameters);
        var errors = new JsonObject();
        foreach (var username in usernames)
            if (!_accounts.DelAccount(username))
                errors[username] = HfsUris.HttpNotFound;
        return Task.FromResult<JsonNode?>(errors.Count == 0
            ? new JsonObject()
            : new JsonObject { ["errors"] = errors });
    }

    private Task<JsonNode?> InvalidateSessionsAsync(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        ApiParams.AssertTypes(parameters, "string", "username");
        _accounts.InvalidateAccountSessions(ApiParams.RequireString(parameters, "username"));
        return Task.FromResult<JsonNode?>(new JsonObject());
    }

    private static List<string> ReadUsernames(JsonObject parameters)
    {
        if (!parameters.TryGetPropertyValue("username", out var node) || node is null)
            throw new ApiException(HfsUris.HttpBadRequest, "bad username");
        if (node is JsonValue value && value.TryGetValue<string>(out var single))
            return [single];
        if (node is JsonArray array)
        {
            var result = new List<string>(array.Count);
            foreach (var item in array)
            {
                if (item is not JsonValue itemValue || !itemValue.TryGetValue<string>(out var name))
                    throw new ApiException(HfsUris.HttpBadRequest, "bad username");
                result.Add(name);
            }
            return result;
        }
        throw new ApiException(HfsUris.HttpBadRequest, "bad username");
    }

    private void PreserveSession(HfsRequestState state, string requestedUsername, Account account)
    {
        var session = Session?.Invoke(state);
        if (session is null)
            return;
        var current = session.GetString("username");
        if (!string.Equals(current, AccountService.NormalizeUsername(requestedUsername), StringComparison.Ordinal))
            return;
        session.SetString("username", account.Username);
        session.SetString("stamp", _accounts.Stamps.GetStamp(account.Username) ?? "");
    }

    private static JsonArray ToArray(IEnumerable<string> values)
    {
        var result = new JsonArray();
        foreach (var value in values)
            result.Add((JsonNode?)JsonValue.Create(value));
        return result;
    }
}
