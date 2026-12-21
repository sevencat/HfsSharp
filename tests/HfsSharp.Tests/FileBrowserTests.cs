using System.IO.Compression;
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

public sealed class FileBrowserTests : IDisposable
{
    private readonly string _dir;
    private readonly string _root;
    private readonly HfsStore _store;
    private readonly HfsConfigService _config;
    private readonly AccountService _accounts;
    private readonly ApiDispatcher _api;
    private readonly FileDownloadService _downloads;
    private readonly FileBrowserService _browser;

    public FileBrowserTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-browser-tests-" + Guid.NewGuid().ToString("N"));
        _root = Path.Combine(_dir, "www");
        Directory.CreateDirectory(_root);
        _store = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        _config = new HfsConfigService(_store);
        _accounts = new AccountService(_config, new EventBus());
        _api = new ApiDispatcher();
        _downloads = new FileDownloadService(_config, _accounts);
        _browser = new FileBrowserService(_config, _accounts, _downloads.Coordinator);
        _browser.Register(_api);
        _downloads.Browser = _browser;
        SetVfs(_root);
        Write("a.txt", "aaa");
        Write("b2.txt", "bb");
        Write("b10.txt", "b");
        Directory.CreateDirectory(Path.Combine(_root, "dir"));
        Write(Path.Combine("dir", "z.bin"), "zzzz");
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private void SetVfs(string source)
    {
        var json = "{\"source\":" + JsonSerializer.Serialize(source) + "}";
        _config.SetValues(new Dictionary<string, JsonElement?> { ["vfs"] = Json(json) });
    }

    private void SetConfig(string key, string json) =>
        _config.SetValues(new Dictionary<string, JsonElement?> { [key] = Json(json) });

    private string Write(string name, string content)
    {
        var path = Path.Combine(_root, name);
        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        File.WriteAllText(path, content);
        return path;
    }

