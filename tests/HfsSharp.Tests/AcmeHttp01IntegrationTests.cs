using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HfsSharp.Tests;

public sealed class AcmeHttp01IntegrationTests
{
    private const string Token = "integration-token";
    private const string CertificatePem = "-----BEGIN CERTIFICATE-----\nMOCK\n-----END CERTIFICATE-----\n";

    [Fact]
    public async Task MakeCert_Http01_Serves_Challenge_With_ForceHttps_And_Redacts_Logs()
    {
        var logs = new List<string>();
        var challenges = new AcmeChallengeStore();
        var certDir = Path.Combine(Path.GetTempPath(), "hfs-acme-integration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(certDir);
        HttpsFixture? fixture = null;
        HttpStatusCode? challengeStatus = null;
        string? servedKeyAuthorization = null;
        var completed = new TaskCompletionSource<AcmeStatus>(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            using var acmeStore = new HfsStore(Path.Combine(certDir, "acme.blite"));
            var acmeConfig = new HfsConfigService(acmeStore);
            var acmeEvents = new EventBus();
            var certificateStore = new TempCertificateStore(acmeConfig, certDir);
            var handler = new MockAcmeHandler(async token =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, "/.well-known/acme-challenge/" + token);
                request.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.5");
                var response = await fixture!.Http.SendAsync(request);
                challengeStatus = response.StatusCode;
                servedKeyAuthorization = response.IsSuccessStatusCode
                    ? await response.Content.ReadAsStringAsync()
                    : null;
            });
            var acme = new AcmeService(
                acmeConfig,
                acmeEvents,
                certificateStore,
                challenges,
                new AcmeServiceOptions
                {
                    DirectoryUri = new Uri("http://acme.test/dir"),
                    Handler = handler,
                    PollInterval = TimeSpan.Zero,
                },
                logs.Add);
            acmeEvents.On<AcmeStatus>(AcmeService.StatusEvent, status =>
            {
                if (status.State is "done" or "error")
                    completed.TrySetResult(status);
            });

            await using var f = await HttpsFixture.CreateAsync(
                config => config.SetValues(new Dictionary<string, JsonElement?>
                {
                    ["force_https"] = Json("true"),
                    ["proxies"] = Json("1"),
                }),
                hooks => hooks.Acme = (context, state) => challenges.TryHandle(context, state),
                api =>
                {
                    api.AdminAccess = (_, _) => true;
                    api.AdminPossible = () => true;
                    new AdminCertApi(acme, certificateStore).Register(api);
                });
            fixture = f;

            var request = new HttpRequestMessage(HttpMethod.Post, "/~/api/make_cert")
            {
                Content = new StringContent(
                    """{"domain":"example.com","background":true}""",
                    Encoding.UTF8,
                    "application/json"),
            };
            request.Headers.TryAddWithoutValidation("x-hfs-anti-csrf", "1");
            var response = await f.Http.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var makeJson = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            Assert.True(makeJson["id"]!.GetValue<int>() > 0);

            var status = await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("done", status.State);
            Assert.Equal(HttpStatusCode.OK, challengeStatus);
            Assert.Equal(Token + "." + ComputeThumbprint(), servedKeyAuthorization);
            Assert.False(challenges.IsActive);
            Assert.Equal(0, challenges.Count);
            Assert.Equal(CertificatePem, File.ReadAllText(Path.Combine(certDir, "acme.cer")));
            Assert.Contains("BEGIN PRIVATE KEY", File.ReadAllText(Path.Combine(certDir, "acme.key")), StringComparison.Ordinal);
            Assert.Equal(Path.Combine(certDir, "acme.cer"), acmeConfig.Current.Cert);
            Assert.Equal(Path.Combine(certDir, "acme.key"), acmeConfig.Current.PrivateKey);

            var allLogs = string.Join("\n", logs);
            Assert.DoesNotContain(Token, allLogs, StringComparison.Ordinal);
            Assert.DoesNotContain("nonce-", allLogs, StringComparison.Ordinal);
            Assert.DoesNotContain("BEGIN PRIVATE KEY", allLogs, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(certDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TryHandle_Serves_Only_Active_Known_Tokens()
    {
        var challenges = new AcmeChallengeStore();
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        context.Request.Method = "GET";
        context.Request.Path = "/.well-known/acme-challenge/abc123";
        var state = new HfsRequestState { Context = context };
        Assert.False(challenges.TryHandle(context, state));

        challenges.SetActive(true);
        Assert.False(challenges.TryHandle(context, state)); // unknown token falls through

        challenges.Set("abc123", "abc123.thumbprint");
        Assert.True(challenges.TryHandle(context, state));
        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal("abc123.thumbprint", Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
        Assert.True(state.SkipFilters);

        context.Request.Path = "/.well-known/acme-challenge/abc123/extra";
        Assert.False(challenges.TryHandle(context, state));
        context.Request.Path = "/.well-known/acme-challenge/abc123";
        context.Request.Method = "POST";
        Assert.False(challenges.TryHandle(context, state));

        context.Request.Method = "HEAD";
        Assert.True(challenges.TryHandle(context, state));
        Assert.Equal(200, context.Response.StatusCode);
    }

    private static string ComputeThumbprint()
    {
        // Deterministic check via the JWK embedded in the first JWS of the mock flow.
        var jws = MockAcmeHandler.LastJws ?? throw new InvalidOperationException("No JWS was sent");
        var header = JsonNode.Parse(jws)!["protected"]!.GetValue<string>();
        var jwk = JsonNode.Parse(Decode(header))!["jwk"]!.AsObject();
        var canonical = new JsonObject
        {
            ["crv"] = jwk["crv"]!.GetValue<string>(),
            ["kty"] = jwk["kty"]!.GetValue<string>(),
            ["x"] = jwk["x"]!.GetValue<string>(),
            ["y"] = jwk["y"]!.GetValue<string>(),
        };
        return Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToJsonString())));
    }

    private static string Decode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", _ => "" };
        return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private sealed class TempCertificateStore(HfsConfigService config, string dir) : ICertificateStore
    {
        public CertificateInfo? GetCurrent() => null;

        public Task<CertificateSaveResult> SaveSelfSignedAsync(
            string certPem, string privateKeyPem, string? fileName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CertificateSaveResult> SaveIssuedAsync(
            string certPem, string privateKeyPem, CancellationToken cancellationToken = default)
        {
            var certPath = Path.Combine(dir, "acme.cer");
            var keyPath = Path.Combine(dir, "acme.key");
            File.WriteAllText(keyPath, privateKeyPem, Encoding.ASCII);
            File.WriteAllText(certPath, certPem, Encoding.ASCII);
            config.SetValues(new Dictionary<string, JsonElement?>
            {
                ["cert"] = Json("\"" + certPath.Replace("\\", "\\\\") + "\""),
                ["private_key"] = Json("\"" + keyPath.Replace("\\", "\\\\") + "\""),
            });
            return Task.FromResult(new CertificateSaveResult(
                certPem, privateKeyPem, new CertificatePaths(certPath, keyPath)));
        }
    }

    private sealed class MockAcmeHandler(Func<string, Task> onChallenge) : HttpMessageHandler
    {
        private int _nonce;

        public static string? LastJws { get; private set; }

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

            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            LastJws ??= body;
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
                    response.Content = Json($$"""
                    {
                      "status": "pending",
                      "challenges": [
                        {
                          "type": "http-01",
                          "url": "http://acme.test/chall/1",
                          "token": "{{Token}}",
                          "status": "pending"
                        }
                      ]
                    }
                    """);
                    break;
                case "/chall/1":
                    await onChallenge(Token);
                    response.Content = Json($$"""
                    {
                      "type": "http-01",
                      "url": "http://acme.test/chall/1",
                      "token": "{{Token}}",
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
