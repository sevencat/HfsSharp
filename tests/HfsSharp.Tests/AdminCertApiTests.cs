using System.Text;
using System.Text.Json.Nodes;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Xunit;

namespace HfsSharp.Tests;

public sealed class AdminCertApiTests : IDisposable
{
    private readonly string _dir;
    private readonly HfsStore _store;
    private readonly HfsConfigService _config;
    private readonly EventBus _events;
    private readonly AdminCertApi _admin;
    private readonly ApiDispatcher _api;
    private bool _allowAdmin = true;

    public AdminCertApiTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-admin-cert-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _store = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        _config = new HfsConfigService(_store);
        _events = new EventBus();
        var acme = new PlaceholderAcmeService(_config, _events, TimeSpan.FromMilliseconds(20));
        _admin = new AdminCertApi(acme, new FileCertificateStore(_config));
        _api = new ApiDispatcher
        {
            AdminAccess = (_, _) => _allowAdmin,
            AdminPossible = () => true,
        };
        _admin.Register(_api);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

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

    private static JsonObject MakeSettings(
        string challenge = "dns-01",
        string token = "secret-one",
        int dnsCount = 1,
        bool stringCredential = true)
    {
        var dns = new JsonArray();
        for (var index = 0; index < dnsCount; index++)
        {
            var credentials = new JsonObject();
            credentials["token"] = stringCredential
                ? (JsonNode?)JsonValue.Create(token)
                : (JsonNode?)JsonValue.Create(5);
            dns.Add((JsonNode?)new JsonObject
            {
                ["id"] = "dns" + index,
                ["provider"] = "Cloudflare",
                ["config_version"] = 1,
                ["credentials"] = credentials,
            });
        }
        return new JsonObject
        {
            ["domain"] = "example.test",
            ["renew"] = true,
            ["challenge"] = challenge,
            ["dns"] = dns,
        };
    }

    [Fact]
    public async Task GetAcme_And_SetAcme_Persist_Settings()
    {
        var (initialStatus, initial, _) = await CallAsync("get_acme", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpOk, initialStatus);
        Assert.Equal("", initial!["domain"]!.GetValue<string>());
        Assert.Equal("http-01", initial["challenge"]!.GetValue<string>());
        Assert.Empty(initial["dns"]!.AsArray());
        var providers = initial["providers"]!.AsArray();
        Assert.NotEmpty(providers);
        Assert.Contains(providers, p => p!["id"]!.GetValue<string>() == "Cloudflare"
            && p["config_version"]!.GetValue<int>() == 1
            && p["available"]!.GetValue<bool>());

        var (status, saved, _) = await CallAsync("set_acme", new JsonObject
        {
            ["settings"] = MakeSettings(),
        });
        Assert.Equal(HfsUris.HttpOk, status);
        Assert.Equal("example.test", saved!["domain"]!.GetValue<string>());
        Assert.True(saved["renew"]!.GetValue<bool>());
        var dns = Assert.Single(saved!["dns"]!.AsArray())!.AsObject();
        Assert.Equal("secret-one", dns["credentials"]!["token"]!.GetValue<string>());

        var reloaded = new HfsConfigService(_store);
        Assert.Equal("example.test", reloaded.Current.AcmeDomain);
        Assert.True(reloaded.Current.AcmeRenew);
        Assert.Equal("dns-01", reloaded.Current.AcmeChallenge);
        Assert.Single(reloaded.Current.AcmeDns);
        Assert.Equal("secret-one", reloaded.Current.AcmeDns[0]
            .GetProperty("credentials").GetProperty("token").GetString());
    }

    [Fact]
    public async Task SetAcme_Rejects_Invalid_Settings()
    {
        var (missing, _, _) = await CallAsync("set_acme", new JsonObject());
        Assert.Equal(HfsUris.HttpBadRequest, missing);

        var (badChallenge, _, _) = await CallAsync("set_acme", new JsonObject
        {
            ["settings"] = MakeSettings(challenge: "http-99"),
        });
        Assert.Equal(HfsUris.HttpBadRequest, badChallenge);

        var (tooManyDns, _, _) = await CallAsync("set_acme", new JsonObject
        {
            ["settings"] = MakeSettings(dnsCount: 2),
        });
        Assert.Equal(HfsUris.HttpBadRequest, tooManyDns);

        var (badCredentials, _, _) = await CallAsync("set_acme", new JsonObject
        {
            ["settings"] = MakeSettings(stringCredential: false),
        });
        Assert.Equal(HfsUris.HttpBadRequest, badCredentials);
    }

