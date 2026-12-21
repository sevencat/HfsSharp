using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Xunit;

namespace HfsSharp.Tests;

public sealed class AdminMonitorApiTests : IDisposable
{
    private readonly string _dir;
    private readonly HfsStore _store;
    private readonly HfsConfigService _config;
    private readonly EventBus _events;
    private readonly AccountService _accounts;
    private readonly SecurityService _security;
    private readonly AdminMonitorApi _admin;
    private readonly ApiDispatcher _api;
    private bool _allowAdmin = true;

    public AdminMonitorApiTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-admin-monitor-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _store = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        _config = new HfsConfigService(_store);
        _events = new EventBus();
        _accounts = new AccountService(_config, _events);
        _security = new SecurityService(_config, _events, _accounts, _store);
        _admin = new AdminMonitorApi(_security, _events, _store, TimeSpan.FromMilliseconds(20));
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
            Query = new JsonObject(),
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

    private async Task<string> CallSseAsync(string api, JsonObject parameters, CancellationToken token)
    {
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpRequestLifetimeFeature>(new HttpRequestLifetimeFeature { RequestAborted = token });
        context.Request.Method = "GET";
        context.Request.Path = "/~/api/" + api;
        context.Request.Host = new HostString("example.com");
        context.Request.Headers["x-hfs-anti-csrf"] = "1";
        context.Request.Headers.Accept = "text/event-stream";
        context.Response.Body = new MemoryStream();
        var state = new HfsRequestState
        {
            Context = context,
            ClientIp = "192.0.2.10",
            Host = "example.com",
            Path = "/",
            OriginalPath = "/",
            Query = parameters,
            GetOrHead = true,
        };
        context.Items[HfsRequestState.ItemKey] = state;
        await _api.DispatchAsync(context, state, api);
        return Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
    }

