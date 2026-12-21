using System.Net;
using System.Text;
using HfsSharp.Foundation;

namespace HfsSharp.Http;

/// <summary>URI and HTTP constants ported from HFS's cross-const.ts / const.ts.</summary>
public static class HfsUris
{
    public const string SpecialUri = "/~/";
    public const string FrontendUri = SpecialUri + "frontend/";
    public const string AdminUri = SpecialUri + "admin/";
    public const string ApiUri = SpecialUri + "api/";
    public const string PluginsPubUri = SpecialUri + "plugins/";
    public const string IconsUri = SpecialUri + "icons/";
    public const string UploadTempHash = "upload-temp-hash";
    public const string MimeAuto = "auto";
    public const string BasicAuthenticateHeader = "Basic realm=\"HFS\"";
    public const int PortDisabled = -1;
    public const int Kb = 1024;
    public const int Mb = 1024 * 1024;

    public const int HttpOk = 200;
    public const int HttpCreated = 201;
    public const int HttpNoContent = 204;
    public const int HttpPartialContent = 206;
    public const int HttpMultiStatus = 207;
    public const int HttpMovedPermanently = 301;
    public const int HttpTemporaryRedirect = 302;
    public const int HttpNotModified = 304;
    public const int HttpTemporaryRedirectKeepMethod = 307;
    public const int HttpBadRequest = 400;
    public const int HttpUnauthorized = 401;
    public const int HttpForbidden = 403;
    public const int HttpNotFound = 404;
    public const int HttpMethodNotAllowed = 405;
    public const int HttpNotAcceptable = 406;
    public const int HttpConflict = 409;
    public const int HttpLengthRequired = 411;
    public const int HttpPreconditionFailed = 412;
    public const int HttpPayloadTooLarge = 413;
    public const int HttpRangeNotSatisfiable = 416;
    public const int HttpFool = 418;
    public const int HttpLocked = 423;
    public const int HttpFailedDependency = 424;
    public const int HttpTooManyRequests = 429;
    public const int HttpServerError = 500;
    public const int HttpServiceUnavailable = 503;
    public const int HttpInsufficientStorage = 507;

    public static string MessageFor(int status) => status switch
    {
        HttpUnauthorized => "Unauthorized",
        HttpForbidden => "Forbidden",
        HttpNotFound => "Not found",
        HttpServerError => "Server error",
        HttpTooManyRequests => "Too many requests",
        _ => "",
    };
}

/// <summary>Minimal error page renderer matching HFS's errorPages.ts SIMPLE_PAGE.</summary>
public static class HfsErrorPages
{
    public const string SimplePage = """
        <!DOCTYPE html>
        <html><head>
        <meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <title>$MESSAGE</title>
        <style>
        body{margin-top:30vh; text-align:center; font-family:sans-serif;}
        a{color:#68a}
        @media (prefers-color-scheme:dark){body{background:#111; color:#999;}}
        </style>
        </head><body>
        <h1>$MESSAGE</h1>
        <h2><a href="$URL">$HOME</a></h2>
        </body></html>
        """;

    public static Task SendAsync(HttpContext context, int status, string? revProxyPath = null)
    {
        var message = HfsUris.MessageFor(status);
        if (message.Length == 0)
        {
            context.Response.StatusCode = status;
            return Task.CompletedTask;
        }
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.Remove("Content-Disposition");
        var url = string.IsNullOrEmpty(revProxyPath) ? "/" : revProxyPath;
        var body = SimplePage
            .Replace("$MESSAGE", message, StringComparison.Ordinal)
            .Replace("$HOME", "home", StringComparison.Ordinal)
            .Replace("$URL", url.Replace("&", "&amp;", StringComparison.Ordinal), StringComparison.Ordinal);
        var bytes = System.Text.Encoding.UTF8.GetBytes(body);
        context.Response.ContentLength = bytes.Length;
        return context.Response.Body.WriteAsync(bytes, context.RequestAborted).AsTask();
    }

    public static Task SendAsync(
        HttpContext context,
        int status,
        string? revProxyPath,
        string title,
        string favicon,
        IReadOnlyDictionary<string, string> sections)
    {
        var message = HfsUris.MessageFor(status);
        if (message.Length == 0)
        {
            context.Response.StatusCode = status;
            return Task.CompletedTask;
        }

        context.Response.StatusCode = status;
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.Remove("Content-Disposition");

        var homeUrl = string.IsNullOrEmpty(revProxyPath) ? "/" : revProxyPath;
        var html = new StringBuilder()
            .Append("<!DOCTYPE html><html><head>")
            .Append("<meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">")
            .Append("<title>").Append(WebUtility.HtmlEncode(title)).Append("</title>");
        if (favicon.Length > 0)
            html.Append("<link rel=\"icon\" href=\"").Append(WebUtility.HtmlEncode(favicon)).Append("\">");
        html.Append("<style>body{margin-top:12vh;text-align:center;font-family:sans-serif}")
            .Append("a{color:#68a}@media(prefers-color-scheme:dark){body{background:#111;color:#999}}</style>");

        AppendSection(html, sections, "style", wrap: value => "<style id=\"hfs-custom-style\">" + value + "</style>");
        AppendSection(html, sections, "script", wrap: value => "<script id=\"hfs-custom-script\">" + value + "</script>");
        AppendSection(html, sections, "htmlHead", wrap: static value => value);
        html.Append("</head><body>");
        AppendSection(html, sections, "basicHeader", wrap: static value => value);
        html.Append("<main><h1>").Append(WebUtility.HtmlEncode(message)).Append("</h1>")
            .Append("<h2><a href=\"").Append(WebUtility.HtmlEncode(homeUrl)).Append("\">home</a></h2>")
            .Append("</main>");
        AppendSection(html, sections, status.ToString(), wrap: static value => value);
        AppendSection(html, sections, "basicFooter", wrap: static value => value);
        html.Append("</body></html>");

        var bytes = Encoding.UTF8.GetBytes(html.ToString());
        context.Response.ContentLength = bytes.Length;
        return context.Response.Body.WriteAsync(bytes, context.RequestAborted).AsTask();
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

    public static Task RedirectAsync(HttpContext context, string location, int status = HfsUris.HttpTemporaryRedirect)
    {
        context.Response.StatusCode = status;
        context.Response.Headers.Location = location;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            context.Response.ContentType = "text/plain; charset=utf-8";
            var text = $"Redirecting to {location}.";
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            context.Response.ContentLength = bytes.Length;
            return context.Response.Body.WriteAsync(bytes, context.RequestAborted).AsTask();
        }
        return Task.CompletedTask;
    }
}

internal static class HttpMethods
{
    public static bool IsHead(string method) => string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);
    public static bool IsGet(string method) => string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase);
    public static bool IsPost(string method) => string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase);
    public static bool IsPut(string method) => string.Equals(method, "PUT", StringComparison.OrdinalIgnoreCase);
    public static bool IsDelete(string method) => string.Equals(method, "DELETE", StringComparison.OrdinalIgnoreCase);
    public static bool IsOptions(string method) => string.Equals(method, "OPTIONS", StringComparison.OrdinalIgnoreCase);
}