    [Fact]
    public async Task MakeCert_Validates_Params_And_Maps_Conflict_And_Error()
    {
        var (missingDomain, _, _) = await CallAsync("make_cert", new JsonObject());
        Assert.Equal(HfsUris.HttpBadRequest, missingDomain);

        var (badAltNames, _, _) = await CallAsync("make_cert", new JsonObject
        {
            ["domain"] = "example.test",
            ["altNames"] = new JsonArray((JsonNode?)JsonValue.Create(5)),
        });
        Assert.Equal(HfsUris.HttpBadRequest, badAltNames);

        var (wildcard, _, wildcardText) = await CallAsync("make_cert", new JsonObject
        {
            ["domain"] = "*.example.test",
        });
        Assert.Equal(HfsUris.HttpServerError, wildcard);
        Assert.Contains("Select a DNS provider", wildcardText, StringComparison.Ordinal);

        var (background, backgroundJson, _) = await CallAsync("make_cert", new JsonObject
        {
            ["domain"] = "example.test",
            ["background"] = true,
        });
        Assert.Equal(HfsUris.HttpOk, background);
        Assert.True(backgroundJson!["id"]!.GetValue<int>() > 0);

        var (conflict, _, _) = await CallAsync("make_cert", new JsonObject
        {
            ["domain"] = "example.test",
        });
        Assert.Equal(HfsUris.HttpConflict, conflict);
        await Task.Delay(80);
    }

    [Fact]
    public async Task GetAcmeStatus_Streams_Running_And_Error()
    {
        using var cts = new CancellationTokenSource();
        var stream = CallSseAsync("get_acme_status", cts.Token);
        await Task.Delay(30);

        var (status, response, _) = await CallAsync("make_cert", new JsonObject
        {
            ["domain"] = "example.test",
            ["background"] = true,
        });
        Assert.Equal(HfsUris.HttpOk, status);
        Assert.True(response!["id"]!.GetValue<int>() > 0);
        await Task.Delay(80);
        cts.Cancel();
        var text = await stream.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Contains("\"state\":\"idle\"", text, StringComparison.Ordinal);
        Assert.Contains("\"state\":\"running\"", text, StringComparison.Ordinal);
        Assert.Contains("\"state\":\"error\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetCert_Returns_None_Then_Info_After_SelfSigned()
    {
        var (noneStatus, none, _) = await CallAsync("get_cert", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpOk, noneStatus);
        Assert.True(none!["none"]!.GetValue<bool>());

        var prefix = Path.Combine(_dir, "self");
        var (status, json, _) = await CallAsync("make_self_signed_cert", new JsonObject
        {
            ["fileName"] = prefix,
        });
        Assert.Equal(HfsUris.HttpOk, status);
        Assert.Equal(prefix + ".cer", json!["cert"]!.GetValue<string>());
        Assert.Equal(prefix + ".key", json["private_key"]!.GetValue<string>());
        Assert.True(File.Exists(prefix + ".cer"));
        Assert.True(File.Exists(prefix + ".key"));
        Assert.Equal(prefix + ".cer", _config.Current.Cert);
        Assert.Equal(prefix + ".key", _config.Current.PrivateKey);

        var (certStatus, cert, _) = await CallAsync("get_cert", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpOk, certStatus);
        Assert.Equal("localhost", cert!["subject"]!["CN"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(cert["validTo"]!.GetValue<string>()));
        Assert.NotEmpty(cert["altNames"]!.AsArray());
    }

    [Fact]
    public async Task MakeSelfSignedCert_Without_File_Returns_Pem_And_Rejects_Bad_Attributes()
    {
        var (status, json, _) = await CallAsync("make_self_signed_cert", new JsonObject
        {
            ["attributes"] = new JsonObject { ["CN"] = "pem.test" },
        });
        Assert.Equal(HfsUris.HttpOk, status);
        Assert.Contains("BEGIN CERTIFICATE", json!["cert"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("BEGIN PRIVATE KEY", json["private_key"]!.GetValue<string>(), StringComparison.Ordinal);

        var (bad, _, _) = await CallAsync("make_self_signed_cert", new JsonObject
        {
            ["attributes"] = new JsonObject { ["CN"] = 5 },
        });
        Assert.Equal(HfsUris.HttpBadRequest, bad);
    }

    [Fact]
    public async Task Admin_Gate_Denies_Certificate_Apis()
    {
        _allowAdmin = false;
        var (status, json, _) = await CallAsync("get_cert", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpUnauthorized, status);
        Assert.True(json!["possible"]!.GetValue<bool>());
    }
}
