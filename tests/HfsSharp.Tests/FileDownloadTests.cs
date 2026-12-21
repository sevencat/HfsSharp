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

public sealed class FileDownloadTests : IDisposable
{
    private readonly string _dir;
    private readonly string _root;
    private readonly HfsStore _store;
    private readonly HfsConfigService _config;
    private readonly AccountService _accounts;
    private readonly FileDownloadService _service;

    public FileDownloadTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-download-tests-" + Guid.NewGuid().ToString("N"));
        _root = Path.Combine(_dir, "www");
        Directory.CreateDirectory(_root);
        _store = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        _config = new HfsConfigService(_store);
        _accounts = new AccountService(_config, new EventBus());
        _service = new FileDownloadService(_config, _accounts);
        SetVfs(_root);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private void SetVfs(string source, string extra = "")
    {
        var json = "{\"source\":" + JsonSerializer.Serialize(source) + extra + "}";
        _config.SetValues(new Dictionary<string, JsonElement?> { ["vfs"] = Json(json) });
    }

    private void SetConfig(string key, string json) =>
        _config.SetValues(new Dictionary<string, JsonElement?> { [key] = Json(json) });

    private string WriteFile(string name, string content)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static (DefaultHttpContext Context, HfsRequestState State, MemoryStream Body) Request(
        string path,
        string method = "GET",
        bool getOrHead = true,
        string host = "example.com",
        string ip = "203.0.113.9")
    {
        var context = new DefaultHttpContext();
        var body = new MemoryStream();
        context.Response.Body = body;
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.Host = new HostString(host);
        var state = new HfsRequestState
        {
            Context = context,
            Host = host,
            ClientIp = ip,
            Path = path,
            OriginalPath = path,
            GetOrHead = getOrHead,
            Query = new JsonObject(),
        };
        context.Items[HfsRequestState.ItemKey] = state;
        return (context, state, body);
    }

    private async Task<DefaultHttpContext> ServeAsync(
        string path = "/hello.txt",
        string method = "GET",
        bool getOrHead = true,
        string host = "example.com",
        string ip = "203.0.113.9",
        Action<DefaultHttpContext>? configure = null,
        Action<HfsRequestState>? configureState = null)
    {
        var (context, state, _) = Request(path, method, getOrHead, host, ip);
        configure?.Invoke(context);
        configureState?.Invoke(state);
        Assert.True(await _service.ServeSharedFilesAsync(context, state));
        return context;
    }

    [Fact]
    public void ParseRange_Covers_Suffix_OpenEnded_And_Errors()
    {
        Assert.Null(FileDownloadService.ParseRange(null, 20).Range);
        Assert.Equal(new DownloadRange(5, 9), FileDownloadService.ParseRange("bytes=5-9", 20).Range!.Value);
        Assert.Equal(new DownloadRange(5, 19), FileDownloadService.ParseRange("bytes=5-", 20).Range!.Value);
        Assert.Equal(new DownloadRange(15, 19), FileDownloadService.ParseRange("bytes=-5", 20).Range!.Value);
        Assert.Equal(new DownloadRange(0, 19), FileDownloadService.ParseRange("bytes=-100", 20).Range!.Value);

        var unsatisfiable = FileDownloadService.ParseRange("bytes=20-", 20);
        Assert.Equal(HfsUris.HttpRangeNotSatisfiable, unsatisfiable.Status);
        Assert.Equal("bytes */20", unsatisfiable.ContentRange);
        Assert.Equal(HfsUris.HttpBadRequest, FileDownloadService.ParseRange("items=0-1", 20).Status);
        Assert.Equal(HfsUris.HttpBadRequest, FileDownloadService.ParseRange("bytes=0-1,3-4", 20).Status);
        Assert.Equal(HfsUris.HttpBadRequest, FileDownloadService.ParseRange("bytes=x-1", 20).Status);
    }

    [Fact]
    public void IsFresh_Prefers_ETag_And_Handles_Weak_And_Date()
    {
        var last = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
        Assert.True(FileDownloadService.IsFresh("\"abc\"", null, "abc", last));
        Assert.True(FileDownloadService.IsFresh("W/\"abc\"", null, "abc", last));
        Assert.True(FileDownloadService.IsFresh("*", null, "abc", last));
        Assert.False(FileDownloadService.IsFresh("\"old\"", last.ToString("r"), "abc", last));
        Assert.True(FileDownloadService.IsFresh(null, last.ToString("r"), "abc", last));
        Assert.True(FileDownloadService.IsFresh(null, last.AddSeconds(1).ToString("r"), "abc", last));
        Assert.False(FileDownloadService.IsFresh(null, last.AddSeconds(-1).ToString("r"), "abc", last));
    }