    private (HttpContext Context, HfsRequestState State) OpenConnection(string ip, int port, string? user = null)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        context.Connection.RemotePort = port;
        context.Request.Headers.UserAgent = "monitor-test";
        var state = new HfsRequestState
        {
            Context = context,
            ClientIp = ip,
            Host = "example.com",
            Path = "/",
            OriginalPath = "/",
            Username = user ?? "",
        };
        context.Items[HfsRequestState.ItemKey] = state;
        _security.Connections.Open(context, state);
        return (context, state);
    }

    [Fact]
    public async Task GetConnections_Snapshot_Includes_Active_Connections_And_You()
    {
        var first = OpenConnection("198.51.100.1", 1111, "alice");
        var second = OpenConnection("198.51.100.2", 2222);

        var (status, json, _) = await CallAsync("get_connections", new JsonObject(), "GET");

        Assert.Equal(HfsUris.HttpOk, status);
        Assert.Equal("192.0.2.10", json!["you"]!.GetValue<string>());
        var list = json["list"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Equal(2, list.Count);
        Assert.Contains(list, x => x["ip"]!.GetValue<string>() == "198.51.100.1"
            && x["port"]!.GetValue<int>() == 1111
            && x["user"]!.GetValue<string>() == "alice");
        Assert.Contains(list, x => x["ip"]!.GetValue<string>() == "198.51.100.2");

        _security.Connections.Close(first.Context);
        _security.Connections.Close(second.Context);
    }

    [Fact]
    public async Task GetConnections_Sse_Streams_Add_Update_And_Remove()
    {
        using var cts = new CancellationTokenSource();
        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var offWatch = _events.OnListeners(ConnectionMonitor.ConnectionEvent, count =>
        {
            if (count > 0)
                subscribed.TrySetResult();
        });
        var stream = CallSseAsync("get_connections", new JsonObject(), cts.Token);
        try
        {
            await subscribed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var opened = OpenConnection("198.51.100.10", 3333);
            await Task.Delay(30);
            _security.Connections.SetCountry(opened.Context, "US");
            await Task.Delay(30);
            _security.Connections.SetClientIp(opened.Context, "198.51.100.11");
            await Task.Delay(30);
            _security.Connections.Close(opened.Context);
            await Task.Delay(30);
        }
        finally
        {
            offWatch();
            cts.Cancel();
        }

        var text = await stream.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Contains("data:", text, StringComparison.Ordinal);
        Assert.Contains("\"198.51.100.10\"", text, StringComparison.Ordinal);
        Assert.Contains("\"country\":\"US\"", text, StringComparison.Ordinal);
        Assert.Contains("\"198.51.100.11\"", text, StringComparison.Ordinal);
        Assert.Contains("\"-\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetConnectionStats_Streams_Periodic_Stats()
    {
        _store.SetString(HfsKeys.Stat("totalSent"), "100");
        _store.SetString(HfsKeys.Stat("totalGot"), "200");
        _store.SetString(HfsKeys.Stat("totalGotSentResetTime"), "123");
        var opened = OpenConnection("198.51.100.20", 4444);

        using var cts = new CancellationTokenSource();
        var stream = CallSseAsync("get_connection_stats", new JsonObject(), cts.Token);
        await Task.Delay(70);
        cts.Cancel();
        var text = await stream.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Contains("\"connections\":1", text, StringComparison.Ordinal);
        Assert.Contains("\"ips\":1", text, StringComparison.Ordinal);
        Assert.Contains("[100,200,123]", text, StringComparison.Ordinal);
        Assert.True(text.Split("data:", StringSplitOptions.None).Length >= 3);
        _security.Connections.Close(opened.Context);
    }

    [Fact]
    public async Task Disconnect_Aborts_Matching_Connection_And_Reports_Count()
    {
        OpenConnection("198.51.100.30", 5555);

        var (status, json, _) = await CallAsync("disconnect", new JsonObject
        {
            ["ip"] = "198.51.100.30",
            ["port"] = 5555,
        });
        Assert.Equal(HfsUris.HttpOk, status);
        Assert.Equal(1, json!["result"]!.GetValue<int>());

        var (_, _, snapshot) = await CallAsync("get_connections", new JsonObject(), "GET");
        Assert.DoesNotContain("198.51.100.30", snapshot, StringComparison.Ordinal);

        var (_, none, _) = await CallAsync("disconnect", new JsonObject { ["ip"] = "203.0.113.99" });
        Assert.Equal(0, none!["result"]!.GetValue<int>());
    }

    [Fact]
    public async Task ClearPersistent_Deletes_Keys_And_Resets_Time()
    {
        _store.SetString(HfsKeys.Stat("foo"), "bar");
        _store.SetString(HfsKeys.Stat("totalSent"), "42");

        var (status, _, _) = await CallAsync("clear_persistent", new JsonObject
        {
            ["k"] = new JsonArray((JsonNode?)HfsKeys.Stat("foo"), (JsonNode?)HfsKeys.Stat("totalSent")),
        });
        Assert.Equal(HfsUris.HttpOk, status);
        Assert.False(_store.Exists(HfsKeys.Stat("foo")));
        Assert.False(_store.Exists(HfsKeys.Stat("totalSent")));
        var reset = _store.GetString(HfsKeys.Stat("totalGotSentResetTime"));
        Assert.True(long.TryParse(reset, NumberStyles.Integer, CultureInfo.InvariantCulture, out _));
    }

    [Fact]
    public async Task IpCountry_IsIpBlocked_And_ValidateNetMask_Return_Expected_Values()
    {
        _security.Blocks.Add(new BlockRule("203.0.113.7", "test"));
        var ips = new JsonArray((JsonNode?)"203.0.113.7", (JsonNode?)"198.51.100.1");

        var (_, countries, _) = await CallAsync("ip_country", new JsonObject { ["ips"] = ips.DeepClone() });
        Assert.Equal(2, countries!["codes"]!.AsArray().Count);

        var (_, blocked, _) = await CallAsync("is_ip_blocked", new JsonObject { ["ips"] = ips.DeepClone() });
        var values = blocked!["blocked"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray();
        Assert.Equal([1, 0], values);

        var (_, valid, _) = await CallAsync("validate_net_mask", new JsonObject { ["mask"] = "192.168.0.0/16" });
        Assert.True(valid!["result"]!.GetValue<bool>());
        var (_, invalid, _) = await CallAsync("validate_net_mask", new JsonObject { ["mask"] = "%" });
        Assert.False(invalid!["result"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Admin_Gate_And_Invalid_Params_Return_Errors()
    {
        var (badMask, _, _) = await CallAsync("validate_net_mask", new JsonObject());
        Assert.Equal(HfsUris.HttpBadRequest, badMask);

        var (badKeys, _, _) = await CallAsync("clear_persistent", new JsonObject { ["k"] = true });
        Assert.Equal(HfsUris.HttpBadRequest, badKeys);

        _allowAdmin = false;
        var (unauthorized, _, _) = await CallAsync("get_connections", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpUnauthorized, unauthorized);
    }
}
