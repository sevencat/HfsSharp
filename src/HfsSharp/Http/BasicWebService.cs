using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Vfs;

namespace HfsSharp.Http;

/// <summary>Server-rendered, JavaScript-free directory listings for legacy browsers.</summary>
public sealed class BasicWebService
{
    private readonly HfsConfigService _config;
    private readonly CustomHtmlService _customHtml;
    private readonly FileBrowserService _browser;
    private readonly ErrorPageService _errors;
    private readonly AuthService _auth;
    private readonly AuthApi _authApi;
    private readonly WhoEvaluator _who;

    public BasicWebService(
        HfsConfigService config,
        CustomHtmlService customHtml,
        FileBrowserService browser,
        ErrorPageService errors,
        AccountService accounts,
        AuthService auth,
        AuthApi authApi)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _customHtml = customHtml ?? throw new ArgumentNullException(nameof(customHtml));
        _browser = browser ?? throw new ArgumentNullException(nameof(browser));
        _errors = errors ?? throw new ArgumentNullException(nameof(errors));
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _authApi = authApi ?? throw new ArgumentNullException(nameof(authApi));
        ArgumentNullException.ThrowIfNull(accounts);
        _who = new WhoEvaluator(accounts);
    }

    public async Task<bool> HandleAsync(HttpContext context, HfsRequestState state)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(state);

        if (HttpMethods.IsPost(context.Request.Method))
            return await HandleLoginPostAsync(context, state).ConfigureAwait(false);
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
            return false;
        if (!WantsBasic(context))
            return false;
        if (context.Request.Query.ContainsKey("logout"))
            return await HandleLogoutAsync(context, state).ConfigureAwait(false);

        var cfg = _config.Current;
        var autoBasic = WhoValue.ParseConfig(cfg.AutoBasic);
        if (autoBasic is null || autoBasic.Kind is WhoKind.NoOne or WhoKind.Invalid)
            return false;

        var allowed = _who.CheckSimple(autoBasic, state.Username, state.Account?.Admin == true);
        if (!allowed.IsAllowed)
        {
            await _errors.SendAsync(context, state, allowed.Code == 0 ? HfsUris.HttpForbidden : allowed.Code)
                .ConfigureAwait(false);
            return true;
        }

        var listing = await _browser.GetBasicListingAsync(context, state, context.RequestAborted).ConfigureAwait(false);
        if (!listing.Status.IsAllowed)
        {
            if (listing.Status.Code == HfsUris.HttpNotFound)
                return false;
            if (listing.Status.Code == HfsUris.HttpUnauthorized)
            {
                await RenderLoginAsync(context, state, null).ConfigureAwait(false);
                return true;
            }
            await _errors.SendAsync(context, state, listing.Status.Code).ConfigureAwait(false);
            return true;
        }

        await RenderAsync(context, state, listing).ConfigureAwait(false);
        return true;
    }

    private static bool WantsBasic(HttpContext context)
    {
        if (context.Request.Query.TryGetValue("basic", out var raw))
        {
            var value = raw.ToString();
            return value.Length == 0
                || (!string.Equals(value, "0", StringComparison.Ordinal)
                    && !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase));
        }

        var agent = context.Request.Headers.UserAgent.ToString();
        if (agent.Length == 0)
            return true;
        return agent.Contains("Mozilla/4", StringComparison.OrdinalIgnoreCase)
            || agent.Contains("MSIE 5", StringComparison.OrdinalIgnoreCase)
            || agent.Contains("MSIE 6", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> HandleLoginPostAsync(HttpContext context, HfsRequestState state)
    {
        if (!WantsBasic(context) || !context.Request.HasFormContentType)
            return false;

        var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        var username = form["username"].ToString();
        var password = form["password"].ToString();
        var parameters = new JsonObject
        {
            ["username"] = username,
            ["password"] = password,
        };
        state.Params = parameters;
        try
        {
            await _authApi.LoginAsync(state, parameters).ConfigureAwait(false);
        }
        catch (ApiException ex)
        {
            var message = string.IsNullOrEmpty(ex.Message) ? "Login failed" : ex.Message;
            await RenderLoginAsync(context, state, message).ConfigureAwait(false);
            return true;
        }

        _auth.CommitSession(state);
        var target = SafeReturnUrl(form["return"].ToString(), state.RevProxyPath, state.Path);
        await HfsErrorPages.RedirectAsync(context, target, HfsUris.HttpTemporaryRedirect).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> HandleLogoutAsync(HttpContext context, HfsRequestState state)
    {
        await _auth.SetLoggedInAsync(state, null).ConfigureAwait(false);
        _auth.CommitSession(state);
        var target = (state.RevProxyPath ?? "").TrimEnd('/') + state.Path + "?basic=1";
        await HfsErrorPages.RedirectAsync(context, target, HfsUris.HttpTemporaryRedirect).ConfigureAwait(false);
        return true;
    }

    private Task RenderLoginAsync(HttpContext context, HfsRequestState state, string? error)
    {
        var cfg = _config.Current;
        var sections = _customHtml.GetActiveSections();
        var title = string.IsNullOrWhiteSpace(cfg.Title) ? "HFS" : cfg.Title;
        var prefix = (state.RevProxyPath ?? "").TrimEnd('/');
        var current = state.Path.EndsWith('/') ? state.Path : state.Path + "/";
        var action = prefix + current + "?basic=1";

        var html = new StringBuilder()
            .Append("<!DOCTYPE html><html><head>")
            .Append("<meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">")
            .Append("<title>").Append(WebUtility.HtmlEncode(title)).Append(" - login</title>");
        var favicon = EmbeddedGuiFiles.SafeFaviconUrl(cfg.Favicon);
        if (favicon.Length > 0)
            html.Append("<link rel=\"icon\" href=\"").Append(WebUtility.HtmlEncode(favicon)).Append("\">");
        html.Append("<style>body{font-family:sans-serif;margin:2rem auto;max-width:32rem}")
            .Append("label{display:block;margin:.6rem 0}input{padding:.35rem;width:100%}</style>");
        AppendSection(html, sections, "style", value => "<style id=\"hfs-custom-style\">" + value + "</style>");
        AppendSection(html, sections, "htmlHead", static value => value);
        html.Append("</head><body>");
        AppendSection(html, sections, "basicHeader", static value => value);
        AppendSection(html, sections, "beforeLogin", static value => value);
        html.Append("<h1>Login</h1>");
        if (!string.IsNullOrEmpty(error))
            html.Append("<p role=\"alert\">").Append(WebUtility.HtmlEncode(error)).Append("</p>");
        html.Append("<form method=\"post\" action=\"").Append(EncodeHref(action)).Append("\">")
            .Append("<input type=\"hidden\" name=\"return\" value=\"").Append(EncodeHref(action)).Append("\">")
            .Append("<label>Username<input name=\"username\" autocomplete=\"username\"></label>")
            .Append("<label>Password<input name=\"password\" type=\"password\" autocomplete=\"current-password\"></label>")
            .Append("<button type=\"submit\">Login</button></form>");
        AppendSection(html, sections, "basicFooter", static value => value);
        html.Append("</body></html>");

        var bytes = Encoding.UTF8.GetBytes(html.ToString());
        context.Response.StatusCode = HfsUris.HttpOk;
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentLength = bytes.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
            return context.Response.Body.WriteAsync(bytes, context.RequestAborted).AsTask();
        return Task.CompletedTask;
    }

    private static string SafeReturnUrl(string raw, string? revProxyPath, string path)
    {
        var prefix = (revProxyPath ?? "").TrimEnd('/');
        var fallback = prefix + path + "?basic=1";
        var value = raw.Trim();
        if (value.Length == 0 || value.StartsWith("//", StringComparison.Ordinal)
            || value.StartsWith('\\') || value.Contains("://", StringComparison.Ordinal))
            return fallback;
        if (prefix.Length > 0 && !value.Equals(prefix, StringComparison.Ordinal)
            && !value.StartsWith(prefix + "/", StringComparison.Ordinal))
            return fallback;
        if (prefix.Length == 0 && !value.StartsWith('/'))
            return fallback;
        return value;
    }

    private async Task RenderAsync(HttpContext context, HfsRequestState state, BasicListingResult listing)
    {
        var cfg = _config.Current;
        var sections = _customHtml.GetActiveSections();
        var title = string.IsNullOrWhiteSpace(cfg.Title) ? "HFS" : cfg.Title;
        var prefix = (state.RevProxyPath ?? "").TrimEnd('/');
        var current = state.Path.EndsWith('/') ? state.Path : state.Path + "/";

        var html = new StringBuilder()
            .Append("<!DOCTYPE html><html><head>")
            .Append("<meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">")
            .Append("<title>").Append(WebUtility.HtmlEncode(title)).Append("</title>");
        var favicon = EmbeddedGuiFiles.SafeFaviconUrl(cfg.Favicon);
        if (favicon.Length > 0)
            html.Append("<link rel=\"icon\" href=\"").Append(WebUtility.HtmlEncode(favicon)).Append("\">");
        html.Append("<style>body{font-family:sans-serif;margin:2rem auto;max-width:64rem}")
            .Append("td,th{padding:.25rem .75rem;text-align:left}table{border-collapse:collapse}</style>");
        AppendSection(html, sections, "style", value => "<style id=\"hfs-custom-style\">" + value + "</style>");
        AppendSection(html, sections, "htmlHead", static value => value);
        html.Append("</head><body>");
        AppendSection(html, sections, "basicHeader", static value => value);
        html.Append("<h1>Index of ").Append(WebUtility.HtmlEncode(current)).Append("</h1><table><thead><tr>")
            .Append("<th>Name</th><th>Size</th><th>Modified</th></tr></thead><tbody>");

        if (current != "/")
        {
            var trimmed = current.TrimEnd('/');
            var slash = trimmed.LastIndexOf('/');
            var parent = slash > 0 ? trimmed[..slash] + "/" : "/";
            html.Append("<tr><td><a href=\"").Append(EncodeHref(prefix + parent))
                .Append("\">../</a></td><td></td><td></td></tr>");
        }

        foreach (var entry in listing.Entries)
        {
            var name = entry.Name.TrimEnd('/');
            var localPath = current + VfsNode.EncodeName(name) + (entry.IsFolder ? "/" : "");
            var href = string.IsNullOrEmpty(entry.Url) ? prefix + localPath : entry.Url;
            html.Append("<tr><td><a href=\"").Append(EncodeHref(href)).Append("\">")
                .Append(WebUtility.HtmlEncode(name)).Append(entry.IsFolder ? "/" : "")
                .Append("</a></td><td>")
                .Append(WebUtility.HtmlEncode(entry.IsFolder ? "" : FormatSize(entry.Size ?? 0)))
                .Append("</td><td>")
                .Append(WebUtility.HtmlEncode(entry.Modified?.ToString("yyyy-MM-dd HH:mm") ?? ""))
                .Append("</td></tr>");
        }
        html.Append("</tbody></table>");
        var username = _auth.GetCurrentUsername(state);
        if (username.Length > 0)
        {
            html.Append("<p>").Append(WebUtility.HtmlEncode(username))
                .Append(" <a href=\"").Append(EncodeHref(prefix + current + "?basic=1&logout=1"))
                .Append("\">logout</a></p>");
        }
        AppendSection(html, sections, "basicFooter", static value => value);
        html.Append("</body></html>");

        var bytes = Encoding.UTF8.GetBytes(html.ToString());
        context.Response.StatusCode = HfsUris.HttpOk;
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentLength = bytes.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
            await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    private static string EncodeHref(string value) => WebUtility.HtmlEncode(value);

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024)
            return bytes + " B";
        if (bytes < 1024 * 1024)
            return (bytes / 1024.0).ToString("0.#") + " KB";
        if (bytes < 1024 * 1024 * 1024)
            return (bytes / (1024.0 * 1024)).ToString("0.#") + " MB";
        return (bytes / (1024.0 * 1024 * 1024)).ToString("0.#") + " GB";
    }

    private static void AppendSection(
        StringBuilder html,
        IReadOnlyDictionary<string, string> sections,
        string name,
        Func<string, string> wrap)
    {
        var value = sections.GetValueOrDefault(name, "");
        if (value.Length > 0)
            html.Append(wrap(value));
    }
}
