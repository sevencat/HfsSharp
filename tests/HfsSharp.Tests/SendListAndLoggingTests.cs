using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Logging;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Xunit;

namespace HfsSharp.Tests;

public class SendListTests
{
    [Fact]
    public async Task CollectInitial_Returns_Props_List_And_Error()
    {
        await using var list = new SendList<JsonNode>(new SendListOptions<JsonNode> { BufferTime = TimeSpan.FromMilliseconds(10) });
        list.Add(new JsonObject { ["n"] = "a.txt" });
        list.Add(new JsonObject { ["n"] = "b.txt" });
        list.Props(new JsonObject { ["page"] = 1 });
        list.Ready();

        var result = await list.CollectInitialAsync();
        Assert.Equal(1, result.Props["page"]!.GetValue<int>());
        Assert.Equal(2, result.List.Count);
        Assert.Equal("a.txt", result.List[0]!["n"]!.GetValue<string>());
        Assert.Null(result.Error);

        await using var failing = new SendList<JsonNode>(new SendListOptions<JsonNode> { BufferTime = TimeSpan.FromMilliseconds(10) });
        failing.InstallErrorForTest("boom");
        var failed = await failing.CollectInitialAsync();
        Assert.Equal("boom", failed.Error!.GetValue<string>());
    }

    [Fact]
    public async Task Batches_Are_Buffered_And_Flushed_OnClose()
    {
        var ended = 0;
        await using var list = new SendList<JsonNode>(new SendListOptions<JsonNode>
        {
            BufferTime = TimeSpan.FromMilliseconds(50),
            OnEnd = _ => Interlocked.Increment(ref ended),
        });
        await using var enumerator = list.ReadBatchesAsync().GetAsyncEnumerator();

        list.Add(new JsonObject { ["n"] = "a" });
        list.Add(new JsonObject { ["n"] = "b" });
        var first = enumerator.MoveNextAsync().AsTask();
        var done = await Task.WhenAny(first, Task.Delay(2000));
        Assert.Same(first, done);
        Assert.True(await first);
        Assert.Equal(2, enumerator.Current.Count);

        list.Add(new JsonObject { ["n"] = "c" });
        list.Ready();
        list.Close();
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(2, enumerator.Current.Count); // add + ready
        Assert.False(await enumerator.MoveNextAsync());
        list.Close();
        Assert.Equal(1, ended);
        Assert.True(list.IsClosed);
    }

    [Fact]
    public async Task SseWriter_Formats_Data_And_End_Marker()
    {
        var list = new SendList<JsonNode>(new SendListOptions<JsonNode> { BufferTime = TimeSpan.FromMilliseconds(5) });
        using var stream = new MemoryStream();
        var task = SseWriter.WriteSseAsync(stream, _ => Task.CompletedTask, list);
        list.Add(new JsonObject { ["n"] = "a.txt" });
        list.Props(new JsonObject { ["total"] = 1 });
        list.Ready();
        list.Close();
        await task.WaitAsync(TimeSpan.FromSeconds(2));

        var text = Encoding.UTF8.GetString(stream.ToArray());
        Assert.StartsWith("data: [", text);
        Assert.Contains("\"+\"", text);
        Assert.Contains("\"props\"", text);
        Assert.Contains("\"ready\"", text);
        Assert.EndsWith("data:\n\n", text);
    }

    [Fact]
    public async Task SseWriter_Emits_Heartbeats_While_Idle()
    {
        var list = new SendList<JsonNode>(new SendListOptions<JsonNode> { BufferTime = TimeSpan.FromSeconds(10) });
        using var stream = new MemoryStream();
        var task = SseWriter.WriteSseAsync(stream, _ => Task.CompletedTask, list, new SseOptions { HeartbeatInterval = TimeSpan.FromMilliseconds(25) });
        await Task.Delay(120);
        list.Add(new JsonObject { ["n"] = "x" });
        list.Close();
        await task.WaitAsync(TimeSpan.FromSeconds(2));

        var text = Encoding.UTF8.GetString(stream.ToArray());
        Assert.Contains(": heartbeat\n\n", text);
        Assert.Contains("\"n\":\"x\"", text);
        Assert.EndsWith("data:\n\n", text);
    }

    [Fact]
    public async Task SseWriter_Cleans_Up_List_When_Client_Disconnects()
    {
        var ended = 0;
        var list = new SendList<JsonNode>(new SendListOptions<JsonNode>
        {
            BufferTime = TimeSpan.FromMilliseconds(10),
            OnEnd = _ => Interlocked.Increment(ref ended),
        });
        using var stream = new MemoryStream();
        using var cts = new CancellationTokenSource();
        var task = SseWriter.WriteSseAsync(stream, _ => Task.CompletedTask, list, null, cts.Token);
        await Task.Delay(30);
        cts.Cancel();
        await task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(list.IsClosed);
        Assert.Equal(1, ended);
    }
}

