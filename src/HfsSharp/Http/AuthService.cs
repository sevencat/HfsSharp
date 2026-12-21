using System.Globalization;
using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

public sealed class AuthOptions
{
    /// <summary>Cookie signing keys (COOKIE_SIGN_KEYS split by ','); null/empty falls back to a random key.</summary>
    public IReadOnlyList<string>? SigningKeys { get; init; }

    /// <summary>Clock override in unix milliseconds (tests).</summary>
    public Func<long>? NowMs { get; init; }

    public TimeSpan SrpCheckCacheTtl { get; init; } = TimeSpan.FromSeconds(60);
}

/// <summary>Payload for the authentication events emitted through the EventBus.</summary>
public sealed class AuthEventArgs
{
    public required HttpContext Ctx { get; init; }
    public HfsRequestState? State { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }
    public string? Via { get; init; }
    public bool Success { get; init; }
    public JsonObject? Inputs { get; init; }
}

/// <summary>
/// Session management and login logic ported from HFS's auth.ts + sessionMiddleware +
/// middlewares.ts prepareState authentication block.
/// </summary>
public sealed class AuthService
{
    private static readonly Regex MozillaUaRegex = new("^Mozilla/", RegexOptions.CultureInvariant);
    private const long DayMs = 86_400_000L;
    private const string AllowSessionIpChange = "allow_session_ip_change";

    private sealed class AuthFlow
    {
        public string? Via;
    }

    private readonly HfsConfigService _config;
    private readonly EventBus _events;
    private readonly AccountService _accounts;
    private readonly CookieSigner _signer;
    private readonly Func<long> _nowMs;
    private readonly ExpiringCache<string, bool?> _srpCache;

    public AuthService(HfsConfigService config, EventBus events, AccountService accounts, AuthOptions? options = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        options ??= new AuthOptions();
        _signer = CookieSigner.FromOptions(options.SigningKeys);
        _nowMs = options.NowMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _srpCache = new ExpiringCache<string, bool?>(options.SrpCheckCacheTtl);
    }

    public CookieSigner Signer => _signer;

    public EventBus Events => _events;

    public long NowMs() => _nowMs();

    /// <summary>Koa ctx.protocol/req.protocol: https when the connection is TLS or proxies trust X-Forwarded-Proto.</summary>
    public static bool IsSecureRequest(HttpContext context, HfsConfig cfg)
    {
        if (context.Request.IsHttps)
            return true;
        if (cfg.Proxies > 0)
        {
            var forwardedProto = context.Request.Headers["X-Forwarded-Proto"].ToString();
            if (!string.IsNullOrEmpty(forwardedProto))
                return string.Equals(forwardedProto.Split(',')[0].Trim(), "https", StringComparison.Ordinal);
        }
        return false;
    }

    /// <summary>Session middleware hook: sets up the holder (lazy cookie load) and auto-commit on response start.</summary>
    public void LoadSession(HttpContext context, HfsRequestState state)
    {
        if (state.SessionHolder is not null)
            return;
        var cfg = _config.Current;
        var secure = IsSecureRequest(context, cfg);
        var keyName = secure ? "hfs_https" : "hfs_http";
        var holder = new SessionHolder(context, keyName, _signer, secure, renew: true, _nowMs);
        state.SessionHolder = holder;
        context.Response.OnStarting(() =>
        {
            CommitSession(state);
            return Task.CompletedTask;
        });
    }

    public void CommitSession(HfsRequestState state) => state.SessionHolder?.Commit();

    private SessionHolder EnsureHolder(HfsRequestState state)
    {
        if (state.SessionHolder is null)
            LoadSession(state.Context, state);
        return state.SessionHolder!;
    }

    public SessionState? GetSession(HfsRequestState state) => EnsureHolder(state).GetSession();

    public SessionState EnsureSession(HfsRequestState state) => EnsureHolder(state).EnsureSession();

    public void SetSessionObject(HfsRequestState state, JsonObject value) => EnsureHolder(state).SetSessionObject(value);

    public void SetSessionNull(HfsRequestState state) => EnsureHolder(state).SetSessionNull();

