using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using HfsSharp.Http;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HfsSharp.Tests;

public sealed class DomainCheckAndSelfCheckTests
{
    private static Func<string, AddressFamily, CancellationToken, Task<IReadOnlyList<string>>> Resolver(
        Func<string, AddressFamily, IReadOnlyList<string>> a,
        Func<string, AddressFamily, IReadOnlyList<string>>? aaaa = null) =>
        (domain, family, _) => Task.FromResult(family == AddressFamily.InterNetworkV6
            ? (aaaa?.Invoke(domain, family) ?? [])
            : a(domain, family));

    // ---------- check_domain ----------

    [Fact]
    public async Task CheckDomain_Accepts_Matching_Ipv4_And_Ipv6()
    {
        var service = new DomainCheckService(
            query: Resolver(
                (_, _) => ["203.0.113.9"],
                (_, _) => ["2001:db8::9"]),
            systemLookup: (_, _) => Task.FromResult<IReadOnlyList<string>>(["203.0.113.9"]));

        var result = await service.CheckDomainAsync("example.com", ["203.0.113.9", "2001:db8::9"]);
        Assert.True(result.Success);
        Assert.Contains("203.0.113.9", result.Ips);
        Assert.Contains("2001:db8::9", result.Ips);

        // Only the families with a known public IP are compared.
        var ipv4Only = await service.CheckDomainAsync("example.com", ["203.0.113.9"]);
        Assert.True(ipv4Only.Success);
    }

    [Fact]
    public async Task CheckDomain_Reports_Mismatch_With_Expected_And_Current_Ips()
    {
        var service = new DomainCheckService(
            query: Resolver(
                (_, _) => ["198.51.100.7"],
                (_, _) => ["2001:db8::7"]),
            systemLookup: (_, _) => Task.FromResult<IReadOnlyList<string>>([]));

        var ipv4 = await service.CheckDomainAsync("example.com", ["203.0.113.9"]);
        Assert.False(ipv4.Success);
        Assert.Equal(HfsUris.HttpPreconditionFailed, ipv4.StatusCode);
        Assert.Contains("203.0.113.9", ipv4.Message, StringComparison.Ordinal);
        Assert.Contains("198.51.100.7", ipv4.Message, StringComparison.Ordinal);
        Assert.Contains("a change can take hours", ipv4.Message, StringComparison.Ordinal);

        var ipv6Service = new DomainCheckService(
            query: Resolver(
                (_, _) => ["203.0.113.9"],
                (_, _) => ["2001:db8::7"]),
            systemLookup: (_, _) => Task.FromResult<IReadOnlyList<string>>([]));
        var ipv6 = await ipv6Service.CheckDomainAsync("example.com", ["203.0.113.9", "2001:db8::9"]);
        Assert.Equal(HfsUris.HttpPreconditionFailed, ipv6.StatusCode);
        Assert.Contains("2001:db8::9", ipv6.Message, StringComparison.Ordinal);
        Assert.Contains("2001:db8::7", ipv6.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckDomain_Maps_No_Records_And_Dns_Refusal()
    {
        var empty = new DomainCheckService(
            query: Resolver((_, _) => []),
            systemLookup: (_, _) => Task.FromResult<IReadOnlyList<string>>([]));
        var noRecords = await empty.CheckDomainAsync("example.com", ["203.0.113.9"]);
        Assert.Equal(HfsUris.HttpFailedDependency, noRecords.StatusCode);
        Assert.Equal("domain not working", noRecords.Message);

        var refused = new DomainCheckService(
            query: (_, _, _) => throw new DnsServerUnavailableException("refused"),
            systemLookup: (_, _) => Task.FromResult<IReadOnlyList<string>>([]));
        var cannotResolve = await refused.CheckDomainAsync("example.com", ["203.0.113.9"]);
        Assert.Equal(HfsUris.HttpServiceUnavailable, cannotResolve.StatusCode);
        Assert.Equal("cannot resolve domain", cannotResolve.Message);
    }

    [Fact]
    public void DnsUdpResolver_BuildQuery_And_ParseAnswers_With_Compression()
    {
        var query = DnsUdpResolver.BuildQuery("example.com", AddressFamily.InterNetwork, 0x1234);
        Assert.Equal(0x1234, (query[0] << 8) | query[1]);
        Assert.Equal(0x0100, (query[2] << 8) | query[3]);
        Assert.Equal(1, (query[4] << 8) | query[5]);
        // \x07example\x03com\x00 + QTYPE A + QCLASS IN
        Assert.Equal([7, (byte)'e', (byte)'x', (byte)'a', (byte)'m', (byte)'p', (byte)'l', (byte)'e',
            3, (byte)'c', (byte)'o', (byte)'m', 0, 0, 1, 0, 1], query[12..]);

        var response = new List<byte>();
        response.AddRange([0x12, 0x34, 0x81, 0x80, 0, 1, 0, 2, 0, 0, 0, 0]);
        response.AddRange(query[12..]); // echoed question
        // CNAME answer pointing to the question name (compressed pointer 0xC00C)
        response.AddRange([0xC0, 0x0C, 0, 5, 0, 1, 0, 0, 0, 60, 0, 2, 0xC0, 0x0C]);
        // A answer with compressed name
        response.AddRange([0xC0, 0x0C, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 203, 0, 113, 9]);

        var ips = DnsUdpResolver.ParseAnswers(response.ToArray(), AddressFamily.InterNetwork, 0x1234);
        Assert.Equal(["203.0.113.9"], ips);
        Assert.Empty(DnsUdpResolver.ParseAnswers(response.ToArray(), AddressFamily.InterNetworkV6, 0x1234));
        Assert.Empty(DnsUdpResolver.ParseAnswers(response.ToArray(), AddressFamily.InterNetwork, 0x9999));
    }

    // ---------- selfCheck ----------

    [Fact]
    public async Task SelfCheckMiddleware_Answers_Hfs_Only_While_Check_Is_Active()
    {
        SelfCheckService? service = null;
        var seen = new List<(string Url, bool MiddlewareAnswered, string? Body, bool SkipFilters)>();
        var handler = new FakeHandler(async (request, ct) =>
        {
            var context = new DefaultHttpContext();
            context.Request.Path = "/~/self-check";
            context.Response.Body = new MemoryStream();
            var state = new HfsRequestState { Context = context };
            var other = new DefaultHttpContext();
            other.Request.Path = "/~/api/get_nat";
            Assert.False(service!.TryHandle(other, new HfsRequestState { Context = other }));
            var handled = service.TryHandle(context, state);
            var body = handled ? Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()) : null;
            seen.Add((request.RequestUri!.ToString(), handled, body, state.SkipFilters));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(handled && body == "HFS" ? "true" : "false"),
            };
        });
        service = new SelfCheckService(
            [new SelfCheckServiceDescriptor("https://probe.invalid/check?ip=$IP&port=$PORT&url=$URL", "true", "false")],
            () => new HttpClient(handler));

        var inactive = new DefaultHttpContext();
        Assert.False(service.TryHandle(inactive, new HfsRequestState { Context = inactive }));

        var result = await service.CheckUrlAsync("http://[2001:db8::1]:8080/");
        Assert.NotNull(result);
        Assert.True(result.Success);
        Assert.Equal("http://[2001:db8::1]:8080/", result.Url);
        Assert.Equal("probe.invalid", result.Service);
        Assert.Equal(0, service.ActiveSelfChecks);

        var call = Assert.Single(seen);
        Assert.True(call.MiddlewareAnswered);
        Assert.Equal("HFS", call.Body);
        Assert.True(call.SkipFilters);
        Assert.Contains("ip=2001:db8::1", call.Url, StringComparison.Ordinal);
        Assert.Contains("port=8080", call.Url, StringComparison.Ordinal);
        Assert.Equal("http://[2001:db8::1]:8080/~/self-check",
            HttpUtility.ParseQueryString(new Uri(call.Url).Query)["url"]);
    }

