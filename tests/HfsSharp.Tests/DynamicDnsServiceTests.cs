using System.Net;
using HfsSharp.Config;
using HfsSharp.Http;
using HfsSharp.Storage;
using Xunit;

namespace HfsSharp.Tests;

public sealed class DynamicDnsServiceTests : IDisposable
{
    private readonly string _dir;
    private readonly HfsStore _store;
    private readonly HfsConfigService _config;
    private readonly FakeNat _nat = new();

    public DynamicDnsServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-ddns-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _store = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        _config = new HfsConfigService(_store);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void ReplaceSymbols_Supports_Ip_Variants()
    {
        var symbols = new Dictionary<string, string>
        {
            ["IP"] = "203.0.113.9", ["IPX"] = "203.0.113.9",
            ["IP4"] = "203.0.113.9", ["IP6"] = "2001:db8::1",
        };
        Assert.Equal("https://ddns.test/?ip=203.0.113.9&v6=2001:db8::1",
            DynamicDnsService.ReplaceSymbols("https://ddns.test/?ip=$IP&v6=$IP6", symbols));
    }

    [Fact]
    public async Task UpdateAsync_Prefers_Errors_And_Exposes_Stream()
    {
        _nat.Ips = _ => Task.FromResult<IReadOnlyList<string>>(["203.0.113.9", "2001:db8::1"]);
        _config.Update(c => c with
        {
            DynamicDnsUrl = "https://ddns.test/update?ip=$IP&ip4=$IP4&ip6=$IP6\nhttps://ddns.test/check?ip=$IPX>GOOD",
        });
        var urls = new List<string>();
        var outbound = new OutboundProxyService(_config, handlerFactory: () => new StubHandler((request, ct) =>
        {
            urls.Add(request.RequestUri!.ToString());
            var good = request.RequestUri.AbsolutePath == "/check";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(good ? "BAD" : "ok"),
            });
        }));
        var service = new DynamicDnsService(_config, _nat, outbound, checkInterval: TimeSpan.FromHours(1));

        var result = await service.UpdateAsync();
        Assert.NotNull(result);
        Assert.NotEmpty(result.Error);
        Assert.Equal("BAD", result.Error);
        Assert.Equal(2, urls.Count);
        Assert.Contains("ip=203.0.113.9&ip4=203.0.113.9&ip6=2001:db8::1", urls[0], StringComparison.Ordinal);
        Assert.Equal(result, service.LastResult);
        Assert.Equal(result, Assert.Single(await CollectStream(service)));
        await service.DisposeAsync();
    }

    [Fact]
    public async Task UpdateAsync_Deduplicates_Unchanged_Config_And_Ips()
    {
        _nat.Ips = _ => Task.FromResult<IReadOnlyList<string>>(["203.0.113.9"]);
        _config.Update(c => c with { DynamicDnsUrl = "https://ddns.test/update?ip=$IP" });
        var calls = 0;
        var outbound = new OutboundProxyService(_config, handlerFactory: () => new StubHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
        }));
        var service = new DynamicDnsService(_config, _nat, outbound, checkInterval: TimeSpan.FromHours(1));

        var first = await service.UpdateAsync();
        var second = await service.UpdateAsync();
        Assert.NotNull(first);
        Assert.Equal("", first.Error);
        Assert.Equal(first, second);
        Assert.Equal(1, calls);

        _nat.Ips = _ => Task.FromResult<IReadOnlyList<string>>(["203.0.113.10"]);
        await service.UpdateAsync();
        Assert.Equal(2, calls);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task Start_Publishes_Update_When_Configuration_Changes()
    {
        _nat.Ips = _ => Task.FromResult<IReadOnlyList<string>>(["203.0.113.9"]);
        var outbound = new OutboundProxyService(_config, handlerFactory: () => new StubHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("good") })));
        await using var service = new DynamicDnsService(_config, _nat, outbound, checkInterval: TimeSpan.FromHours(1));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var stream = CollectStream(service, cts.Token);
        service.Start();
        _config.Update(c => c with { DynamicDnsUrl = "https://ddns.test/update?ip=$IP>good" });

        var result = await stream.WaitAsync(TimeSpan.FromSeconds(6));
        Assert.Equal("https://ddns.test/update?ip=203.0.113.9", Assert.Single(result).Url);
    }

    [Fact]
    public async Task UpdateAsync_Reports_Network_Error_And_Redacts_Credentials()
    {
        _nat.Ips = _ => Task.FromResult<IReadOnlyList<string>>(["203.0.113.9"]);
        _config.Update(c => c with
        {
            DynamicDnsUrl = "https://user:pass@ddns.test/update?ip=$IP",
            OutboundProxy = "http://proxyuser:proxypass@proxy.test:8080",
        });
        var outbound = new OutboundProxyService(_config, handlerFactory: () => new StubHandler((_, _) =>
            throw new HttpRequestException("failed for proxyuser:proxypass")));
        var service = new DynamicDnsService(_config, _nat, outbound, checkInterval: TimeSpan.FromHours(1));

        var result = await service.UpdateAsync();
        Assert.NotNull(result);
        Assert.NotEmpty(result.Error);
        Assert.DoesNotContain("pass@", result.Url, StringComparison.Ordinal);
        Assert.Contains("[redacted]@", result.Url, StringComparison.Ordinal);
        await service.DisposeAsync();
    }

    private static async Task<List<DynamicDnsResult>> CollectStream(
        IDynamicDnsService service, CancellationToken cancellationToken = default)
    {
        var result = new List<DynamicDnsResult>();
        await foreach (var item in service.SubscribeAsync(cancellationToken))
        {
            result.Add(item);
            if (result.Count >= 1)
                break;
        }
        return result;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private sealed class FakeNat : INatService
    {
        public Func<CancellationToken, Task<IReadOnlyList<string>>> Ips { get; set; } =
            _ => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<NatInfo> GetInfoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new NatInfo(false, null, null, null, null, false, null, null, ""));
        public Task<IReadOnlyList<string>> GetPublicIpsAsync(CancellationToken cancellationToken = default) =>
            Ips(cancellationToken);
        public Task<PortMappingResult> MapPortAsync(
            int? external, int? internalPort, CancellationToken cancellationToken = default) =>
            Task.FromResult(PortMappingResult.Fail(HfsUris.HttpServiceUnavailable, "upnp failed"));
    }
}
