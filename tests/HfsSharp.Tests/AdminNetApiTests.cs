using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using HfsSharp.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Xunit;

namespace HfsSharp.Tests;

public sealed class AdminNetApiTests
{
    private readonly FakeNatService _nat = new();
    private readonly FakeDomainCheckService _domains = new();
    private readonly FakeSelfCheckService _selfCheck = new();
    private readonly ApiDispatcher _api;
    private AdminNetApi _admin;
    private bool _allowAdmin = true;

    public AdminNetApiTests()
    {
        _ddns = new FakeDdnsService();
        _admin = new AdminNetApi(_nat, _domains, _selfCheck, _ddns);
        _api = new ApiDispatcher
        {
            AdminAccess = (_, _) => _allowAdmin,
            AdminPossible = () => true,
        };
        _admin.Register(_api);
    }

    private readonly FakeDdnsService _ddns;

    private void ReRegister() => _admin.Register(_api);

    private async Task<(int Status, JsonNode? Json, string Text)> CallAsync(
        string api, JsonObject parameters, string method = "POST")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = "/~/api/" + api;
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
            GetOrHead = method == "GET",
        };
        context.Items[HfsRequestState.ItemKey] = state;
        await _api.DispatchAsync(context, state, api);
        var text = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        var json = context.Response.ContentType?.StartsWith("application/json", StringComparison.Ordinal) == true
            ? JsonNode.Parse(text)
            : null;
        return (context.Response.StatusCode, json, text);
    }

    private async Task<string> CallSseAsync(string api, CancellationToken token)
    {
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpRequestLifetimeFeature>(new HttpRequestLifetimeFeature { RequestAborted = token });
        context.Request.Method = "GET";
        context.Request.Path = "/~/api/" + api;
        context.Request.Host = new HostString("example.com");
        context.Request.Headers.Accept = "text/event-stream";
        context.Response.Body = new MemoryStream();
        var state = new HfsRequestState
        {
            Context = context,
            ClientIp = "192.0.2.10",
            Host = "example.com",
            Path = "/",
            OriginalPath = "/",
            Query = new JsonObject(),
            GetOrHead = true,
        };
        context.Items[HfsRequestState.ItemKey] = state;
        await _api.DispatchAsync(context, state, api);
        return Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
    }

    [Fact]
    public async Task Placeholder_GetNat_And_GetPublicIps_Return_Stable_Shape()
    {
        _admin = new AdminNetApi(
            new PlaceholderNatService(),
            new PlaceholderDomainCheckService(),
            new PlaceholderSelfCheckService(),
            new PlaceholderDynamicDnsService());
        ReRegister();

        var (natStatus, natJson, _) = await CallAsync("get_nat", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpOk, natStatus);
        Assert.False(natJson!["upnp"]!.GetValue<bool>());
        Assert.Equal("", natJson["proto"]!.GetValue<string>());

        var (ipsStatus, ipsJson, _) = await CallAsync("get_public_ips", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpOk, ipsStatus);
        Assert.Empty(ipsJson!.AsArray());
    }

    [Fact]
    public async Task CheckDomain_Validates_Params_And_Maps_Service_Error()
    {
        string? seenDomain = null;
        IReadOnlyList<string> seenIps = [];
        _nat.PublicIps = _ => Task.FromResult<IReadOnlyList<string>>(["203.0.113.9"]);
        _domains.Check = (domain, ips, _) =>
        {
            seenDomain = domain;
            seenIps = ips;
            return Task.FromResult(DomainCheckResult.Fail(
                HfsUris.HttpPreconditionFailed, "configure your domain"));
        };

        var (status, _, text) = await CallAsync("check_domain", new JsonObject { ["domain"] = "example.com" });
        Assert.Equal(HfsUris.HttpPreconditionFailed, status);
        Assert.Contains("configure your domain", text, StringComparison.Ordinal);
        Assert.Equal("example.com", seenDomain);
        Assert.Equal("203.0.113.9", Assert.Single(seenIps));

        var (bad, _, _) = await CallAsync("check_domain", new JsonObject { ["domain"] = 123 });
        Assert.Equal(HfsUris.HttpBadRequest, bad);
    }

    [Fact]
    public async Task MapPort_Validates_Types_And_Maps_Hfs_Errors()
    {
        var (badType, _, _) = await CallAsync("map_port", new JsonObject { ["external"] = "80" });
        Assert.Equal(HfsUris.HttpBadRequest, badType);

        var (noUpnp, _, noUpnpText) = await CallAsync("map_port", new JsonObject());
        Assert.Equal(HfsUris.HttpServiceUnavailable, noUpnp);
        Assert.Contains("upnp failed", noUpnpText, StringComparison.Ordinal);

        _nat.Info = _ => Task.FromResult(new NatInfo(
            true, "10.0.0.2", "10.0.0.1", null, null, false, null, null, "http"));
        var (noPort, _, noPortText) = await CallAsync("map_port", new JsonObject());
        Assert.Equal(HfsUris.HttpFailedDependency, noPort);
        Assert.Contains("no internal port", noPortText, StringComparison.Ordinal);

        _nat.Info = _ => Task.FromResult(new NatInfo(
            true, "10.0.0.2", "10.0.0.1", null, null, false, 8080, 80, "http"));
        _nat.Map = (_, _, _) => Task.FromResult(
            PortMappingResult.Fail(HfsUris.HttpServerError, "Port not available"));
        var (failed, _, failedText) = await CallAsync("map_port", new JsonObject { ["external"] = 80 });
        Assert.Equal(HfsUris.HttpServerError, failed);
        Assert.Contains("Port not available", failedText, StringComparison.Ordinal);

        int? seenExternal = null;
        int? seenInternal = null;
        _nat.Map = (external, internalPort, _) =>
        {
            seenExternal = external;
            seenInternal = internalPort;
            return Task.FromResult(PortMappingResult.Ok());
        };
        var (ok, okJson, _) = await CallAsync("map_port", new JsonObject
        {
            ["external"] = 8080,
            ["internal"] = 9090,
        });
        Assert.Equal(HfsUris.HttpOk, ok);
        Assert.Empty(okJson!.AsObject());
        Assert.Equal(8080, seenExternal);
        Assert.Equal(9090, seenInternal);
    }

    [Fact]
    public async Task SelfCheck_Follows_Hfs_Result_And_Error_Mapping()
    {
        _selfCheck.ByUrl = (url, _) => Task.FromResult<SelfCheckResult?>(
            new SelfCheckResult(true, "test-service", url));
        var (urlStatus, urlJson, _) = await CallAsync("self_check", new JsonObject { ["url"] = "http://example.com" });
        Assert.Equal(HfsUris.HttpOk, urlStatus);
        Assert.True(urlJson!["success"]!.GetValue<bool>());

        _selfCheck.ByUrl = (_, _) => Task.FromResult<SelfCheckResult?>(null);
        var (unavailable, _, _) = await CallAsync("self_check", new JsonObject { ["url"] = "http://example.com" });
        Assert.Equal(HfsUris.HttpServiceUnavailable, unavailable);

        var (badType, _, _) = await CallAsync("self_check", new JsonObject { ["url"] = 5 });
        Assert.Equal(HfsUris.HttpBadRequest, badType);

        var (noIps, _, noIpsText) = await CallAsync("self_check", new JsonObject());
        Assert.Equal(HfsUris.HttpFailedDependency, noIps);
        Assert.Contains("cannot detect public ip", noIpsText, StringComparison.Ordinal);

        _nat.PublicIps = _ => Task.FromResult<IReadOnlyList<string>>(["203.0.113.9"]);
        _nat.Info = _ => Task.FromResult(new NatInfo(
            false, null, null, null, null, false, null, null, "http"));
        var (noPort, _, noPortText) = await CallAsync("self_check", new JsonObject());
        Assert.Equal(HfsUris.HttpFailedDependency, noPort);
        Assert.Contains("no internal port", noPortText, StringComparison.Ordinal);

        _nat.Info = _ => Task.FromResult(new NatInfo(
            false, null, null, null, null, false, 8080, 80, "https"));
        string? seenProto = null;
        int? seenPort = null;
        _selfCheck.Public = (_, nat, proto, _) =>
        {
            seenProto = proto;
            seenPort = nat.ExternalPort ?? nat.InternalPort;
            return Task.FromResult<IReadOnlyList<SelfCheckResult>>(
                [new SelfCheckResult(true, "svc", "https://203.0.113.9:80")]);
        };
        var (ok, okJson, _) = await CallAsync("self_check", new JsonObject());
        Assert.Equal(HfsUris.HttpOk, ok);
        Assert.Single(okJson!.AsArray());
        Assert.Equal("https", seenProto);
        Assert.Equal(80, seenPort);

        _selfCheck.Public = (_, _, _, _) =>
            Task.FromResult<IReadOnlyList<SelfCheckResult>>([]);
        var (empty, _, _) = await CallAsync("self_check", new JsonObject());
        Assert.Equal(HfsUris.HttpServiceUnavailable, empty);
    }

    [Fact]
    public async Task GetDynamicDnsError_Streams_Injected_Last_Result()
    {
        _ddns.LastResult = new DynamicDnsResult(
            "2026-12-21T00:00:00.000Z", "", "http://ddns.example/update");
        ReRegister();

        using var cts = new CancellationTokenSource();
        var stream = CallSseAsync("get_dynamic_dns_error", cts.Token);
        await Task.Delay(30);
        cts.Cancel();
        var text = await stream.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Contains("data:", text, StringComparison.Ordinal);
        Assert.Contains("http://ddns.example/update", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Admin_Gate_Denies_Network_Apis()
    {
        _allowAdmin = false;
        var (status, json, _) = await CallAsync("get_nat", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpUnauthorized, status);
        Assert.True(json!["possible"]!.GetValue<bool>());
    }

    private sealed class FakeNatService : INatService
    {
        public Func<CancellationToken, Task<NatInfo>> Info { get; set; } = _ =>
            Task.FromResult(new NatInfo(false, null, null, null, null, false, null, null, ""));

        public Func<CancellationToken, Task<IReadOnlyList<string>>> PublicIps { get; set; } = _ =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Func<int?, int?, CancellationToken, Task<PortMappingResult>> Map { get; set; } =
            (_, _, _) => Task.FromResult(PortMappingResult.Ok());

        public Task<NatInfo> GetInfoAsync(CancellationToken cancellationToken = default) => Info(cancellationToken);

        public Task<IReadOnlyList<string>> GetPublicIpsAsync(CancellationToken cancellationToken = default) =>
            PublicIps(cancellationToken);

        public Task<PortMappingResult> MapPortAsync(
            int? external, int? internalPort, CancellationToken cancellationToken = default) =>
            Map(external, internalPort, cancellationToken);
    }

    private sealed class FakeDomainCheckService : IDomainCheckService
    {
        public Func<string, IReadOnlyList<string>, CancellationToken, Task<DomainCheckResult>> Check { get; set; } =
            (_, _, _) => Task.FromResult(DomainCheckResult.Ok([]));

        public Task<DomainCheckResult> CheckDomainAsync(
            string domain,
            IReadOnlyList<string> publicIps,
            CancellationToken cancellationToken = default) =>
            Check(domain, publicIps, cancellationToken);
    }

    private sealed class FakeSelfCheckService : ISelfCheckService
    {
        public Func<string, CancellationToken, Task<SelfCheckResult?>> ByUrl { get; set; } = (url, _) =>
            Task.FromResult<SelfCheckResult?>(new SelfCheckResult(true, "fake", url));

        public Func<IReadOnlyList<string>, NatInfo, string, CancellationToken, Task<IReadOnlyList<SelfCheckResult>>> Public { get; set; } =
            (_, _, _, _) => Task.FromResult<IReadOnlyList<SelfCheckResult>>(
                [new SelfCheckResult(true, "fake", "http://example.com")]);

        public Task<SelfCheckResult?> CheckUrlAsync(string url, CancellationToken cancellationToken = default) =>
            ByUrl(url, cancellationToken);

        public Task<IReadOnlyList<SelfCheckResult>> CheckPublicAsync(
            IReadOnlyList<string> publicIps,
            NatInfo nat,
            string proto,
            CancellationToken cancellationToken = default) =>
            Public(publicIps, nat, proto, cancellationToken);
    }

    private sealed class FakeDdnsService : IDynamicDnsService
    {
        public DynamicDnsResult? LastResult { get; set; }

        public async IAsyncEnumerable<DynamicDnsResult> SubscribeAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (LastResult is { } last)
                yield return last;
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }
    }
}