    /// <summary>enforceSessionIp from HFS middlewares.ts.</summary>
    public void EnforceSessionIp(HfsRequestState state)
    {
        var s = GetSession(state);
        if (s is null)
            return;
        if (string.IsNullOrEmpty(s.GetString("username")) || s.GetTruthy(AllowSessionIpChange))
            return;
        var ip = s.GetString("ip");
        if (string.IsNullOrEmpty(ip))
            s.SetString("ip", state.ClientIp);
        else if (!string.Equals(ip, state.ClientIp, StringComparison.Ordinal))
        {
            s.Remove("username");
            s.SetString("ip", state.ClientIp);
        }
    }

    public string GetCurrentUsername(HfsRequestState state) => state.Account?.Username ?? "";

    public bool FailAllowNet(HfsRequestState state, Account? account)
    {
        var mask = _accounts.GetStringFromAccount(account, a => a.AllowNet);
        if (string.IsNullOrEmpty(mask))
            return false;
        var failed = !NetMatcher.Cached(mask, emptyMaskReturns: true)(state.ClientIp);
        if (failed && _config.Current.Debug)
            Console.Error.WriteLine("Login failed: allow_net");
        return failed;
    }

    /// <summary>
    /// prepareState authentication block: resolves the current account from the session,
    /// URL login credentials, Basic auth or auto_login_net.
    /// Returns false when the request must stop here (plain 401 or redirect).
    /// </summary>
    public async Task<bool> AuthenticateAsync(HttpContext context, HfsRequestState state)
    {
        var cfg = _config.Current;
        EnforceSessionIp(state);

        var holder = EnsureHolder(state);
        var s = holder.GetSession();
        if (s is not null && !string.IsNullOrEmpty(s.GetString("username")))
        {
            var storedUsername = s.GetString("username")!;
            var account = _accounts.GetAccount(storedUsername, normalize: false);
            var stamp = s.GetString("stamp");
            if (account is null || string.IsNullOrEmpty(stamp)
                || !string.Equals(stamp, _accounts.Stamps.GetStamp(storedUsername), StringComparison.Ordinal))
            {
                s.Remove("username");
                s.Remove("stamp");
            }
            holder.SetMaxAge((long)cfg.SessionDuration * 1000L);
        }

        var flow = new AuthFlow();
        var urlAccount = await UrlLoginAsync(state, s, flow).ConfigureAwait(false);
        var implicitLogin = !SessionJson.IsTruthy(s?.GetNode("basicLoggedOut"))
            || (state.Query is { } query
                && query.TryGetPropertyValue("get", out var getNode)
                && string.Equals(SessionJson.GetStrictString(getNode), "login", StringComparison.Ordinal)
                && state.GetOrHead);

        Account? a = null;
        if (state.UrlLoginPage is null)
        {
            if (urlAccount is not null)
                a = urlAccount;
            else if (implicitLogin)
            {
                a = await GetHttpAccountAsync(state, s, cfg, flow).ConfigureAwait(false);
                if (a is null && string.IsNullOrEmpty(s?.GetString("username")))
                    a = AutoLogin(state, cfg, flow);
            }
        }
        var loggedInNotBySession = a;
        a ??= _accounts.GetAccount(s?.GetString("username"), normalize: false);
        state.Account = a;

        if (a is not null)
        {
            if (!_accounts.AccountCanLogin(a) || FailAllowNet(state, a))
            {
                await SetLoggedInAsync(state, null).ConfigureAwait(false);
                SetSessionObject(state, new JsonObject());
            }
            else if (loggedInNotBySession is not null)
            {
                try
                {
                    if (!string.IsNullOrEmpty(a.Username))
                        await SetLoggedInAsync(state, a.Username, flow.Via).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    var failVia = state.Query is not null
                        && state.Query.TryGetPropertyValue("login", out var loginNode)
                        && SessionJson.IsTruthy(loginNode)
                            ? "url"
                            : !string.IsNullOrEmpty(state.GetHeader("authorization"))
                                ? "header"
                                : null;
                    _events.Emit("failedLogin", new AuthEventArgs
                    {
                        Ctx = context,
                        State = state,
                        Username = a.Username,
                        Via = failVia,
                    });
                    await WritePlainAsync(context, HfsUris.HttpUnauthorized, ex.Message).ConfigureAwait(false);
                    return false;
                }
                context.Response.Headers["x-username"] = a.Username;
            }
        }

        if (state.PendingUrlLoginRedirect is { } cleanUrl)
        {
            await HfsErrorPages.RedirectAsync(context, cleanUrl, HfsUris.HttpTemporaryRedirect).ConfigureAwait(false);
            return false;
        }
        return true;
    }

