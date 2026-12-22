using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using HfsSharp.Http;
using Xunit;

namespace HfsSharp.Tests;

public sealed class AcmeDnsProviderTests
{
    [Fact]
    public void Catalog_Exposes_Builtin_HttpJson1_Providers()
    {
        var providers = AcmeDnsCatalog.Providers;
        Assert.NotEmpty(providers);
        foreach (var id in new[]
                 {
                     "Cloudflare", "DigitalOcean", "Porkbun", "Vultr", "Linode", "DNSimple",
                     "IONOS", "Name.com", "OVHcloud", "OVHcloud Canada", "Dynu",
                 })
            Assert.Contains(providers, p => p.Id == id && p.ConfigVersion == 1 && p.Available);
        Assert.Equal(providers.Select(p => p.Label).OrderBy(x => x, StringComparer.Ordinal),
            providers.Select(p => p.Label));
        var cloudflare = Assert.Single(providers, p => p.Id == "Cloudflare");
        Assert.True(cloudflare.Fields["token"].Secret);
        Assert.Equal("https://dash.cloudflare.com/profile/api-tokens", cloudflare.HelpUrl);
        Assert.NotNull(AcmeDnsCatalog.FindRecipe("Cloudflare", 1));
        Assert.Null(AcmeDnsCatalog.FindRecipe("Cloudflare", 9));
    }

    [Fact]
    public void Template_Handles_Nested_Values_Typed_Captures_And_Url_Escaping()
    {
        var vars = new Dictionary<string, JsonNode?>
        {
            ["credentials"] = new JsonObject { ["token"] = "a/b+c" },
            ["zone"] = "example.com",
            ["success"] = true,
            ["result"] = new JsonArray(new JsonObject { ["id"] = 42 }),
        };
        Assert.Equal("a/b+c", AcmeDnsTemplate.Expand("{credentials.token}", vars)!.GetValue<string>());
        Assert.True(AcmeDnsTemplate.Expand("{success}", vars)!.GetValue<bool>());
        Assert.Equal(42, AcmeDnsTemplate.Expand("{result.0.id}", vars)!.GetValue<int>());
        Assert.Equal("a%2Fb%2Bc", AcmeDnsTemplate.Expand("{credentials.token}", vars, url: true)!.GetValue<string>());
        var body = AcmeDnsTemplate.Expand(
            new JsonObject { ["name"] = "{zone}", ["nested"] = new JsonArray("{credentials.token}") }, vars)!;
        Assert.Equal("example.com", body["name"]!.GetValue<string>());
        Assert.Equal("a/b+c", body["nested"]![0]!.GetValue<string>());
        Assert.Throws<FormatException>(() => AcmeDnsTemplate.Expand("{missing}", vars));
    }

