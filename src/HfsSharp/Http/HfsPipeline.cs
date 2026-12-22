using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Logging;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>Optional integrations filled in by later phases (accounts, plugins, WebDAV, VFS...).</summary>
public sealed class PipelineHooks
{
    /// <summary>Reads/updates the session. Return true when the request has been fully handled.</summary>
    public Func<HttpContext, HfsRequestState, bool>? Session { get; set; }
    /// <summary>prepareState authentication block (HFS auth.ts). Return false when handled (401/302).</summary>
    public Func<HttpContext, HfsRequestState, Task<bool>>? PrepareAuth { get; set; }
    /// <summary>enforceSessionIp hook called at the start of someSecurity.</summary>
    public Action<HttpContext, HfsRequestState>? EnforceSessionIp { get; set; }
    /// <summary>Renders the URL-login confirm/error page (someSecurity short-circuit).</summary>
    public Func<HttpContext, HfsRequestState, UrlLoginPageState, Task>? UrlLoginPage { get; set; }
    /// <summary>Commits the session (koa-session autoCommit) at the end of the request.</summary>
    public Action<HttpContext, HfsRequestState>? SessionCommit { get; set; }
    /// <summary>Self-check middleware. Return true when the request has been fully handled.</summary>
    public Func<HttpContext, HfsRequestState, bool>? SelfCheck { get; set; }
    /// <summary>ACME middleware (e.g. serves /.well-known/acme-challenge/). Return true when handled.</summary>
    public Func<HttpContext, HfsRequestState, bool>? Acme { get; set; }
    /// <summary>Returns true when the connection should be terminated (blockFilter).</summary>
    public Func<HttpContext, HfsRequestState, bool>? BlockFilter { get; set; }
    /// <summary>Resolves the geo country for the request (geoFilter); returns null when unknown/disabled.</summary>
    public Func<HttpContext, HfsRequestState, Task<string?>>? GeoFilter { get; set; }
    public Action<HttpContext, HfsRequestState>? TrackIps { get; set; }
    /// <summary>Flushes deferred IP counters once the final response status is known.</summary>
    public Action<HttpContext, HfsRequestState>? TrackIpsComplete { get; set; }
    /// <summary>Registers an active connection after the client IP has been resolved.</summary>
    public Action<HttpContext, HfsRequestState>? ConnectionOpened { get; set; }
    /// <summary>Removes an active connection when the request finishes.</summary>
    public Action<HttpContext, HfsRequestState>? ConnectionClosed { get; set; }
    /// <summary>Wraps the response body for bandwidth throttling (throttler).</summary>
    public Func<HttpContext, HfsRequestState, Task>? Throttler { get; set; }
    /// <summary>Returns true when the request has been handled by a plugin.</summary>
    public Func<HttpContext, HfsRequestState, Task<bool>>? Plugins { get; set; }
    /// <summary>
    /// Ordered plugin middleware/route pipeline. The hook receives the continuation
    /// for core handlers and is responsible for invoking it when no plugin handles the request.
    /// </summary>
    public Func<HttpContext, HfsRequestState, Func<Task>, CancellationToken, Task>? PluginPipeline { get; set; }
    /// <summary>Returns true when an admin session can access the admin panel (ctxAdminAccess).</summary>
    public Func<HttpContext, HfsRequestState, bool>? AdminAccess { get; set; }
    /// <summary>Serves server-rendered basic pages before the SPA shell. Returns true when handled.</summary>
    public Func<HttpContext, HfsRequestState, Task<bool>>? BasicWeb { get; set; }
    /// <summary>Serves /~/admin, /~/frontend and /~/icons files (phase 4). Returns true when handled.</summary>
    public Func<HttpContext, HfsRequestState, Task<bool>>? GuiFiles { get; set; }
    /// <summary>Handles WebDAV requests (phase 5). Returns true when handled.</summary>
    public Func<HttpContext, HfsRequestState, Task<bool>>? WebDav { get; set; }
    /// <summary>Handles shared VFS files (phase 1 VFS tasks). Returns true when handled.</summary>
    public Func<HttpContext, HfsRequestState, Task<bool>>? SharedFiles { get; set; }
    /// <summary>Custom error page writer; defaults to HFS SIMPLE_PAGE.</summary>
    public Func<HttpContext, HfsRequestState, int, Task>? ErrorPage { get; set; }
    /// <summary>Port of the working HTTPS listener, or null when HTTPS is not listening.</summary>
    public Func<int?>? HttpsWorkingPort { get; set; }
}