    private async Task<Account?> UrlLoginAsync(HfsRequestState state, SessionState? s, AuthFlow flow)
    {
        flow.Via = "url";
        if (state.Query is null
            || !state.Query.TryGetPropertyValue("login", out var loginNode)
            || !SessionJson.IsTruthy(loginNode))
            return null;
        var login = SessionJson.ToJsString(loginNode);
        var (u, p) = PathUtil.SplitAt(":", login);
        var queryString = state.Context.Request.QueryString.Value ?? "";
        var originalUrl = state.OriginalUrl;
        var end = Math.Max(0, originalUrl.Length - queryString.Length);
        var cleanUrl = originalUrl[..end];
        var token = state.Query.TryGetPropertyValue("login_confirm", out var tokenNode)
            ? SessionJson.ToJsStringOrEmpty(tokenNode)
            : "";
        var pending = s?.GetObject("urlLoginConfirmation");
        var confirmed = token.Length > 0
            && pending is not null
            && string.Equals(SessionJson.GetStrictString(pending["token"]), token, StringComparison.Ordinal)
            && string.Equals(SessionJson.GetStrictString(pending["username"]), u, StringComparison.Ordinal)
            && SessionJson.GetNumber(pending["expires"]) is { } expires && expires > _nowMs();
        if (token.Length > 0 && s is not null)
            s.Remove("urlLoginConfirmation");
        if (!confirmed && NeedsConfirmation(state, s, u))
        {
            state.UrlLoginPage = new UrlLoginPageState(cleanUrl, u);
            return null;
        }
        if (s is not null)
            s.Remove("urlLoginConfirmation");
        Account? account = null;
        if (!string.IsNullOrEmpty(u))
            account = await ClearTextLoginAsync(state, u, p, "url").ConfigureAwait(false);
        if (account is null && confirmed)
            state.UrlLoginPage = new UrlLoginPageState(cleanUrl, null);
        else
            state.PendingUrlLoginRedirect = cleanUrl;
        return account;
    }

    private bool NeedsConfirmation(HfsRequestState state, SessionState? s, string username)
    {
        if (state.GetHeader("sec-fetch-mode") != "navigate"
            && !MozillaUaRegex.IsMatch(state.GetHeader("user-agent") ?? ""))
            return false;
        var current = s?.GetString("username");
        if (!string.IsNullOrEmpty(current))
            return !string.Equals(
                _accounts.GetAccount(username)?.Username,
                _accounts.GetAccount(current)?.Username,
                StringComparison.Ordinal);
        var fetchSite = state.GetHeader("sec-fetch-site");
        if (!string.IsNullOrEmpty(fetchSite))
            return fetchSite is "same-site" or "cross-site";
        var referer = state.GetHeader("referer");
        if (string.IsNullOrEmpty(referer))
            return true;
        return RefererNeedsConfirmation(referer, state.Host);
    }

    private static bool RefererNeedsConfirmation(string referer, string host)
    {
        try
        {
            if (!Uri.TryCreate(referer, UriKind.Absolute, out var uri))
                return true;
            var refererHost = uri.Authority.ToLowerInvariant();
            return !string.Equals(refererHost, host.ToLowerInvariant(), StringComparison.Ordinal);
        }
        catch
        {
            return true;
        }
    }

