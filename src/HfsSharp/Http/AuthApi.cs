using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>
/// Authentication API handlers ported from HFS's api.auth.ts:
/// login, loginSrp1, loginSrp2, logout, refresh_session, change_srp.
/// </summary>
public sealed class AuthApi
{
    private sealed record OngoingLogin(SrpServerSession Session, long ExpiresAt);

    private sealed class AuthProofException : Exception
    {
        public AuthProofException() : base("")
        {
        }
    }

    private readonly AuthService _auth;
    private readonly HfsConfigService _config;
    private readonly AccountService _accounts;
    private readonly EventBus _events;
    private readonly ConcurrentDictionary<string, OngoingLogin> _ongoingLogins = new(StringComparer.Ordinal);
    private readonly byte[] _fakeSrpSecret = RandomNumberGenerator.GetBytes(32);

    public AuthApi(AuthService auth, HfsConfigService config, AccountService accounts)
    {
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _events = auth.Events;
    }

    public void Register(ApiDispatcher api)
    {
        api.RegisterJson("login", (_, state, parameters) => LoginAsync(state, parameters));
        api.RegisterJson("loginSrp1", (_, state, parameters) => LoginSrp1Async(state, parameters));
        api.RegisterJson("loginSrp2", (_, state, parameters) => LoginSrp2Async(state, parameters));
        api.RegisterJson("logout", (_, state, parameters) => LogoutAsync(state, parameters));
        api.RegisterJson("refresh_session", (_, state, _) => RefreshSessionHandler(state));
        api.RegisterJson("change_srp", (_, state, parameters) => ChangeSrpAsync(state, parameters));
    }

    private async Task<JsonNode?> RefreshSessionHandler(HfsRequestState state) =>
        await RefreshSessionAsync(state).ConfigureAwait(false);

    /// <summary>refresh_session: session and account details for the frontend.</summary>
    public Task<JsonObject> RefreshSessionAsync(HfsRequestState state)
    {
        if (_auth.GetSession(state) is null)
            throw new ApiException(HfsUris.HttpServerError);
        GetSessionId(state);
        var cfg = _config.Current;
        var username = _auth.GetCurrentUsername(state);
        var isAdmin = AdminAccessPolicy.CtxAdminAccess(state, cfg, _accounts, state.Account);
        var result = new JsonObject
        {
            ["username"] = username,
            ["expandedUsername"] = BuildExpandedUsername(username),
        };
        if (isAdmin)
        {
            result["isAdmin"] = true;
            result["adminUrl"] = state.RevProxyPath + HfsUris.AdminUri;
        }
        if (state.Account is not null)
            result["canChangePassword"] = _accounts.AccountCanChangePassword(state.Account);
        if (state.Account?.RequirePasswordChange == true)
            result["requireChangePassword"] = true;
        if (!string.IsNullOrEmpty(username) && cfg.KeepSessionAlive)
        {
            var now = DateTimeOffset.FromUnixTimeMilliseconds(_auth.NowMs());
            result["exp"] = Account.FormatDate(now.AddMilliseconds((long)cfg.SessionDuration * 1000L));
        }
        if (state.Account?.Expire is { } accountExpire)
            result["accountExp"] = Account.FormatDate(accountExpire);
        return Task.FromResult(result);
    }

    private JsonArray BuildExpandedUsername(string username)
    {
        var array = new JsonArray();
        foreach (var name in _accounts.ExpandUsername(username))
            array.Add((JsonNode?)JsonValue.Create(name));
        return array;
    }

    private string GetSessionId(HfsRequestState state)
    {
        var session = _auth.GetSession(state);
        if (session is null)
            throw new ApiException(HfsUris.HttpServerError);
        var existing = session.GetString("sessionId");
        if (string.IsNullOrEmpty(existing))
        {
            existing = Guid.NewGuid().ToString();
            session.SetString("sessionId", existing);
        }
        return existing;
    }