/// <summary>Compiled `roots` configuration: host mask -> normalized VFS root path.</summary>
public sealed class RootsMapping
{
    private readonly List<(GlobMatcher Mask, string Root)> _entries;

    private RootsMapping(List<(GlobMatcher, string)> entries) => _entries = entries;

    public bool IsEmpty => _entries.Count == 0;

    public static RootsMapping FromConfig(HfsConfig config)
    {
        if (config.Roots.Count == 0)
            return new RootsMapping([]);
        var entries = new List<(GlobMatcher, string)>(config.Roots.Count);
        foreach (var (mask, root) in config.Roots)
        {
            if (string.IsNullOrEmpty(mask))
                continue;
            entries.Add((GlobMatcher.Compile(mask), PathUtil.NormalizeVfsPath(root ?? "")));
        }
        return new RootsMapping(entries);
    }

    public string? Lookup(string host)
    {
        foreach (var (mask, root) in _entries)
            if (mask.IsMatch(host))
                return root;
        return null;
    }
}

/// <summary>
/// Kestrel request pipeline mirroring the middleware order of HFS's src/index.ts.
/// </summary>
public sealed class HfsPipeline
{
    public const int DefaultApiBodyMaxBytes = 10 * 1024 * 1024;
    private static readonly Regex BaseUrlHostRegex = new("//([^/]+)", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> LoginApis = new(StringComparer.Ordinal) { "login", "loginSrp1", "loginSrp2" };

    private readonly HfsConfigService _config;
    private readonly EventBus _events;
    private readonly LogManager _logs;
    private readonly ApiDispatcher _api;
    private readonly PipelineHooks _hooks;
    private readonly bool _enableHealthEndpoint;

    private DateTimeOffset? _proxyDetectedAt;
    private string _lastProxyPrefix = "";
    private DateTimeOffset? _cloudflareDetectedAt;

    public HfsPipeline(
        HfsConfigService config,
        EventBus events,
        LogManager logs,
        ApiDispatcher api,
        PipelineHooks hooks,
        bool enableHealthEndpoint = true,
        int apiBodyMaxBytes = DefaultApiBodyMaxBytes)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _logs = logs ?? throw new ArgumentNullException(nameof(logs));
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _hooks = hooks ?? throw new ArgumentNullException(nameof(hooks));
        _enableHealthEndpoint = enableHealthEndpoint;
        ApiBodyMaxBytes = apiBodyMaxBytes;
    }

    public int ApiBodyMaxBytes { get; }
    public DateTimeOffset? ProxyDetectedAt => _proxyDetectedAt;
    public DateTimeOffset? CloudflareDetectedAt => _cloudflareDetectedAt;

