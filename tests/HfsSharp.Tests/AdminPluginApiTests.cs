using System.Text;
using System.Text.Json.Nodes;
using HfsSharp.Http;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HfsSharp.Tests;

public sealed class AdminPluginApiTests
{
    private readonly ApiDispatcher _api;
    private AdminPluginApi _admin;
    private bool _allowAdmin = true;

    public AdminPluginApiTests()
    {
        _admin = new AdminPluginApi(new PlaceholderPluginService());
        _api = new ApiDispatcher
        {
            AdminAccess = (_, _) => _allowAdmin,
            AdminPossible = () => true,
        };
        _admin.Register(_api);
    }

    private void Use(IPluginService service)
    {
        _admin = new AdminPluginApi(service);
        _admin.Register(_api);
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

    [Fact]
    public async Task Placeholder_Lists_And_Status_Are_Stable()
    {
        var (status, json, _) = await CallAsync("get_plugin_status", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpOk, status);
        Assert.False(json!["enabled"]!.GetValue<bool>());
        Assert.Equal(PluginServiceMessages.Disabled, json["message"]!.GetValue<string>());
        Assert.Equal(0, json["installed"]!.GetValue<int>());
        Assert.Equal(0, json["updates"]!.GetValue<int>());

        foreach (var name in new[] { "get_plugins", "get_plugin_updates", "get_online_plugins" })
        {
            var (listStatus, listJson, _) = await CallAsync(name, new JsonObject(), "GET");
            Assert.Equal(HfsUris.HttpOk, listStatus);
            Assert.Empty(listJson!["list"]!.AsArray());
            Assert.False(listJson["enabled"]!.GetValue<bool>());
            Assert.Equal(PluginServiceMessages.Disabled, listJson["error"]!.GetValue<string>());
        }

        var (logStatus, logJson, _) = await CallAsync("get_plugin_log", new JsonObject { ["id"] = "demo" }, "GET");
        Assert.Equal(HfsUris.HttpOk, logStatus);
        Assert.Empty(logJson!["list"]!.AsArray());
    }

    [Fact]
    public async Task GetPlugin_Returns_Disabled_State_Instead_Of_Error()
    {
        var (status, json, _) = await CallAsync("get_plugin", new JsonObject { ["id"] = "demo" });
        Assert.Equal(HfsUris.HttpOk, status);
        Assert.False(json!["enabled"]!.GetValue<bool>());
        Assert.Empty(json["config"]!.AsObject());
        Assert.Equal(PluginServiceMessages.Disabled, json["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task Mutations_Return_503_And_Validate_Params()
    {
        var mutations = new (string Api, JsonObject Params)[]
        {
            ("start_plugin", new JsonObject { ["id"] = "demo" }),
            ("stop_plugin", new JsonObject { ["id"] = "demo" }),
            ("set_plugin", new JsonObject { ["id"] = "demo", ["enabled"] = true }),
            ("download_plugin", new JsonObject { ["id"] = "demo" }),
            ("update_plugin", new JsonObject { ["id"] = "demo" }),
            ("uninstall_plugin", new JsonObject { ["id"] = "demo" }),
        };
        foreach (var (api, parameters) in mutations)
        {
            var (status, _, text) = await CallAsync(api, parameters);
            Assert.Equal(HfsUris.HttpServiceUnavailable, status);
            Assert.Contains(PluginServiceMessages.Disabled, text, StringComparison.Ordinal);
        }

        var (missingId, _, _) = await CallAsync("start_plugin", new JsonObject());
        Assert.Equal(HfsUris.HttpBadRequest, missingId);

        var (badText, _, _) = await CallAsync("get_online_plugins", new JsonObject { ["text"] = 5 }, "GET");
        Assert.Equal(HfsUris.HttpBadRequest, badText);

        var (badEnabled, _, _) = await CallAsync("set_plugin", new JsonObject
        {
            ["id"] = "demo",
            ["enabled"] = "yes",
        });
        Assert.Equal(HfsUris.HttpBadRequest, badEnabled);

        var (badBranch, _, _) = await CallAsync("download_plugin", new JsonObject
        {
            ["id"] = "demo",
            ["branch"] = 5,
        });
        Assert.Equal(HfsUris.HttpBadRequest, badBranch);
    }

    [Fact]
    public async Task Injected_Plugin_Service_Is_Used_For_Lists_Details_And_Actions()
    {
        var demo = () => new JsonObject { ["id"] = "demo", ["started"] = null };
        Use(new FakePluginService
        {
            Status = new PluginStatusInfo(true, "", 1, 0),
            Installed = () => [demo()],
            Updates = () => [new JsonObject { ["id"] = "demo", ["installedVersion"] = "1.0" }],
            Online = text => [new JsonObject { ["id"] = "repo", ["text"] = text ?? "" }],
            Log = id => [new JsonObject { ["id"] = "log-1", ["msg"] = "hello " + id }],
            Details = id => new JsonObject
            {
                ["enabled"] = true,
                ["config"] = new JsonObject { ["message"] = "ok " + id },
            },
            Start = (id, _) => Task.FromResult(new JsonObject { ["id"] = id, ["started"] = "now" }),
        });

        var (status, json, _) = await CallAsync("get_plugin_status", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpOk, status);
        Assert.True(json!["enabled"]!.GetValue<bool>());

        var (listStatus, listJson, _) = await CallAsync("get_plugins", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpOk, listStatus);
        Assert.Equal("demo", Assert.Single(listJson!["list"]!.AsArray())!["id"]!.GetValue<string>());
        Assert.True(listJson["enabled"]!.GetValue<bool>());
        Assert.False(listJson.AsObject().ContainsKey("error"));

        var (skippedStatus, skippedJson, _) = await CallAsync("get_plugins", new JsonObject
        {
            ["skipInitial"] = true,
        }, "GET");
        Assert.Equal(HfsUris.HttpOk, skippedStatus);
        Assert.Empty(skippedJson!["list"]!.AsArray());

        var (detailStatus, detailJson, _) = await CallAsync("get_plugin", new JsonObject { ["id"] = "demo" });
        Assert.Equal(HfsUris.HttpOk, detailStatus);
        Assert.Equal("ok demo", detailJson!["config"]!["message"]!.GetValue<string>());

        var (startStatus, startJson, _) = await CallAsync("start_plugin", new JsonObject { ["id"] = "demo" });
        Assert.Equal(HfsUris.HttpOk, startStatus);
        Assert.Equal("now", startJson!["started"]!.GetValue<string>());
    }

    [Fact]
    public async Task Admin_Gate_Denies_Plugin_Apis()
    {
        _allowAdmin = false;
        var (status, json, _) = await CallAsync("get_plugins", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpUnauthorized, status);
        Assert.True(json!["possible"]!.GetValue<bool>());
    }

    private sealed class FakePluginService : IPluginService
    {
        public PluginStatusInfo Status { get; set; } = new(false, PluginServiceMessages.Disabled, 0, 0);
        public Func<IReadOnlyList<JsonObject>> Installed { get; set; } = () => [];
        public Func<IReadOnlyList<JsonObject>> Updates { get; set; } = () => [];
        public Func<string?, IReadOnlyList<JsonObject>> Online { get; set; } = _ => [];
        public Func<string, IReadOnlyList<JsonObject>> Log { get; set; } = _ => [];
        public Func<string, JsonObject> Details { get; set; } = id => new JsonObject { ["id"] = id };
        public Func<string, CancellationToken, Task<JsonObject>> Start { get; set; } =
            (id, _) => Task.FromResult(new JsonObject { ["id"] = id });
        public Func<string, CancellationToken, Task<JsonObject>> Stop { get; set; } =
            (id, _) => Task.FromResult(new JsonObject { ["id"] = id });
        public Func<string, bool?, JsonObject?, CancellationToken, Task<JsonObject>> Set { get; set; } =
            (id, _, _, _) => Task.FromResult(new JsonObject { ["id"] = id });
        public Func<string, string?, bool, CancellationToken, Task<JsonObject>> Download { get; set; } =
            (id, _, _, _) => Task.FromResult(new JsonObject { ["id"] = id });
        public Func<string, CancellationToken, Task<JsonObject>> Update { get; set; } =
            (id, _) => Task.FromResult(new JsonObject { ["id"] = id });
        public Func<string, bool, CancellationToken, Task<JsonObject>> Uninstall { get; set; } =
            (id, _, _) => Task.FromResult(new JsonObject { ["id"] = id });

        public PluginStatusInfo GetStatus() => Status;
        public IReadOnlyList<JsonObject> ListInstalled() => Installed();
        public IReadOnlyList<JsonObject> ListUpdates() => Updates();
        public IReadOnlyList<JsonObject> ListOnline(string? text) => Online(text);
        public IReadOnlyList<JsonObject> GetLog(string id) => Log(id);
        public JsonObject GetPlugin(string id) => Details(id);
        public Task<JsonObject> StartAsync(string id, CancellationToken cancellationToken = default) => Start(id, cancellationToken);
        public Task<JsonObject> StopAsync(string id, CancellationToken cancellationToken = default) => Stop(id, cancellationToken);
        public Task<JsonObject> SetAsync(string id, bool? enabled, JsonObject? config, CancellationToken cancellationToken = default) =>
            Set(id, enabled, config, cancellationToken);
        public Task<JsonObject> DownloadAsync(string id, string? branch, bool stop, CancellationToken cancellationToken = default) =>
            Download(id, branch, stop, cancellationToken);
        public Task<JsonObject> UpdateAsync(string id, CancellationToken cancellationToken = default) => Update(id, cancellationToken);
        public Task<JsonObject> UninstallAsync(string id, bool deleteConfig, CancellationToken cancellationToken = default) =>
            Uninstall(id, deleteConfig, cancellationToken);
    }
}