    [Fact]
    public async Task HttpJson1_Recipe_Performs_Prepare_Create_And_Cleanup_With_Captures()
    {
        var calls = new List<(string Method, string Uri, string? Body, string? Auth)>();
        using var client = new HttpClient(new StubHandler((request, ct) =>
        {
            calls.Add((request.Method.Method, request.RequestUri!.ToString(),
                request.Content?.ReadAsStringAsync(ct).GetAwaiter().GetResult(),
                request.Headers.TryGetValues("Authorization", out var v) ? v.FirstOrDefault() : null));
            var path = request.RequestUri.AbsolutePath;
            var text = path.EndsWith("/zones", StringComparison.Ordinal)
                ? """{"success":true,"result":[{"id":"zone-1","name":"example.com"}]}"""
                : path.EndsWith("/records", StringComparison.Ordinal)
                    ? """{"success":true,"id":"record-9"}"""
                    : path.EndsWith("/records/record-9", StringComparison.Ordinal)
                        ? """{"success":true}"""
                : "{}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(text),
            });
        }));
        var recipe = AcmeDnsCatalog.ParseRecipe(JsonNode.Parse("""
        {
          "driver": "http-json1", "config_version": 1,
          "fields": {"token": {"secret": true}},
          "providers": {"Test": {"endpoint": "https://api.example.com"}},
          "headers": {"Authorization": "Bearer {credentials.token}"},
          "prepare": [{"method":"GET","path":"/zones?name={zone}","expect":["success",true],"capture":{"zoneId":"result.0.id"}}],
          "create": [{"method":"POST","path":"/zones/{zoneId}/records","body":{"name":"{name}","content":"{value}"},"expect":["success",true],"capture":{"recordId":"id"}}],
          "remove": [{"method":"DELETE","path":"/zones/{zoneId}/records/{recordId}"}]
        }
        """));
        using var provider = new HttpJsonDnsProvider(recipe, "https://api.example.com/v1", client);
        var cleanup = await provider.PresentAsync(
            new DnsChallengeRecord("_acme-challenge.example.com", "example.com", "_acme-challenge", "txt-value"),
            new Dictionary<string, string> { ["token"] = "secret-token" });

        Assert.Equal(2, calls.Count);
        Assert.Equal(("GET", "https://api.example.com/v1/zones?name=example.com", null, "Bearer secret-token"), calls[0]);
        Assert.Equal("POST", calls[1].Method);
        Assert.Equal("https://api.example.com/v1/zones/zone-1/records", calls[1].Uri);
        Assert.Contains("\"content\":\"txt-value\"", calls[1].Body, StringComparison.Ordinal);
        await cleanup(CancellationToken.None);
        Assert.Equal(3, calls.Count);
        Assert.Equal("DELETE", calls[2].Method);
        Assert.Equal("https://api.example.com/v1/zones/zone-1/records/record-9", calls[2].Uri);
    }

    [Fact]
    public async Task HttpJson1_Cleans_Up_When_Create_Fails_After_Record_Capture()
    {
        var methods = new List<string>();
        using var client = new HttpClient(new StubHandler((request, _) =>
        {
            methods.Add(request.Method.Method);
            var text = request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/records"
                ? """{"id":"rec-1"}"""
                : request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/fail"
                    ? """{"success":false}"""
                    : """{"success":true}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text) });
        }));
        var recipe = AcmeDnsCatalog.ParseRecipe(JsonNode.Parse("""
        {
          "driver":"http-json1","config_version":1,"fields":{},
          "providers":{"Test":{"endpoint":"https://api.example.com"}},"headers":{},
          "create":[{"method":"POST","path":"/records","capture":{"recordId":"id"}},
                    {"method":"POST","path":"/fail","expect":["success",true]}],
          "remove":[{"method":"DELETE","path":"/records/{recordId}"}]
        }
        """));
        using var provider = new HttpJsonDnsProvider(recipe, "https://api.example.com", client);
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.PresentAsync(
            new DnsChallengeRecord("name", "zone", "rel", "value"), new Dictionary<string, string>()));
        Assert.Equal(["POST", "POST", "DELETE"], methods);
    }

    [Fact]
    public async Task HttpJson1_Supports_Basic_And_Ovh_Authentication()
    {
        var headers = new List<(string Key, string? Value)>();
        using var client = new HttpClient(new StubHandler((request, _) =>
        {
            headers.Add(("Authorization", request.Headers.TryGetValues("Authorization", out var v) ? v.FirstOrDefault() : null));
            headers.Add(("X-Ovh-Signature", request.Headers.TryGetValues("X-Ovh-Signature", out var s) ? s.FirstOrDefault() : null));
            var text = request.RequestUri!.AbsolutePath == "/auth/time"
                ? "1700000000"
                : """{"success":true}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text) });
        }));

        var basicRecipe = AcmeDnsCatalog.ParseRecipe(JsonNode.Parse("""
        {"driver":"http-json1","config_version":1,"fields":{},"providers":{"Test":{"endpoint":"https://api.example.com"}},"headers":{},
         "auth":{"basic":"{credentials.user}:{credentials.token}"},
         "create":[{"method":"POST","path":"/record"}],"remove":[{"method":"DELETE","path":"/record"}]}
        """));
        using (var basic = new HttpJsonDnsProvider(basicRecipe, "https://api.example.com", client))
        {
            await basic.PresentAsync(new DnsChallengeRecord("n", "z", "r", "v"),
                new Dictionary<string, string> { ["user"] = "alice", ["token"] = "pw" });
        }
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("alice:pw")),
            headers[0].Value);

        headers.Clear();
        var ovhRecipe = AcmeDnsCatalog.ParseRecipe(JsonNode.Parse("""
        {"driver":"http-json1","config_version":1,"fields":{},"providers":{"Test":{"endpoint":"https://api.example.com"}},"headers":{},"auth":"ovh",
         "create":[{"method":"POST","path":"/record"}],"remove":[{"method":"DELETE","path":"/record"}]}
        """));
        using (var ovh = new HttpJsonDnsProvider(ovhRecipe, "https://api.example.com", client))
        {
            var cleanup = await ovh.PresentAsync(new DnsChallengeRecord("n", "z", "r", "v"),
                new Dictionary<string, string>
                {
                    ["applicationKey"] = "app", ["applicationSecret"] = "app-secret", ["consumerKey"] = "consumer",
                });
            await cleanup(CancellationToken.None);
        }
        Assert.All(headers.Where(x => x.Key == "X-Ovh-Signature" && x.Value is not null),
            x => Assert.StartsWith("$1$", x.Value!, StringComparison.Ordinal));
        Assert.Contains(headers, x => x.Key == "X-Ovh-Signature" && x.Value is not null);
    }

    [Fact]
    public async Task HttpJson1_Reports_Redacted_Errors()
    {
        using var client = new HttpClient(new StubHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"errorCode":"INVALID","message":"bad super-secret-value"}"""),
            })));
        var recipe = AcmeDnsCatalog.ParseRecipe(JsonNode.Parse("""
        {"driver":"http-json1","config_version":1,"fields":{},"providers":{"Test":{"endpoint":"https://api.example.com"}},"headers":{},
         "auth":"ovh",
         "create":[{"method":"POST","path":"/record"}],"remove":[{"method":"DELETE","path":"/record"}]}
        """));
        using var provider = new HttpJsonDnsProvider(recipe, "https://api.example.com", client);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.PresentAsync(
            new DnsChallengeRecord("n", "z", "r", "v"),
            new Dictionary<string, string>
            {
                ["applicationSecret"] = "super-secret-value",
                ["applicationKey"] = "app", ["consumerKey"] = "consumer",
            }));
        Assert.DoesNotContain("super-secret-value", error.Message, StringComparison.Ordinal);
        Assert.Contains("[redacted]", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CertificateNames_Normalizes_Wildcards_And_Punycode()
    {
        var names = AcmeDnsSolver.CertificateNames(["*.Example.COM.", "example.com", "bücher.example"]);
        Assert.Equal(["*.example.com", "example.com", "xn--bcher-kva.example"], names);
        Assert.Throws<InvalidOperationException>(() => AcmeDnsSolver.CertificateNames(["bad_domain.example"]));
    }

    [Fact]
    public async Task Solver_Follows_Cname_Finds_Zone_And_Waits_For_Txt()
    {
        var queries = new List<(string Name, ushort Type)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Task<IReadOnlyList<string>> Query(string name, ushort type, CancellationToken _)
        {
            queries.Add((name, type));
            var key = type + ":" + name;
            if (!seen.Add(key))
                return Task.FromResult<IReadOnlyList<string>>(["txt-value"]);
            return Task.FromResult<IReadOnlyList<string>>(type switch
            {
                5 when name == "_acme-challenge.example.com" => ["_acme-challenge.cdn.example.net."],
                6 when name == "_acme-challenge.cdn.example.net" => [],
                6 when name == "cdn.example.net" => ["ns1.example.net"],
                16 when name == "_acme-challenge.cdn.example.net" => ["other", "txt-value"],
                _ => [],
            });
        }

        var solver = new AcmeDnsSolver(
            new AcmeDnsConfig("cfg", "Cloudflare", 1, new Dictionary<string, string> { ["token"] = "t" }),
            httpClient: new HttpClient(new StubHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") }))),
            query: Query,
            pollInterval: TimeSpan.FromMilliseconds(5));
        var record = await solver.BuildChallengeRecordAsync("example.com", "txt-value");
        Assert.Equal("_acme-challenge.cdn.example.net", record.Name);
        Assert.Equal("cdn.example.net", record.Zone);
        Assert.Equal("_acme-challenge", record.Relative);
        Assert.Contains(queries, q => q == ("_acme-challenge.example.com", (ushort)5));
        await solver.WaitForRecordAsync(record, TimeSpan.FromSeconds(1));
        solver.Dispose();
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