    [Fact]
    public async Task SelfCheck_Prefers_Positive_Result_And_Rejects_Inconsistent_Responses()
    {
        var handler = new FakeHandler((request, _) =>
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            var text = query["mode"] switch
            {
                "negative" => "false",
                "mixed" => "true false",
                "positive" => "true",
                _ => "false",
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text) });
        });
        var service = new SelfCheckService(
            [
                new SelfCheckServiceDescriptor("https://slow.invalid/?mode=negative", "true", "false"),
                new SelfCheckServiceDescriptor("https://good.invalid/?mode=positive", "true", "false"),
            ],
            () => new HttpClient(handler));

        var result = await service.CheckUrlAsync("https://example.com");
        Assert.NotNull(result);
        Assert.True(result.Success);
        Assert.Equal("good.invalid", result.Service);
    }

    [Fact]
    public async Task SelfCheck_Rejects_Inconsistent_Responses()
    {
        var handler = new FakeHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("true false") }));
        var service = new SelfCheckService(
            [new SelfCheckServiceDescriptor("https://bad.invalid/?url=$URL", "true", "false")],
            () => new HttpClient(handler));

        Assert.Null(await service.CheckUrlAsync("https://example.com"));
        Assert.Null(await service.CheckUrlAsync("not-a-url"));
    }

    [Fact]
    public async Task SelfCheck_CheckPublic_Builds_Expected_Urls()
    {
        var urls = new List<string>();
        var handler = new FakeHandler((request, _) =>
        {
            urls.Add(HttpUtility.ParseQueryString(request.RequestUri!.Query)["url"]!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("true") });
        });
        var service = new SelfCheckService(
            [new SelfCheckServiceDescriptor("https://probe.invalid/?url=$URL", "true", "false")],
            () => new HttpClient(handler));

        var nat = new NatInfo(false, null, null, null, null, false, 8080, null, "https");
        var results = await service.CheckPublicAsync(["203.0.113.9", "2001:db8::1"], nat, "https");
        Assert.Equal(2, results.Count);
        Assert.Contains("https://203.0.113.9:8080/~/self-check", urls);
        Assert.Contains("https://[2001:db8::1]:8080/~/self-check", urls);

        urls.Clear();
        await service.CheckPublicAsync(["203.0.113.9"], nat with { ExternalPort = 443, InternalPort = 443 }, "https");
        Assert.Equal(["https://203.0.113.9/~/self-check"], urls);
    }

    [Fact]
    public async Task SelfCheck_And_CheckDomain_Work_EndToEnd_Through_Real_Pipeline()
    {
        PipelineFixture? fixture = null;
        var seenProbes = new List<string>();
        var handler = new FakeHandler(async (request, ct) =>
        {
            var probedUrl = HttpUtility.ParseQueryString(request.RequestUri!.Query)["url"]!;
            seenProbes.Add(probedUrl);
            var probe = await fixture!.Client.GetAsync(probedUrl, ct);
            var body = await probe.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body == "HFS" ? "true" : "false"),
            };
        });
        var selfCheck = new SelfCheckService(
            [new SelfCheckServiceDescriptor("https://probe.invalid/?url=$URL", "true", "false")],
            () => new HttpClient(handler));
        var domains = new DomainCheckService(
            query: (domain, _, _) => Task.FromResult<IReadOnlyList<string>>(
                domain == "other.com" ? ["198.51.100.7"] : ["127.0.0.1"]),
            systemLookup: (_, _) => Task.FromResult<IReadOnlyList<string>>([]));
        var nat = new DelegateNatService(
            _ => Task.FromResult<IReadOnlyList<string>>(["127.0.0.1"]),
            _ => Task.FromResult(new NatInfo(false, null, null, null, null, false, fixture!.Port, fixture!.Port, "http")));
        var adminNet = new AdminNetApi(nat, domains, selfCheck, new PlaceholderDynamicDnsService());

        fixture = await PipelineFixture.CreateAsync(
            configureApi: api =>
            {
                api.AdminAccess = (_, _) => true;
                api.AdminPossible = () => true;
                adminNet.Register(api);
            },
            configureHooks: hooks => hooks.SelfCheck = selfCheck.TryHandle);
        await using (fixture)
        {
            var before = await fixture.Client.GetAsync("/~/self-check");
            Assert.Equal(HttpStatusCode.NotFound, before.StatusCode);

            var check = new HttpRequestMessage(HttpMethod.Post, "/~/api/self_check")
            {
                Content = new StringContent("{\"url\":\"" + fixture.BaseUrl + "\"}", Encoding.UTF8, "application/json"),
            };
            check.Headers.Add("x-hfs-anti-csrf", "1");
            var checkResponse = await fixture.Client.SendAsync(check);
            Assert.Equal(HttpStatusCode.OK, checkResponse.StatusCode);
            var checkJson = JsonNode.Parse(await checkResponse.Content.ReadAsStringAsync())!;
            Assert.True(checkJson["success"]!.GetValue<bool>());
            Assert.Equal("probe.invalid", checkJson["service"]!.GetValue<string>());
            Assert.Contains(fixture.BaseUrl + "/~/self-check", seenProbes);

            var domainReq = new HttpRequestMessage(HttpMethod.Post, "/~/api/check_domain")
            {
                Content = new StringContent("{\"domain\":\"example.com\"}", Encoding.UTF8, "application/json"),
            };
            domainReq.Headers.Add("x-hfs-anti-csrf", "1");
            var domainResponse = await fixture.Client.SendAsync(domainReq);
            Assert.Equal(HttpStatusCode.OK, domainResponse.StatusCode);

            var mismatchReq = new HttpRequestMessage(HttpMethod.Post, "/~/api/check_domain")
            {
                Content = new StringContent("{\"domain\":\"other.com\"}", Encoding.UTF8, "application/json"),
            };
            mismatchReq.Headers.Add("x-hfs-anti-csrf", "1");
            var mismatchResponse = await fixture.Client.SendAsync(mismatchReq);
            Assert.Equal(HttpStatusCode.PreconditionFailed, mismatchResponse.StatusCode);
            Assert.Contains("127.0.0.1", await mismatchResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private sealed class DelegateNatService(
        Func<CancellationToken, Task<IReadOnlyList<string>>> publicIps,
        Func<CancellationToken, Task<NatInfo>> info) : INatService
    {
        public Task<NatInfo> GetInfoAsync(CancellationToken cancellationToken = default) => info(cancellationToken);
        public Task<IReadOnlyList<string>> GetPublicIpsAsync(CancellationToken cancellationToken = default) =>
            publicIps(cancellationToken);
        public Task<PortMappingResult> MapPortAsync(
            int? external, int? internalPort, CancellationToken cancellationToken = default) =>
            Task.FromResult(PortMappingResult.Fail(HfsUris.HttpServiceUnavailable, "upnp failed"));
    }
}