    public async Task InvokeAsync(HttpContext context)
    {
        var state = new HfsRequestState
        {
            Context = context,
            Host = (context.Request.Host.Value ?? "").ToLowerInvariant(),
            ClientIp = HfsRequestState.NormalizeClientIp(context),
            Secure = context.Request.IsHttps,
        };
        context.Items[HfsRequestState.ItemKey] = state;

        try
        {
            // 1-3. session / selfCheck / acme
            if (_hooks.Session is not null && _hooks.Session(context, state))
                return;
            if (_hooks.SelfCheck is not null && _hooks.SelfCheck(context, state))
                return;
            if (_hooks.Acme is not null && _hooks.Acme(context, state))
                return;

            var cfg = _config.Current;

            // 4. prepareConnection
            state.ClientIp = ResolveClientIp(context, cfg.Proxies);
            context.Items[HfsRequestState.ClientIpItemKey] = state.ClientIp;
            _hooks.ConnectionOpened?.Invoke(context, state);

            // 5. blockFilter
            if (!state.SkipFilters && _hooks.BlockFilter is not null && _hooks.BlockFilter(context, state))
            {
                context.Abort();
                return;
            }

            // 6. geoFilter
            if (!state.SkipFilters && _hooks.GeoFilter is not null)
            {
                var country = await _hooks.GeoFilter(context, state).ConfigureAwait(false);
                if (country is not null)
                {
                    state.GeoCountry = country;
                    context.Items[AccessLogState.GeoCountryItemKey] = country;
                }
                if (state.GeoBlocked)
                {
                    try { context.Abort(); } catch { }
                    return;
                }
            }

            // 7. prepareState (including the authentication block)
            PrepareState(context, state, cfg);
            if (_hooks.PrepareAuth is not null && !await _hooks.PrepareAuth(context, state).ConfigureAwait(false))
                return;

            // 8. trackIps
            _hooks.TrackIps?.Invoke(context, state);

            // 9. gzipper
            var originalBody = ResponseCompression.Install(context, state);

            try
            {
                // 10. rootsHostGuard
                if (!await RootsHostGuardAsync(context, state, cfg).ConfigureAwait(false))
                    return;

                // 11. logMw wraps the remainder
                var logMiddleware = new AccessLogMiddleware(async c =>
                {
                    try
                    {
                        await RunAfterLogAsync(c, state).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        await HandleErrorAsync(c, state, ex).ConfigureAwait(false);
                    }
                }, _logs);
                await logMiddleware.InvokeAsync(context).ConfigureAwait(false);
            }
            finally
            {
                if (context.Response.Body is CompressionResponseStream)
                {
                    try { await context.Response.Body.DisposeAsync().ConfigureAwait(false); } catch { }
                    if (!context.Response.HasStarted)
                    {
                        try { context.Response.Body = originalBody; } catch { }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            await HandleErrorAsync(context, state, ex).ConfigureAwait(false);
        }
        finally
        {
            _hooks.TrackIpsComplete?.Invoke(context, state);
            _hooks.ConnectionClosed?.Invoke(context, state);
            _hooks.SessionCommit?.Invoke(context, state);
        }
    }

    private async Task RunAfterLogAsync(HttpContext context, HfsRequestState state)
    {
        var cfg = _config.Current;

        // 12. someSecurity
        if (!await SomeSecurityAsync(context, state, cfg).ConfigureAwait(false))
            return;

        // 13. paramsDecoder
        if (!await ParamsDecoderAsync(context, state).ConfigureAwait(false))
            return;

        // 14. rootsMiddleware
        RootsMiddleware(context, state);

        // 15. throttler
        if (_hooks.Throttler is not null)
            await _hooks.Throttler(context, state).ConfigureAwait(false);

        // 16. pluginsMiddleware
        if (_hooks.PluginPipeline is not null)
        {
            await _hooks.PluginPipeline(
                context,
                state,
                () => RunAfterPluginsAsync(context, state, cfg),
                context.RequestAborted).ConfigureAwait(false);
            return;
        }
        if (_hooks.Plugins is not null && await _hooks.Plugins(context, state).ConfigureAwait(false))
            return;

        await RunAfterPluginsAsync(context, state, cfg).ConfigureAwait(false);
    }

    private async Task RunAfterPluginsAsync(HttpContext context, HfsRequestState state, HfsConfig cfg)
    {
        // 17. mount(API_URI, apiMiddleware)
        if (state.Path.StartsWith(HfsUris.ApiUri, StringComparison.Ordinal))
        {
            if (!cfg.LogApi)
                state.DontLog = true;
            await _api.DispatchAsync(context, state, state.Path[HfsUris.ApiUri.Length..]).ConfigureAwait(false);
            return;
        }

        // 17.5 server-rendered basic pages take precedence over the SPA shell
        if (_hooks.BasicWeb is not null && await _hooks.BasicWeb(context, state).ConfigureAwait(false))
            return;

        // 18. webdav runs before GUI files: the SPA shell only serves GET/HEAD/OPTIONS
        // and would otherwise answer DAV methods on the root path with 405.
        if (_hooks.WebDav is not null && await _hooks.WebDav(context, state).ConfigureAwait(false))
            return;

        // 19. guiFilesMiddleware
        if (await GuiFilesAsync(context, state, cfg).ConfigureAwait(false))
            return;

        // 20. serveSharedFiles
        if (_hooks.SharedFiles is not null && await _hooks.SharedFiles(context, state).ConfigureAwait(false))
            return;

        // 21. not found
        await SendErrorAsync(context, state, HfsUris.HttpNotFound).ConfigureAwait(false);
    }

    private static string ResolveClientIp(HttpContext context, int proxies)
    {
        if (proxies > 0)
        {
            var xff = context.Request.Headers["X-Forwarded-For"].ToString();
            if (!string.IsNullOrWhiteSpace(xff))
            {
                var ips = xff.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (ips.Length > proxies)
                    ips = ips[^proxies..];
                if (ips.Length > 0)
                    return PathUtil.NormalizeIp(ips[0]);
            }
        }
        return HfsRequestState.NormalizeClientIp(context);
    }

    private void PrepareState(HttpContext context, HfsRequestState state, HfsConfig cfg)
    {
        var request = context.Request;
        state.GetOrHead = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method);
        state.OriginalUrl = HfsRequestState.BuildOriginalUrl(context);
        state.OriginalPath = request.Path.HasValue ? request.Path.Value! : "/";
        state.Path = state.OriginalPath;
        state.Query = HfsRequestState.ParseQuery(request.QueryString);
        state.Secure = AuthService.IsSecureRequest(context, cfg);
        state.SafeUrl = state.Query.TryGetPropertyValue("login", out var loginNode) && SessionJson.IsTruthy(loginNode)
            ? HfsRequestState.MaskLoginInSafeUrl(state.Path, request.QueryString)
            : state.OriginalUrl;
        context.Items[AccessLogState.SafeUrlItemKey] = state.SafeUrl;

        if (!string.IsNullOrEmpty(request.Headers["X-Forwarded-For"].ToString()))
        {
            _proxyDetectedAt = DateTimeOffset.UtcNow;
            state.WhenProxyDetected = _proxyDetectedAt;
        }

        state.RevProxyPath = cfg.Proxies > 0
            ? HfsRequestState.ValidateProxyPrefix(request.Headers["X-Forwarded-Prefix"].ToString(), ref _lastProxyPrefix) ?? ""
            : "";
    }

    private async Task<bool> RootsHostGuardAsync(HttpContext context, HfsRequestState state, HfsConfig cfg)
    {
        var roots = RootsMapping.FromConfig(cfg);
        if (string.IsNullOrEmpty(state.Path) || roots.IsEmpty)
            return true;

        if (state.Path.StartsWith(HfsUris.SpecialUri, StringComparison.Ordinal))
        {
            if (!state.Path.StartsWith(HfsUris.ApiUri, StringComparison.Ordinal))
                return true;

            var referer = state.GetHeader("referer");
            var fromAdmin = false;
            if (!string.IsNullOrEmpty(referer) && Uri.TryCreate(referer, UriKind.Absolute, out var refererUri))
                fromAdmin = refererUri.AbsolutePath.StartsWith(state.RevProxyPath + HfsUris.AdminUri, StringComparison.Ordinal);
            var apiName = state.Path[HfsUris.ApiUri.Length..];
            if (fromAdmin && ((_hooks.AdminAccess?.Invoke(context, state) ?? false) || LoginApis.Contains(apiName)))
                return true;
        }

        var root = roots.Lookup(state.Host);
        state.Root = root;
        if (!state.SkipFilters && cfg.ForceAddress
            && root is null
            && !PathUtil.IsIpLocalHost(state.ClientIp)
            && !string.Equals(state.Host, BaseUrlHost(cfg), StringComparison.OrdinalIgnoreCase))
        {
            context.Abort();
            return false;
        }
        return true;
    }

    private static string? BaseUrlHost(HfsConfig cfg)
    {
        if (string.IsNullOrEmpty(cfg.BaseUrl))
            return null;
        var match = BaseUrlHostRegex.Match(cfg.BaseUrl);
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
    }

    private async Task<bool> SomeSecurityAsync(HttpContext context, HfsRequestState state, HfsConfig cfg)
    {
        _hooks.EnforceSessionIp?.Invoke(context, state);

        string? decodedPath;
        try { decodedPath = Uri.UnescapeDataString(state.Path); }
        catch { decodedPath = null; }
        if (string.IsNullOrEmpty(decodedPath) || HfsRequestState.HasDirTraversal(decodedPath))
        {
            // Koa middleware returning without calling next() yields 404
            context.Response.StatusCode = HfsUris.HttpNotFound;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync("Not Found", context.RequestAborted).ConfigureAwait(false);
            return false;
        }

        if (!string.IsNullOrEmpty(state.GetHeader("cf-ray")))
            _cloudflareDetectedAt = DateTimeOffset.UtcNow;

        if (!state.Secure && cfg.ForceHttps)
        {
            var httpsPort = _hooks.HttpsWorkingPort?.Invoke();
            if (httpsPort is > 0 && !PathUtil.IsIpLocalHost(state.ClientIp))
            {
                var url = BuildHttpsUrl(state, httpsPort.Value);
                await HfsErrorPages.RedirectAsync(context, url, HfsUris.HttpTemporaryRedirectKeepMethod).ConfigureAwait(false);
                return false;
            }
        }

        if (state.UrlLoginPage is { } page)
        {
            if (_hooks.UrlLoginPage is not null)
            {
                await _hooks.UrlLoginPage(context, state, page).ConfigureAwait(false);
            }
            else
            {
                context.Response.StatusCode = HfsUris.HttpUnauthorized;
                context.Response.ContentType = "text/plain; charset=utf-8";
                await context.Response.WriteAsync("Unauthorized", context.RequestAborted).ConfigureAwait(false);
            }
            return false;
        }

        if (_enableHealthEndpoint && state.Path == "/health" && state.GetOrHead)
        {
            context.Response.StatusCode = HfsUris.HttpOk;
            context.Response.ContentType = "application/json; charset=utf-8";
            var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                new HealthResponse("ok", HfsInfo.Version), HfsJsonContext.Default.HealthResponse);
            context.Response.ContentLength = bytes.Length;
            await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
            return false;
        }

        return true;
    }

    private static string BuildHttpsUrl(HfsRequestState state, int httpsPort)
    {
        var hostname = PathUtil.NormalizeHost(state.Host);
        var hostForUrl = PathUtil.IpForUrl(hostname);
        var portSuffix = httpsPort == 443 ? "" : ":" + httpsPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return $"https://{hostForUrl}{portSuffix}{state.OriginalUrl}";
    }

    private async Task<bool> ParamsDecoderAsync(HttpContext context, HfsRequestState state)
    {
        if (!HttpMethods.IsPost(context.Request.Method)
            || !state.OriginalPath.StartsWith(HfsUris.ApiUri, StringComparison.Ordinal))
            return true;

        // Uploads and binary payloads must reach their handler unread. Only JSON
        // bodies are decoded into api parameters (HFS paramsDecoder uses tryJson).
        if (IsUnstructuredBody(context.Request.ContentType))
        {
            state.Params = state.Query is null ? new JsonObject() : (JsonObject)state.Query.DeepClone();
            return true;
        }

        if (context.Request.ContentLength is { } declared && declared > ApiBodyMaxBytes)
        {
            await SendPayloadTooLargeAsync(context).ConfigureAwait(false);
            return false;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            int read;
            try
            {
                read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted).ConfigureAwait(false);
            }
            catch (BadHttpRequestException)
            {
                await SendPayloadTooLargeAsync(context).ConfigureAwait(false);
                return false;
            }
            if (read <= 0)
                break;
            if (buffer.Length + read > ApiBodyMaxBytes)
            {
                await SendPayloadTooLargeAsync(context).ConfigureAwait(false);
                return false;
            }
            buffer.Write(chunk, 0, read);
        }

        var text = Encoding.UTF8.GetString(buffer.ToArray());
        state.RawBody = text;
        JsonNode? parsed = null;
        if (!string.IsNullOrWhiteSpace(text))
        {
            try { parsed = JsonNode.Parse(text); }
            catch (System.Text.Json.JsonException) { parsed = null; }
        }
        state.Params = parsed as JsonObject ?? new JsonObject();
        return true;
    }

