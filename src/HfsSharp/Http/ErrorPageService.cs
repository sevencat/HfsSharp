using HfsSharp.Config;

namespace HfsSharp.Http;

/// <summary>Renders HFS error pages with the active custom.html sections.</summary>
public sealed class ErrorPageService
{
    private readonly HfsConfigService _config;
    private readonly CustomHtmlService _customHtml;

    public ErrorPageService(HfsConfigService config, CustomHtmlService customHtml)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _customHtml = customHtml ?? throw new ArgumentNullException(nameof(customHtml));
    }

    public Task SendAsync(HttpContext context, HfsRequestState state, int status)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(state);

        var cfg = _config.Current;
        var title = string.IsNullOrWhiteSpace(cfg.Title) ? "HFS" : cfg.Title;
        var favicon = EmbeddedGuiFiles.SafeFaviconUrl(cfg.Favicon);
        return HfsErrorPages.SendAsync(
            context, status, state.RevProxyPath, title, favicon, _customHtml.GetActiveSections());
    }
}
