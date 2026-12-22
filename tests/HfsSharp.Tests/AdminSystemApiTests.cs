using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HfsSharp.Tests;

public sealed class AdminSystemApiTests : IDisposable
{
    private readonly string _dir;
    private readonly HfsStore _store;
    private readonly HfsConfigService _config;
    private readonly AccountService _accounts;
    private readonly ApiDispatcher _api;
    private readonly CustomHtmlService _customHtml;
    private readonly AdminSystemApi _system;

    public AdminSystemApiTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-admin-system-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _store = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        _config = new HfsConfigService(_store);
        _accounts = new AccountService(_config, new EventBus());
        _api = new ApiDispatcher
        {
            AdminAccess = (_, _) => true,
            AdminPossible = () => true,
        };
        _customHtml = new CustomHtmlService(_store, _config);
        var configApi = new AdminConfigApi(_config, _store.DatabasePath, () => _customHtml.GetText());
        configApi.Register(_api);
        _system = new AdminSystemApi(_config, _accounts, _store.DatabasePath, _customHtml);
        _system.ServerStatus.Interfaces = () =>
        [
            new NetworkInterfaceAddress("lo", IPAddress.Loopback, true),
            new NetworkInterfaceAddress("Ethernet", IPAddress.Parse("192.168.1.10"), false),
            new NetworkInterfaceAddress("vEthernet (WSL)", IPAddress.Parse("172.20.0.1"), false),
            new NetworkInterfaceAddress("Ethernet", IPAddress.Parse("169.254.10.2"), false),
            new NetworkInterfaceAddress("Ethernet", IPAddress.Parse("2001:db8::1"), false),
            new NetworkInterfaceAddress("Ethernet", IPAddress.Parse("fe80::1"), false),
        ];
        _system.Register(_api);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private static JsonObject Obj(string raw) => JsonNode.Parse(raw)!.AsObject();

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
            ClientIp = "203.0.113.9",
            Host = "example.com",
            Path = "/",
            OriginalPath = "/",
            Query = new JsonObject(),
            Params = parameters,
        };
        context.Items[HfsRequestState.ItemKey] = state;
        await _api.DispatchAsync(context, state, api);
        var text = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        var json = context.Response.ContentType?.StartsWith("application/json", StringComparison.Ordinal) == true
            ? JsonNode.Parse(text)
            : null;
        return (context.Response.StatusCode, json, text);
    }

    [Fact]
    public async Task GetCustomHtml_Returns_All_Sections_And_Disable_Flag()
    {
        var (status, json, _) = await CallAsync("get_custom_html", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpOk, status);
        var payload = json!.AsObject();
        Assert.True(payload["enabled"]!.GetValue<bool>());
        var sections = payload["sections"]!.AsObject();
        Assert.True(sections.ContainsKey("style"));
        Assert.True(sections.ContainsKey("404"));
        Assert.True(sections.ContainsKey("basicFooter"));
        Assert.Equal("", sections["footer"]!.GetValue<string>());

        _config.SetValue("disable_custom_html", Json("true"));
        var (_, disabled, _) = await CallAsync("get_custom_html", new JsonObject(), "GET");
        Assert.False(disabled!["enabled"]!.GetValue<bool>());
    }

    [Fact]
    public async Task SetCustomHtml_Persists_Sections_And_Appears_In_ConfigText()
    {
        var (status, _, _) = await CallAsync("set_custom_html", new JsonObject
        {
            ["sections"] = Obj("{\"style\":\"body{color:red}\",\"404\":\"<h1>missing</h1>\",\"empty\":\"  \"}"),
        });
        Assert.Equal(HfsUris.HttpOk, status);

        var (_, json, _) = await CallAsync("get_custom_html", new JsonObject(), "GET");
        var sections = json!["sections"]!.AsObject();
        Assert.Equal("body{color:red}", sections["style"]!.GetValue<string>());
        Assert.Equal("<h1>missing</h1>", sections["404"]!.GetValue<string>());
        Assert.False(sections.ContainsKey("empty"));

        var (_, configText, _) = await CallAsync("get_config_text", new JsonObject(), "GET");
        var customHtml = configText!["customHtml"]!.GetValue<string>();
        Assert.Contains("[style]", customHtml, StringComparison.Ordinal);
        Assert.Contains("body{color:red}", customHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetCustomHtml_Rejects_Non_String_Section()
    {
        var (status, _, _) = await CallAsync("set_custom_html", new JsonObject
        {
            ["sections"] = Obj("{\"style\":123}"),
        });
        Assert.Equal(HfsUris.HttpBadRequest, status);
    }

    [Fact]
    public async Task GetStatus_Returns_Admin_Fields_And_Update_Placeholders()
    {
        _accounts.AddAccount("root", new AccountChanges().SetPassword("pw").SetAdmin(true));
        _system.Addresses = () => ["http://127.0.0.1:8080/"];
        _system.PortStatus = () => new ConfigPortStatus(true, false, 8080, -1);

        var (status, json, _) = await CallAsync("get_status", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpOk, status);
        var payload = json!.AsObject();
        Assert.Equal(HfsInfo.Version, payload["version"]!.GetValue<string>());
        Assert.Equal(13.73, payload["apiVersion"]!.GetValue<double>());
        Assert.Equal(1, payload["compatibleApiVersion"]!.GetValue<int>());
        Assert.Equal("win32", payload["platform"]!.GetValue<string>());
        Assert.Equal("http://192.168.1.10:8080", payload["urls"]!["http"]![0]!.GetValue<string>());
        Assert.Equal("http://[2001:db8::1]:8080", payload["urls"]!["http"]![1]!.GetValue<string>());
        Assert.Equal("192.168.1.10", payload["ips"]![0]!.GetValue<string>());
        Assert.Equal("http://192.168.1.10:8080", payload["baseUrl"]!.GetValue<string>());
        Assert.Equal(8080, payload["http"]!["port"]!.GetValue<int>());
        Assert.True(payload["anyAccountCanLoginAdmin"]!.GetValue<bool>());
        Assert.False(payload["updatePossible"]!.GetValue<bool>());
        Assert.Empty(payload["alerts"]!.AsArray());

        var (checkStatus, check, _) = await CallAsync("check_update", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpOk, checkStatus);
        Assert.Empty(check!["options"]!.AsArray());

        var (versionsStatus, versions, _) = await CallAsync("get_other_versions", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpOk, versionsStatus);
        Assert.Empty(versions!["options"]!.AsArray());

        var (updateStatus, update, _) = await CallAsync("update", Obj("{\"tag\":\"v1\"}"));
        Assert.Equal(HfsUris.HttpOk, updateStatus);
        Assert.Empty(update!.AsObject());
    }

    [Fact]
    public async Task GetStatus_Exposes_Certificate_Error()
    {
        _system.PortStatus = () => new ConfigPortStatus(
            false, false, 8080, 8443, "bad private key");

        var (status, json, _) = await CallAsync("get_status", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpOk, status);
        Assert.Equal("bad private key", json!["certificateError"]!.GetValue<string>());

        _system.PortStatus = () => new ConfigPortStatus(true, true, 8080, 8443);
        var (_, clean, _) = await CallAsync("get_status", new JsonObject(), "GET");
        Assert.Null(clean!["certificateError"]);
    }
}
