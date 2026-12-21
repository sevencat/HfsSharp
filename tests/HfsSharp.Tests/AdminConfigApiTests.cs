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

public sealed class AdminConfigApiTests : IDisposable
{
    private readonly string _dir;
    private readonly HfsStore _store;
    private readonly HfsConfigService _config;
    private readonly ApiDispatcher _api;
    private readonly AdminConfigApi _admin;
    private bool _allowAdmin = true;

    public AdminConfigApiTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-admin-config-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _store = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        _config = new HfsConfigService(_store);
        var accounts = new AccountService(_config, new EventBus());
        _api = new ApiDispatcher
        {
            AdminAccess = (_, _) => _allowAdmin,
            AdminPossible = () => true,
        };
        _admin = new AdminConfigApi(_config, _store.DatabasePath);
        _admin.Register(_api);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private static JsonObject Obj(string raw) => JsonNode.Parse(raw)!.AsObject();

    private static JsonArray Strings(params string[] values)
    {
        var array = new JsonArray();
        foreach (var value in values)
            array.Add((JsonNode?)JsonValue.Create(value));
        return array;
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
    public async Task GetConfig_Returns_Whole_Config_And_Only_Filter()
    {
        _config.SetValues(new Dictionary<string, JsonElement?>
        {
            ["title"] = Json("\"Files\""),
            ["port"] = Json("8080"),
        });

        var (status, json, _) = await CallAsync("get_config", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpOk, status);
        var all = json!.AsObject();
        Assert.Equal("Files", all["title"]!.GetValue<string>());
        Assert.Equal(8080, all["port"]!.GetValue<int>());
        Assert.True(all.ContainsKey("vfs"));

        var (_, filtered, _) = await CallAsync("get_config", new JsonObject
        {
            ["only"] = Strings("title", "port"),
        }, "GET");
        var only = filtered!.AsObject();
        Assert.Equal(2, only.Count);
        Assert.Equal("Files", only["title"]!.GetValue<string>());
    }

    [Fact]
    public async Task SetConfig_Applies_Persists_And_Requires_Admin()
    {
        var (status, json, _) = await CallAsync("set_config", new JsonObject
        {
            ["values"] = Obj("{\"title\":\"API Title\",\"show_hidden_files\":true}"),
        });
        Assert.Equal(HfsUris.HttpOk, status);
        Assert.Empty(json!.AsObject());
        Assert.Equal("API Title", _config.Current.Title);
        Assert.True(_config.Current.ShowHiddenFiles);

        _allowAdmin = false;
        var (denied, payload, _) = await CallAsync("set_config", new JsonObject
        {
            ["values"] = Obj("{\"title\":\"Nope\"}"),
        });
        Assert.Equal(HfsUris.HttpUnauthorized, denied);
        Assert.True(payload!["possible"]!.GetValue<bool>());
        Assert.Equal("API Title", _config.Current.Title);

        _store.Dispose();
        using var reopened = new HfsStore(_store.DatabasePath);
        var reloaded = new HfsConfigService(reopened);
        Assert.Equal("API Title", reloaded.Current.Title);
        Assert.True(reloaded.Current.ShowHiddenFiles);
    }

    [Fact]
    public async Task ConfigText_Roundtrip_Reparses_Full_Snapshot()
    {
        _config.SetValue("title", Json("\"Before\""));
        var (status, response, _) = await CallAsync("get_config_text", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpOk, status);
        var payload = response!.AsObject();
        Assert.EndsWith("hfs.blite", payload["fullPath"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("", payload["customHtml"]!.GetValue<string>());

        var text = payload["text"]!.GetValue<string>();
        Assert.Contains("\"title\":\"Before\"", text, StringComparison.Ordinal);
        var edited = JsonNode.Parse(text)!.AsObject();
        edited["title"] = "After";

        var (setStatus, _, _) = await CallAsync("set_config_text", new JsonObject
        {
            ["text"] = JsonValue.Create(edited.ToJsonString())!,
        });
        Assert.Equal(HfsUris.HttpOk, setStatus);
        Assert.Equal("After", _config.Current.Title);
    }

    [Fact]
    public async Task SetConfig_PortZero_Waits_For_Listener_Status()
    {
        var calls = 0;
        _admin.PortStatus = () => ++calls < 2
            ? new ConfigPortStatus(false, false, 0, -1)
            : new ConfigPortStatus(true, false, 38123, -1);

        var (status, json, _) = await CallAsync("set_config", new JsonObject
        {
            ["values"] = Obj("{\"port\":0}"),
        });

        Assert.Equal(HfsUris.HttpOk, status);
        Assert.True(calls >= 2);
        var http = json!["http"]!.AsObject();
        Assert.True(http["listening"]!.GetValue<bool>());
        Assert.Equal(38123, http["port"]!.GetValue<int>());
        Assert.Equal(0, http["configuredPort"]!.GetValue<int>());
    }

    [Fact]
    public async Task SetConfig_Rejects_Invalid_Values_And_Text()
    {
        var (badKey, _, _) = await CallAsync("set_config", new JsonObject
        {
            ["values"] = Obj("{\"unknown_key\":1}"),
        });
        Assert.Equal(HfsUris.HttpBadRequest, badKey);

        var (badText, _, _) = await CallAsync("set_config_text", new JsonObject
        {
            ["text"] = JsonValue.Create("not json")!,
        });
        Assert.Equal(HfsUris.HttpBadRequest, badText);
    }
}
