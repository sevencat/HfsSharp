using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using HfsSharp.Config;

namespace HfsSharp.Http;

public sealed record UpnpPortMapping(
    string RemoteHost,
    int ExternalPort,
    string InternalClient,
    int InternalPort,
    string Protocol,
    string Description,
    bool Enabled);

/// <summary>UPnP IGD gateway abstraction; injectable for local/mock tests.</summary>
public interface IUpnpGateway
{
    string? GatewayIp { get; }
    Task<string?> GetExternalIpAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<UpnpPortMapping>> GetMappingsAsync(CancellationToken cancellationToken = default);
    Task<bool> AddMappingAsync(UpnpPortMapping mapping, CancellationToken cancellationToken = default);
    Task<bool> DeleteMappingAsync(int externalPort, string protocol, CancellationToken cancellationToken = default);
}

/// <summary>Abstraction for discovering an IGD gateway (SSDP first, gateway host fallback).</summary>
public interface IUpnpGatewayDiscovery
{
    Task<IUpnpGateway?> DiscoverAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// HFS-compatible NAT service: builds get_nat state, restores mappings remembered
/// in mapped_port, and creates/removes UPnP mappings for map_port.
/// </summary>
public sealed class UpnpNatService : INatService
{
    private const string MappingDescription = "HFS";
    private readonly HfsConfigService _config;
    private readonly ServerStatusService _serverStatus;
    private readonly IUpnpGatewayDiscovery _discovery;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IUpnpGateway? _gateway;
    private bool _discovered;

    public UpnpNatService(
        HfsConfigService config,
        ServerStatusService serverStatus,
        IUpnpGatewayDiscovery? discovery = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _serverStatus = serverStatus ?? throw new ArgumentNullException(nameof(serverStatus));
        _discovery = discovery ?? new SsdpUpnpGatewayDiscovery();
    }

