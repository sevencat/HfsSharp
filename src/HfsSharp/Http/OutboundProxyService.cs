using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using HfsSharp.Config;

namespace HfsSharp.Http;

/// <summary>Sanitized snapshot of outbound_proxy / outbound_interface settings.</summary>
public sealed record OutboundProxyDiagnostics(
    string Proxy,
    string ProxyHost,
    string ProxyScheme,
    bool ProxyConfigured,
    bool ProxyValid,
    string ProxyError,
    string OutboundInterface,
    bool InterfaceValid,
    string InterfaceError,
    bool FromWindows);

/// <summary>Result of an active HTTP probe through the configured outbound client.</summary>
public sealed record OutboundProxyTestResult(
    bool Success,
    string Url,
    int StatusCode,
    long ElapsedMs,
    string Error);

/// <summary>
/// Applies HFS's outbound_proxy and outbound_interface settings to outbound HTTP clients
/// and exposes configuration diagnostics. Mirrors src/outboundProxy.ts.
/// </summary>
public sealed class OutboundProxyService
{
    private static readonly Regex UrlCredentials = new(
        @"^([a-zA-Z][a-zA-Z0-9+.-]*://)([^/@\s]*@)",
        RegexOptions.CultureInvariant);
    private static readonly Regex HttpProxyScheme = new(
        @"(^|=)https?://",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly HfsConfigService _config;
    private readonly Action<string>? _log;
    private readonly Func<HttpMessageHandler>? _handlerFactory;
    private readonly string _defaultTestUrl;
    private readonly TimeSpan _testTimeout;
    private bool _proxyFromWindows;

    public OutboundProxyService(
        HfsConfigService config,
        Action<string>? log = null,
        Func<HttpMessageHandler>? handlerFactory = null,
        string defaultTestUrl = "https://google.com",
        TimeSpan? testTimeout = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _log = log;
        _handlerFactory = handlerFactory;
        _defaultTestUrl = defaultTestUrl;
        _testTimeout = testTimeout ?? TimeSpan.FromSeconds(9);
    }

    /// <summary>Validates an HTTP(S) proxy URL. Empty is valid and means no proxy.</summary>
    public static bool TryParseProxy(string value, out Uri? uri, out string error)
    {
        uri = null;
        error = "";
        if (string.IsNullOrWhiteSpace(value))
            return true;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var parsed)
            || parsed.Scheme is not ("http" or "https")
            || string.IsNullOrEmpty(parsed.Host))
        {
            error = "Invalid proxy URL";
            return false;
        }
        uri = parsed;
        return true;
    }

    /// <summary>Validates outbound_interface as an IP address. Empty means automatic.</summary>
    public static bool TryParseInterface(string value, out IPAddress? address, out string error)
    {
        address = null;
        error = "";
        if (string.IsNullOrWhiteSpace(value))
            return true;
        if (!IPAddress.TryParse(value.Trim(), out var parsed))
        {
            error = "Invalid outbound interface IP";
            return false;
        }
        address = parsed;
        return true;
    }

    /// <summary>Ports HFS's parseWindowsProxy (src/outboundProxy.ts).</summary>
    public static string? ParseWindowsProxy(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var entries = value.Split([';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(x => !x.Contains("://", StringComparison.Ordinal) || HttpProxyScheme.IsMatch(x))
            .ToList();
        string? ForProtocol(string protocol) => entries
            .FirstOrDefault(x => x.StartsWith(protocol + "=", StringComparison.OrdinalIgnoreCase))?[(protocol.Length + 1)..];
        var address = ForProtocol("https")
            ?? entries.FirstOrDefault(x => !x.Contains('='))
            ?? ForProtocol("http");
        if (string.IsNullOrWhiteSpace(address))
            return null;
        return address.Contains("://", StringComparison.Ordinal) ? address : "http://" + address;
    }

    /// <summary>
    /// Reads the Windows system proxy on first startup without a persisted configuration.
    /// Logs only the host so credentials are never written to the log.
    /// </summary>
    public bool TryDetectWindowsProxy()
    {
        if (!OperatingSystem.IsWindows() || !string.IsNullOrWhiteSpace(_config.Current.OutboundProxy))
            return false;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
            if (key is null)
                return false;
            var enable = key.GetValue("ProxyEnable")?.ToString();
            if (!int.TryParse(enable, out var enabled) || enabled == 0)
                return false;
            var server = key.GetValue("ProxyServer")?.ToString()?.Trim();
            var url = ParseWindowsProxy(server ?? "");
            if (url is null || !TryParseProxy(url, out var parsed, out _))
                return false;
            _config.Update(c => c with { OutboundProxy = url });
            _proxyFromWindows = true;
            _log?.Invoke("Detected proxy " + (parsed?.Host ?? ""));
            return true;
        }
        catch (Exception ex)
        {
            _log?.Invoke("Cannot read Windows proxy settings: " + ex.Message);
            return false;
        }
    }

    /// <summary>Creates a handler honoring the current proxy and bound local interface.</summary>
    public HttpMessageHandler CreateHandler(int? addressFamily = null, bool allowAutoRedirect = true)
    {
        if (_handlerFactory is not null)
            return _handlerFactory();

        var cfg = _config.Current;
        TryParseProxy(cfg.OutboundProxy, out var proxyUri, out _);
        TryParseInterface(cfg.OutboundInterface, out var localAddress, out _);
        var handler = new SocketsHttpHandler
        {
            UseProxy = proxyUri is not null,
            Proxy = proxyUri is not null ? CreateWebProxy(proxyUri) : null,
            AllowAutoRedirect = allowAutoRedirect,
            ConnectTimeout = TimeSpan.FromSeconds(15),
        };
        if (localAddress is not null || addressFamily is not null)
        {
            var wantedFamily = addressFamily is null
                ? (AddressFamily?)null
                : addressFamily == 6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
            handler.ConnectCallback = async (context, ct) =>
            {
                IPAddress address;
                if (IPAddress.TryParse(context.DnsEndPoint.Host, out var direct))
                    address = direct;
                else
                {
                    var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct).ConfigureAwait(false);
                    address = addresses.FirstOrDefault(x =>
                        (wantedFamily is null || x.AddressFamily == wantedFamily.Value)
                        && (localAddress is null || x.AddressFamily == localAddress.AddressFamily))
                        ?? throw new SocketException((int)SocketError.AddressFamilyNotSupported);
                }
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    if (localAddress is not null)
                        socket.Bind(new IPEndPoint(localAddress, 0));
                    await socket.ConnectAsync(address, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }
        return handler;
    }

    public HttpClient CreateClient(int? addressFamily = null) =>
        new(CreateHandler(addressFamily), disposeHandler: true);

    public OutboundProxyDiagnostics GetDiagnostics()
    {
        var cfg = _config.Current;
        var proxyValid = TryParseProxy(cfg.OutboundProxy, out var proxyUri, out var proxyError);
        var interfaceValid = TryParseInterface(cfg.OutboundInterface, out _, out var interfaceError);
        var proxyHost = proxyUri is null
            ? ""
            : proxyUri.Host + (proxyUri.IsDefaultPort ? "" : ":" + proxyUri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return new OutboundProxyDiagnostics(
            Proxy: SanitizeUrl(cfg.OutboundProxy),
            ProxyHost: proxyHost,
            ProxyScheme: proxyUri?.Scheme ?? "",
            ProxyConfigured: !string.IsNullOrWhiteSpace(cfg.OutboundProxy),
            ProxyValid: proxyValid,
            ProxyError: proxyError,
            OutboundInterface: cfg.OutboundInterface,
            InterfaceValid: interfaceValid,
            InterfaceError: interfaceError,
            FromWindows: _proxyFromWindows && !string.IsNullOrWhiteSpace(cfg.OutboundProxy));
    }

    /// <summary>Probes a URL through the configured outbound client without following redirects.</summary>
    public async Task<OutboundProxyTestResult> TestAsync(
        string? url = null, CancellationToken cancellationToken = default)
    {
        var target = string.IsNullOrWhiteSpace(url) ? _defaultTestUrl : url.Trim();
        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            return new OutboundProxyTestResult(false, SanitizeUrl(target), 0, 0, "Invalid URL");
        }

        var sw = Stopwatch.StartNew();
        try
        {
            using var client = new HttpClient(CreateHandler(allowAutoRedirect: false), disposeHandler: true)
            {
                Timeout = _testTimeout,
            };
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            sw.Stop();
            var status = (int)response.StatusCode;
            return new OutboundProxyTestResult(
                status < 400,
                SanitizeUrl(target),
                status,
                sw.ElapsedMilliseconds,
                status < 400 ? "" : "HTTP " + status.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            sw.Stop();
            var message = Redact(ex.Message);
            if (ex.InnerException is { } inner)
            {
                var innerMessage = Redact(inner.Message);
                if (innerMessage.Length > 0 && !message.Contains(innerMessage, StringComparison.Ordinal))
                    message += ": " + innerMessage;
            }
            return new OutboundProxyTestResult(false, SanitizeUrl(target), 0, sw.ElapsedMilliseconds, message);
        }
    }

    public static string SanitizeUrl(string url)
    {
        if (string.IsNullOrEmpty(url))
            return url;
        var match = UrlCredentials.Match(url);
        return match.Success ? match.Groups[1].Value + "[redacted]@" + url[match.Length..] : url;
    }

    private string Redact(string message)
    {
        if (string.IsNullOrEmpty(message))
            return "";
        var proxy = _config.Current.OutboundProxy;
        if (!string.IsNullOrEmpty(proxy))
        {
            var userInfo = Uri.TryCreate(proxy, UriKind.Absolute, out var uri) ? uri.UserInfo : "";
            if (userInfo.Length > 0)
            {
                var at = userInfo.IndexOf(':');
                var user = at < 0 ? userInfo : userInfo[..at];
                var pass = at < 0 ? "" : userInfo[(at + 1)..];
                foreach (var secret in new[] { userInfo, Uri.UnescapeDataString(userInfo), pass, Uri.UnescapeDataString(pass) })
                    if (secret.Length >= 2)
                        message = message.Replace(secret, "[redacted]", StringComparison.Ordinal);
                if (user.Length >= 2)
                    message = message.Replace(Uri.UnescapeDataString(user), "[redacted]", StringComparison.Ordinal);
            }
        }
        return UrlCredentials.Replace(message, "$1[redacted]@");
    }

    private static WebProxy CreateWebProxy(Uri proxyUri)
    {
        var address = new UriBuilder(proxyUri) { UserName = "", Password = "" }.Uri;
        var proxy = new WebProxy(address)
        {
            BypassProxyOnLocal = false,
            UseDefaultCredentials = false,
        };
        if (proxyUri.UserInfo.Length > 0)
        {
            var colon = proxyUri.UserInfo.IndexOf(':');
            var user = colon < 0 ? proxyUri.UserInfo : proxyUri.UserInfo[..colon];
            var password = colon < 0 ? "" : proxyUri.UserInfo[(colon + 1)..];
            proxy.Credentials = new NetworkCredential(Uri.UnescapeDataString(user), Uri.UnescapeDataString(password));
        }
        return proxy;
    }
}