    [Fact]
    public void Disposition_And_Mime_Overrides_Are_Hfs_Compatible()
    {
        Assert.Equal("rsum", FileDownloadService.ToAsciiEquivalent("résumé"));
        var disposition = FileDownloadService.BuildContentDisposition("résumé 文件.txt", true);
        Assert.StartsWith("attachment; filename=\"rsum .txt\"", disposition, StringComparison.Ordinal);
        Assert.Contains("filename*=UTF-8''r%C3%A9sum%C3%A9%20%E6%96%87%E4%BB%B6.txt", disposition, StringComparison.Ordinal);

        var mimeConfig = new MimeConfig(new Dictionary<string, string> { ["*.foo"] = "text/x-foo" });
        Assert.Equal("text/x-foo", FileDownloadService.ResolveMime("x.foo", null, mimeConfig));
        Assert.Equal("application/pdf", FileDownloadService.ResolveMime("x.pdf", "application/pdf", mimeConfig));
        Assert.Equal("text/plain", FileDownloadService.ResolveMime("x.txt", HfsUris.MimeAuto, mimeConfig));
    }

    [Fact]
    public async Task Range_Request_Returns_Exact_Bytes_And_Partial_Headers()
    {
        WriteFile("hello.txt", "0123456789");
        var context = await ServeAsync(configure: ctx => ctx.Request.Headers.Range = "bytes=2-5");

        Assert.Equal(HfsUris.HttpPartialContent, context.Response.StatusCode);
        Assert.Equal("bytes 2-5/10", context.Response.Headers.ContentRange.ToString());
        Assert.Equal("bytes", context.Response.Headers.AcceptRanges.ToString());
        Assert.Equal(4, context.Response.ContentLength);
        Assert.False(string.IsNullOrEmpty(context.Response.Headers.ETag.ToString()));
        Assert.False(string.IsNullOrEmpty(context.Response.Headers.LastModified.ToString()));
        Assert.Equal("2345", Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
    }

    [Fact]
    public async Task Full_Get_And_Head_Keep_ContentLength_Without_Unneeded_Body()
    {
        WriteFile("hello.txt", "0123456789");

        var get = await ServeAsync();
        Assert.Equal(HfsUris.HttpOk, get.Response.StatusCode);
        Assert.Equal(10, get.Response.ContentLength);
        Assert.Equal("0123456789", Encoding.UTF8.GetString(((MemoryStream)get.Response.Body).ToArray()));
        Assert.StartsWith("inline;", get.Response.Headers.ContentDisposition.ToString(), StringComparison.Ordinal);

        var head = await ServeAsync(method: "HEAD");
        Assert.Equal(HfsUris.HttpOk, head.Response.StatusCode);
        Assert.Equal(10, head.Response.ContentLength);
        Assert.Empty(((MemoryStream)head.Response.Body).ToArray());
    }

    [Fact]
    public async Task Conditional_Request_With_Matching_Etag_Returns_304()
    {
        WriteFile("hello.txt", "0123456789");
        var first = await ServeAsync();
        var etag = first.Response.Headers.ETag.ToString();

        var second = await ServeAsync(configure: ctx => ctx.Request.Headers.IfNoneMatch = etag);
        Assert.Equal(HfsUris.HttpNotModified, second.Response.StatusCode);
        Assert.Empty(((MemoryStream)second.Response.Body).ToArray());
    }

    [Fact]
    public async Task Options_And_Unsupported_Methods_Are_Handled()
    {
        WriteFile("hello.txt", "0123456789");

        var options = await ServeAsync(method: "OPTIONS", getOrHead: false);
        Assert.Equal(HfsUris.HttpNoContent, options.Response.StatusCode);
        Assert.Equal("OPTIONS, GET, HEAD", options.Response.Headers.Allow.ToString());

        var post = await ServeAsync(method: "POST", getOrHead: false);
        Assert.Equal(HfsUris.HttpMethodNotAllowed, post.Response.StatusCode);
    }

    [Fact]
    public async Task Unsatisfiable_Range_Returns_416_With_ContentRange()
    {
        WriteFile("hello.txt", "0123456789");
        var context = await ServeAsync(configure: ctx => ctx.Request.Headers.Range = "bytes=99-");

        Assert.Equal(HfsUris.HttpRangeNotSatisfiable, context.Response.StatusCode);
        Assert.Equal("bytes */10", context.Response.Headers.ContentRange.ToString());
        Assert.Equal("Requested Range Not Satisfiable",
            Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
    }

    [Fact]
    public async Task Traversal_Request_Is_Rejected()
    {
        WriteFile("hello.txt", "secret");
        var context = await ServeAsync(path: "/../hello.txt");
        Assert.Equal(HfsUris.HttpNotFound, context.Response.StatusCode);
    }

    [Fact]
    public async Task AllowedReferer_Rejects_Unknown_Host()
    {
        WriteFile("hello.txt", "0123456789");
        SetConfig("allowed_referer", "\"*.trusted.example\"");

        var denied = await ServeAsync(configure: ctx => ctx.Request.Headers.Referer = "https://evil.example/page");
        Assert.Equal(HfsUris.HttpForbidden, denied.Response.StatusCode);

        var sameHost = await ServeAsync(configure: ctx => ctx.Request.Headers.Referer = "https://example.com/page");
        Assert.Equal(HfsUris.HttpOk, sameHost.Response.StatusCode);

        var allowed = await ServeAsync(configure: ctx => ctx.Request.Headers.Referer = "https://cdn.trusted.example/page");
        Assert.Equal(HfsUris.HttpOk, allowed.Response.StatusCode);
    }

    [Fact]
    public async Task Active_Content_Can_Be_Blocked_By_Upload_Policy()
    {
        WriteFile("page.html", "<h1>hello</h1>");

        _service.ActiveContentBlocked = _ => Task.FromResult(true);
        var blocked = await ServeAsync(path: "/page.html");
        Assert.Equal(HfsUris.HttpForbidden, blocked.Response.StatusCode);
        Assert.StartsWith("text/html", blocked.Response.ContentType, StringComparison.Ordinal);

        _service.ActiveContentBlocked = _ => Task.FromResult(false);
        var allowed = await ServeAsync(path: "/page.html");
        Assert.Equal(HfsUris.HttpOk, allowed.Response.StatusCode);
    }

    [Fact]
    public async Task Dl_Query_Forces_Attachment()
    {
        WriteFile("hello.txt", "0123456789");
        var context = await ServeAsync(configureState: state => state.Query!["dl"] = true);
        Assert.StartsWith("attachment;", context.Response.Headers.ContentDisposition.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task GuiAsset_Is_Excluded_From_Download_Limits()
    {
        var asset = WriteFile("asset.txt", "asset");
        SetVfs(_root, ",\"children\":[{\"name\":\"asset.txt\",\"source\":" + JsonSerializer.Serialize(asset) + ",\"gui_asset\":true}]");

        var (context, state, _) = Request("/asset.txt");
        Assert.True(await _service.ServeSharedFilesAsync(context, state));
        Assert.True(state.ConsiderAsGui);
        Assert.Equal(HfsUris.HttpOk, context.Response.StatusCode);
    }

    [Fact]
    public async Task Large_File_Range_Streams_Expected_Bytes()
    {
        var bytes = Enumerable.Range(0, 256 * 1024).Select(i => (byte)(i % 251)).ToArray();
        var path = Path.Combine(_root, "large.bin");
        await File.WriteAllBytesAsync(path, bytes);

        var context = await ServeAsync(path: "/large.bin", configure: ctx => ctx.Request.Headers.Range = "bytes=100000-100255");
        var body = ((MemoryStream)context.Response.Body).ToArray();
        Assert.Equal(HfsUris.HttpPartialContent, context.Response.StatusCode);
        Assert.Equal(256, body.Length);
        Assert.Equal(bytes[100000..100256], body);
    }

    [Fact]
    public void Concurrency_Limits_And_Throttle_Groups_Follow_Config()
    {
        SetConfig("max_downloads", "1");
        SetConfig("max_kbps", "10");
        SetConfig("max_kbps_per_ip", "5");
        var cfg = _config.Current;

        var (_, firstState, _) = Request("/hello.txt");
        var (_, secondState, _) = Request("/hello.txt", ip: "198.51.100.20");

        Assert.Equal(DownloadAcquireResult.Acquired, _service.Coordinator.TryAcquire(firstState, cfg, out var release));
        Assert.Equal(DownloadAcquireResult.Limited, _service.Coordinator.TryAcquire(secondState, cfg, out var secondRelease));
        Assert.Null(secondRelease);
        release!.Dispose();
        Assert.Equal(DownloadAcquireResult.Acquired, _service.Coordinator.TryAcquire(secondState, cfg, out var thirdRelease));
        thirdRelease!.Dispose();

        var (_, localState, _) = Request("/hello.txt", ip: "127.0.0.1");
        Assert.Equal(DownloadAcquireResult.Skipped, _service.Coordinator.TryAcquire(localState, cfg, out var localRelease));
        Assert.Null(localRelease);

        var group = _service.Coordinator.GetThrottleGroup(firstState, cfg);
        Assert.Equal(5, group.LimitKbps);
        Assert.Equal(10, group.Parent!.LimitKbps);
    }
}