    private async Task<Account?> GetHttpAccountAsync(HfsRequestState state, SessionState? s, HfsConfig cfg, AuthFlow flow)
    {
        flow.Via = "header";
        string? b64 = null;
        if (cfg.AuthorizationHeader)
        {
            var header = state.GetHeader("authorization");
            if (header is not null)
            {
                var parts = header.Split(' ');
                if (parts.Length > 1)
                    b64 = parts[1];
            }
        }
        if (string.IsNullOrEmpty(b64))
            return null;
        try
        {
            var raw = CookieCodec.DecodeBase64Loose(b64);
            if (!CookieCodec.TryDecodeStrictUtf8(raw, out var decoded))
                decoded = Encoding.Latin1.GetString(raw);
            var (u, p) = PathUtil.SplitAt(":", decoded);
            if (string.IsNullOrEmpty(u)
                || string.Equals(u, s?.GetString("username"), StringComparison.Ordinal))
                return null;
            return await ClearTextLoginAsync(state, u, p, "header").ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private Account? AutoLogin(HfsRequestState state, HfsConfig cfg, AuthFlow flow)
    {
        var host = state.Host.ToLowerInvariant();
        var hostname = PathUtil.NormalizeHost(host);
        var baseUrlHost = BaseUrlHost(cfg.BaseUrl);
        if (!string.Equals(hostname, "localhost", StringComparison.Ordinal)
            && !StrictIsIp(hostname)
            && !string.Equals(host, baseUrlHost, StringComparison.Ordinal)
            && RootsMapping.FromConfig(cfg).Lookup(host) is null)
            return null;
        flow.Via = "net";
        foreach (var account in _accounts.GetAccounts())
        {
            if (!_accounts.AccountCanLogin(account))
                continue;
            var mask = account.AutoLoginNet;
            if (string.IsNullOrEmpty(mask))
                continue;
            if (NetMatcher.Cached(mask, emptyMaskReturns: true)(state.ClientIp))
                return account;
        }
        return null;
    }

    private static string? BaseUrlHost(string? baseUrl)
    {
        if (string.IsNullOrEmpty(baseUrl))
            return "";
        try
        {
            if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
                return uri.Authority.ToLowerInvariant();
        }
        catch
        {
        }
        return null;
    }

    /// <summary>A stricter net.isIP replacement: dotted-quad IPv4 without leading zeros or IPv6.</summary>
    public static bool StrictIsIp(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return false;
        if (input.Contains('[') || input.Contains(']') || input.Contains('%') || input.Contains('/'))
            return false;
        if (input.Contains(':'))
        {
            return IPAddress.TryParse(input, out var v6) && v6.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
        }
        var parts = input.Split('.');
        if (parts.Length != 4)
            return false;
        foreach (var part in parts)
        {
            if (part.Length == 0 || part.Length > 3)
                return false;
            if (part.Length > 1 && part[0] == '0')
                return false;
            var value = 0;
            foreach (var c in part)
            {
                if (c is < '0' or > '9')
                    return false;
                value = value * 10 + (c - '0');
            }
            if (value > 255)
                return false;
        }
        return IPAddress.TryParse(input, out var v4)
            && v4.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            && string.Equals(v4.ToString(), input, StringComparison.Ordinal);
    }

    /// <summary>
    /// clearTextLogin from HFS auth.ts: emits events and resolves the account either via
    /// a plugin returning true or via SRP verification of the password.
    /// </summary>
    public async Task<Account?> ClearTextLoginAsync(HfsRequestState state, string? u, string? p, string? via)
    {
        if (string.IsNullOrEmpty(p))
            return null;
        Account? account = null;
        try
        {
            var attempting = await _events.EmitAsync("attemptingLogin", new AuthEventArgs
            {
                Ctx = state.Context,
                State = state,
                Username = u,
                Via = via,
            }).ConfigureAwait(false);
            if (attempting.IsDefaultPrevented)
                return null;
            var plugins = await _events.EmitAsync("clearTextLogin", new AuthEventArgs
            {
                Ctx = state.Context,
                State = state,
                Username = u,
                Password = p,
                Via = via,
            }).ConfigureAwait(false);
            account = plugins.Output.Any(x => x is true)
                ? _accounts.GetAccount(u)
                : await SrpCheckAsync(u, p).ConfigureAwait(false);
            if (account is null && !string.IsNullOrEmpty(u))
            {
                _events.Emit("failedLogin", new AuthEventArgs
                {
                    Ctx = state.Context,
                    State = state,
                    Username = u,
                    Via = via,
                });
            }
            return account;
        }
        finally
        {
            _events.Emit("loginAttemptFinished", new AuthEventArgs
            {
                Ctx = state.Context,
                State = state,
                Username = u,
                Via = via,
                Success = account is not null,
            });
        }
    }

    /// <summary>
    /// Verifies username/password through a local SRP-6a handshake, caching positive and
    /// negative outcomes for 60 seconds keyed by a SHA-256 of username+password+verifier.
    /// </summary>
    public async Task<Account?> SrpCheckAsync(string? username, string? password)
    {
        var account = _accounts.GetAccount(username);
        if (account is null || string.IsNullOrEmpty(account.Srp) || string.IsNullOrEmpty(password))
            return null;
        var verifier = account.Srp;
        var sessionStamp = _accounts.Stamps.GetStamp(account.Username);
        var keyMaterial = (username ?? "") + password + verifier;
        var cacheKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(keyMaterial)));
        var good = await _srpCache.TryGetAsync(cacheKey, async _ =>
        {
            var (server, salt, publicKey) = SrpServerStep1(account);
            var client = SrpClientSession.Step1(username, password);
            var clientStep2 = client.Step2(
                BigInteger.Parse(salt, CultureInfo.InvariantCulture),
                BigInteger.Parse(publicKey, CultureInfo.InvariantCulture));
            try
            {
                server.Step2(clientStep2.A, clientStep2.M1);
                return true;
            }
            catch
            {
                return false;
            }
        }).ConfigureAwait(false);
        if (good == true
            && ReferenceEquals(_accounts.GetAccount(username), account)
            && string.Equals(account.Srp, verifier, StringComparison.Ordinal)
            && string.Equals(_accounts.Stamps.GetStamp(account.Username), sessionStamp, StringComparison.Ordinal))
            return account;
        return null;
    }

