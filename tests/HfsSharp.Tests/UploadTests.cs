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

public sealed class UploadTests : IDisposable
{
    private const string Boundary = "----hfs-upload-test-boundary";
    private readonly string _dir;
    private readonly string _root;
    private readonly HfsStore _store;
    private readonly HfsConfigService _config;
    private readonly AccountService _accounts;
    private readonly UploadService _service;

    public UploadTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-upload-tests-" + Guid.NewGuid().ToString("N"));
        _root = Path.Combine(_dir, "www");
        Directory.CreateDirectory(_root);
        _store = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        _config = new HfsConfigService(_store);
        _accounts = new AccountService(_config, new EventBus());
        _service = new UploadService(_config, _accounts, _store);
        SetVfs("{\"source\":" + JsonSerializer.Serialize(_root)
            + ",\"can_upload\":true,\"can_delete\":true}");
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private void SetVfs(string json) =>
        _config.SetValues(new Dictionary<string, JsonElement?> { ["vfs"] = Json(json) });

    private void SetConfig(string key, string json) =>
        _config.SetValues(new Dictionary<string, JsonElement?> { [key] = Json(json) });

    private static (byte[] Body, string ContentType) Multipart(params (string Name, string? Filename, byte[] Content)[] parts)
    {
        using var stream = new MemoryStream();
        void Write(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            stream.Write(bytes, 0, bytes.Length);
        }
        foreach (var part in parts)
        {
            Write("--" + Boundary + "\r\n");
            var disposition = $"Content-Disposition: form-data; name=\"{part.Name}\"";
            if (part.Filename is not null)
                disposition += $"; filename=\"{part.Filename}\"";
            Write(disposition + "\r\n");
            if (part.Filename is not null)
                Write("Content-Type: application/octet-stream\r\n");
            Write("\r\n");
            stream.Write(part.Content, 0, part.Content.Length);
            Write("\r\n");
        }
        Write("--" + Boundary + "--\r\n");
        return (stream.ToArray(), "multipart/form-data; boundary=" + Boundary);
    }

    private async Task<(DefaultHttpContext Context, JsonObject? Json)> PostAsync(
        byte[] body,
        string contentType,
        string path = "/",
        Action<JsonObject>? configureQuery = null,
        Action<DefaultHttpContext>? configure = null)
    {
        var context = new DefaultHttpContext();
        var responseBody = new MemoryStream();
        context.Response.Body = responseBody;
        context.Request.Method = "POST";
        context.Request.Path = path;
        context.Request.Host = new HostString("example.com");
        context.Request.ContentType = contentType;
        context.Request.ContentLength = body.Length;
        context.Request.Body = new MemoryStream(body);
        configure?.Invoke(context);

        var state = new HfsRequestState
        {
            Context = context,
            Host = "example.com",
            ClientIp = "203.0.113.9",
            Path = path,
            OriginalPath = path,
            GetOrHead = false,
            Query = new JsonObject(),
        };
        configureQuery?.Invoke(state.Query);
        context.Items[HfsRequestState.ItemKey] = state;

        Assert.True(await _service.HandleAsync(context, state));
        JsonObject? json = null;
        if (responseBody.Length > 0)
            json = JsonNode.Parse(Encoding.UTF8.GetString(responseBody.ToArray())) as JsonObject;
        return (context, json);
    }

    private static byte[] Bytes(string value) => Encoding.UTF8.GetBytes(value);

