using System.Net;
using System.Text;
using System.Text.Json;
using HfsSharp.Config;
using HfsSharp.Http;
using HfsSharp.Storage;
using Xunit;

namespace HfsSharp.Tests;

public sealed class UpnpNatServiceTests : IDisposable
{
    private readonly string _dir;
    private readonly HfsStore _store;
    private readonly HfsConfigService _config;
    private readonly ServerStatusService _status;
    private readonly FakeGateway _gateway = new();
    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    public UpnpNatServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-upnp-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _store = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        _config = new HfsConfigService(_store);
        _status = new ServerStatusService(_config, () => new ConfigPortStatus(true, false, 8080, -1))
        {
            Interfaces = () => [new NetworkInterfaceAddress("eth0", IPAddress.Parse("192.168.1.10"), false)],
        };
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private UpnpNatService CreateService(IUpnpGateway? gateway = null) =>
        new(_config, _status, new FakeDiscovery(gateway ?? _gateway));

    [Fact]
    public async Task GetInfo_Reports_Gateway_Mapping_And_Listener_State()
    {
        _gateway.Mappings.Add(new UpnpPortMapping("", 8080, "192.168.1.10", 8080, "TCP", "HFS", true));
        var info = await CreateService().GetInfoAsync();

        Assert.True(info.Upnp);
        Assert.Equal("192.168.1.10", info.LocalIp);
        Assert.Equal("192.168.1.1", info.GatewayIp);
        Assert.Equal("203.0.113.5", info.ExternalIp);
        Assert.Equal(8080, info.InternalPort);
        Assert.Equal(8080, info.ExternalPort);
        Assert.Equal("http", info.Proto);
        Assert.Equal(8080, info.Mapped!["private"]!["port"]!.GetValue<int>());
        Assert.Equal(8080, info.Mapped["public"]!["port"]!.GetValue<int>());
        Assert.False(info.Mapped80);
    }

    [Fact]
    public async Task MapPort_Creates_And_Removes_Mapping_And_Remembers_Port()
    {
        var service = CreateService();
        var added = await service.MapPortAsync(8888, null);
        Assert.True(added.Success);
        var mapping = Assert.Single(_gateway.Added);
        Assert.Equal(8888, mapping.ExternalPort);
        Assert.Equal(8080, mapping.InternalPort);
        Assert.Equal("192.168.1.10", mapping.InternalClient);
        Assert.Equal("HFS", mapping.Description);
        Assert.Equal(8888, _config.Current.MappedPort);

        var removed = await service.MapPortAsync(0, null);
        Assert.True(removed.Success);
        Assert.Equal(8888, Assert.Single(_gateway.Deleted));
        Assert.Equal(0, _config.Current.MappedPort);
    }

    [Fact]
    public async Task MapPort_Replaces_Existing_Mapping_When_Port_Changes()
    {
        _gateway.Mappings.Add(new UpnpPortMapping("", 8080, "192.168.1.10", 8080, "TCP", "HFS", true));
        var service = CreateService();
        var result = await service.MapPortAsync(9000, null);
        Assert.True(result.Success);
        Assert.Equal(8080, Assert.Single(_gateway.Deleted));
        Assert.Equal(9000, Assert.Single(_gateway.Added).ExternalPort);
    }

    [Fact]
    public async Task MapPort_Maps_Errors_To_Hfs_Status_Codes()
    {
        var noGateway = new UpnpNatService(_config, _status, new FakeDiscovery(null));
        var unavailable = await noGateway.MapPortAsync(8080, null);
        Assert.False(unavailable.Success);
        Assert.Equal(HfsUris.HttpServiceUnavailable, unavailable.StatusCode);
        Assert.Equal("upnp failed", unavailable.Message);

        _gateway.AddResult = _ => false;
        var refused = await CreateService().MapPortAsync(8080, null);
        Assert.False(refused.Success);
        Assert.Equal(HfsUris.HttpServerError, refused.StatusCode);
        Assert.Equal("Port not available", refused.Message);

        _gateway.AddResult = _ => throw new InvalidOperationException("UPnP error 718");
        var busy = await CreateService().MapPortAsync(8080, null);
        Assert.False(busy.Success);
        Assert.Equal("Port not available", busy.Message);
    }

    [Fact]
    public async Task GetInfo_Restores_Remembered_Mapping_After_Router_Forgets_It()
    {
        _config.SetValue("mapped_port", Json("9000"));
        var service = CreateService();
        var info = await service.GetInfoAsync();
        Assert.Equal(9000, Assert.Single(_gateway.Added).ExternalPort);
        Assert.Equal(9000, info.ExternalPort);
        Assert.Equal("HFS", _gateway.Mappings[0].Description);
    }