    /// <summary>login: username + password (clear text).</summary>
    public async Task<JsonNode?> LoginAsync(HfsRequestState state, JsonObject parameters)
    {
        parameters.TryGetPropertyValue("username", out var usernameNode);
        if (!SessionJson.IsTruthy(usernameNode))
            throw new ApiException(HfsUris.HttpBadRequest);
        if (_auth.GetSession(state) is null)
            throw new ApiException(HfsUris.HttpServerError);
        var username = SessionJson.AssertString(parameters, "username");
        var known = _accounts.GetAccount(username);
        if (known is not null && (!_accounts.AccountCanLogin(known) || _auth.FailAllowNet(state, known)))
        {
            try
            {
                var attempting = await _events.EmitAsync("attemptingLogin", new AuthEventArgs
                {
                    Ctx = state.Context,
                    State = state,
                    Username = username,
                    Via = "api",
                }).ConfigureAwait(false);
                if (!attempting.IsDefaultPrevented)
                {
                    _events.Emit("failedLogin", new AuthEventArgs
                    {
                        Ctx = state.Context,
                        State = state,
                        Username = username,
                        Via = "api",
                    });
                }
            }
            finally
            {
                _events.Emit("loginAttemptFinished", new AuthEventArgs
                {
                    Ctx = state.Context,
                    State = state,
                    Username = username,
                    Via = "api",
                    Success = false,
                });
            }
            throw new ApiException(HfsUris.HttpUnauthorized, _accounts.AccountIsDisabled(known) ? "Account disabled" : null);
        }

        Account? account;
        try
        {
            var password = parameters.TryGetPropertyValue("password", out var passwordNode)
                ? SessionJson.GetStrictString(passwordNode) ?? ""
                : "";
            account = await _auth.ClearTextLoginAsync(state, username, password, "api").ConfigureAwait(false);
            if (account is not null)
            {
                await _auth.SetLoggedInAsync(state, account.Username, state.Params is not null ? "body" : "url")
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _events.Emit("failedLogin", new AuthEventArgs
            {
                Ctx = state.Context,
                State = state,
                Username = username,
                Via = "api",
            });
            throw new ApiException(HfsUris.HttpUnauthorized, ex.Message);
        }
        if (account is null)
            throw new ApiException(HfsUris.HttpUnauthorized);

        var response = new JsonObject();
        if (!string.IsNullOrEmpty(state.Account?.Redirect))
            response["redirect"] = state.Account!.Redirect;
        var refresh = await RefreshSessionAsync(state).ConfigureAwait(false);
        foreach (var (key, node) in refresh)
            response[key] = node?.DeepClone();
        return response;
    }

    /// <summary>loginSrp1: starts an SRP handshake, returning salt and public key B.</summary>
    public async Task<JsonNode?> LoginSrp1Async(HfsRequestState state, JsonObject parameters)
    {
        var username = SessionJson.AssertString(parameters, "username");
        if (string.IsNullOrEmpty(username))
            throw new ApiException(HfsUris.HttpBadRequest);
        var account = _accounts.GetAccount(username);
        if (_auth.GetSession(state) is null)
            throw new ApiException(HfsUris.HttpServerError);
        if (account?.Plugin is { } plugin
            && plugin.TryGetPropertyValue("auth", out var pluginAuth)
            && SessionJson.IsTruthy(pluginAuth))
            throw new ApiException(HfsUris.HttpMethodNotAllowed);

        var attempting = await _events.EmitAsync("attemptingLogin", new AuthEventArgs
        {
            Ctx = state.Context,
            State = state,
            Username = username,
            Via = "srp",
        }).ConfigureAwait(false);
        if (attempting.IsDefaultPrevented)
            return ApiDispatcher.UndefinedResult;

        if (account is not null && !_accounts.AccountCanLogin(account))
        {
            state.SetLogExtra(new JsonObject { ["u"] = username });
            state.DontLog = false;
            _events.Emit("failedLogin", new AuthEventArgs
            {
                Ctx = state.Context,
                State = state,
                Username = username,
            });
            throw new ApiException(HfsUris.HttpUnauthorized, _accounts.AccountIsDisabled(account) ? "Account disabled" : null);
        }
        if (account is not null && _auth.FailAllowNet(state, account))
        {
            _events.Emit("failedLogin", new AuthEventArgs
            {
                Ctx = state.Context,
                State = state,
                Username = username,
            });
            throw new ApiException(HfsUris.HttpUnauthorized);
        }

        try
        {
            var stamp = account is not null ? _accounts.Stamps.GetStamp(account.Username) : null;
            var (srpServer, salt, publicKey) = _auth.SrpServerStep1(account ?? FakeSrpAccount(username));
            CleanupOngoingLogins(_auth.NowMs());
            var sid = Guid.NewGuid().ToString();
            _ongoingLogins[sid] = new OngoingLogin(srpServer, _auth.NowMs() + 60_000L);
            var session = _auth.GetSession(state)!;
            var loggingIn = new JsonObject
            {
                ["username"] = username,
                ["sid"] = sid,
            };
            if (stamp is not null)
                loggingIn["stamp"] = stamp;
            session.SetObject("loggingIn", loggingIn);
            return new JsonObject
            {
                ["salt"] = salt,
                ["pubKey"] = publicKey,
            };
        }
        catch
        {
            throw new ApiException(HfsUris.HttpNotAcceptable);
        }
    }

    /// <summary>loginSrp2: verifies the SRP proof and logs in.</summary>
    public async Task<JsonNode?> LoginSrp2Async(HfsRequestState state, JsonObject parameters)
    {
        var session = _auth.GetSession(state);
        if (session is null)
            throw new ApiException(HfsUris.HttpServerError);
        var loggingIn = session.GetObject("loggingIn");
        if (loggingIn is null)
            throw new ApiException(HfsUris.HttpConflict);
        var username = loggingIn.TryGetPropertyValue("username", out var usernameNode)
            ? SessionJson.GetStrictString(usernameNode) ?? ""
            : "";
        var sid = loggingIn.TryGetPropertyValue("sid", out var sidNode)
            ? SessionJson.GetStrictString(sidNode) ?? ""
            : "";
        var stamp = loggingIn.TryGetPropertyValue("stamp", out var stampNode)
            ? SessionJson.GetStrictString(stampNode)
            : null;
        session.Remove("loggingIn");
        if (sid.Length == 0 || !_ongoingLogins.TryRemove(sid, out var ongoing) || ongoing.ExpiresAt <= _auth.NowMs())
            throw new ApiException(HfsUris.HttpNotFound);

        var success = false;
        try
        {
            var attempting = await _events.EmitAsync("attemptingLogin", new AuthEventArgs
            {
                Ctx = state.Context,
                State = state,
                Username = username,
                Via = "srp2",
            }).ConfigureAwait(false);
            if (attempting.IsDefaultPrevented)
                return null;

            var publicKeyNode = parameters.TryGetPropertyValue("pubKey", out var pkNode) ? pkNode : null;
            var proofNode = parameters.TryGetPropertyValue("proof", out var proofValue) ? proofValue : null;
            if (!SessionJson.TryParseBigInt(publicKeyNode, out var aPublic)
                || !SessionJson.TryParseBigInt(proofNode, out var m1))
                throw new AuthProofException();
            BigInteger m2;
            try
            {
                m2 = ongoing.Session.Step2(aPublic, m1);
            }
            catch
            {
                throw new AuthProofException();
            }
            var account = _accounts.GetAccount(username);
            if (account is null
                || string.IsNullOrEmpty(stamp)
                || !string.Equals(stamp, _accounts.Stamps.GetStamp(account.Username), StringComparison.Ordinal))
                throw new AuthProofException();

            await _auth.SetLoggedInAsync(state, username, "srp").ConfigureAwait(false);
            success = true;
            var response = new JsonObject
            {
                ["proof"] = m2.ToString(CultureInfo.InvariantCulture),
            };
            if (!string.IsNullOrEmpty(state.Account?.Redirect))
                response["redirect"] = state.Account!.Redirect;
            var refresh = await RefreshSessionAsync(state).ConfigureAwait(false);
            foreach (var (key, node) in refresh)
                response[key] = node?.DeepClone();
            return response;
        }
        catch (Exception ex)
        {
            state.SetLogExtra(new JsonObject { ["u"] = username });
            state.DontLog = false;
            _events.Emit("failedLogin", new AuthEventArgs
            {
                Ctx = state.Context,
                State = state,
                Username = username,
            });
            throw new ApiException(HfsUris.HttpUnauthorized, ex.Message);
        }
        finally
        {
            _events.Emit("loginAttemptFinished", new AuthEventArgs
            {
                Ctx = state.Context,
                State = state,
                Username = username,
                Via = "srp",
                Success = success,
            });
        }
    }

    public async Task<JsonNode?> LogoutAsync(HfsRequestState state, JsonObject parameters)
    {
        if (_auth.GetSession(state) is null)
            throw new ApiException(HfsUris.HttpServerError);
        await _auth.SetLoggedInAsync(state, null).ConfigureAwait(false);
        throw new ApiException(HfsUris.HttpUnauthorized);
    }

    /// <summary>change_srp: stores a new salt/verifier pair and refreshes the current session stamp.</summary>
    public Task<JsonNode?> ChangeSrpAsync(HfsRequestState state, JsonObject parameters) =>
        Task.FromResult<JsonNode?>(ChangeSrp(state, parameters));

    private JsonObject ChangeSrp(HfsRequestState state, JsonObject parameters)
    {
        var username = parameters.TryGetPropertyValue("username", out var usernameNode)
            ? SessionJson.GetStrictString(usernameNode)
            : null;
        var account = !string.IsNullOrEmpty(username) ? _accounts.GetAccount(username) : null;
        var cfg = _config.Current;
        var can = account is not null
            && (AdminAccessPolicy.CtxAdminAccess(state, cfg, _accounts, state.Account)
                || (string.Equals(username, _auth.GetCurrentUsername(state), StringComparison.Ordinal)
                    && _accounts.AccountCanChangePassword(account)));
        if (!can)
            throw new ApiException(HfsUris.HttpUnauthorized);
        var salt = parameters.TryGetPropertyValue("salt", out var saltNode)
            ? SessionJson.GetStrictString(saltNode)
            : null;
        var verifier = parameters.TryGetPropertyValue("verifier", out var verifierNode)
            ? SessionJson.GetStrictString(verifierNode)
            : null;
        if (string.IsNullOrEmpty(salt) || string.IsNullOrEmpty(verifier))
            throw new ApiException(HfsUris.HttpBadRequest, "missing parameters");
        var changes = new AccountChanges()
            .SetSrp(salt + "|" + verifier)
            .SetBool("require_password_change", false);
        _accounts.UpdateAccount(account!, changes);
        account!.RequirePasswordChange = false;
        var session = _auth.GetSession(state);
        if (session is not null
            && string.Equals(session.GetString("username"), account.Username, StringComparison.Ordinal))
            session.SetString("stamp", _accounts.Stamps.GetStamp(account.Username));
        return new JsonObject();
    }

    private Account FakeSrpAccount(string username)
    {
        var normalized = AccountService.NormalizeUsername(username);
        string Derive(string field)
        {
            var message = Encoding.UTF8.GetBytes(field + normalized);
            var mac = HMACSHA256.HashData(_fakeSrpSecret, message);
            return Convert.ToHexStringLower(mac);
        }
        var saltHex = Derive("salt0") + Derive("salt1") + Derive("salt2") + Derive("salt3");
        var verifierHex = Derive("verifier");
        var salt = new BigInteger(Convert.FromHexString(saltHex), isUnsigned: true, isBigEndian: true);
        var verifier = new BigInteger(Convert.FromHexString(verifierHex), isUnsigned: true, isBigEndian: true);
        return new Account
        {
            Username = normalized,
            Srp = Srp.FormatSrpInfo(salt, verifier),
        };
    }

    private void CleanupOngoingLogins(long now)
    {
        foreach (var (sid, entry) in _ongoingLogins)
        {
            if (entry.ExpiresAt <= now)
                _ongoingLogins.TryRemove(sid, out _);
        }
    }
}