    public async Task<NatInfo> GetInfoAsync(CancellationToken cancellationToken = default)
    {
        var gateway = await GetGatewayAsync(cancellationToken).ConfigureAwait(false);
        var status = _serverStatus.GetStatus();
        var localIp = _serverStatus.GetIps(includeExternal: false)
            .FirstOrDefault(ip => IPAddress.TryParse(ip, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetwork);
        var internalPort = status.Https.Listening
            ? status.Https.Port
            : status.Http.Listening ? status.Http.Port : (int?)null;
        IReadOnlyList<UpnpPortMapping> mappings = [];
        var mappingsRead = false;
        if (gateway is not null)
        {
            try
            {
                mappings = await gateway.GetMappingsAsync(cancellationToken).ConfigureAwait(false);
                mappingsRead = true;
            }
            catch { /* UPnP enumeration is best-effort */ }
        }

        var mapped = mappings.FirstOrDefault(m =>
            m.Enabled
            && string.Equals(m.InternalClient, localIp, StringComparison.OrdinalIgnoreCase)
            && m.InternalPort == internalPort);
        var remembered = _config.Current.MappedPort;
        if (gateway is not null && mappingsRead && localIp is not null && internalPort is > 0
            && mapped is null && remembered > 0 && !mappings.Any(m => m.ExternalPort == remembered))
        {
            try
            {
                if (await gateway.AddMappingAsync(
                        new UpnpPortMapping("", remembered, localIp, internalPort.Value, "TCP", MappingDescription, true),
                        cancellationToken).ConfigureAwait(false))
                {
                    mappings = await gateway.GetMappingsAsync(cancellationToken).ConfigureAwait(false);
                    mapped = mappings.FirstOrDefault(m =>
                        string.Equals(m.InternalClient, localIp, StringComparison.OrdinalIgnoreCase)
                        && m.InternalPort == internalPort);
                }
            }
            catch { /* mapping restore is best-effort */ }
        }

        string? externalIp = null;
        if (gateway is not null)
        {
            try { externalIp = await gateway.GetExternalIpAsync(cancellationToken).ConfigureAwait(false); }
            catch { /* external IP is best-effort */ }
        }
        var mappedJson = mapped is null ? null : new JsonObject
        {
            ["public"] = new JsonObject
            {
                ["host"] = mapped.RemoteHost,
                ["port"] = mapped.ExternalPort,
            },
            ["private"] = new JsonObject
            {
                ["host"] = mapped.InternalClient,
                ["port"] = mapped.InternalPort,
            },
            ["protocol"] = mapped.Protocol,
            ["description"] = mapped.Description,
            ["enabled"] = mapped.Enabled,
        };
        var proto = status.Https.Listening ? "https" : status.Http.Listening ? "http" : "";
        return new NatInfo(
            gateway is not null,
            localIp,
            gateway?.GatewayIp,
            externalIp,
            mappedJson,
            mappings.Any(m => m.InternalClient == localIp && m.InternalPort == 80 && m.ExternalPort == 80),
            internalPort,
            mapped?.ExternalPort,
            proto);
    }

    public Task<IReadOnlyList<string>> GetPublicIpsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public async Task<PortMappingResult> MapPortAsync(
        int? external,
        int? internalPort,
        CancellationToken cancellationToken = default)
    {
        var gateway = await GetGatewayAsync(cancellationToken).ConfigureAwait(false);
        if (gateway is null)
            return PortMappingResult.Fail(HfsUris.HttpServiceUnavailable, "upnp failed");
        var info = await GetInfoAsync(cancellationToken).ConfigureAwait(false);
        if (info.InternalPort is null)
            return PortMappingResult.Fail(HfsUris.HttpFailedDependency, "no internal port");
        if (string.IsNullOrEmpty(info.LocalIp))
            return PortMappingResult.Fail(HfsUris.HttpFailedDependency, "no local ip");

        var targetInternal = internalPort ?? info.InternalPort.Value;
        var targetExternal = external ?? 0;
        try
        {
            if (info.ExternalPort is { } oldExternal && oldExternal != targetExternal)
                await gateway.DeleteMappingAsync(oldExternal, "TCP", cancellationToken).ConfigureAwait(false);
            if (targetExternal == 0)
            {
                _config.SetValue("mapped_port", System.Text.Json.JsonDocument.Parse("0").RootElement.Clone());
                return PortMappingResult.Ok();
            }
            var added = await gateway.AddMappingAsync(
                new UpnpPortMapping("", targetExternal, info.LocalIp, targetInternal, "TCP", MappingDescription, true),
                cancellationToken).ConfigureAwait(false);
            if (!added)
                return PortMappingResult.Fail(HfsUris.HttpServerError, "Port not available");
            _config.SetValue("mapped_port",
                System.Text.Json.JsonDocument.Parse(targetExternal.ToString(System.Globalization.CultureInfo.InvariantCulture)).RootElement.Clone());
            return PortMappingResult.Ok();
        }
        catch (HttpRequestException)
        {
            return PortMappingResult.Fail(HfsUris.HttpServerError, "Port not available");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return PortMappingResult.Fail(HfsUris.HttpServerError, "Port not available");
        }
        catch (Exception error)
        {
            var message = error.Message.Contains("718", StringComparison.Ordinal)
                ? "Port not available"
                : error.Message;
            return PortMappingResult.Fail(HfsUris.HttpServerError, message);
        }
    }

    private async Task<IUpnpGateway?> GetGatewayAsync(CancellationToken cancellationToken)
    {
        if (_discovered)
            return _gateway;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_discovered)
            {
                try { _gateway = await _discovery.DiscoverAsync(cancellationToken).ConfigureAwait(false); }
                catch { _gateway = null; }
                _discovered = true;
            }
            return _gateway;
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>SSDP/UPnP SOAP gateway implementation using only AOT-safe BCL APIs.</summary>
public sealed class SsdpUpnpGatewayDiscovery : IUpnpGatewayDiscovery
{
    private readonly TimeSpan _timeout;
    private readonly Func<HttpClient> _clientFactory;

    public SsdpUpnpGatewayDiscovery(TimeSpan? timeout = null, Func<HttpClient>? clientFactory = null)
    {
        _timeout = timeout ?? TimeSpan.FromSeconds(2);
        _clientFactory = clientFactory ?? (() => new HttpClient { Timeout = TimeSpan.FromSeconds(5) });
    }

    public async Task<IUpnpGateway?> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        var location = await DiscoverLocationAsync(cancellationToken).ConfigureAwait(false);
        if (location is not null)
        {
            var gateway = await UpnpGateway.TryCreateAsync(location, _clientFactory(), cancellationToken).ConfigureAwait(false);
            if (gateway is not null)
                return gateway;
        }
        foreach (var host in GatewayHosts())
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_timeout);
            var gateway = await UpnpGateway.TryCreateAsync(
                "http://" + host + "/rootDesc.xml", _clientFactory(), timeout.Token).ConfigureAwait(false);
            if (gateway is not null)
                return gateway;
        }
        return null;
    }