internal static class SendListTestExtensions
{
    public static void InstallErrorForTest(this SendList<JsonNode> list, string message) =>
        list.Error(JsonValue.Create(message), close: true);
}

public class LoggingTests : IDisposable
{
    private readonly string _dir;
    private readonly HfsStore _store;
    private readonly HfsConfigService _config;
    private readonly EventBus _events;
    private readonly LogManager _logs;
    private readonly string _accessPath;
    private readonly string _errorPath;

    public LoggingTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-log-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _accessPath = Path.Combine(_dir, "logs", "access.log");
        _errorPath = Path.Combine(_dir, "logs", "access-error.log");

        _store = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        _config = new HfsConfigService(_store);
        _config.SetValues(new Dictionary<string, System.Text.Json.JsonElement?>
        {
            ["log"] = Json("\"" + _accessPath.Replace("\\", "\\\\") + "\""),
            ["error_log"] = Json("\"" + _errorPath.Replace("\\", "\\\\") + "\""),
            ["log_rotation"] = Json("\"\""),
            ["dont_log_net"] = Json("\"\""),
        });
        _events = new EventBus();
        _logs = new LogManager(_config, _events, enableDebugLog: false);
    }

    public void Dispose()
    {
        _logs.Close();
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static System.Text.Json.JsonElement Json(string raw) => System.Text.Json.JsonDocument.Parse(raw).RootElement.Clone();

    private static DefaultHttpContext CreateContext(
        string method = "GET",
        string path = "/hello.txt",
        int status = 200,
        string ip = "192.0.2.10",
        string protocol = "HTTP/1.1",
        long? contentLength = 123)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.Protocol = protocol;
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("localhost");
        context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        context.Response.StatusCode = status;
        if (contentLength.HasValue)
            context.Response.ContentLength = contentLength.Value;
        return context;
    }

    private static string[] ReadLines(string path)
    {
        if (!File.Exists(path))
            return [];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
            lines.Add(line);
        return [.. lines];
    }

    private static string ReadTextShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    [Fact]
    public async Task Access_Log_Writes_Common_Log_Format_Once()
    {
        var context = CreateContext();
        context.Request.QueryString = new QueryString("?a=1");
        var state = new AccessLogState { UserAtStart = "bob" };
        await _logs.CompleteRequestAsync(context, state);
        await _logs.CompleteRequestAsync(context, state);

        var lines = ReadLines(_accessPath);
        var line = Assert.Single(lines);
        Assert.Matches(
            @"^192\.0\.2\.10 - bob \[\d{2}/[A-Z][a-z]{2}/\d{4}:\d{2}:\d{2}:\d{2} [+-]\d{4}\] ""GET /hello\.txt\?a=1 HTTP/1\.1"" 200 123\s*$",
            line);
        Assert.Empty(ReadLines(_errorPath));
    }

    [Fact]
    public async Task Error_Status_Goes_To_Error_Log()
    {
        var context = CreateContext(path: "/missing", status: 404, contentLength: null);
        await _logs.CompleteRequestAsync(context, new AccessLogState());

        Assert.Empty(ReadLines(_accessPath));
        var line = Assert.Single(ReadLines(_errorPath));
        Assert.Contains("\"GET /missing HTTP/1.1\" 404 -", line);
    }

    [Fact]
    public async Task DontLogNet_Filter_Is_Updated_By_Config()
    {
        _config.SetValue("dont_log_net", Json("\"192.168.0.0/16\""));
        await _logs.CompleteRequestAsync(CreateContext(ip: "192.168.5.5"), new AccessLogState());
        Assert.Empty(ReadLines(_accessPath));

        await _logs.CompleteRequestAsync(CreateContext(ip: "10.0.0.5"), new AccessLogState());
        Assert.Single(ReadLines(_accessPath));
    }

    [Fact]
    public async Task DontLog_And_Gui_Flags_Are_Respected()
    {
        var skipped = CreateContext(path: "/api");
        skipped.Items[AccessLogState.DontLogItemKey] = true;
        await _logs.CompleteRequestAsync(skipped, new AccessLogState());
        Assert.Empty(ReadLines(_accessPath));

        var gui = CreateContext(path: "/~/admin/");
        gui.Items[AccessLogState.GuiItemKey] = true;
        await _logs.CompleteRequestAsync(gui, new AccessLogState());
        Assert.Empty(ReadLines(_accessPath));

        _config.SetValue("log_gui", Json("true"));
        await _logs.CompleteRequestAsync(gui, new AccessLogState());
        Assert.Single(ReadLines(_accessPath));
    }

    [Fact]
    public async Task LogUa_And_LogHost_Add_Json_Extra()
    {
        _config.SetValues(new Dictionary<string, System.Text.Json.JsonElement?>
        {
            ["log_ua"] = Json("true"),
            ["log_host"] = Json("true"),
        });
        var context = CreateContext();
        context.Request.Headers.UserAgent = "MyAgent";
        context.Request.Headers.Host = "example.com";
        await _logs.CompleteRequestAsync(context, new AccessLogState());

        var line = Assert.Single(ReadLines(_accessPath));
        Assert.Contains("\\\"ua\\\":\\\"MyAgent\\\"", line);
        Assert.Contains("\\\"host\\\":\\\"example.com\\\"", line);
    }

    [Fact]
    public async Task Download_And_Upload_Extra_Includes_Speed()
    {
        var context = CreateContext(contentLength: 1000);
        context.Items[AccessLogState.VfsNodeItemKey] = true;
        context.Items[AccessLogState.IncludesLastByteItemKey] = true;
        await _logs.CompleteRequestAsync(context, new AccessLogState());
        var line = Assert.Single(ReadLines(_accessPath));
        Assert.Contains("\\\"speed\\\":", line);
        Assert.Contains("\\\"dl\\\":1", line);

        var upload = CreateContext(method: "POST", path: "/upload", status: 200, contentLength: 500);
        upload.Items[AccessLogState.UploadSizeItemKey] = 500L;
        upload.Items[AccessLogState.UploadsItemKey] = 1;
        await _logs.CompleteRequestAsync(upload, new AccessLogState());
        var uploadLine = ReadLines(_accessPath)[1];
        Assert.Contains("\\\"ul\\\":1", uploadLine);
        Assert.Contains("\\\"size\\\":500", uploadLine);
    }

    [Fact]
    public async Task Spam_Requests_Emit_Event_And_Are_Not_Logged()
    {
        var spamEvents = 0;
        var offSpam = _events.Subscribe<HttpContext>("spam", _ => Interlocked.Increment(ref spamEvents));

        await _logs.CompleteRequestAsync(CreateContext(path: "/robots.txt", status: 404, contentLength: null), new AccessLogState());
        Assert.Equal(1, spamEvents);
        Assert.Empty(ReadLines(_accessPath));

        var querySpam = CreateContext(path: "/index", status: 200);
        querySpam.Request.QueryString = new QueryString("?x={.exec|1}");
        await _logs.CompleteRequestAsync(querySpam, new AccessLogState());
        Assert.Equal(2, spamEvents);
        Assert.Empty(ReadLines(_accessPath));
        offSpam();
    }

    [Fact]
    public async Task BeforeLog_Listener_Can_Prevent_Logging()
    {
        var off = _events.On("beforeLog", new HfsEventHandler((_, _) => _events.Stop));
        await _logs.CompleteRequestAsync(CreateContext(), new AccessLogState());
        Assert.Empty(ReadLines(_accessPath));

        off();
        await _logs.CompleteRequestAsync(CreateContext(), new AccessLogState());
        Assert.Single(ReadLines(_accessPath));
    }

    [Fact]
    public void RotatingLogWriter_Rotates_Daily_And_Zips()
    {
        var path = Path.Combine(_dir, "rotate", "access.log");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "old line\n");
        var yesterday = DateTimeOffset.Now.AddDays(-1);
        File.SetLastWriteTime(path, yesterday.LocalDateTime);

        var writer = new RotatingLogWriter("log");
        writer.SetPath(path);
        writer.SetRotation("daily");
        writer.WriteLine("new line\n", DateTimeOffset.Now);

        var rotatedZip = Path.Combine(Path.GetDirectoryName(path)!, $"access-{yesterday:yyyy-MM-dd}.log.zip");
        var rotatedPlainForWait = Path.Combine(Path.GetDirectoryName(path)!, $"access-{yesterday:yyyy-MM-dd}.log");
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while ((!File.Exists(rotatedZip) || File.Exists(rotatedPlainForWait)) && DateTime.UtcNow < deadline)
            Thread.Sleep(30);

        Assert.True(File.Exists(rotatedZip), "rotated zip expected at " + rotatedZip);
        var rotatedPlain = Path.Combine(Path.GetDirectoryName(path)!, $"access-{yesterday:yyyy-MM-dd}.log");
        Assert.False(File.Exists(rotatedPlain));
        Assert.Equal("new line\n", ReadTextShared(Path.Combine(Path.GetDirectoryName(path)!, "access.log")));

        using (var zip = ZipFile.OpenRead(rotatedZip))
        {
            var entry = Assert.Single(zip.Entries);
            using var reader = new StreamReader(entry.Open());
            Assert.Equal("old line\n", reader.ReadToEnd());
        }

        var rotated = writer.GetRotatedFiles();
        Assert.Contains(rotated, f => f.Path.EndsWith(".log.zip", StringComparison.Ordinal) && f.Size > 0);
        writer.Close();
    }

    [Fact]
    public void RotatingLogWriter_Weekly_And_Monthly_Boundaries()
    {
        var path = Path.Combine(_dir, "weekly", "access.log");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "old\n");
        var eightDaysAgo = DateTimeOffset.Now.AddDays(-8);
        File.SetLastWriteTime(path, eightDaysAgo.LocalDateTime);

        var writer = new RotatingLogWriter("log");
        writer.SetPath(path);
        writer.SetRotation("weekly");
        writer.WriteLine("fresh\n", DateTimeOffset.Now);

        var expectedZip = Path.Combine(Path.GetDirectoryName(path)!, $"access-{eightDaysAgo:yyyy-MM-dd}.log.zip");
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!File.Exists(expectedZip) && DateTime.UtcNow < deadline)
            Thread.Sleep(30);
        Assert.True(File.Exists(expectedZip));
        writer.Close();

        // monthly with a file from last month
        var monthlyPath = Path.Combine(_dir, "monthly", "error.log");
        Directory.CreateDirectory(Path.GetDirectoryName(monthlyPath)!);
        File.WriteAllText(monthlyPath, "old month\n");
        var lastMonth = new DateTimeOffset(DateTimeOffset.Now.Year, DateTimeOffset.Now.Month, 1, 0, 0, 0, DateTimeOffset.Now.Offset).AddDays(-2);
        File.SetLastWriteTime(monthlyPath, lastMonth.LocalDateTime);
        var monthly = new RotatingLogWriter("error_log");
        monthly.SetPath(monthlyPath);
        monthly.SetRotation("monthly");
        monthly.WriteLine("new month\n", DateTimeOffset.Now);
        var expectedMonthlyZip = Path.Combine(Path.GetDirectoryName(monthlyPath)!, $"error-{lastMonth:yyyy-MM-dd}.log.zip");
        deadline = DateTime.UtcNow.AddSeconds(3);
        while (!File.Exists(expectedMonthlyZip) && DateTime.UtcNow < deadline)
            Thread.Sleep(30);
        Assert.True(File.Exists(expectedMonthlyZip));
        monthly.Close();
    }

    [Fact]
    public void DebugLog_Writes_Timestamped_Lines()
    {
        var path = Path.Combine(_dir, "debug.log");
        using var debug = new DebugLog(path);
        debug.Write("something happened");
        var text = ReadTextShared(path);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2} - something happened\n$", text);
    }

    [Fact]
    public async Task Middleware_Sets_State_And_Logs_On_Response_Completion()
    {
        var feature = new TestResponseFeature();
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpResponseFeature>(feature);
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.20");
        context.Request.Method = "GET";
        context.Request.Path = "/middleware.txt";
        context.Request.Protocol = "HTTP/1.1";
        context.Response.StatusCode = 204;

        AccessLogState? captured = null;
        var middleware = new AccessLogMiddleware(ctx =>
        {
            captured = ctx.Items[AccessLogState.ItemKey] as AccessLogState;
            return Task.CompletedTask;
        }, _logs);

        await middleware.InvokeAsync(context);
        Assert.NotNull(captured);
        await feature.FireCompletedAsync();

        var line = Assert.Single(ReadLines(_accessPath));
        Assert.Contains("\"GET /middleware.txt HTTP/1.1\" 204", line);
    }

    private sealed class TestResponseFeature : IHttpResponseFeature
    {
        private readonly List<(Func<object, Task> Callback, object State)> _completed = [];
        public int StatusCode { get; set; } = 200;
        public string? ReasonPhrase { get; set; }
        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();
        public Stream Body { get; set; } = new MemoryStream();
        public bool HasStarted { get; set; }
        public void OnStarting(Func<object, Task> callback, object state) { }
        public void OnCompleted(Func<object, Task> callback, object state) => _completed.Add((callback, state));
        public async Task FireCompletedAsync()
        {
            foreach (var (callback, state) in _completed)
                await callback(state);
        }
    }
}
