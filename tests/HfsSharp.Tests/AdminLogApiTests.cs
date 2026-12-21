using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Logging;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Xunit;

namespace HfsSharp.Tests;

public sealed class AdminLogApiTests : IDisposable
{
    private readonly string _dir;
    private readonly string _accessPath;
    private readonly string _errorPath;
    private readonly HfsStore _store;
    private readonly HfsConfigService _config;
    private readonly EventBus _events;
    private readonly LogManager _logs;
    private readonly IpTrackingService _ips;
    private readonly AdminLogApi _admin;
    private readonly ApiDispatcher _api;
    private bool _allowAdmin = true;

    public AdminLogApiTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-admin-log-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _accessPath = Path.Combine(_dir, "logs", "access.log");
        _errorPath = Path.Combine(_dir, "logs", "access-error.log");

        _store = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        _config = new HfsConfigService(_store);
        _config.SetValues(new Dictionary<string, JsonElement?>
        {
            ["log"] = Json("\"" + _accessPath.Replace("\\", "\\\\") + "\""),
            ["error_log"] = Json("\"" + _errorPath.Replace("\\", "\\\\") + "\""),
            ["log_rotation"] = Json("\"\""),
            ["dont_log_net"] = Json("\"\""),
        });
        _events = new EventBus();
        _logs = new LogManager(_config, _events, enableDebugLog: false);
        _ips = new IpTrackingService(_config, _store);
        _admin = new AdminLogApi(_logs, _ips, _events);
        _api = new ApiDispatcher
        {
            AdminAccess = (_, _) => _allowAdmin,
            AdminPossible = () => true,
        };
        _admin.Register(_api);
    }

    public void Dispose()
    {
        _admin.Dispose();
        _logs.Close();
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private async Task<(int Status, JsonNode? Json, string Text, IHeaderDictionary Headers)> CallAsync(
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
            GetOrHead = method == "GET",
        };
        context.Items[HfsRequestState.ItemKey] = state;
        await _api.DispatchAsync(context, state, api);
        var text = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        var json = context.Response.ContentType?.StartsWith("application/json", StringComparison.Ordinal) == true
            ? JsonNode.Parse(text)
            : null;
        return (context.Response.StatusCode, json, text, context.Response.Headers);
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
            ClientIp = "203.0.113.9",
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

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = Encoding.UTF8.GetBytes(text);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete);
        stream.Write(bytes, 0, bytes.Length);
    }

    [Fact]
    public async Task GetLogInfo_Returns_Current_And_Rotated_Sizes()
    {
        Write(_accessPath, "current-log");
        Write(Path.Combine(_dir, "logs", "access-2026-01-02.log"), "rotated");

        var (status, json, _, _) = await CallAsync("get_log_info", new JsonObject(), "GET");

        Assert.Equal(HfsUris.HttpOk, status);
        Assert.Equal(11, json!["current"]!["log"]!.GetValue<long>());
        Assert.Equal(0, json["current"]!["error_log"]!.GetValue<long>());
        var rotated = json["rotated"]!["log"]!.AsArray();
        Assert.Contains(rotated, x => x?["size"]!.GetValue<long>() == 7);
        Assert.Empty(json["rotated"]!["error_log"]!.AsArray());
    }

    [Fact]
    public async Task GetLogFile_Serves_Range_As_Attachment()
    {
        Write(_accessPath, "0123456789");

        var (status, _, text, headers) = await CallAsync("get_log_file", new JsonObject
        {
            ["file"] = "log",
            ["range"] = "2-5",
        }, "GET");

        Assert.Equal(HfsUris.HttpPartialContent, status);
        Assert.Equal("2345", text);
        Assert.Equal("bytes 2-5/10", headers["Content-Range"].ToString());
        Assert.Contains("attachment", headers["Content-Disposition"].ToString(), StringComparison.Ordinal);
        Assert.Equal("bytes", headers["Accept-Ranges"].ToString());
    }

    [Fact]
    public async Task GetLogFile_Validates_File_Path_And_Range()
    {
        Write(_accessPath, "abc");

        var (missing, _, _, _) = await CallAsync("get_log_file", new JsonObject { ["file"] = "nope" }, "GET");
        Assert.Equal(HfsUris.HttpNotFound, missing);

        var (badType, _, _, _) = await CallAsync("get_log_file", new JsonObject { ["file"] = 1 }, "GET");
        Assert.Equal(HfsUris.HttpBadRequest, badType);

        var (badRange, _, _, headers) = await CallAsync("get_log_file", new JsonObject
        {
            ["file"] = "log",
            ["range"] = "9-10",
        }, "GET");
        Assert.Equal(HfsUris.HttpRangeNotSatisfiable, badRange);
        Assert.Equal("bytes */3", headers["Content-Range"].ToString());

        _config.SetValue("log", Json("\"\""));
        var (disabled, _, _, _) = await CallAsync("get_log_file", new JsonObject { ["file"] = "log" }, "GET");
        Assert.Equal(HfsUris.HttpNotAcceptable, disabled);
    }

    [Fact]
    public async Task GetLog_Provides_Ips_Snapshot_And_SkipInitial()
    {
        _store.Set(HfsKeys.Ips("198.51.100.4"),
            new IpRecord(DateTimeOffset.UtcNow, "US", 5, 2), HfsJsonContext.Default.IpRecord);

        var (status, json, _, _) = await CallAsync("get_log", new JsonObject { ["file"] = "ips" }, "GET");
        Assert.Equal(HfsUris.HttpOk, status);
        var entry = Assert.Single(json!["list"]!.AsArray().OfType<JsonObject>());
        Assert.Equal("198.51.100.4", entry["ip"]!.GetValue<string>());
        Assert.Equal("US", entry["country"]!.GetValue<string>());
        Assert.Equal(5, entry["served"]!.GetValue<long>());
        Assert.Equal(2, entry["failed"]!.GetValue<long>());

        var (_, skipped, _, _) = await CallAsync("get_log", new JsonObject
        {
            ["file"] = "ips",
            ["skipInitial"] = true,
        }, "GET");
        Assert.Empty(skipped!["list"]!.AsArray());
    }

    [Fact]
    public async Task GetLog_Provides_Console_And_Disconnection_Snapshots()
    {
        _admin.RecordConsole("warn", "console message");
        {
            var monitor = new ConnectionMonitor(_events);
            var context = new DefaultHttpContext();
            var state = new HfsRequestState
            {
                Context = context,
                ClientIp = "203.0.113.7",
                Host = "example.com",
                Path = "/",
            };
            context.Items[HfsRequestState.ItemKey] = state;
            monitor.Open(context, state);
            monitor.Abort(context, "geo-filter");
        }

        var (_, console, _, _) = await CallAsync("get_log", new JsonObject { ["file"] = "console" }, "GET");
        var consoleEntry = Assert.Single(console!["list"]!.AsArray().OfType<JsonObject>());
        Assert.Equal("warn", consoleEntry["k"]!.GetValue<string>());
        Assert.Equal("console message", consoleEntry["msg"]!.GetValue<string>());

        var (_, disconnections, _, _) = await CallAsync("get_log", new JsonObject { ["file"] = "disconnections" }, "GET");
        var disconnection = Assert.Single(disconnections!["list"]!.AsArray().OfType<JsonObject>());
        Assert.Equal("203.0.113.7", disconnection["ip"]!.GetValue<string>());
        Assert.Equal("geo-filter", disconnection["msg"]!.GetValue<string>());
    }

    [Fact]
    public async Task GetLog_Streams_New_Log_Events_Over_Sse()
    {
        using var cts = new CancellationTokenSource();
        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var offWatch = _events.OnListeners("log", count =>
        {
            if (count > 0)
                subscribed.TrySetResult();
        });
        var stream = CallSseAsync("get_log", new JsonObject { ["file"] = "log" }, cts.Token);
        try
        {
            await subscribed.Task.WaitAsync(TimeSpan.FromSeconds(2));

            var context = new DefaultHttpContext();
            context.Request.Method = "POST";
            context.Response.StatusCode = 201;
            context.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.8");
            var state = new HfsRequestState
            {
                Context = context,
                ClientIp = "198.51.100.8",
                Host = "example.com",
                Path = "/",
            };
            context.Items[HfsRequestState.ItemKey] = state;
            _events.Emit("log", new LogEventPayload(context, new JsonObject
            {
                ["length"] = 7,
                ["user"] = "alice",
                ["ts"] = DateTimeOffset.UtcNow.ToString("O"),
                ["uri"] = "/live",
                ["extra"] = new JsonObject(),
            }));
            await Task.Delay(50);
        }
        finally
        {
            offWatch();
            cts.Cancel();
        }

        var text = await stream.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Contains("data:", text, StringComparison.Ordinal);
        Assert.Contains("\"ip\":\"198.51.100.8\"", text, StringComparison.Ordinal);
        Assert.Contains("\"method\":\"POST\"", text, StringComparison.Ordinal);
        Assert.Contains("\"status\":201", text, StringComparison.Ordinal);
        Assert.Contains("\"uri\":\"/live\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetLog_Invalid_File_And_Admin_Gate_Return_Errors()
    {
        var (status, json, _, _) = await CallAsync("get_log", new JsonObject { ["file"] = "bogus" }, "GET");
        Assert.Equal(HfsUris.HttpOk, status);
        Assert.Equal(HfsUris.HttpNotFound, json!["error"]!.GetValue<int>());

        _allowAdmin = false;
        var (unauthorized, _, _, _) = await CallAsync("get_log_info", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpUnauthorized, unauthorized);
    }
}