    [Fact]
    public async Task Small_File_Is_Uploaded_And_Metadata_Persists()
    {
        var (body, contentType) = Multipart(("file", "hello.txt", Bytes("hello world")));
        var (context, json) = await PostAsync(body, contentType);

        Assert.Equal(HfsUris.HttpOk, context.Response.StatusCode);
        Assert.Equal("hello world", File.ReadAllText(Path.Combine(_root, "hello.txt")));
        Assert.Contains("/hello.txt", json!["uris"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.False(json.ContainsKey("errors"));

        var meta = _service.GetUploadMeta("/hello.txt");
        Assert.NotNull(meta);
        Assert.True(meta.Completed);
        Assert.Equal("203.0.113.9", meta.Ip);

        _store.Dispose();
        using var reopened = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        var again = new UploadService(new HfsConfigService(reopened), _accounts, reopened);
        var restored = again.GetUploadMeta("/hello.txt");
        Assert.NotNull(restored);
        Assert.True(restored.Completed);
    }

    [Fact]
    public async Task Large_File_Is_Streamed_To_Destination()
    {
        var content = new byte[2 * 1024 * 1024];
        for (var i = 0; i < content.Length; i++)
            content[i] = (byte)(i % 251);
        var (body, contentType) = Multipart(("file", "big.bin", content));

        var (context, json) = await PostAsync(body, contentType);

        Assert.Equal(HfsUris.HttpOk, context.Response.StatusCode);
        var path = Path.Combine(_root, "big.bin");
        Assert.Equal(content.Length, new FileInfo(path).Length);
        var written = File.ReadAllBytes(path);
        Assert.Equal(content, written);
        Assert.False(json!.ContainsKey("errors"));
    }

    [Fact]
    public async Task Partial_Upload_Keeps_Temp_And_Resume_Completes_It()
    {
        var (firstBody, contentType) = Multipart(("file", "chunk.txt", Bytes("abcdef")));
        var (first, _) = await PostAsync(firstBody, contentType,
            configureQuery: q => q["partial"] = "1000");

        Assert.Equal(HfsUris.HttpOk, first.Response.StatusCode);
        var temp = UploadService.GetUploadTempFor(Path.Combine(_root, "chunk.txt"));
        Assert.True(File.Exists(temp));
        Assert.Equal("abcdef", File.ReadAllText(temp));
        Assert.NotNull(_service.GetUploadOwner("/" + Path.GetFileName(temp)));
        Assert.False(File.Exists(Path.Combine(_root, "chunk.txt")));

        var (secondBody, _) = Multipart(("file", "chunk.txt", Bytes("ghij")));
        var (second, secondJson) = await PostAsync(secondBody, contentType,
            configureQuery: q => q["resume"] = "6");

        Assert.Equal(HfsUris.HttpOk, second.Response.StatusCode);
        Assert.Equal("abcdefghij", File.ReadAllText(Path.Combine(_root, "chunk.txt")));
        Assert.False(File.Exists(temp));
        Assert.Null(_service.GetUploadOwner("/" + Path.GetFileName(temp)));
        Assert.Contains("/chunk.txt", secondJson!["uris"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public async Task Malformed_Multipart_Returns_Bad_Request()
    {
        var bytes = Bytes("--bogus\r\nContent-Disposition: form-data; name=\"file\"; filename=\"x.txt\"\r\n\r\nabc");
        var (context, _) = await PostAsync(bytes, "multipart/form-data; boundary=bogus");

        Assert.Equal(HfsUris.HttpBadRequest, context.Response.StatusCode);
    }

    [Fact]
    public async Task Missing_Filename_And_No_Files_Are_Errors()
    {
        var (body, contentType) = Multipart(("upload", null, Bytes("")));
        var (context, json) = await PostAsync(body, contentType);

        Assert.Equal(HfsUris.HttpBadRequest, context.Response.StatusCode);
        Assert.Contains("empty filename", json!["errors"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public async Task Can_Upload_False_Blocks_Upload()
    {
        SetVfs("{\"source\":" + JsonSerializer.Serialize(_root)
            + ",\"can_upload\":false}");
        var (body, contentType) = Multipart(("file", "blocked.txt", Bytes("nope")));

        var (context, json) = await PostAsync(body, contentType);

        Assert.Equal(HfsUris.HttpForbidden, context.Response.StatusCode);
        Assert.False(File.Exists(Path.Combine(_root, "blocked.txt")));
        Assert.Contains("forbidden", json!["errors"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public async Task Min_Available_Mb_Enforces_Insufficient_Storage()
    {
        SetConfig("min_available_mb", "1000000000");
        var (body, contentType) = Multipart(("file", "quota.txt", Bytes("data")));

        var (context, json) = await PostAsync(body, contentType);

        Assert.Equal(HfsUris.HttpInsufficientStorage, context.Response.StatusCode);
        Assert.False(File.Exists(Path.Combine(_root, "quota.txt")));
        Assert.Contains("insufficient storage", json!["errors"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public async Task Existing_Skip_And_Dont_Overwrite_Uploading_Are_Honored()
    {
        File.WriteAllText(Path.Combine(_root, "dup.txt"), "old");
        var (body, contentType) = Multipart(("file", "dup.txt", Bytes("new")));
        var (skipContext, skipJson) = await PostAsync(body, contentType,
            configureQuery: q => q["existing"] = "skip");
        Assert.Equal(HfsUris.HttpConflict, skipContext.Response.StatusCode);
        Assert.Equal("old", File.ReadAllText(Path.Combine(_root, "dup.txt")));

        var (numbered, numberJson) = await PostAsync(body, contentType);
        Assert.Equal(HfsUris.HttpOk, numbered.Response.StatusCode);
        Assert.Equal("new", File.ReadAllText(Path.Combine(_root, "dup (1).txt")));
        Assert.Contains("/dup%20(1).txt", numberJson!["uris"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public async Task Mtime_Is_Applied_To_Completed_File()
    {
        var expected = DateTimeOffset.FromUnixTimeMilliseconds(1_600_000_000_000).UtcDateTime;
        var (body, contentType) = Multipart(("file", "dated.txt", Bytes("x")));
        await PostAsync(body, contentType, configureQuery: q => q["mtime"] = "1600000000000");

        var actual = File.GetLastWriteTimeUtc(Path.Combine(_root, "dated.txt"));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task Unfinished_Temp_File_Can_Be_Cleaned_Up()
    {
        SetConfig("delete_unfinished_uploads_after", "0");
        var (body, contentType) = Multipart(("file", "temp.txt", Bytes("partial")));
        await PostAsync(body, contentType, configureQuery: q => q["partial"] = "1");

        var temp = UploadService.GetUploadTempFor(Path.Combine(_root, "temp.txt"));
        Assert.True(File.Exists(temp));
        Assert.NotNull(_service.GetUploadOwner("/" + Path.GetFileName(temp)));

        var removed = _service.CleanupUnfinishedUploads();

        Assert.True(removed > 0);
        Assert.False(File.Exists(temp));
        Assert.Null(_service.GetUploadOwner("/" + Path.GetFileName(temp)));
    }
}