    [Fact]
    public async Task UpnpGateway_Parses_Description_And_Soap_Responses()
    {
        using var client = new HttpClient(new SoapHandler());
        var gateway = await UpnpGateway.TryCreateAsync("http://192.168.1.1/rootDesc.xml", client, CancellationToken.None);
        Assert.NotNull(gateway);
        Assert.Equal("192.168.1.1", gateway.GatewayIp);
        Assert.Equal("203.0.113.5", await gateway.GetExternalIpAsync(CancellationToken.None));
        var mappings = await gateway.GetMappingsAsync(CancellationToken.None);
        var mapping = Assert.Single(mappings);
        Assert.Equal(8080, mapping.ExternalPort);
        Assert.Equal(8080, mapping.InternalPort);
        Assert.Equal("192.168.1.10", mapping.InternalClient);
        Assert.True(mapping.Enabled);
        Assert.True(await gateway.AddMappingAsync(mapping, CancellationToken.None));
        Assert.True(await gateway.DeleteMappingAsync(8080, "TCP", CancellationToken.None));
    }

    private sealed class FakeDiscovery(IUpnpGateway? gateway) : IUpnpGatewayDiscovery
    {
        public Task<IUpnpGateway?> DiscoverAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(gateway);
    }

    private sealed class FakeGateway : IUpnpGateway
    {
        public string? GatewayIp => "192.168.1.1";
        public List<UpnpPortMapping> Mappings { get; } = [];
        public List<UpnpPortMapping> Added { get; } = [];
        public List<int> Deleted { get; } = [];
        public Func<UpnpPortMapping, bool> AddResult { get; set; } = _ => true;

        public Task<string?> GetExternalIpAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>("203.0.113.5");

        public Task<IReadOnlyList<UpnpPortMapping>> GetMappingsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<UpnpPortMapping>>(Mappings);

        public Task<bool> AddMappingAsync(UpnpPortMapping mapping, CancellationToken cancellationToken = default)
        {
            if (!AddResult(mapping))
                return Task.FromResult(false);
            Added.Add(mapping);
            Mappings.RemoveAll(m => m.ExternalPort == mapping.ExternalPort);
            Mappings.Add(mapping);
            return Task.FromResult(true);
        }

        public Task<bool> DeleteMappingAsync(int externalPort, string protocol, CancellationToken cancellationToken = default)
        {
            Deleted.Add(externalPort);
            Mappings.RemoveAll(m => m.ExternalPort == externalPort);
            return Task.FromResult(true);
        }
    }

    private sealed class SoapHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
                return Text("""
                <?xml version="1.0"?>
                <root xmlns="urn:schemas-upnp-org:device-1-0">
                  <URLBase>http://192.168.1.1/</URLBase>
                  <device><serviceList><service>
                    <serviceType>urn:schemas-upnp-org:service:WANIPConnection:1</serviceType>
                    <controlURL>/upnp/control/WANIPConn1</controlURL>
                  </service></serviceList></device>
                </root>
                """);
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            foreach (var action in new[]
                     {
                         "GetExternalIPAddress", "GetGenericPortMappingEntry",
                         "AddPortMapping", "DeletePortMapping",
                     })
            {
                if (!body.Contains(action, StringComparison.Ordinal))
                    continue;
                if (action == "GetGenericPortMappingEntry" && body.Contains("<NewPortMappingIndex>1<", StringComparison.Ordinal))
                    return Text(Soap("GetGenericPortMappingEntry", "<UPnPError><errorCode>713</errorCode></UPnPError>"));
                if (action == "GetExternalIPAddress")
                    return Text(Soap(action, "<NewExternalIPAddress>203.0.113.5</NewExternalIPAddress>"));
                if (action == "GetGenericPortMappingEntry")
                    return Text(Soap(action,
                        "<NewRemoteHost></NewRemoteHost><NewExternalPort>8080</NewExternalPort>" +
                        "<NewProtocol>TCP</NewProtocol><NewInternalPort>8080</NewInternalPort>" +
                        "<NewInternalClient>192.168.1.10</NewInternalClient><NewEnabled>1</NewEnabled>" +
                        "<NewPortMappingDescription>HFS</NewPortMappingDescription>"));
                return Text(Soap(action, ""));
            }
            return Text(Soap("Unknown", ""));
        }

        private static HttpResponseMessage Text(string text) =>
            new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "text/xml") };

        private static string Soap(string action, string inner) =>
            "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\">" +
            "<s:Body><u:" + action + "Response xmlns:u=\"urn:schemas-upnp-org:service:WANIPConnection:1\">" +
            inner + "</u:" + action + "Response></s:Body></s:Envelope>";
    }
}
