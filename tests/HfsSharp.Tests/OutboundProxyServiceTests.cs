using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using HfsSharp.Config;
using HfsSharp.Http;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HfsSharp.Tests;

public sealed class OutboundProxyServiceTests : IDisposable
{
    private readonly string _dir;
    private readonly HfsStore _store;
    private readonly HfsConfigService _config;

    public OutboundProxyServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-outbound-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _store = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        _config = new HfsConfigService(_store);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData("", true, "")]
    [InlineData("http://127.0.0.1:8888", true, "")]
    [InlineData("https://user:pass@proxy.example:8443", true, "")]
    [InlineData("socks5://127.0.0.1:1080", false, "Invalid proxy URL")]
    [InlineData("not a url", false, "Invalid proxy URL")]
    [InlineData("http://", false, "Invalid proxy URL")]
    public void TryParseProxy_Validates_Http_And_Https_Urls(string value, bool valid, string error)
    {
        var ok = OutboundProxyService.TryParseProxy(value, out var uri, out var actualError);
        Assert.Equal(valid, ok);
        Assert.Equal(error, actualError);
        if (valid && value.Length > 0)
            Assert.NotNull(uri);
    }

    [Theory]
    [InlineData("", true, "")]
    [InlineData("192.168.1.10", true, "")]
    [InlineData("2001:db8::1", true, "")]
    [InlineData("not-an-ip", false, "Invalid outbound interface IP")]
    [InlineData("999.1.1.1", false, "Invalid outbound interface IP")]
    public void TryParseInterface_Validates_Ip_Addresses(string value, bool valid, string error)
    {
        var ok = OutboundProxyService.TryParseInterface(value, out var address, out var actualError);
        Assert.Equal(valid, ok);
        Assert.Equal(error, actualError);
        if (valid && value.Length > 0)
            Assert.NotNull(address);
    }

    [Theory]
    [InlineData("http=1.2.3.4:8080;https=5.6.7.8:8443;ftp=9.9.9.9:21", "http://5.6.7.8:8443")]
    [InlineData("1.2.3.4:8080", "http://1.2.3.4:8080")]
    [InlineData("http=1.2.3.4:8080", "http://1.2.3.4:8080")]
    [InlineData("socks=127.0.0.1:1080; http://[::1]:3128", "http://[::1]:3128")]
    [InlineData("socks=127.0.0.1:1080;ftp=1.2.3.4:21", null)]
    [InlineData("", null)]
    public void ParseWindowsProxy_Matches_Hfs_Logic(string value, string? expected)
    {
        Assert.Equal(expected, OutboundProxyService.ParseWindowsProxy(value));
    }

    [Fact]
    public void GetDiagnostics_Redacts_Credentials_And_Reports_Invalid_Settings()
    {
        var outbound = new OutboundProxyService(_config);
        var empty = outbound.GetDiagnostics();
        Assert.False(empty.ProxyConfigured);
        Assert.True(empty.ProxyValid);
        Assert.True(empty.InterfaceValid);
        Assert.Equal("", empty.ProxyError);

        _config.Update(c => c with
        {
            OutboundProxy = "http://alice:s3cr3t@proxy.example:8888",
            OutboundInterface = "192.168.1.10",
        });
        var d = outbound.GetDiagnostics();
        Assert.True(d.ProxyConfigured);
        Assert.True(d.ProxyValid);
        Assert.Equal("http://[redacted]@proxy.example:8888", d.Proxy);
        Assert.Equal("proxy.example:8888", d.ProxyHost);
        Assert.Equal("http", d.ProxyScheme);
        Assert.Equal("192.168.1.10", d.OutboundInterface);
        Assert.DoesNotContain("s3cr3t", d.ToString(), StringComparison.Ordinal);

        _config.Update(c => c with
        {
            OutboundProxy = "socks5://127.0.0.1:1080",
            OutboundInterface = "bad-ip",
        });
        var invalid = outbound.GetDiagnostics();
        Assert.False(invalid.ProxyValid);
        Assert.Equal("Invalid proxy URL", invalid.ProxyError);
        Assert.False(invalid.InterfaceValid);
        Assert.Equal("Invalid outbound interface IP", invalid.InterfaceError);
    }

    [Fact]
    public async Task CreateClient_Routes_Requests_Through_Configured_Proxy_With_Auth()
    {
        using var proxy = new FakeProxyServer();
        _config.Update(c => c with
        {
            OutboundProxy = $"http://user:pass@127.0.0.1:{proxy.Port}",
        });
        var outbound = new OutboundProxyService(_config);

        using var client = outbound.CreateClient();
        using var response = await client.GetAsync("http://example.invalid/probe");
        Assert.Equal("proxy-hit", await response.Content.ReadAsStringAsync());
        Assert.All(proxy.Requests, r => Assert.Equal("GET http://example.invalid/probe HTTP/1.1", r.RequestLine));
        Assert.Contains(proxy.Requests, r =>
            r.ProxyAuthorization == "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("user:pass")));
    }

    [Fact]
    public async Task TestAsync_Reports_Status_And_Redacts_Credentials_From_Errors()
    {
        var calls = 0;
        var outbound = new OutboundProxyService(
            _config,
            handlerFactory: () => new StubHandler((request, _) =>
            {
                calls++;
                if (request.RequestUri!.Host == "throw.invalid")
                    throw new HttpRequestException("connect failed to http://user:pass@proxy.invalid:8080");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.MovedPermanently));
            }));
        _config.Update(c => c with { OutboundProxy = "http://user:pass@proxy.invalid:8080" });

        var redirect = await outbound.TestAsync("http://target.invalid/path");
        Assert.True(redirect.Success);
        Assert.Equal(301, redirect.StatusCode);
        Assert.Equal("http://target.invalid/path", redirect.Url);
        Assert.Equal("", redirect.Error);
        Assert.Equal(1, calls);

        var failed = await outbound.TestAsync("http://throw.invalid/");
        Assert.False(failed.Success);
        Assert.Equal(0, failed.StatusCode);
        Assert.DoesNotContain("pass", failed.Error, StringComparison.Ordinal);
        Assert.Contains("[redacted]", failed.Error, StringComparison.Ordinal);

        var invalid = await outbound.TestAsync("not-a-url");
        Assert.False(invalid.Success);
        Assert.Equal("Invalid URL", invalid.Error);
    }

    [Fact]
    public async Task AdminNetApi_Exposes_Outbound_Diagnostics_And_Test()
    {
        var outbound = new OutboundProxyService(
            _config,
            handlerFactory: () => new StubHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.MovedPermanently))));
        _config.Update(c => c with { OutboundProxy = "http://user:pass@proxy.invalid:8080" });
        var api = new ApiDispatcher
        {
            AdminAccess = (_, _) => true,
            AdminPossible = () => true,
        };
        new AdminNetApi(
            new PlaceholderNatService(),
            new PlaceholderDomainCheckService(),
            new PlaceholderSelfCheckService(),
            new PlaceholderDynamicDnsService(),
            outbound).Register(api);

        var diagnostics = await CallAsync(api, "get_outbound_proxy", new JsonObject());
        Assert.Equal(HfsUris.HttpOk, diagnostics.Status);
        Assert.Equal("http://[redacted]@proxy.invalid:8080", diagnostics.Json!["proxy"]!.GetValue<string>());
        Assert.True(diagnostics.Json["proxyValid"]!.GetValue<bool>());

        var test = await CallAsync(api, "test_outbound_proxy", new JsonObject { ["url"] = "http://example.invalid/" });
        Assert.Equal(HfsUris.HttpOk, test.Status);
        Assert.True(test.Json!["success"]!.GetValue<bool>());
        Assert.Equal(301, test.Json["status"]!.GetValue<int>());

        var badType = await CallAsync(api, "test_outbound_proxy", new JsonObject { ["url"] = 5 });
        Assert.Equal(HfsUris.HttpBadRequest, badType.Status);

        var noService = new ApiDispatcher { AdminAccess = (_, _) => true, AdminPossible = () => true };
        new AdminNetApi(
            new PlaceholderNatService(),
            new PlaceholderDomainCheckService(),
            new PlaceholderSelfCheckService(),
            new PlaceholderDynamicDnsService()).Register(noService);
        var unavailable = await CallAsync(noService, "get_outbound_proxy", new JsonObject());
        Assert.Equal(HfsUris.HttpServiceUnavailable, unavailable.Status);
    }

    private static async Task<(int Status, JsonNode? Json, string Text)> CallAsync(
        ApiDispatcher api, string name, JsonObject parameters)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/~/api/" + name;
        context.Request.Host = new HostString("example.com");
        context.Request.Headers["x-hfs-anti-csrf"] = "1";
        context.Response.Body = new MemoryStream();
        var state = new HfsRequestState
        {
            Context = context,
            ClientIp = "192.0.2.10",
            Host = "example.com",
            Path = "/",
            OriginalPath = "/",
            Query = parameters,
            Params = parameters,
        };
        context.Items[HfsRequestState.ItemKey] = state;
        await api.DispatchAsync(context, state, name);
        var text = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        var json = context.Response.ContentType?.StartsWith("application/json", StringComparison.Ordinal) == true
            ? JsonNode.Parse(text)
            : null;
        return (context.Response.StatusCode, json, text);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    /// <summary>Minimal loopback HTTP proxy that records the absolute request target and auth header.</summary>
    private sealed class FakeProxyServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public List<(string RequestLine, string? ProxyAuthorization)> Requests { get; } = [];
        public int Port { get; }

        public FakeProxyServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(ListenAsync);
        }

        private async Task ListenAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { break; }
                using (client)
                {
                    var stream = client.GetStream();
                    var buffer = new byte[8192];
                    var text = new StringBuilder();
                    while (!text.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var read = await stream.ReadAsync(buffer, _cts.Token);
                        if (read <= 0)
                            break;
                        text.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    }
                    var lines = text.ToString().Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                    string? auth = null;
                    if (lines.Length > 0)
                    {
                        foreach (var line in lines[1..])
                        {
                            if (line.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase))
                                auth = line["Proxy-Authorization:".Length..].Trim();
                        }
                        lock (Requests)
                            Requests.Add((lines[0], auth));
                    }
                    var reply = auth is null
                        ? "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"hfs-test\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                        : "HTTP/1.1 200 OK\r\nContent-Length: 9\r\nConnection: close\r\n\r\nproxy-hit";
                    var body = Encoding.ASCII.GetBytes(reply);
                    await stream.WriteAsync(body, _cts.Token);
                }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { }
            _cts.Dispose();
        }
    }
}
