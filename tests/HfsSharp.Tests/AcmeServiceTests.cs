using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HfsSharp.Tests;

public sealed class AcmeServiceTests : IDisposable
{
    private const string Token = "token-http01";
    private const string CertificatePem = "-----BEGIN CERTIFICATE-----\nMOCK\n-----END CERTIFICATE-----\n";

    private readonly string _dir;
    private readonly HfsStore _store;
    private readonly HfsConfigService _config;
    private readonly EventBus _events;
    private readonly AcmeChallengeStore _challenges;
    private readonly RecordingCertificateStore _certificates;
    private readonly List<string> _logs = [];

    public AcmeServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-acme-service-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _store = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        _config = new HfsConfigService(_store);
        _events = new EventBus();
        _challenges = new AcmeChallengeStore();
        _certificates = new RecordingCertificateStore();
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private AcmeService CreateService(HttpMessageHandler handler, AcmeServiceOptions? options = null) => new(
        _config,
        _events,
        _certificates,
        _challenges,
        new AcmeServiceOptions
        {
            DirectoryUri = options?.DirectoryUri ?? new Uri("http://acme.test/dir"),
            Handler = handler,
            PollInterval = options?.PollInterval ?? TimeSpan.Zero,
            MaxPollAttempts = options?.MaxPollAttempts ?? 30,
            DnsSolverFactory = options?.DnsSolverFactory,
        },
        _logs.Add);

    [Fact]
    public async Task StartRequest_Completes_Http01_Flow_And_Stores_KeyAuthorization()
    {
        using var handler = new MockAcmeHandler(_challenges);
        var service = CreateService(handler);
        string? keyAuthorizationAtValidation = null;
        handler.ChallengeValidated = keyAuthorization =>
        {
            keyAuthorizationAtValidation = _challenges.TryGet(Token, out var value) ? value : null;
            Assert.Equal(Token + "." + ComputeThumbprint(handler.JwsBodies[0]), keyAuthorization);
        };

        var statuses = new List<AcmeStatus>();
        using var cts = new CancellationTokenSource();
        var subscriber = Task.Run(async () =>
        {
            await foreach (var status in service.SubscribeStatusAsync(cts.Token))
            {
                statuses.Add(status);
                if (status.State is "done" or "error")
                    break;
            }
        });

        var request = service.StartRequest("example.com", "admin@example.com", ["www.example.com"], CancellationToken.None);
        var result = await request.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        await subscriber.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();

        Assert.Equal("done", result.State);
        Assert.Equal("Certificate created", result.Message);
        Assert.Equal(CertificatePem, _certificates.CertPem);
        Assert.Contains("BEGIN PRIVATE KEY", _certificates.PrivateKeyPem, StringComparison.Ordinal);
        Assert.Equal(Token + "." + ComputeThumbprint(handler.JwsBodies[0]), keyAuthorizationAtValidation);
        Assert.Equal(0, _challenges.Count);
        Assert.Null(handler.CsrError);
        Assert.Contains(handler.CsrNames, name => name == "example.com");
        Assert.Contains(handler.CsrNames, name => name == "www.example.com");
        Assert.Contains(statuses, status => status.State == "running" && status.Message == "Validating domain");
        Assert.Contains(statuses, status => status.State == "done");

        var allText = string.Join("\n", _logs.Concat(statuses.Select(status => status.Message)));
        Assert.DoesNotContain(Token, allText, StringComparison.Ordinal);
        Assert.DoesNotContain("nonce-", allText, StringComparison.Ordinal);
        Assert.DoesNotContain("BEGIN PRIVATE KEY", allText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("*.example.com", "http-01", "Select a DNS provider for wildcard certificates")]
    [InlineData("example.com", "dns-01", "Select a DNS provider for DNS-01 validation")]
    public async Task StartRequest_Rejects_Unsupported_Challenge(string domain, string challenge, string expected)
    {
        using var handler = new MockAcmeHandler(_challenges);
        var service = CreateService(handler);
        await service.SetSettingsAsync(new AcmeSettings("example.com", false, challenge, []));

        var request = service.StartRequest(domain, null, [], CancellationToken.None);
        var result = await request.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("error", result.State);
        Assert.Equal(expected, result.Message);
        Assert.Empty(handler.JwsBodies);
        Assert.Null(_certificates.CertPem);
    }

    [Fact]
    public async Task StartRequest_With_Dns01_Presents_And_Cleans_Up_Expected_Txt_Value()
    {
        using var handler = new MockAcmeHandler(_challenges) { ChallengeType = "dns-01" };
        var presented = new List<(string Domain, string Value)>();
        var cleaned = new List<string>();
        var solver = new FakeDnsSolver((domain, value) =>
        {
            presented.Add((domain, value));
            return Task.FromResult<Func<CancellationToken, Task>>(ct =>
            {
                cleaned.Add(domain);
                return Task.CompletedTask;
            });
        });
        var service = CreateService(handler, new AcmeServiceOptions
        {
            DirectoryUri = new Uri("http://acme.test/dir"),
            DnsSolverFactory = _ => solver,
        });
        await service.SetSettingsAsync(new AcmeSettings("example.com", false, "dns-01",
            [new AcmeDnsConfig("cfg", "Cloudflare", 1, new Dictionary<string, string> { ["token"] = "t" })]));

        var request = service.StartRequest("example.com", null, [], CancellationToken.None);
        var result = await request.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.State == "done", result.Message);
        var (domain, txt) = Assert.Single(presented);
        Assert.Equal("example.com", domain);
        var keyAuthorization = Token + "." + ComputeThumbprint(handler.JwsBodies[0]);
        var expected = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(keyAuthorization)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal(expected, txt);
        Assert.Equal("example.com", Assert.Single(cleaned));
    }

