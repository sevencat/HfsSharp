using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HfsSharp.Config;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>Optional hooks used by <see cref="EmbeddedGuiFiles"/>.</summary>
public sealed record EmbeddedGuiFilesOptions
{
    /// <summary>Builds the initial <c>session</c> object exposed in HFS_BOOTSTRAP.</summary>
    public Func<HfsRequestState, Task<JsonObject>>? SessionFactory { get; init; }

    /// <summary>Title used for the admin page.</summary>
    public string AdminTitle { get; init; } = "HFS 管理后台";
}

/// <summary>
/// Serves the pre-built single-file GUI pages from embedded gzip resources and
/// injects the HFS bootstrap/custom-html contract into their HTML shell.
/// </summary>
public sealed class EmbeddedGuiFiles
{
    public const string AdminResource = "HfsSharp.WebUI.admin.index.html.gz";
    public const string FrontendResource = "HfsSharp.WebUI.frontend.index.html.gz";

    private const string ContentType = "text/html; charset=utf-8";
    private const string AllowHeader = "OPTIONS, GET, HEAD";
    private const int MaxCachedPages = 64;

    private static readonly Regex TitleRegex = new(
        "<title\\b[^>]*>.*?</title>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);
    private static readonly Regex IconLinkRegex = new(
        "<link\\b[^>]*\\brel\\s*=\\s*[\"']icon[\"'][^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex HrefRegex = new(
        "href\\s*=\\s*([\"'])(?<value>.*?)\\1",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);
    private static readonly Regex RelativeRefRegex = new(
        "((?:src|href)\\s*=\\s*[\"'])/(?!/)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BodyOpenRegex = new(
        "<body\\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BodyCloseRegex = new(
        "</body\\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly HfsConfigService _config;
    private readonly CustomHtmlService _customHtml;
    private readonly LanguageService _languages;
    private readonly EmbeddedGuiFilesOptions _options;
    private readonly Lazy<byte[]?> _adminPlain;
    private readonly Lazy<byte[]?> _frontendPlain;
    private readonly ConcurrentDictionary<string, byte[]> _plainCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte[]> _gzipCache = new(StringComparer.Ordinal);

    public EmbeddedGuiFiles(
        HfsConfigService config,
        CustomHtmlService customHtml,
        LanguageService languages,
        EmbeddedGuiFilesOptions? options = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _customHtml = customHtml ?? throw new ArgumentNullException(nameof(customHtml));
        _languages = languages ?? throw new ArgumentNullException(nameof(languages));
        _options = options ?? new EmbeddedGuiFilesOptions();
        _adminPlain = new Lazy<byte[]?>(() => DecodeEmbedded(AdminResource), LazyThreadSafetyMode.ExecutionAndPublication);
        _frontendPlain = new Lazy<byte[]?>(() => DecodeEmbedded(FrontendResource), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Handles embedded GUI pages. Returns false when the path is not a GUI page.</summary>
    public async Task<bool> HandleAsync(HttpContext context, HfsRequestState state)
    {
        var page = ResolvePage(state.Path);
        if (page is null)
            return false;

        var cfg = _config.Current;
        if (!cfg.LogGui)
            state.DontLog = true;
        state.MarkConsiderAsGui();

        if (HttpMethods.IsOptions(context.Request.Method))
        {
            context.Response.StatusCode = HfsUris.HttpNoContent;
            context.Response.Headers.Allow = AllowHeader;
            return true;
        }
        if (!state.GetOrHead)
        {
            context.Response.StatusCode = HfsUris.HttpMethodNotAllowed;
            context.Response.Headers.Allow = AllowHeader;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync("Method Not Allowed", context.RequestAborted).ConfigureAwait(false);
            return true;
        }

        var baseHtml = page == GuiPage.Admin ? _adminPlain.Value : _frontendPlain.Value;
        if (baseHtml is null)
        {
            await MissingResourceAsync(context, page == GuiPage.Admin ? AdminResource : FrontendResource)
                .ConfigureAwait(false);
            return true;
        }

        var body = await InjectAsync(state, page.Value, baseHtml).ConfigureAwait(false);
        var etag = ComputeEtag(body);
        context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        context.Response.Headers.ETag = etag;
        context.Response.Headers.Vary = "Accept-Encoding";

        if (IsNotModified(context, etag))
        {
            context.Response.StatusCode = HfsUris.HttpNotModified;
            return true;
        }

        context.Response.StatusCode = HfsUris.HttpOk;
        context.Response.ContentType = ContentType;
        if (HttpMethods.IsHead(context.Request.Method))
        {
            context.Response.ContentLength = body.Length;
            return true;
        }

        if (ResponseCompression.SelectEncoding(context.Request.Headers.AcceptEncoding.ToString())
            == ResponseCompression.EncodingChoice.Gzip)
        {
            var compressed = _gzipCache.GetOrAdd(etag, _ => Compress(body));
            TrimCache(_gzipCache);
            context.Response.Headers.ContentEncoding = "gzip";
            context.Response.ContentLength = compressed.Length;
            await context.Response.Body.WriteAsync(compressed, context.RequestAborted).ConfigureAwait(false);
            return true;
        }

        var plain = _plainCache.GetOrAdd(etag, _ => body);
        TrimCache(_plainCache);
        context.Response.ContentLength = plain.Length;
        await context.Response.Body.WriteAsync(plain, context.RequestAborted).ConfigureAwait(false);
        return true;
    }

    private static GuiPage? ResolvePage(string path)
    {
        if (path == "/")
            return GuiPage.Frontend;
        if (path == "/~/admin/" || path == "/~/admin/index.html")
            return GuiPage.Admin;
        if (path.StartsWith(HfsUris.FrontendUri, StringComparison.Ordinal))
            return GuiPage.Frontend;
        return null;
    }

    private async Task<byte[]> InjectAsync(HfsRequestState state, GuiPage page, byte[] baseHtml)
    {
        var cfg = _config.Current;
        var isAdmin = page == GuiPage.Admin;
        var bootstrap = await BuildBootstrapAsync(state, isAdmin).ConfigureAwait(false);
        var bootstrapJson = EscapeForScript(
            JsonSerializer.Serialize((JsonNode)bootstrap, HfsJsonContext.Default.JsonNode));

        var sections = _customHtml.GetActiveSections();
        var title = isAdmin ? _options.AdminTitle : cfg.Title;
        if (string.IsNullOrWhiteSpace(title))
            title = "HFS";

        var html = Encoding.UTF8.GetString(baseHtml);
        html = TitleRegex.Replace(html, _ => "<title>" + WebUtility.HtmlEncode(title) + "</title>");

        var favicon = SafeFaviconUrl(cfg.Favicon);
        if (favicon.Length > 0)
        {
            html = IconLinkRegex.Replace(html, match =>
                HrefRegex.IsMatch(match.Value)
                    ? HrefRegex.Replace(match.Value, _ => "href=\"" + WebUtility.HtmlEncode(favicon) + "\"")
                    : match.Value.Replace(">", " href=\"" + WebUtility.HtmlEncode(favicon) + "\">", StringComparison.Ordinal));
        }

        if (!string.IsNullOrEmpty(state.RevProxyPath))
        {
            var prefix = WebUtility.HtmlEncode(state.RevProxyPath);
            html = RelativeRefRegex.Replace(html, match => match.Groups[1].Value + prefix);
        }

        var top = Section(sections, "top");
        var bottom = Section(sections, "bottom");
        if (top.Length > 0)
            html = BodyOpenRegex.Replace(html, match => match.Value + top, count: 1);
        if (bottom.Length > 0)
            html = BodyCloseRegex.Replace(html, match => bottom + match.Value, count: 1);

        var headExtra = new StringBuilder();
        headExtra.Append("<script>window.HFS_BOOTSTRAP=").Append(bootstrapJson).Append(";</script>");
        var style = Section(sections, "style");
        if (style.Length > 0)
            headExtra.Append("<style id=\"hfs-custom-style\">").Append(style).Append("</style>");
        var script = Section(sections, "script");
        if (script.Length > 0)
            headExtra.Append("<script id=\"hfs-custom-script\">").Append(script).Append("</script>");
        var htmlHead = Section(sections, "htmlHead");
        if (htmlHead.Length > 0)
            headExtra.Append(htmlHead);

        var headEnd = FindTagEnd(html, "<head");
        if (headEnd < 0)
            return Encoding.UTF8.GetBytes(headExtra.ToString() + html);
        return Encoding.UTF8.GetBytes(html[..(headEnd + 1)] + headExtra + html[(headEnd + 1)..]);
    }

    private async Task<JsonObject> BuildBootstrapAsync(HfsRequestState state, bool isAdmin)
    {
        var cfg = _config.Current;
        var langCode = ResolveLangCode(state, cfg, isAdmin);
        var result = new JsonObject
        {
            ["version"] = HfsInfo.Version,
            ["apiVersion"] = 13.73,
            ["compatibleApiVersion"] = 1,
            ["specialUri"] = HfsUris.SpecialUri,
            ["apiUri"] = HfsUris.ApiUri,
            ["frontendUri"] = HfsUris.FrontendUri,
            ["adminUri"] = HfsUris.AdminUri,
            ["pluginsPubUri"] = HfsUris.PluginsPubUri,
            ["pathSeparator"] = Path.DirectorySeparatorChar.ToString(),
            ["platform"] = isAdmin ? "win32" : null,
            ["title"] = isAdmin ? _options.AdminTitle : cfg.Title,
            ["favicon"] = SafeFaviconUrl(cfg.Favicon),
            ["prefixUrl"] = state.RevProxyPath ?? "",
            ["proxyDetected"] = state.WhenProxyDetected is not null,
            ["root"] = state.Root,
            ["dontOverwriteUploading"] = cfg.DontOverwriteUploading,
            ["splitUploads"] = cfg.SplitUploads,
            ["kb"] = cfg.Size1024 ? 1024 : 1000,
            ["session"] = await GetSessionAsync(state).ConfigureAwait(false),
            ["plugins"] = BuildFrontendPluginConfig(cfg),
            ["loadScripts"] = new JsonArray(),
            ["pluginMessage"] = PluginServiceMessages.Disabled,
            ["lang"] = isAdmin ? _languages.GetAdminLangData(langCode) : _languages.GetUserLangData(langCode),
            ["customHtml"] = BuildCustomHtmlSections(),
            ["frontendOptions"] = BuildFrontendOptions(cfg),
        };
        if (isAdmin)
        {
            var langs = new JsonArray();
            foreach (var entry in _languages.List())
            {
                if (entry["admin"] is not JsonValue admin || !admin.TryGetValue<bool>(out var isAdminLang) || !isAdminLang)
                    continue;
                var code = SessionJson.GetStrictString(entry["code"]) ?? "";
                var name = SessionJson.GetStrictString(entry["name"]) ?? code;
                langs.Add((JsonNode?)new JsonObject { ["code"] = code, ["name"] = name });
            }
            result["adminLangs"] = langs;
            result["adminLang"] = cfg.AdminLang;
        }
        return result;
    }

    private static JsonObject BuildFrontendPluginConfig(HfsConfig cfg)
    {
        var result = new JsonObject();
        foreach (var (id, element) in cfg.PluginsConfig)
        {
            if (element.ValueKind != JsonValueKind.Object)
                continue;
            var value = JsonNode.Parse(element.GetRawText()) as JsonObject ?? new JsonObject();
            if (id == "download-counter" && value["where"] is null)
                value["where"] = "menu";
            if (id == "list-uploader" && value["display"] is null)
                value["display"] = "ip+user";
            result[id] = value;
        }
        return result;
    }

    private JsonObject BuildCustomHtmlSections()
    {
        var result = new JsonObject();
        foreach (var (name, value) in _customHtml.GetActiveSections())
        {
            if (name is "style" or "script" or "htmlHead" or "top" or "bottom")
                continue;
            result[name] = value;
        }
        return result;
    }

    private async Task<JsonObject> GetSessionAsync(HfsRequestState state)
    {
        if (_options.SessionFactory is not null)
            return await _options.SessionFactory(state).ConfigureAwait(false);
        var result = new JsonObject();
        if (!string.IsNullOrEmpty(state.Username))
            result["username"] = state.Username;
        return result;
    }

    private static JsonObject BuildFrontendOptions(HfsConfig cfg) => new()
    {
        ["file_menu_on_link"] = cfg.FileMenuOnLink,
        ["menu_at_top"] = cfg.MenuAtTop,
        ["tile_size"] = cfg.TileSize,
        ["page_size"] = cfg.PageSize,
        ["sort_by"] = cfg.SortBy,
        ["invert_order"] = cfg.InvertOrder,
        ["folders_first"] = cfg.FoldersFirst,
        ["sort_numerics"] = cfg.SortNumerics,
        ["title_with_path"] = cfg.TitleWithPath,
        ["theme"] = cfg.Theme,
        ["auto_play_seconds"] = cfg.AutoPlaySeconds,
        ["disableTranslation"] = cfg.DisableTranslation,
        ["size_1024"] = cfg.Size1024,
        ["split_uploads"] = cfg.SplitUploads,
        ["dont_overwrite_uploading"] = cfg.DontOverwriteUploading,
    };

    private static string ResolveLangCode(HfsRequestState state, HfsConfig cfg, bool isAdmin)
    {
        var forced = isAdmin ? cfg.AdminLang : cfg.ForceLang;
        if (!string.IsNullOrWhiteSpace(forced))
            return LanguageService.NormalizeCode(forced);

        var header = state.GetHeader("Accept-Language") ?? "";
        foreach (var token in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var code = LanguageService.NormalizeCode(token.Split(';', 2)[0]);
            if (code.Length > 0)
                return code;
        }
        return "en";
    }

    private static string Section(IReadOnlyDictionary<string, string> sections, string name) =>
        sections.GetValueOrDefault(name, "");

    internal static string SafeFaviconUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";
        var s = value.Trim();
        if (s.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return s;
        return s.StartsWith('/') && !s.StartsWith("//", StringComparison.Ordinal) ? s : "";
    }

    private static int FindTagEnd(string html, string tag)
    {
        var start = html.IndexOf(tag, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
            return -1;
        var end = html.IndexOf('>', start + tag.Length);
        return end < 0 ? -1 : end;
    }

    private static string EscapeForScript(string json)
    {
        var sb = new StringBuilder(json.Length);
        foreach (var c in json)
        {
            switch (c)
            {
                case '<': sb.Append("\\u003C"); break;
                case '>': sb.Append("\\u003E"); break;
                case '&': sb.Append("\\u0026"); break;
                case '\u2028': sb.Append("\\u2028"); break;
                case '\u2029': sb.Append("\\u2029"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    private static byte[] Compress(byte[] body)
    {
        using var output = new MemoryStream(body.Length / 2);
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(body, 0, body.Length);
        return output.ToArray();
    }

    private static byte[]? DecodeEmbedded(string resourceName)
    {
        var assembly = typeof(EmbeddedGuiFiles).Assembly;
        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
            return null;
        using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return output.ToArray();
    }

    private static string ComputeEtag(byte[] body) =>
        "\"" + Convert.ToHexString(SHA256.HashData(body))[..16].ToLowerInvariant() + "\"";

    private static bool IsNotModified(HttpContext context, string etag)
    {
        var header = context.Request.Headers.IfNoneMatch.ToString();
        if (header.Length == 0)
            return false;
        foreach (var item in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = item.StartsWith("W/", StringComparison.OrdinalIgnoreCase) ? item[2..] : item;
            if (candidate == "*" || string.Equals(candidate, etag, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static void TrimCache(ConcurrentDictionary<string, byte[]> cache)
    {
        if (cache.Count <= MaxCachedPages)
            return;
        foreach (var key in cache.Keys.Take(cache.Count - MaxCachedPages + 8))
            cache.TryRemove(key, out _);
    }

    private static Task MissingResourceAsync(HttpContext context, string resourceName)
    {
        context.Response.StatusCode = HfsUris.HttpNotFound;
        context.Response.ContentType = "text/plain; charset=utf-8";
        var message = $"Embedded GUI page is missing: {resourceName}. Run scripts/build-web.ps1 to rebuild src/HfsSharp/WebUI/.";
        return context.Response.WriteAsync(message, context.RequestAborted);
    }

    private enum GuiPage
    {
        Admin,
        Frontend,
    }
}
