using System.Net;
using System.Text.Json;
using HfsSharp.Config;
using HfsSharp.Http;
using HfsSharp.Storage;
using Xunit;

namespace HfsSharp.Tests;

public sealed class ServerStatusServiceTests : IDisposable
{
    private readonly string _dir;
    private readonly HfsStore _store;
    private readonly HfsConfigService _config;
    private readonly ServerStatusService _service;
    private ConfigPortStatus _port = new(true, false, 8080, -1);

    public ServerStatusServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-server-status-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _store = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        _config = new HfsConfigService(_store);
        _service = new ServerStatusService(_config, () => _port)
        {
            Interfaces = () =>
            [
                new NetworkInterfaceAddress("lo", IPAddress.Loopback, true),
                new NetworkInterfaceAddress("Ethernet", IPAddress.Parse("192.168.1.10"), false),
                new NetworkInterfaceAddress("LAN 2", IPAddress.Parse("10.0.0.5"), false),
                new NetworkInterfaceAddress("vEthernet (WSL)", IPAddress.Parse("172.20.0.1"), false),
                new NetworkInterfaceAddress("Ethernet", IPAddress.Parse("169.254.10.2"), false),
                new NetworkInterfaceAddress("Ethernet", IPAddress.Parse("2001:db8::1"), false),
                new NetworkInterfaceAddress("Ethernet", IPAddress.Parse("fe80::1"), false),
            ],
        };
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private void SetConfig(string key, string raw) => _config.SetValue(key, Json(raw));

    [Fact]
    public void GetIps_Filters_Internal_Virtual_LinkLocal_And_Sorts_IPv4_First()
    {
        Assert.Equal(
            ["192.168.1.10", "10.0.0.5", "2001:db8::1"],
            _service.GetIps());

        _service.ExternalIp = () => "203.0.113.7";
        Assert.DoesNotContain("203.0.113.7", _service.GetIps(includeExternal: false));
        Assert.Equal(
            ["192.168.1.10", "10.0.0.5", "203.0.113.7", "2001:db8::1"],
            _service.GetIps());
    }

    [Theory]
    [InlineData("\"0.0.0.0\"", new[] { "192.168.1.10", "10.0.0.5" })]
    [InlineData("\"::\"", new[] { "2001:db8::1" })]
    public void GetIps_Respects_ListenInterface_Family(string listen, string[] expected)
    {
        SetConfig("listen_interface", listen);
        Assert.Equal(expected, _service.GetIps(includeExternal: false));
    }

    [Fact]
    public void GetUrls_Omits_Default_Ports_And_Brackets_IPv6()
    {
        _port = new ConfigPortStatus(true, true, 80, 443);
        var urls = _service.GetUrls();
        Assert.Equal(
            ["http://192.168.1.10", "http://10.0.0.5", "http://[2001:db8::1]"],
            urls["http"]!.AsArray().Select(node => node!.GetValue<string>()));
        Assert.Equal(
            ["https://192.168.1.10", "https://10.0.0.5", "https://[2001:db8::1]"],
            urls["https"]!.AsArray().Select(node => node!.GetValue<string>()));

        _port = new ConfigPortStatus(false, true, 8080, 8443);
        var httpsOnly = _service.GetUrls();
        Assert.Empty(httpsOnly["http"]!.AsArray());
        Assert.Equal("https://192.168.1.10:8443", httpsOnly["https"]![0]!.GetValue<string>());
    }

    [Fact]
    public void GetUrls_Uses_Specific_ListenInterface()
    {
        SetConfig("listen_interface", "\"127.0.0.1\"");
        var urls = _service.GetUrls();
        Assert.Equal(["http://127.0.0.1:8080"], urls["http"]!.AsArray().Select(node => node!.GetValue<string>()));
        Assert.Empty(urls["https"]!.AsArray());
    }

    [Fact]
    public void GetBaseUrlOrDefault_Applies_Config_Https_ExternalIp_And_MappedPort()
    {
        SetConfig("base_url", "\"https://files.example.com/sub\"");
        Assert.Equal("https://files.example.com/sub", _service.GetBaseUrlOrDefault());

        SetConfig("base_url", "\"\"");
        Assert.Equal("http://192.168.1.10:8080", _service.GetBaseUrlOrDefault());

        _port = new ConfigPortStatus(true, true, 8080, 443);
        Assert.Equal("https://192.168.1.10", _service.GetBaseUrlOrDefault());

        _service.ExternalIp = () => "203.0.113.7";
        Assert.Equal("https://203.0.113.7", _service.GetBaseUrlOrDefault());

        SetConfig("mapped_port", "8443");
        Assert.Equal("https://203.0.113.7:8443", _service.GetBaseUrlOrDefault());
    }

    [Fact]
    public void GetBaseUrlOrDefault_Falls_Back_To_Localhost_When_No_Ip_Found()
    {
        _service.Interfaces = () => [];
        _port = new ConfigPortStatus(true, false, 80, -1);
        Assert.Equal("http://localhost", _service.GetBaseUrlOrDefault());
    }

    [Fact]
    public void GetStatus_Exposes_Ports_And_Https_Error_And_Reflects_Config_Changes()
    {
        _port = new ConfigPortStatus(true, false, 8080, 8443, "bad private key");
        var status = _service.GetStatus();
        Assert.True(status.Http.Listening);
        Assert.Equal(8080, status.Http.Port);
        Assert.Equal(80, status.Http.ConfiguredPort);
        Assert.False(status.Https.Listening);
        Assert.Equal(8443, status.Https.Port);
        Assert.Equal("bad private key", status.Https.Error);
        Assert.Equal("bad private key", status.Https.ToJson()["error"]!.GetValue<string>());

        SetConfig("port", "9000");
        var updated = _service.GetStatus();
        Assert.Equal(9000, updated.Http.ConfiguredPort);
    }
}