    private static DefaultHttpContext NewContext(JsonObject? query = null)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        context.Request.Host = new HostString("example.com");
        context.Request.Headers["x-hfs-anti-csrf"] = "1";
        context.Request.Path = "/";
        var state = new HfsRequestState
        {
            Context = context,
            Host = "example.com",
            ClientIp = "203.0.113.9",
            Path = "/",
            OriginalPath = "/",
            GetOrHead = true,
            Query = query ?? new JsonObject(),
        };
        context.Items[HfsRequestState.ItemKey] = state;
        return context;
    }

    private async Task<JsonObject> CallApiAsync(string name, JsonObject parameters)
    {
        var context = NewContext();
        var state = HfsRequestState.Get(context);
        state.Params = parameters;
        await _api.DispatchAsync(context, state, name);
        var text = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        Assert.Equal(HfsUris.HttpOk, context.Response.StatusCode);
        return JsonNode.Parse(text)!.AsObject();
    }

    private static IReadOnlyList<string> Names(JsonObject response) =>
        response["list"]!.AsArray().Select(x => x!["n"]!.GetValue<string>()).ToList();

    [Fact]
    public async Task GetFileList_Uses_Hfs_DirEntry_Contract_And_Sorting()
    {
        SetConfig("sort_by", "\"name\"");
        SetConfig("sort_numerics", "true");
        SetConfig("folders_first", "true");

        var response = await CallApiAsync("get_file_list", new JsonObject { ["uri"] = "/" });
        var names = Names(response);
        Assert.Equal(new[] { "dir/", "a.txt", "b2.txt", "b10.txt" }, names);

        var first = response["list"]![0]!.AsObject();
        Assert.True(first.ContainsKey("n"));
        Assert.False(first.ContainsKey("s"));
        Assert.True(first.ContainsKey("c"));
        Assert.False(first.ContainsKey("m"));

        var file = response["list"]![1]!.AsObject();
        Assert.Equal(3, file["s"]!.GetValue<long>());
        Assert.True(file.ContainsKey("c"));
        Assert.True(response["can_archive"]!.GetValue<bool>());
        Assert.False(response["can_upload"]!.GetValue<bool>());
        Assert.False(response["can_delete"]!.GetValue<bool>());
    }

    [Fact]
    public async Task GetFileList_Supports_Offset_Limit_Search_And_Type_Filters()
    {
        var page = await CallApiAsync("get_file_list", new JsonObject
        {
            ["uri"] = "/",
            ["offset"] = 1,
            ["limit"] = 2,
        });
        Assert.Equal(new[] { "a.txt", "b10.txt" }, Names(page));

        var search = await CallApiAsync("get_file_list", new JsonObject
        {
            ["uri"] = "/",
            ["search"] = "z",
            ["wild"] = "no",
        });
        Assert.Contains("dir/z.bin", Names(search));

        var folders = await CallApiAsync("get_file_list", new JsonObject
        {
            ["uri"] = "/",
            ["onlyFolders"] = true,
        });
        Assert.Equal(new[] { "dir/" }, Names(folders));

        var files = await CallApiAsync("get_file_list", new JsonObject
        {
            ["uri"] = "/",
            ["onlyFiles"] = true,
        });
        Assert.DoesNotContain("dir/", Names(files));
        Assert.Contains("a.txt", Names(files));
    }

    [Fact]
    public async Task CalculateFolderSize_Returns_Counts_And_Partial_Is_Cleaned_Up()
    {
        var size = await CallApiAsync("calculate_folder_size", new JsonObject { ["uri"] = "/" });
        Assert.Equal(10, size["bytes"]!.GetValue<long>());
        Assert.Equal(4, size["files"]!.GetValue<long>());
        Assert.Equal(1, size["folders"]!.GetValue<long>());

        var context = NewContext();
        var state = HfsRequestState.Get(context);
        state.Params = new JsonObject { ["id"] = "missing" };
        await _api.DispatchAsync(context, state, "get_folder_size_partial");
        Assert.Equal(HfsUris.HttpNotFound, context.Response.StatusCode);
    }

    [Fact]
    public async Task GetList_Query_Streams_Valid_Json()
    {
        var context = NewContext(new JsonObject { ["get"] = "list" });
        var state = HfsRequestState.Get(context);
        Assert.True(await _downloads.ServeSharedFilesAsync(context, state));

        var text = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        var obj = JsonNode.Parse(text)!.AsObject();
        Assert.Contains("a.txt", Names(obj));
        Assert.True(obj["can_archive"]!.GetValue<bool>());
    }

    [Fact]
    public async Task GetZip_Query_Streams_Archive_With_Relative_Paths()
    {
        var context = NewContext(new JsonObject { ["get"] = "zip" });
        var state = HfsRequestState.Get(context);
        Assert.True(await _downloads.ServeSharedFilesAsync(context, state));

        Assert.Equal(HfsUris.HttpOk, context.Response.StatusCode);
        Assert.Equal("application/zip", context.Response.ContentType);
        Assert.StartsWith("attachment;", context.Response.Headers.ContentDisposition.ToString(), StringComparison.Ordinal);
        Assert.True(long.TryParse(context.Response.Headers["X-HFS-Zip-Estimated-Size"].ToString(), out var estimate) && estimate > 0);

        var bytes = ((MemoryStream)context.Response.Body).ToArray();
        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var entries = archive.Entries.ToDictionary(x => x.FullName, x => x, StringComparer.Ordinal);
        Assert.True(entries.ContainsKey("dir/"));
        Assert.Equal("aaa", ReadEntry(entries["a.txt"]));
        Assert.Equal("zzzz", ReadEntry(entries["dir/z.bin"]));
    }

    [Fact]
    public void EstimateZipSize_Scales_With_Entries()
    {
        var specs = new[]
        {
            new ZipEntrySpec("a.txt", false, 100, DateTimeOffset.UnixEpoch, "a"),
            new ZipEntrySpec("dir/", true, 0, DateTimeOffset.UnixEpoch, ""),
            new ZipEntrySpec("big.bin", false, 10_000, DateTimeOffset.UnixEpoch, "b"),
        };
        var small = FileBrowserService.EstimateZipSize(specs[..1], 1);
        var all = FileBrowserService.EstimateZipSize(specs, 1);
        Assert.True(small > 0);
        Assert.True(all > small);
    }

    private static string ReadEntry(ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