    private static bool IsUnstructuredBody(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
            return false;
        return contentType.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase)
            || contentType.StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase)
            || contentType.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)
            || contentType.StartsWith("application/zip", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task SendPayloadTooLargeAsync(HttpContext context)
    {
        context.Response.Headers.Connection = "close";
        context.Response.StatusCode = HfsUris.HttpPayloadTooLarge;
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync("Payload Too Large", CancellationToken.None).ConfigureAwait(false);
    }

    private static void RootsMiddleware(HttpContext context, HfsRequestState state)
    {
        if (string.IsNullOrEmpty(state.Path))
            return;

        JsonObject? parameters = null;
        if (state.Path.StartsWith(HfsUris.SpecialUri, StringComparison.Ordinal))
        {
            if (!state.Path.StartsWith(HfsUris.ApiUri, StringComparison.Ordinal))
                return;
            parameters = state.Params ?? state.Query;
            if (parameters is not null)
                ChangeUriParams(parameters, v => PathUtil.RemoveStarting(state.RevProxyPath, v));
        }

        var root = state.Root;
        if (string.IsNullOrEmpty(root) || root == "/")
            return;

        if (parameters is not null)
            ChangeUriParams(parameters, v => PathUtil.Join(root, v));
        else
            state.Path = PathUtil.Join(root, state.Path);
    }

    private static void ChangeUriParams(JsonObject parameters, Func<string, string> transform)
    {
        var keys = parameters.Select(kv => kv.Key).Where(k => k.StartsWith("uri", StringComparison.Ordinal)).ToList();
        foreach (var key in keys)
        {
            var value = parameters[key];
            if (value is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var s))
            {
                parameters[key] = JsonValue.Create(transform(s));
            }
            else if (value is JsonArray array)
            {
                for (var i = 0; i < array.Count; i++)
                {
                    if (array[i] is JsonValue item && item.TryGetValue<string>(out var itemString))
                        array[i] = JsonValue.Create(transform(itemString));
                }
            }
        }
    }

    private async Task<bool> GuiFilesAsync(HttpContext context, HfsRequestState state, HfsConfig cfg)
    {
        var path = state.Path;

        // "/" is the frontend SPA shell when a GUI hook is installed.
        if (path == "/" && _hooks.GuiFiles is not null && await _hooks.GuiFiles(context, state).ConfigureAwait(false))
            return true;

        // /~/admin -> /~/admin/ (HFS's ADMIN_URI.slice(0,-1))
        if (path.Length == HfsUris.AdminUri.Length - 1 && HfsUris.AdminUri.StartsWith(path, StringComparison.Ordinal))
        {
            await HfsErrorPages.RedirectAsync(context, state.RevProxyPath + HfsUris.AdminUri, HfsUris.HttpTemporaryRedirect).ConfigureAwait(false);
            return true;
        }

        if (path.StartsWith(HfsUris.AdminUri, StringComparison.Ordinal))
        {
            if (PreventAdminAccess(state, cfg))
            {
                await SendErrorAsync(context, state, HfsUris.HttpForbidden).ConfigureAwait(false);
                return true;
            }
            if (_hooks.GuiFiles is not null && await _hooks.GuiFiles(context, state).ConfigureAwait(false))
                return true;
            await SendErrorAsync(context, state, HfsUris.HttpNotFound).ConfigureAwait(false);
            return true;
        }

        // /~/frontend -> /~/frontend/ (same trailing-slash convention as /~/admin)
        if (path.Length == HfsUris.FrontendUri.Length - 1
            && HfsUris.FrontendUri.StartsWith(path, StringComparison.Ordinal))
        {
            await HfsErrorPages.RedirectAsync(context, state.RevProxyPath + HfsUris.FrontendUri, HfsUris.HttpTemporaryRedirect).ConfigureAwait(false);
            return true;
        }

        if (path.StartsWith(HfsUris.FrontendUri, StringComparison.Ordinal)
            || path.StartsWith(HfsUris.IconsUri, StringComparison.Ordinal)
            || path.StartsWith(HfsUris.PluginsPubUri, StringComparison.Ordinal))
        {
            if (_hooks.GuiFiles is not null && await _hooks.GuiFiles(context, state).ConfigureAwait(false))
                return true;
            await SendErrorAsync(context, state, HfsUris.HttpNotFound).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    public static bool PreventAdminAccess(HfsRequestState state, HfsConfig cfg) =>
        AdminAccessPolicy.PreventAdminAccess(state, cfg);

    private async Task SendErrorAsync(HttpContext context, HfsRequestState state, int status)
    {
        if (_hooks.ErrorPage is not null)
        {
            await _hooks.ErrorPage(context, state, status).ConfigureAwait(false);
            return;
        }
        await HfsErrorPages.SendAsync(context, status, state.RevProxyPath).ConfigureAwait(false);
    }

    private async Task HandleErrorAsync(HttpContext context, HfsRequestState state, Exception ex)
    {
        if (!ErrorClassifier.IsIgnorable(ex))
            Console.Error.WriteLine("Server error: " + ex.Message);

        if (context.Response.HasStarted || context.RequestAborted.IsCancellationRequested)
        {
            if (!context.RequestAborted.IsCancellationRequested)
            {
                try { context.Abort(); } catch { }
            }
            return;
        }

        try
        {
            context.Response.Clear();
            await SendErrorAsync(context, state, HfsUris.HttpServerError).ConfigureAwait(false);
        }
        catch
        {
            try { context.Abort(); } catch { }
        }
    }
}