    private async Task<string?> DiscoverLocationAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var udp = new UdpClient();
            udp.Client.ReceiveTimeout = (int)_timeout.TotalMilliseconds;
            var request = Encoding.ASCII.GetBytes(
                "M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\n" +
                "MAN: \"ssdp:discover\"\r\nMX: 1\r\nST: urn:schemas-upnp-org:device:InternetGatewayDevice:1\r\n\r\n");
            await udp.SendAsync(request, new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900), cancellationToken)
                .ConfigureAwait(false);
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timer.CancelAfter(_timeout);
            while (!timer.IsCancellationRequested)
            {
                var task = udp.ReceiveAsync(timer.Token);
                var response = await task.ConfigureAwait(false);
                var text = Encoding.ASCII.GetString(response.Buffer);
                foreach (var line in text.Split('\n'))
                {
                    if (line.StartsWith("LOCATION:", StringComparison.OrdinalIgnoreCase))
                        return line["LOCATION:".Length..].Trim().TrimEnd('\r');
                }
            }
        }
        catch { /* SSDP may be blocked by the host or network */ }
        return null;
    }

    private static IReadOnlyList<string> GatewayHosts()
    {
        var hosts = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                    continue;
                foreach (var gateway in ni.GetIPProperties().GatewayAddresses)
                {
                    if (gateway.Address.AddressFamily == AddressFamily.InterNetwork)
                        hosts.Add(gateway.Address.ToString());
                }
            }
        }
        catch { }
        return hosts;
    }
}

/// <summary>SOAP client for a discovered IGD device description.</summary>
public sealed class UpnpGateway : IUpnpGateway
{
    private const string IpConnection = "WANIPConnection";
    private readonly HttpClient _http;
    private readonly Uri _control;

    private UpnpGateway(HttpClient http, Uri control, string? gatewayIp)
    {
        _http = http;
        _control = control;
        GatewayIp = gatewayIp;
    }

    public string? GatewayIp { get; }

    public static async Task<UpnpGateway?> TryCreateAsync(
        string descriptionUrl,
        HttpClient http,
        CancellationToken cancellationToken)
    {
        try
        {
            var text = await http.GetStringAsync(descriptionUrl, cancellationToken).ConfigureAwait(false);
            var document = XDocument.Parse(text);
            var ns = document.Root?.Name.NamespaceName ?? "urn:schemas-upnp-org:device-1-0";
            var baseUrl = document.Descendants(XName.Get("URLBase", ns)).FirstOrDefault()?.Value?.Trim();
            var location = new Uri(descriptionUrl);
            var control = document.Descendants(XName.Get("service", ns))
                .Where(service => (service.Element(XName.Get("serviceType", ns))?.Value ?? "")
                    .Contains(IpConnection, StringComparison.OrdinalIgnoreCase)
                    || (service.Element(XName.Get("serviceType", ns))?.Value ?? "")
                    .Contains("WANPPPConnection", StringComparison.OrdinalIgnoreCase))
                .Select(service => service.Element(XName.Get("controlURL", ns))?.Value?.Trim())
                .FirstOrDefault(value => !string.IsNullOrEmpty(value));
            if (string.IsNullOrEmpty(control))
                return null;
            var controlUri = new Uri(new Uri(string.IsNullOrEmpty(baseUrl) ? location.GetLeftPart(UriPartial.Authority) : baseUrl), control);
            var gatewayIp = location.Host;
            return new UpnpGateway(http, controlUri, gatewayIp);
        }
        catch
        {
            return null;
        }
    }

