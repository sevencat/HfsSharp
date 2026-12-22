using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using HfsSharp.Http;
using Xunit;

namespace HfsSharp.Tests;

public class AcmeClientTests
{
    private const string CertificatePem = "-----BEGIN CERTIFICATE-----\nMOCK\n-----END CERTIFICATE-----\n";

    [Fact]
    public async Task RequestCertificate_Completes_Http01_Flow_With_Jws()
    {
        using var handler = new MockAcmeHandler();
        using var client = new AcmeClient(new AcmeClientOptions
        {
            DirectoryUri = new Uri("http://acme.test/dir"),
            Handler = handler,
            PollInterval = TimeSpan.Zero,
        });

        string? presentedToken = null;
        var csr = Encoding.ASCII.GetBytes("mock-csr-der");
        var pem = await client.RequestCertificateAsync(
            "example.com",
            ["www.example.com"],
            csr,
            (challenge, _) =>
            {
                presentedToken = challenge.Token;
                return Task.CompletedTask;
            },
            "admin@example.com");

        Assert.Equal("token-1", presentedToken);
        Assert.Equal(CertificatePem, pem);
        Assert.Equal(6, handler.JwsBodies.Count);

        var protectedHeaders = handler.JwsBodies
            .Select(body => JsonNode.Parse(body)!.AsObject())
            .Select(jws => Decode(RequiredString(jws, "protected")))
            .Select(text => JsonNode.Parse(text)!.AsObject())
            .ToList();
        Assert.True(protectedHeaders[0].ContainsKey("jwk"));
        Assert.All(protectedHeaders.Skip(1), header => Assert.Equal("http://acme.test/acct/1", RequiredString(header, "kid")));
        Assert.All(handler.JwsBodies, body => Assert.DoesNotContain("token-1", body, StringComparison.Ordinal));

        var newOrderPayload = Decode(RequiredString(JsonNode.Parse(handler.JwsBodies[1])!.AsObject(), "payload"));
        var identifiers = JsonNode.Parse(newOrderPayload)!["identifiers"]!.AsArray();
        Assert.Equal(2, identifiers.Count);
        Assert.Equal("example.com", identifiers[0]!["value"]!.GetValue<string>());
        Assert.Equal("www.example.com", identifiers[1]!["value"]!.GetValue<string>());
    }

    private static string RequiredString(JsonObject json, string name) =>
        json[name]?.GetValue<string>() ?? throw new InvalidOperationException("missing " + name);

    private static string Decode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", _ => "" };
        return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
    }

    private sealed class MockAcmeHandler : HttpMessageHandler
    {
        private int _nonce;

        public List<string> JwsBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.TryAddWithoutValidation("Replay-Nonce", "nonce-" + (++_nonce));
            var path = request.RequestUri?.AbsolutePath ?? "/";

            if (request.Method == HttpMethod.Head && path == "/nonce")
                return response;

            if (request.Method == HttpMethod.Get && path == "/dir")
            {
                response.Content = Json("""
                {
                  "newNonce": "http://acme.test/nonce",
                  "newAccount": "http://acme.test/account",
                  "newOrder": "http://acme.test/order"
                }
                """);
                return response;
            }

            if (request.Method != HttpMethod.Post)
            {
                response.StatusCode = HttpStatusCode.NotFound;
                return response;
            }

            JwsBodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            switch (path)
            {
                case "/account":
                    response.StatusCode = HttpStatusCode.Created;
                    response.Headers.Location = new Uri("http://acme.test/acct/1");
                    response.Content = Json("{}");
                    break;
                case "/order":
                    response.StatusCode = HttpStatusCode.Created;
                    response.Content = Json("""
                    {
                      "status": "ready",
                      "authorizations": ["http://acme.test/authz/1"],
                      "finalize": "http://acme.test/finalize"
                    }
                    """);
                    break;
                case "/authz/1":
                    response.Content = Json("""
                    {
                      "status": "pending",
                      "challenges": [
                        {
                          "type": "http-01",
                          "url": "http://acme.test/chall/1",
                          "token": "token-1",
                          "status": "pending"
                        }
                      ]
                    }
                    """);
                    break;
                case "/chall/1":
                    response.Content = Json("""
                    {
                      "type": "http-01",
                      "url": "http://acme.test/chall/1",
                      "token": "token-1",
                      "status": "valid"
                    }
                    """);
                    break;
                case "/finalize":
                    response.Content = Json("""
                    {
                      "status": "valid",
                      "authorizations": ["http://acme.test/authz/1"],
                      "finalize": "http://acme.test/finalize",
                      "certificate": "http://acme.test/cert/1"
                    }
                    """);
                    break;
                case "/cert/1":
                    response.Content = new StringContent(CertificatePem, Encoding.ASCII);
                    break;
                default:
                    response.StatusCode = HttpStatusCode.NotFound;
                    break;
            }
            return response;
        }

        private static StringContent Json(string text) =>
            new(text, Encoding.UTF8, "application/json");
    }
}