    /// <summary>srpServerStep1 from HFS auth.ts: creates a tssrp6a-compatible server session.</summary>
    public (SrpServerSession SrpServer, string Salt, string PublicKey) SrpServerStep1(Account account)
    {
        if (string.IsNullOrEmpty(account.Srp))
            throw new ApiException(HfsUris.HttpNotAcceptable);
        var parts = account.Srp.Split('|');
        if (parts.Length < 2 || parts[0].Length == 0 || parts[1].Length == 0)
            throw new ApiException(HfsUris.HttpNotAcceptable);
        if (!BigInteger.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var salt)
            || !BigInteger.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var verifier))
            throw new ApiException(HfsUris.HttpNotAcceptable);
        var session = SrpServerSession.Step1(account.Username, salt, verifier);
        return (session, parts[0], session.B.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// setLoggedIn from HFS auth.ts. A null username logs out (HFS's false);
    /// otherwise marks the session as logged in as the given account.
    /// </summary>
    public async Task SetLoggedInAsync(HfsRequestState state, string? username, string? via = null)
    {
        var s = GetSession(state);
        if (s is null)
            throw new ApiException(HfsUris.HttpServerError, "session");
        if (username is null)
        {
            if (!string.IsNullOrEmpty(s.GetString("username")))
                _events.Emit("logout", state.Context);
            state.Account = null;
            SetSessionNull(state);
            return;
        }
        s.Remove("loggingIn");
        var a = _accounts.GetAccount(username);
        state.Account = a;
        if (a is null)
            return;
        var sessionStamp = _accounts.Stamps.GetStamp(a.Username);
        var result = await _events.EmitAsync("finalizingLogin", new AuthEventArgs
        {
            Ctx = state.Context,
            State = state,
            Username = a.Username,
            Via = via,
            Inputs = MergeInputs(state),
        }).ConfigureAwait(false);
        var error = result.Output.OfType<string>().FirstOrDefault(x => x.Length > 0);
        if (error is null)
        {
            var invalid = result.IsDefaultPrevented
                || string.IsNullOrEmpty(sessionStamp)
                || !ReferenceEquals(_accounts.GetAccount(username), a)
                || !string.Equals(_accounts.Stamps.GetStamp(a.Username), sessionStamp, StringComparison.Ordinal);
            if (invalid)
                error = "Login denied";
        }
        if (error is not null)
        {
            state.Account = _accounts.GetAccount(s.GetString("username"), normalize: false);
            throw new ApiException(HfsUris.HttpUnauthorized, error);
        }
        var normalized = AccountService.NormalizeUsername(username);
        s.Remove("basicLoggedOut");
        s.SetString("username", normalized);
        s.SetString("ip", state.ClientIp);
        s.SetString("stamp", sessionStamp);
        var allowIpChange = (state.Query?.ContainsKey(AllowSessionIpChange) ?? false)
            || (state.Params is not null
                && state.Params.TryGetPropertyValue(AllowSessionIpChange, out var allowNode)
                && SessionJson.IsTruthy(allowNode));
        s.SetBool(AllowSessionIpChange, allowIpChange);
        if (a.Expire is null && a.DaysToLive is { } days && days != 0)
        {
            _accounts.UpdateAccount(a, new AccountChanges().SetExpire(
                DateTimeOffset.FromUnixTimeMilliseconds(_nowMs() + days * DayMs)));
        }
        await _events.EmitAsync("login", state.Context).ConfigureAwait(false);
    }

    private static JsonObject MergeInputs(HfsRequestState state)
    {
        var inputs = new JsonObject();
        if (state.Params is not null)
        {
            foreach (var (key, node) in state.Params)
                inputs[key] = node?.DeepClone();
        }
        if (state.Query is not null)
        {
            foreach (var (key, node) in state.Query)
                inputs[key] = node?.DeepClone();
        }
        return inputs;
    }

    /// <summary>Renders the URL-login confirm/error page and stores the confirmation token.</summary>
    public Task RenderUrlLoginPageAsync(HttpContext context, HfsRequestState state, UrlLoginPageState page)
    {
        var title = page.Username is null ? "Invalid credentials" : "Confirm";
        string content;
        if (page.Username is null)
        {
            content = $"<script>history.replaceState(null,'',location.pathname)</script>\n"
                + $"                    <p><a href=\"{EscapeHtml(page.CleanUrl)}\">{EscapeHtml("Continue")}</a></p>";
        }
        else
        {
            var s = GetSession(state);
            if (s is null)
            {
                SetSessionObject(state, new JsonObject());
                s = GetSession(state)!;
            }
            var token = Guid.NewGuid().ToString();
            s.SetObject("urlLoginConfirmation", new JsonObject
            {
                ["token"] = token,
                ["username"] = page.Username,
                ["expires"] = _nowMs() + 5 * 60_000L,
            });
            var message = $"This link is trying to log you in as \"{page.Username}\"";
            var clean = EscapeHtml(page.CleanUrl);
            content = $"<p>{EscapeHtml(message)}</p>\n"
                + $"                <p><strong><a class=\"confirm\" href=\"{clean}\">{EscapeHtml("Continue")}</a></strong>\n"
                + $"                <a href=\"{clean}\">{EscapeHtml("Cancel")}</a></p>\n"
                + "                <script>\n"
                + "                    const loginUrl=new URL(location.href);\n"
                + "                    history.replaceState(null,'',loginUrl.pathname);\n"
                + $"                    document.querySelector('.confirm').onclick=ev=>{{ev.preventDefault();loginUrl.searchParams.set('login_confirm','{token}');location.replace(loginUrl)}}\n"
                + "                </script>";
        }
        var html = "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">\n"
            + $"        <title>{EscapeHtml(title)}</title><style>\n"
            + "        body{margin-top:30vh;text-align:center;font-family:sans-serif}a{margin:1em}\n"
            + $"        </style></head><body><h1>{EscapeHtml(title)}</h1>{content}</body></html>";
        context.Response.StatusCode = HfsUris.HttpOk;
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["Content-Security-Policy"] = "frame-ancestors 'none'";
        context.Response.Headers["X-Frame-Options"] = "DENY";
        var bytes = Encoding.UTF8.GetBytes(html);
        context.Response.ContentLength = bytes.Length;
        return context.Response.Body.WriteAsync(bytes, context.RequestAborted).AsTask();
    }

    /// <summary>escapeHTML from HFS cross.ts: escapes characters up to U+00FF outside alphanumerics.</summary>
    public static string EscapeHtml(string text)
    {
        StringBuilder? sb = null;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var escape = c <= '\u002F'
                || (c >= '\u003A' && c <= '\u0040')
                || (c >= '\u005B' && c <= '\u0060')
                || (c >= '\u007B' && c <= '\u00FF');
            if (escape)
            {
                if (sb is null)
                {
                    sb = new StringBuilder(text.Length + 16);
                    if (i > 0)
                        sb.Append(text, 0, i);
                }
                sb.Append("&#").Append(((int)c).ToString("D4", CultureInfo.InvariantCulture)).Append(';');
            }
            else if (sb is not null)
            {
                sb.Append(c);
            }
        }
        return sb is null ? text : sb.ToString();
    }

    private static async Task WritePlainAsync(HttpContext context, int status, string? message)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/plain; charset=utf-8";
        var bytes = Encoding.UTF8.GetBytes(message ?? "");
        context.Response.ContentLength = bytes.Length;
        if (bytes.Length > 0)
            await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }
}
