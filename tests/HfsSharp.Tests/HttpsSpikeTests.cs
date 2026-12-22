using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Logging;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HfsSharp.Tests;

internal sealed class HttpsFixture : IAsyncDisposable
{
    private readonly string _dir;
    private readonly HfsStore _store;

    private HttpsFixture(string dir, HfsStore store, HfsConfigService config, EventBus events, LogManager logs, HfsHost host, HttpClient http, HttpClient https, int httpPort, int httpsPort)
    {
        _dir = dir;
        _store = store;
        Config = config;
        Events = events;
        Logs = logs;
        Host = host;
        Http = http;
        Https = https;
        HttpPort = httpPort;
        HttpsPort = httpsPort;
    }

    public HfsConfigService Config { get; }
    public EventBus Events { get; }
    public LogManager Logs { get; }
    public HfsHost Host { get; }
    public HttpClient Http { get; }
    public HttpClient Https { get; }
    public int HttpPort { get; }
    public int HttpsPort { get; }
    public string Dir => _dir;

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static HttpClientHandler CreateTrustingHandler() => new()
    {
        AllowAutoRedirect = false,
        ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
    };

    public static async Task<HttpsFixture> CreateAsync(
        Action<HfsConfigService>? configure = null,
        Action<PipelineHooks>? configureHooks = null,
        Action<ApiDispatcher>? configureApi = null,
        bool startHttps = true)
    {
        var dir = Path.Combine(Path.GetTempPath(), "hfs-https-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var store = new HfsStore(Path.Combine(dir, "hfs.blite"));
        var config = new HfsConfigService(store);
        var httpPort = GetFreePort();
        var httpsPort = GetFreePort();
        var selfSigned = SelfSignedCertificate.Create();
        var certPath = Path.Combine(dir, "test.cer");
        var keyPath = Path.Combine(dir, "test.key");
        File.WriteAllText(certPath, selfSigned.CertPem);
        File.WriteAllText(keyPath, selfSigned.PrivateKeyPem);

        var values = new Dictionary<string, JsonElement?>
        {
            ["port"] = Json(httpPort.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ["https_port"] = Json((startHttps ? httpsPort : -1).ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ["listen_interface"] = Json("\"127.0.0.1\""),
            ["force_https"] = Json("false"),
            ["cert"] = Json("\"" + certPath.Replace("\\", "\\\\") + "\""),
            ["private_key"] = Json("\"" + keyPath.Replace("\\", "\\\\") + "\""),
            ["log"] = Json("\"" + Path.Combine(dir, "logs", "access.log").Replace("\\", "\\\\") + "\""),
            ["error_log"] = Json("\"" + Path.Combine(dir, "logs", "access-error.log").Replace("\\", "\\\\") + "\""),
            ["log_rotation"] = Json("\"\""),
            ["dont_log_net"] = Json("\"\""),
        };
        config.SetValues(values);
        configure?.Invoke(config);

        var events = new EventBus();
        var logs = new LogManager(config, events, enableDebugLog: false);
        var api = new ApiDispatcher();
        configureApi?.Invoke(api);
        var hooks = new PipelineHooks();
        configureHooks?.Invoke(hooks);

        var host = HfsHost.Create(new HfsHostOptions
        {
            Config = config,
            Events = events,
            Logs = logs,
            Api = api,
            Hooks = hooks,
        });
        await host.StartAsync();

        var http = new HttpClient(CreateTrustingHandler())
        {
            BaseAddress = new Uri($"http://127.0.0.1:{httpPort}"),
            Timeout = TimeSpan.FromSeconds(15),
        };
        var https = new HttpClient(CreateTrustingHandler())
        {
            BaseAddress = new Uri($"https://127.0.0.1:{httpsPort}"),
            Timeout = TimeSpan.FromSeconds(15),
        };
        return new HttpsFixture(dir, store, config, events, logs, host, http, https, httpPort, httpsPort);
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        Https.Dispose();
        await Host.DisposeAsync();
        Logs.Dispose();
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }
}

public class HttpsSpikeTests
{
    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    [Fact]
    public async Task Https_Pem_Certificate_Loads_And_Serves_Requests()
    {
        await using var f = await HttpsFixture.CreateAsync();

        Assert.NotNull(f.Host.HttpsPort);
        Assert.Equal(f.HttpsPort, f.Host.HttpsPort);
        Assert.Null(f.Host.CertificateError);

        var https = await f.Https.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, https.StatusCode);
        var json = JsonNode.Parse(await https.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("ok", json["status"]!.GetValue<string>());

        // HTTP listener simultaneously serves the same pipeline
        var http = await f.Http.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, http.StatusCode);
    }

    [Fact]
    public async Task Https_Serves_Sni_And_Multiple_Hosts_With_Single_Cert()
    {
        await using var f = await HttpsFixture.CreateAsync();

        var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Host = "files.example.com";
        var response = await f.Https.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // Verify TLS handshake succeeds for an unrelated SNI host name
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, f.HttpsPort);
        using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
        await ssl.AuthenticateAsClientAsync("other.example.com");
        Assert.True(ssl.IsAuthenticated);
        using var cert = new X509Certificate2(ssl.RemoteCertificate!);
        Assert.Contains("CN=localhost", cert.Subject, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Pkcs12_Certificate_Loads()
    {
        await using var f = await HttpsFixture.CreateAsync(startHttps: false);

        var selfSigned = SelfSignedCertificate.Create();
        var pemCert = X509Certificate2.CreateFromPem(selfSigned.CertPem, selfSigned.PrivateKeyPem);
        var pfxPath = Path.Combine(f.Dir, "bundle.pfx");
        File.WriteAllBytes(pfxPath, pemCert.Export(X509ContentType.Pkcs12));

        var cfg = new HfsConfig { Cert = pfxPath, HttpsPort = 8443 };
        Assert.True(HfsHost.TryLoadCertificate(cfg, out var loaded, out var error), error);
        Assert.NotNull(loaded);
        Assert.True(loaded!.HasPrivateKey);
        Assert.Null(error);
        loaded.Dispose();
        pemCert.Dispose();
    }

    [Fact]
    public async Task SelfSignedCertificate_Generates_Usable_Pem_Pair()
    {
        var generated = SelfSignedCertificate.Create(new Dictionary<string, string> { ["CN"] = "myhost.example" }, validityDays: 30);
        Assert.Contains("-----BEGIN CERTIFICATE-----", generated.CertPem);
        Assert.Contains("-----BEGIN PRIVATE KEY-----", generated.PrivateKeyPem);

        var cfg = new HfsConfig { Cert = generated.CertPem, PrivateKey = generated.PrivateKeyPem, HttpsPort = 8443 };
        Assert.True(HfsHost.TryLoadCertificate(cfg, out var cert, out var error), error);
        Assert.NotNull(cert);
        using (cert)
        {
            Assert.True(cert!.HasPrivateKey);
            Assert.Contains("CN=myhost.example", cert.Subject);
            Assert.True(cert.NotAfter > DateTime.Now.AddDays(25));
            var san = cert.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
            Assert.NotNull(san);
            Assert.Contains("localhost", san!.EnumerateDnsNames());
        }

        // Config form with paths works too
        var dir = Path.Combine(Path.GetTempPath(), "hfs-cert-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var certPath = Path.Combine(dir, "self.cer");
            var keyPath = Path.Combine(dir, "self.key");
            File.WriteAllText(certPath, generated.CertPem);
            File.WriteAllText(keyPath, generated.PrivateKeyPem);
            var fromPaths = new HfsConfig { Cert = certPath, PrivateKey = keyPath, HttpsPort = 8443 };
            Assert.True(HfsHost.TryLoadCertificate(fromPaths, out var loaded, out var pathError), pathError);
            Assert.True(loaded!.HasPrivateKey);
            loaded.Dispose();
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public void TryLoadCertificate_Reports_Missing_Or_Invalid_Materials()
    {
        Assert.False(HfsHost.TryLoadCertificate(new HfsConfig { HttpsPort = 8443 }, out _, out var missingCert));
        Assert.Equal("missing cert", missingCert);

        Assert.False(HfsHost.TryLoadCertificate(new HfsConfig { Cert = "dummy.cer", HttpsPort = 8443 }, out _, out var missingKey));
        Assert.Equal("missing private key", missingKey);

        var generated = SelfSignedCertificate.Create();
        Assert.False(HfsHost.TryLoadCertificate(new HfsConfig
        {
            Cert = generated.CertPem,
            PrivateKey = generated.PrivateKeyPem.Replace("PRIVATE KEY", "BROKEN KEY", StringComparison.Ordinal),
            HttpsPort = 8443,
        }, out _, out var broken));
        Assert.NotNull(broken);

        Assert.False(HfsHost.TryLoadCertificate(new HfsConfig { Cert = "no-such-file.cer", PrivateKey = "no-such-file.key", HttpsPort = 8443 }, out _, out var unreadable));
        Assert.NotNull(unreadable);
    }

    [Fact]
    public async Task Https_Port_Disabled_Or_Invalid_Cert_Keeps_Http_Working()
    {
        await using var f = await HttpsFixture.CreateAsync(
            config => config.SetValues(new Dictionary<string, JsonElement?>
            {
                ["https_port"] = Json("8443"),
                ["cert"] = Json("\"nonexistent-cert.cer\""),
                ["private_key"] = Json("\"nonexistent.key\""),
            }),
            startHttps: false);

        Assert.Null(f.Host.HttpsPort);
        Assert.False(string.IsNullOrEmpty(f.Host.CertificateError));
        Assert.Contains("nonexistent-cert.cer", f.Host.CertificateError, StringComparison.Ordinal);
        var http = await f.Http.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, http.StatusCode);
        Assert.DoesNotContain(f.Host.Addresses, a => a.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ForceHttps_Redirects_To_Actual_Https_Port()
    {
        await using var f = await HttpsFixture.CreateAsync(
            config => config.SetValues(new Dictionary<string, JsonElement?>
            {
                ["proxies"] = Json("1"),
                ["force_https"] = Json("true"),
            }));

        // remote client (via forwarded ip) gets 307 to the bound HTTPS port
        var request = new HttpRequestMessage(HttpMethod.Post, "/~/api/get_any");
        request.Headers.Host = "example.com";
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.5");
        var response = await f.Http.SendAsync(request);
        Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
        Assert.Equal($"https://example.com:{f.HttpsPort}/~/api/get_any", response.Headers.Location?.OriginalString);

        // localhost is exempt; the same request over HTTPS reaches the pipeline (404 since no API registered)
        var local = await f.Http.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, local.StatusCode);

        var httpsRequest = new HttpRequestMessage(HttpMethod.Post, "/~/api/get_any");
        httpsRequest.Headers.Host = "example.com";
        httpsRequest.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.5");
        var httpsResponse = await f.Https.SendAsync(httpsRequest);
        Assert.Equal(HttpStatusCode.BadRequest, httpsResponse.StatusCode); // invalid api, not a redirect
    }

    [Fact]
    public async Task Acme_Http01_Challenge_Hook_Serves_Token_Before_Other_Middleware()
    {
        var tokens = new Dictionary<string, string>
        {
            ["abc123"] = "abc123.thumbprint-value",
        };
        await using var f = await HttpsFixture.CreateAsync(
            config => config.SetValues(new Dictionary<string, JsonElement?>
            {
                ["force_https"] = Json("true"),
                ["proxies"] = Json("1"),
            }),
            hooks =>
            {
                hooks.Acme = (ctx, state) =>
                {
                    const string prefix = "/.well-known/acme-challenge/";
                    // early hooks run before prepareState: use the raw request path
                    var rawPath = ctx.Request.Path.Value ?? "/";
                    if (!rawPath.StartsWith(prefix, StringComparison.Ordinal))
                        return false;
                    if (!tokens.TryGetValue(rawPath[prefix.Length..], out var value))
                        return false;
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "text/plain";
                    ctx.Response.WriteAsync(value).GetAwaiter().GetResult();
                    state.SkipFilters = true;
                    return true;
                };
            });

        // Challenge is served over HTTP even with force_https and a remote client
        var request = new HttpRequestMessage(HttpMethod.Get, "/.well-known/acme-challenge/abc123");
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.5");
        var response = await f.Http.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("abc123.thumbprint-value", await response.Content.ReadAsStringAsync());

        // Unknown token falls through to normal pipeline (404, not the hook body)
        var missing = await f.Http.GetAsync("/.well-known/acme-challenge/other");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Https_Api_And_Redirect_Work_Over_Tls()
    {
        await using var f = await HttpsFixture.CreateAsync(configureApi: api =>
        {
            api.Register("get_info", async (ctx, state, _) =>
            {
                var payload = new JsonObject
                {
                    ["secure"] = state.Secure,
                    ["clientIp"] = state.ClientIp,
                };
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(payload.ToJsonString());
            });
        });

        var response = await f.Https.GetAsync("/~/api/get_info");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.True(json["secure"]!.GetValue<bool>());
        Assert.Equal("127.0.0.1", json["clientIp"]!.GetValue<string>());

        var redirect = await f.Https.GetAsync("/~/admin");
        Assert.Equal(HttpStatusCode.Found, redirect.StatusCode);
        Assert.Equal("/~/admin/", redirect.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task RunAsync_Exposes_Bound_Https_Port_Before_Serving()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hfs-runasync-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var store = new HfsStore(Path.Combine(dir, "hfs.blite"));
        var config = new HfsConfigService(store);
        var httpPort = 0;
        var httpsPort = 0;
        {
            using var l1 = new TcpListener(IPAddress.Loopback, 0); l1.Start(); httpPort = ((IPEndPoint)l1.LocalEndpoint).Port;
            using var l2 = new TcpListener(IPAddress.Loopback, 0); l2.Start(); httpsPort = ((IPEndPoint)l2.LocalEndpoint).Port;
        }
        var selfSigned = SelfSignedCertificate.Create();
        config.SetValues(new Dictionary<string, JsonElement?>
        {
            ["port"] = Json(httpPort.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ["https_port"] = Json(httpsPort.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ["listen_interface"] = Json("\"127.0.0.1\""),
            ["force_https"] = Json("true"),
            ["proxies"] = Json("1"),
            ["cert"] = Json("\"" + System.Text.Json.JsonEncodedText.Encode(selfSigned.CertPem).ToString() + "\""),
            ["private_key"] = Json("\"" + System.Text.Json.JsonEncodedText.Encode(selfSigned.PrivateKeyPem).ToString() + "\""),
            ["log"] = Json("\"\""),
            ["error_log"] = Json("\"\""),
        });
        var events = new EventBus();
        var logs = new LogManager(config, events, enableDebugLog: false);
        await using var host = HfsHost.Create(new HfsHostOptions
        {
            Config = config,
            Events = events,
            Logs = logs,
            Hooks = new PipelineHooks(),
        });

        using var cts = new CancellationTokenSource();
        var runTask = host.RunAsync(cts.Token);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (host.HttpsPort is null && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.Equal(httpsPort, host.HttpsPort);

        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var http = new HttpClient(handler) { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}") };
        var request = new HttpRequestMessage(HttpMethod.Get, "/hello");
        request.Headers.Host = "example.com";
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.5");
        var response = await http.SendAsync(request);
        Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
        Assert.Equal($"https://example.com:{httpsPort}/hello", response.Headers.Location?.OriginalString);

        cts.Cancel();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        logs.Dispose();
        store.Dispose();
        try { Directory.Delete(dir, true); } catch { }
    }
}