    [Fact]
    public async Task StartRequest_Redacts_Secrets_From_Error_Status_And_Log()
    {
        const string secretToken = "secret-challenge-token";
        using var handler = new ThrowingAcmeHandler(secretToken);
        var service = CreateService(handler);

        var request = service.StartRequest("example.com", null, [], CancellationToken.None);
        var status = await request.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("error", status.State);
        Assert.Contains("[redacted]", status.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secretToken, status.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("nonce-failing123", status.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET KEY MATERIAL", status.Message, StringComparison.Ordinal);
        Assert.False(_challenges.IsActive);
        Assert.Equal(0, _challenges.Count);

        var allLogs = string.Join("\n", _logs);
        Assert.DoesNotContain(secretToken, allLogs, StringComparison.Ordinal);
        Assert.DoesNotContain("nonce-failing123", allLogs, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET KEY MATERIAL", allLogs, StringComparison.Ordinal);
    }

    [Fact]
    public void AcmeCsr_Create_Produces_Valid_PrivateKey_And_San()
    {
        var (keyPem, csrDer) = AcmeCsr.Create(["example.com", "www.example.com", "127.0.0.1"]);
        using var rsa = RSA.Create();
        rsa.ImportFromPem(keyPem);

        var csr = CertificateRequest.LoadSigningRequest(csrDer, HashAlgorithmName.SHA256);
        Assert.Equal("CN=example.com", csr.SubjectName.Decode(X500DistinguishedNameFlags.UseUTF8Encoding));
        var san = ReadSan(csrDer);
        Assert.Contains("example.com", san.EnumerateDnsNames());
        Assert.Contains("www.example.com", san.EnumerateDnsNames());
        Assert.Contains(IPAddress.Loopback, san.EnumerateIPAddresses());
    }

    [Fact]
    public void AcmeCsr_Create_Omits_CommonName_For_Ip_Only()
    {
        var (_, csrDer) = AcmeCsr.Create(["127.0.0.1"]);
        var csr = CertificateRequest.LoadSigningRequest(csrDer, HashAlgorithmName.SHA256);
        Assert.Equal("", csr.SubjectName.Decode(X500DistinguishedNameFlags.UseUTF8Encoding));
        var san = ReadSan(csrDer);
        Assert.Contains(IPAddress.Loopback, san.EnumerateIPAddresses());
    }

    [Fact]
    public void AcmeRedaction_Removes_Tokens_Nonces_And_PrivateKeys()
    {
        _challenges.Set("secret-token-value", "secret-token-value.thumbprint-value");
        var text = "nonce=nonce-123456 token=secret-token-value.thumbprint-value " +
                   "-----BEGIN PRIVATE KEY-----\nMII secret\n-----END PRIVATE KEY-----";
        var sanitized = AcmeRedaction.Sanitize(text, _challenges);
        Assert.DoesNotContain("secret-token-value", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("thumbprint-value", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("nonce-123456", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("MII secret", sanitized, StringComparison.Ordinal);
        Assert.Contains("[redacted]", sanitized, StringComparison.Ordinal);
    }

    private static X509SubjectAlternativeNameExtension ReadSan(byte[] csrDer)
    {
        var csr = CertificateRequest.LoadSigningRequest(
            csrDer,
            HashAlgorithmName.SHA256,
            CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);
        return csr.CertificateExtensions.OfType<X509SubjectAlternativeNameExtension>().Single();
    }

    private static string ComputeThumbprint(string jwsBody)
    {
        var protectedHeader = JsonNode.Parse(jwsBody)!["protected"]!.GetValue<string>();
        var json = JsonNode.Parse(Decode(protectedHeader))!["jwk"]!.AsObject();
        var canonical = new JsonObject
        {
            ["crv"] = json["crv"]!.GetValue<string>(),
            ["kty"] = json["kty"]!.GetValue<string>(),
            ["x"] = json["x"]!.GetValue<string>(),
            ["y"] = json["y"]!.GetValue<string>(),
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

    private sealed class RecordingCertificateStore : ICertificateStore
    {
        public string? CertPem { get; private set; }
        public string? PrivateKeyPem { get; private set; }

        public CertificateInfo? GetCurrent() => null;

        public Task<CertificateSaveResult> SaveSelfSignedAsync(
            string certPem, string privateKeyPem, string? fileName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CertificateSaveResult> SaveIssuedAsync(
            string certPem, string privateKeyPem, CancellationToken cancellationToken = default)
        {
            CertPem = certPem;
            PrivateKeyPem = privateKeyPem;
            return Task.FromResult(new CertificateSaveResult(
                certPem,
                privateKeyPem,
                new CertificatePaths("acme.cer", "acme.key")));
        }
    }

    private sealed class FakeDnsSolver(
        Func<string, string, Task<Func<CancellationToken, Task>>> present) : IAcmeDnsSolver
    {
        public Task<Func<CancellationToken, Task>> PresentAsync(
            string domain, string txtValue, CancellationToken cancellationToken = default) =>
            present(domain, txtValue);
    }

    private sealed class MockAcmeHandler : HttpMessageHandler
    {
        private readonly AcmeChallengeStore _challenges;
        private int _nonce;

        public MockAcmeHandler(AcmeChallengeStore challenges) => _challenges = challenges;

        public List<string> JwsBodies { get; } = [];
        public string ChallengeType { get; init; } = "http-01";
        public Action<string?>? ChallengeValidated { get; set; }
        public string? CsrError { get; private set; }
        public List<string> CsrNames { get; } = [];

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
            JwsBodies.Add(body);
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
                          "type": "{{ChallengeType}}",
                          "url": "http://acme.test/chall/1",
                          "token": "{{Token}}",
                          "status": "pending"
                        }
                      ]
                    }
                    """);
                    break;
                case "/chall/1":
                    _challenges.TryGet(Token, out var keyAuthorization);
                    ChallengeValidated?.Invoke(keyAuthorization);
                    response.Content = Json($$"""
                    {
                      "type": "{{ChallengeType}}",
                      "url": "http://acme.test/chall/1",
                      "token": "{{Token}}",
                      "status": "valid"
                    }
                    """);
                    break;
                case "/finalize":
                    var payload = Decode(JsonNode.Parse(body)!["payload"]!.GetValue<string>());
                    var csrText = JsonNode.Parse(payload)!["csr"]!.GetValue<string>();
                    var padded = csrText.Replace('-', '+').Replace('_', '/');
                    padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", _ => "" };
                    try
                    {
                        var csrBytes = Convert.FromBase64String(padded);
                        var csr = CertificateRequest.LoadSigningRequest(csrBytes, HashAlgorithmName.SHA256);
                        var san = ReadSan(csrBytes);
                        CsrNames.AddRange(san.EnumerateDnsNames());
                        CsrNames.AddRange(san.EnumerateIPAddresses().Select(ip => ip.ToString()));
                    }
                    catch (Exception error)
                    {
                        CsrError = error.Message;
                    }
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

    private sealed class ThrowingAcmeHandler(string token) : HttpMessageHandler
    {
        private int _nonce;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.TryAddWithoutValidation("Replay-Nonce", "nonce-failing" + (++_nonce));
            var path = request.RequestUri?.AbsolutePath ?? "/";
            if (request.Method == HttpMethod.Head && path == "/nonce")
                return Task.FromResult(response);
            if (request.Method == HttpMethod.Get && path == "/dir")
            {
                response.Content = Json("""
                {
                  "newNonce": "http://acme.test/nonce",
                  "newAccount": "http://acme.test/account",
                  "newOrder": "http://acme.test/order"
                }
                """);
                return Task.FromResult(response);
            }
            if (request.Method == HttpMethod.Post && path == "/account")
            {
                response.StatusCode = HttpStatusCode.Created;
                response.Headers.Location = new Uri("http://acme.test/acct/1");
                response.Content = Json("{}");
                return Task.FromResult(response);
            }
            if (request.Method == HttpMethod.Post && path == "/order")
            {
                response.StatusCode = HttpStatusCode.Created;
                response.Content = Json("""
                {
                  "status": "ready",
                  "authorizations": ["http://acme.test/authz/1"],
                  "finalize": "http://acme.test/finalize"
                }
                """);
                return Task.FromResult(response);
            }
            if (request.Method == HttpMethod.Post && path == "/authz/1")
            {
                response.Content = Json($$"""
                {
                  "status": "pending",
                  "challenges": [
                    {
                      "type": "http-01",
                      "url": "http://acme.test/chall/1",
                      "token": "{{token}}",
                      "status": "pending"
                    }
                  ]
                }
                """);
                return Task.FromResult(response);
            }
            throw new InvalidOperationException(
                $"CA rejected (nonce=nonce-failing123) challenge {token}.{token} " +
                "-----BEGIN PRIVATE KEY-----\nSECRET KEY MATERIAL\n-----END PRIVATE KEY-----");
        }

        private static StringContent Json(string text) =>
            new(text, Encoding.UTF8, "application/json");
    }
}