    public async Task<string?> GetExternalIpAsync(CancellationToken cancellationToken)
    {
        var response = await SoapAsync("GetExternalIPAddress", [], cancellationToken).ConfigureAwait(false);
        return response?.Descendants().FirstOrDefault(e => e.Name.LocalName == "NewExternalIPAddress")?.Value;
    }

    public async Task<IReadOnlyList<UpnpPortMapping>> GetMappingsAsync(CancellationToken cancellationToken)
    {
        var result = new List<UpnpPortMapping>();
        for (var index = 0; index < 512; index++)
        {
            XElement? response;
            try
            {
                response = await SoapAsync("GetGenericPortMappingEntry",
                    [new KeyValuePair<string, string>("NewPortMappingIndex", index.ToString(System.Globalization.CultureInfo.InvariantCulture))],
                    cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                break; // UPnP error 713 means there are no more entries
            }
            if (response is null)
                break;
            var values = response.Descendants().ToDictionary(e => e.Name.LocalName, e => e.Value);
            if (!values.TryGetValue("NewExternalPort", out var externalText)
                || !int.TryParse(externalText, out var externalPort))
                break;
            _ = int.TryParse(values.GetValueOrDefault("NewInternalPort"), out var internalPort);
            result.Add(new UpnpPortMapping(
                values.GetValueOrDefault("NewRemoteHost") ?? "",
                externalPort,
                values.GetValueOrDefault("NewInternalClient") ?? "",
                internalPort,
                values.GetValueOrDefault("NewProtocol") ?? "TCP",
                values.GetValueOrDefault("NewPortMappingDescription") ?? "",
                values.GetValueOrDefault("NewEnabled") is "1" or "true"));
        }
        return result;
    }

    public async Task<bool> AddMappingAsync(UpnpPortMapping mapping, CancellationToken cancellationToken)
    {
        var response = await SoapAsync("AddPortMapping",
        [
            new("NewRemoteHost", mapping.RemoteHost),
            new("NewExternalPort", mapping.ExternalPort.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("NewProtocol", mapping.Protocol),
            new("NewInternalPort", mapping.InternalPort.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("NewInternalClient", mapping.InternalClient),
            new("NewEnabled", mapping.Enabled ? "1" : "0"),
            new("NewPortMappingDescription", mapping.Description),
            new("NewLeaseDuration", "0"),
        ], cancellationToken).ConfigureAwait(false);
        return response is not null;
    }

    public async Task<bool> DeleteMappingAsync(int externalPort, string protocol, CancellationToken cancellationToken)
    {
        var response = await SoapAsync("DeletePortMapping",
        [
            new("NewRemoteHost", ""),
            new("NewExternalPort", externalPort.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("NewProtocol", protocol),
        ], cancellationToken).ConfigureAwait(false);
        return response is not null;
    }

    private async Task<XElement?> SoapAsync(
        string action,
        IEnumerable<KeyValuePair<string, string>> arguments,
        CancellationToken cancellationToken)
    {
        var body = new StringBuilder();
        body.Append("<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" ")
            .Append("s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body><u:")
            .Append(action).Append(" xmlns:u=\"urn:schemas-upnp-org:service:").Append(IpConnection).Append(":1\">");
        foreach (var (name, value) in arguments)
            body.Append('<').Append(name).Append('>').Append(System.Net.WebUtility.HtmlEncode(value))
                .Append("</").Append(name).Append('>');
        body.Append("</u:").Append(action).Append("></s:Body></s:Envelope>");

        using var request = new HttpRequestMessage(HttpMethod.Post, _control);
        request.Headers.TryAddWithoutValidation("SOAPACTION", $"\"urn:schemas-upnp-org:service:{IpConnection}:1#{action}\"");
        request.Content = new StringContent(body.ToString(), Encoding.UTF8, "text/xml");
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return null;
        var document = XDocument.Parse(text);
        if (document.Descendants().Any(e => e.Name.LocalName == "UPnPError"))
            throw new InvalidOperationException("UPnP error " + document.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "errorCode")?.Value);
        return document.Descendants().FirstOrDefault(e => e.Name.LocalName == action + "Response");
    }
}
