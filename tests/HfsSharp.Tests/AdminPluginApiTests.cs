using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Plugins;
using HfsSharp.Storage;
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

        foreach (var name in new[] { "get_plugins" })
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
        };
        foreach (var (api, parameters) in mutations)
        {
            var (status, _, text) = await CallAsync(api, parameters);
            Assert.Equal(HfsUris.HttpServiceUnavailable, status);
            Assert.Contains(PluginServiceMessages.Disabled, text, StringComparison.Ordinal);
        }

        var (missingId, _, _) = await CallAsync("start_plugin", new JsonObject());
        Assert.Equal(HfsUris.HttpBadRequest, missingId);

        var (badEnabled, _, _) = await CallAsync("set_plugin", new JsonObject
        {
            ["id"] = "demo",
            ["enabled"] = "yes",
        });
        Assert.Equal(HfsUris.HttpBadRequest, badEnabled);
    }

    [Fact]
    public async Task Online_Plugin_Apis_Are_Not_Registered()
    {
        foreach (var name in new[]
                 {
                     "get_plugin_updates", "get_online_plugins",
                     "download_plugin", "update_plugin", "uninstall_plugin",
                 })
        {
            var (status, _, _) = await CallAsync(name, new JsonObject { ["id"] = "demo" });
            Assert.Equal(HfsUris.HttpBadRequest, status);
        }
    }

    [Fact]
    public void BuiltIn_Plugin_Ids_Map_To_Enable_Plugins()
    {
        Assert.Equal("antibrute", AntiBrutePlugin.Id);
        Assert.Equal("download-counter", DownloadCounterPlugin.Id);
        Assert.Equal("list-uploader", ListUploaderPlugin.Id);

        var config = new HfsConfig
        {
            EnablePlugins = [AntiBrutePlugin.Id, DownloadCounterPlugin.Id, ListUploaderPlugin.Id],
        };
        foreach (var id in config.EnablePlugins)
            Assert.True(PluginManifestPolicy.IsEnabled(config, id));
        Assert.False(PluginManifestPolicy.IsEnabled(config, "unknown"));
    }

    [Fact]
    public async Task Injected_Plugin_Service_Is_Used_For_Lists_Details_And_Actions()
    {
        var demo = () => new JsonObject { ["id"] = "demo", ["started"] = null };
        Use(new FakePluginService
        {
            Status = new PluginStatusInfo(true, "", 1),
            Installed = () => [demo()],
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

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private sealed class TestPlugin : PluginBase
    {
        public TestPlugin(PluginMetadata metadata) => Metadata = metadata;
        public override PluginMetadata Metadata { get; }
        public override Task InitializeAsync(PluginContext context, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    [Fact]
    public async Task SetPlugin_Persists_Config_And_Enablement()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hfs-plugin-api-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        using var store = new HfsStore(Path.Combine(dir, "hfs.blite"));
        try
        {
            var id = "test.plugin." + Guid.NewGuid().ToString("N");
            var metadata = new PluginMetadata(id, "Test", "1.0.0");
            var registration = PluginManifest.Register(metadata, () => new TestPlugin(metadata));
            var config = new HfsConfigService(store);
            config.SetValue("enable_plugins", Json("[]"));
            var context = new PluginContext(() => config.Current, new EventBus(), _ => { });
            await using var host = new PluginHost(context, [registration]);
            await host.StartAsync();

            var api = new ApiDispatcher
            {
                AdminAccess = (_, _) => true,
                AdminPossible = () => true,
            };
            new AdminPluginApi(new PlaceholderPluginService(), host, config).Register(api);

            var http = new DefaultHttpContext();
            http.Request.Method = "POST";
            http.Request.Path = "/~/api/set_plugin";
            http.Request.Host = new HostString("example.com");
            http.Request.Headers["x-hfs-anti-csrf"] = "1";
            http.Response.Body = new MemoryStream();
            var parameters = new JsonObject
            {
                ["id"] = id,
                ["enabled"] = true,
                ["config"] = new JsonObject { ["mode"] = "on" },
            };
            var state = new HfsRequestState
            {
                Context = http,
                ClientIp = "192.0.2.10",
                Host = "example.com",
                Path = "/",
                OriginalPath = "/",
                Params = parameters,
                Query = new JsonObject(),
                GetOrHead = true,
            };
            http.Items[HfsRequestState.ItemKey] = state;

            await api.DispatchAsync(http, state, "set_plugin");

            Assert.Equal(HfsUris.HttpOk, http.Response.StatusCode);
            Assert.Contains(id, config.Current.EnablePlugins);
            Assert.Equal("on", config.Current.PluginsConfig[id].GetProperty("mode").GetString());
            Assert.Equal(
                PluginLifecycleState.Running,
                Assert.Single(host.Statuses, item => item.Metadata.Id == id).State);
        }
        finally
        {
            store.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private sealed class FakePluginService : IPluginService
    {
        public PluginStatusInfo Status { get; set; } = new(false, PluginServiceMessages.Disabled, 0);
        public Func<IReadOnlyList<JsonObject>> Installed { get; set; } = () => [];
        public Func<string, IReadOnlyList<JsonObject>> Log { get; set; } = _ => [];
        public Func<string, JsonObject> Details { get; set; } = id => new JsonObject { ["id"] = id };
        public Func<string, CancellationToken, Task<JsonObject>> Start { get; set; } =
            (id, _) => Task.FromResult(new JsonObject { ["id"] = id });
        public Func<string, CancellationToken, Task<JsonObject>> Stop { get; set; } =
            (id, _) => Task.FromResult(new JsonObject { ["id"] = id });
        public Func<string, bool?, JsonObject?, CancellationToken, Task<JsonObject>> Set { get; set; } =
            (id, _, _, _) => Task.FromResult(new JsonObject { ["id"] = id });

        public PluginStatusInfo GetStatus() => Status;
        public IReadOnlyList<JsonObject> ListInstalled() => Installed();
        public IReadOnlyList<JsonObject> GetLog(string id) => Log(id);
        public JsonObject GetPlugin(string id) => Details(id);
        public Task<JsonObject> StartAsync(string id, CancellationToken cancellationToken = default) => Start(id, cancellationToken);
        public Task<JsonObject> StopAsync(string id, CancellationToken cancellationToken = default) => Stop(id, cancellationToken);
        public Task<JsonObject> SetAsync(string id, bool? enabled, JsonObject? config, CancellationToken cancellationToken = default) =>
            Set(id, enabled, config, cancellationToken);
    }
}
