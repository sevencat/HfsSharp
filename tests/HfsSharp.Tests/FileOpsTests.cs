using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Plugins;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HfsSharp.Tests;

public sealed class FileOpsTests : IDisposable
{
    private readonly string _dir;
    private readonly string _root;
    private readonly HfsStore _store;
    private readonly HfsConfigService _config;
    private readonly AccountService _accounts;
    private readonly ApiDispatcher _dispatcher;
    private readonly EventBus _events = new();
    private readonly FileOpsService _ops;

    public FileOpsTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-fileops-tests-" + Guid.NewGuid().ToString("N"));
        _root = Path.Combine(_dir, "www");
        Directory.CreateDirectory(_root);
        _store = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        _config = new HfsConfigService(_store);
        _accounts = new AccountService(_config, new EventBus());
        _dispatcher = new ApiDispatcher();
        _ops = new FileOpsService(_config, _accounts, _store, _events);
        _ops.Register(_dispatcher);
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

    private async Task<(DefaultHttpContext Context, JsonNode? Json)> CallAsync(
        string api, JsonObject parameters, Account? account = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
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
            Account = account,
        };
        context.Items[HfsRequestState.ItemKey] = state;
        await _dispatcher.DispatchAsync(context, state, api);
        JsonNode? body = null;
        var bytes = ((MemoryStream)context.Response.Body).ToArray();
        if (bytes.Length > 0 && context.Response.ContentType?.StartsWith("application/json", StringComparison.Ordinal) == true)
            body = JsonNode.Parse(Encoding.UTF8.GetString(bytes));
        return (context, body);
    }

    private void SeedOwner(string vfsPath)
    {
        _store.Set(HfsKeys.UploadOwner(vfsPath), new UploadOwner(null, "session-1", "203.0.113.9",
            DateTimeOffset.UtcNow, null, null), HfsJsonContext.Default.UploadOwner);
    }

    private void SeedMeta(string vfsPath, bool approved = false) =>
        _store.Set(HfsKeys.FileAttr(vfsPath + ":uploader"),
            new UploadMeta("uploader", "203.0.113.9", approved, true),
            HfsJsonContext.Default.UploadMeta);

    private UploadMeta? ReadMeta(string vfsPath) =>
        _store.Get(HfsKeys.FileAttr(vfsPath + ":uploader"), HfsJsonContext.Default.UploadMeta);

    private Account SeedAdmin()
    {
        SetConfig("localhost_admin", "false");
        SetConfig("admin_net", "\"203.0.113.0/24\"");
        return _accounts.AddAccount("admin",
            new AccountChanges().SetPassword("pw").SetAdmin(true))!;
    }

    private static JsonArray Strings(params string[] values)
    {
        var array = new JsonArray();
        foreach (var value in values)
            array.Add((JsonNode?)JsonValue.Create(value));
        return array;
    }

    [Fact]
    public async Task CreateFolder_Creates_Directory_And_Upload_Owner()
    {
        var (context, _) = await CallAsync("create_folder", new JsonObject
        {
            ["uri"] = "/",
            ["name"] = "new folder",
        });

        Assert.Equal(HfsUris.HttpOk, context.Response.StatusCode);
        Assert.True(Directory.Exists(Path.Combine(_root, "new folder")));
        var owner = _ops.GetUploadOwner("/new%20folder");
        Assert.NotNull(owner);
        Assert.Equal("203.0.113.9", owner.Ip);
    }

    [Fact]
    public async Task CreateFolder_Rejects_Invalid_Name_And_Unauthorized()
    {
        var (bad, _) = await CallAsync("create_folder", new JsonObject
        {
            ["uri"] = "/",
            ["name"] = "../escape",
        });
        Assert.Equal(HfsUris.HttpBadRequest, bad.Response.StatusCode);

        SetVfs("{\"source\":" + JsonSerializer.Serialize(_root) + ",\"can_upload\":false}");
        var (denied, _) = await CallAsync("create_folder", new JsonObject
        {
            ["uri"] = "/",
            ["name"] = "nope",
        });
        Assert.Equal(HfsUris.HttpForbidden, denied.Response.StatusCode);
        Assert.False(Directory.Exists(Path.Combine(_root, "nope")));
    }

    [Fact]
    public async Task Rename_Moves_File_And_Carries_Comment_And_Owner()
    {
        File.WriteAllText(Path.Combine(_root, "a.txt"), "content");
        SeedOwner("/a.txt");
        await CallAsync("comment", new JsonObject { ["uri"] = "/a.txt", ["comment"] = "hello" });

        var (context, _) = await CallAsync("rename", new JsonObject
        {
            ["uri"] = "/a.txt",
            ["dest"] = "b.txt",
        });

        Assert.Equal(HfsUris.HttpOk, context.Response.StatusCode);
        Assert.False(File.Exists(Path.Combine(_root, "a.txt")));
        Assert.Equal("content", File.ReadAllText(Path.Combine(_root, "b.txt")));
        Assert.Equal("hello", _ops.GetComment(Path.Combine(_root, "b.txt"), _config.Current));
        Assert.Null(_ops.GetComment(Path.Combine(_root, "a.txt"), _config.Current));
        Assert.NotNull(_ops.GetUploadOwner("/b.txt"));
        Assert.Null(_ops.GetUploadOwner("/a.txt"));
        var ion = File.ReadAllText(Path.Combine(_root, "descript.ion"));
        Assert.Contains("b.txt hello", ion);
        Assert.DoesNotContain("a.txt hello", ion);
    }

    [Fact]
    public async Task MoveFiles_Preserves_Comment_And_Attributes()
    {
        File.WriteAllText(Path.Combine(_root, "move.txt"), "payload");
        SeedOwner("/move.txt");
        await CallAsync("comment", new JsonObject { ["uri"] = "/move.txt", ["comment"] = "moved" });
        await CallAsync("create_folder", new JsonObject { ["uri"] = "/", ["name"] = "dest" });

        var (context, result) = await CallAsync("move_files", new JsonObject
        {
            ["uri_from"] = Strings("/move.txt"),
            ["uri_to"] = "/dest/",
        });

        Assert.Equal(HfsUris.HttpOk, context.Response.StatusCode);
        Assert.Equal(new[] { 200 }, result!["errors"]!.AsArray().Select(n => n!.GetValue<int>()));
        Assert.True(File.Exists(Path.Combine(_root, "dest", "move.txt")));
        Assert.Equal("moved", _ops.GetComment(Path.Combine(_root, "dest", "move.txt"), _config.Current));
        Assert.Null(_ops.GetComment(Path.Combine(_root, "move.txt"), _config.Current));
        Assert.NotNull(_ops.GetUploadOwner("/dest/move.txt"));
    }

    [Fact]
    public async Task CopyFiles_Leaves_Source_And_Copies_Metadata()
    {
        File.WriteAllText(Path.Combine(_root, "copy.txt"), "payload");
        await CallAsync("comment", new JsonObject { ["uri"] = "/copy.txt", ["comment"] = "copied" });
        await CallAsync("create_folder", new JsonObject { ["uri"] = "/", ["name"] = "dest" });

        var (context, result) = await CallAsync("copy_files", new JsonObject
        {
            ["uri_from"] = Strings("/copy.txt"),
            ["uri_to"] = "/dest/",
        });

        Assert.Equal(HfsUris.HttpOk, context.Response.StatusCode);
        Assert.Equal(new[] { 200 }, result!["errors"]!.AsArray().Select(n => n!.GetValue<int>()));
        Assert.True(File.Exists(Path.Combine(_root, "copy.txt")));
        Assert.Equal("copied", _ops.GetComment(Path.Combine(_root, "dest", "copy.txt"), _config.Current));
        Assert.Equal("copied", _ops.GetComment(Path.Combine(_root, "copy.txt"), _config.Current));
    }

    [Fact]
    public async Task Delete_Removes_File_And_Metadata()
    {
        File.WriteAllText(Path.Combine(_root, "gone.txt"), "x");
        await CallAsync("comment", new JsonObject { ["uri"] = "/gone.txt", ["comment"] = "bye" });

        var (context, _) = await CallAsync("delete", new JsonObject { ["uri"] = "/gone.txt" });

        Assert.Equal(HfsUris.HttpOk, context.Response.StatusCode);
        Assert.False(File.Exists(Path.Combine(_root, "gone.txt")));
        Assert.Null(_ops.GetComment(Path.Combine(_root, "gone.txt"), _config.Current));
        Assert.Null(_ops.GetUploadOwner("/gone.txt"));
    }

    [Fact]
    public async Task Comment_Uses_Configured_Encoding_And_Multiline_Marker()
    {
        SetConfig("descript_ion_encoding", "\"latin1\"");
        File.WriteAllText(Path.Combine(_root, "enc.txt"), "x");
        var multiline = "première\nseconde ligne";
        await CallAsync("comment", new JsonObject { ["uri"] = "/enc.txt", ["comment"] = multiline });

        var raw = File.ReadAllBytes(Path.Combine(_root, "descript.ion"));
        Assert.Contains((byte)4, raw);
        Assert.Contains((byte)0xC2, raw);
        Assert.Contains("première", Encoding.Latin1.GetString(raw));
        Assert.Equal(multiline, _ops.GetComment(Path.Combine(_root, "enc.txt"), _config.Current));
    }

    [Fact]
    public async Task GetFileDetails_And_Attributes_Roundtrip()
    {
        SetConfig("show_uploader", "true");
        File.WriteAllText(Path.Combine(_root, "detail.txt"), "x");
        await CallAsync("comment", new JsonObject { ["uri"] = "/detail.txt", ["comment"] = "note" });
        var (attrContext, attr) = await CallAsync("get_file_attr", new JsonObject { ["uri"] = "/detail.txt" });
        Assert.Equal(HfsUris.HttpOk, attrContext.Response.StatusCode);
        Assert.Equal("note", attr!["comment"]!.GetValue<string>());

        var (setContext, _) = await CallAsync("set_file_attr", new JsonObject
        {
            ["uri"] = "/detail.txt",
            ["attributes"] = Strings("Hidden", "ReadOnly"),
        });
        Assert.Equal(HfsUris.HttpOk, setContext.Response.StatusCode);
        var flags = File.GetAttributes(Path.Combine(_root, "detail.txt"));
        Assert.True(flags.HasFlag(FileAttributes.Hidden));
        Assert.True(flags.HasFlag(FileAttributes.ReadOnly));

        var (_, details) = await CallAsync("get_file_details", new JsonObject { ["uris"] = Strings("/detail.txt") });
        Assert.NotNull(details!["details"]![0]);
    }

    [Fact]
    public async Task GetFileDetails_Emits_UploadOwner_To_Plugins()
    {
        var admin = SeedAdmin();
        SetConfig("show_uploader", "true");
        File.WriteAllText(Path.Combine(_root, "owner.txt"), "x");
        SeedOwner("/owner.txt");
        PluginFileDetailsEventArgs? seen = null;
        _events.On<PluginFileDetailsEventArgs>(PluginEventNames.FileDetails, args => seen = args);

        var (_, details) = await CallAsync(
            "get_file_details", new JsonObject { ["uris"] = Strings("/owner.txt") }, admin);

        Assert.NotNull(seen);
        Assert.NotNull(seen!.Owner);
        Assert.Equal("203.0.113.9", seen.Owner!.Ip);
        Assert.NotNull(details!["details"]![0]);
        Assert.Equal("203.0.113.9", details["details"]![0]!["upload"]!["ip"]!.GetValue<string>());
    }

    [Fact]
    public async Task SetUploadApproved_Updates_Active_Content_Metadata_For_Admin()
    {
        var admin = SeedAdmin();
        SetConfig("show_uploader", "true");
        File.WriteAllText(Path.Combine(_root, "page.html"), "<b>x</b>");
        SeedMeta("/page.html", approved: false);

        var (context, _) = await CallAsync("set_upload_approved", new JsonObject
        {
            ["uri"] = "/page.html",
            ["approved"] = true,
        }, admin);

        Assert.Equal(HfsUris.HttpOk, context.Response.StatusCode);
        Assert.True(ReadMeta("/page.html")!.Approved);

        var (_, details) = await CallAsync("get_file_details",
            new JsonObject { ["uris"] = Strings("/page.html") }, admin);
        var detail = details!["details"]![0]!.AsObject();
        Assert.True(detail["activeContent"]!.GetValue<bool>());
        Assert.Equal("203.0.113.9", detail["upload"]!["ip"]!.GetValue<string>());
    }

    [Fact]
    public async Task SetUploadApproved_Validates_Admin_Type_And_Active_Content()
    {
        File.WriteAllText(Path.Combine(_root, "plain.txt"), "x");
        SeedMeta("/plain.txt");

        var (denied, _) = await CallAsync("set_upload_approved", new JsonObject
        {
            ["uri"] = "/plain.txt",
            ["approved"] = true,
        });
        Assert.Equal(HfsUris.HttpUnauthorized, denied.Response.StatusCode);

        var admin = SeedAdmin();
        var (wrongType, _) = await CallAsync("set_upload_approved", new JsonObject
        {
            ["uri"] = "/plain.txt",
            ["approved"] = "yes",
        }, admin);
        Assert.Equal(HfsUris.HttpBadRequest, wrongType.Response.StatusCode);

        var (inactive, _) = await CallAsync("set_upload_approved", new JsonObject
        {
            ["uri"] = "/plain.txt",
            ["approved"] = true,
        }, admin);
        Assert.Equal(HfsUris.HttpBadRequest, inactive.Response.StatusCode);

        var (missing, _) = await CallAsync("set_upload_approved", new JsonObject
        {
            ["uri"] = "/missing.html",
            ["approved"] = true,
        }, admin);
        Assert.Equal(HfsUris.HttpNotFound, missing.Response.StatusCode);

        File.WriteAllText(Path.Combine(_root, "untracked.html"), "x");
        var (noMeta, _) = await CallAsync("set_upload_approved", new JsonObject
        {
            ["uri"] = "/untracked.html",
            ["approved"] = true,
        }, admin);
        Assert.Equal(HfsUris.HttpFailedDependency, noMeta.Response.StatusCode);
        Assert.False(ReadMeta("/plain.txt")!.Approved);
    }

    [Fact]
    public async Task GetFileDetails_Hides_Uploader_Unless_Configured()
    {
        File.WriteAllText(Path.Combine(_root, "private.txt"), "x");
        SeedMeta("/private.txt", approved: true);

        var (context, hidden) = await CallAsync("get_file_details",
            new JsonObject { ["uris"] = Strings("/private.txt") });
        Assert.Equal(HfsUris.HttpOk, context.Response.StatusCode);
        Assert.Empty(hidden!["details"]!.AsArray());

        SetConfig("show_uploader", "true");
        var (_, visible) = await CallAsync("get_file_details",
            new JsonObject { ["uris"] = Strings("/private.txt") });
        var detail = visible!["details"]![0]!.AsObject();
        Assert.Equal("uploader", detail["upload"]!["username"]!.GetValue<string>());
        Assert.True(detail["upload"]!["approved"]!.GetValue<bool>());
        Assert.False(detail["activeContent"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Delete_Is_Denied_Without_Can_Delete()
    {
        File.WriteAllText(Path.Combine(_root, "keep.txt"), "x");
        SetVfs("{\"source\":" + JsonSerializer.Serialize(_root)
            + ",\"can_upload\":true,\"can_delete\":false}");

        var (context, _) = await CallAsync("delete", new JsonObject { ["uri"] = "/keep.txt" });

        Assert.Equal(HfsUris.HttpForbidden, context.Response.StatusCode);
        Assert.True(File.Exists(Path.Combine(_root, "keep.txt")));
    }

    private async Task<DefaultHttpContext> HttpDeleteAsync(string path, string method = "DELETE")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.Host = new HostString("example.com");
        context.Response.Body = new MemoryStream();
        var state = new HfsRequestState
        {
            Context = context,
            ClientIp = "203.0.113.9",
            Host = "example.com",
            Path = path,
            OriginalPath = path,
            Query = new JsonObject(),
        };
        context.Items[HfsRequestState.ItemKey] = state;
        Assert.Equal(method == "DELETE", await _ops.HandleHttpDeleteAsync(context, state));
        return context;
    }

    [Fact]
    public async Task Http_Delete_Removes_File_Owner_Metadata_And_Comment()
    {
        var source = Path.Combine(_root, "http-delete.txt");
        File.WriteAllText(source, "data");
        SeedOwner("/http-delete.txt");
        SeedMeta("/http-delete.txt");
        DescriptIon.Set(source, "bye", DescriptIon.ResolveEncoding(_config.Current.DescriptIonEncoding));

        var context = await HttpDeleteAsync("/http-delete.txt");

        Assert.Equal(HfsUris.HttpOk, context.Response.StatusCode);
        Assert.False(File.Exists(source));
        Assert.Null(_ops.GetUploadOwner("/http-delete.txt"));
        Assert.Null(ReadMeta("/http-delete.txt"));
        Assert.Null(_ops.GetComment(source, _config.Current));
    }

    [Fact]
    public async Task Http_Delete_Honors_Permission_And_Deleting_Event()
    {
        var source = Path.Combine(_root, "guarded.txt");
        File.WriteAllText(source, "data");
        SetVfs("{\"source\":" + JsonSerializer.Serialize(_root)
            + ",\"can_upload\":true,\"can_delete\":false}");
        var denied = await HttpDeleteAsync("/guarded.txt");
        Assert.Equal(HfsUris.HttpForbidden, denied.Response.StatusCode);
        Assert.True(File.Exists(source));

        SetVfs("{\"source\":" + JsonSerializer.Serialize(_root)
            + ",\"can_upload\":true,\"can_delete\":true}");
        var cancel = _events.On("deleting", (_, ctx) =>
        {
            ctx.PreventDefault();
            return null;
        });
        var prevented = await HttpDeleteAsync("/guarded.txt");
        Assert.Equal(HfsUris.HttpFailedDependency, prevented.Response.StatusCode);
        Assert.True(File.Exists(source));
        cancel();

        var deleted = await HttpDeleteAsync("/guarded.txt");
        Assert.Equal(HfsUris.HttpOk, deleted.Response.StatusCode);
        Assert.False(File.Exists(source));
    }

    [Fact]
    public async Task Http_Delete_Ignores_Other_Methods_And_Missing_Files()
    {
        var get = await HttpDeleteAsync("/missing.txt", "GET");
        Assert.Equal(HfsUris.HttpOk, get.Response.StatusCode);

        var missing = await HttpDeleteAsync("/missing.txt");
        Assert.Equal(HfsUris.HttpNotFound, missing.Response.StatusCode);
    }
}
