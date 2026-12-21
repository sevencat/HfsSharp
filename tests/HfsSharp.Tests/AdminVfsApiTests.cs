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

public sealed class AdminVfsApiTests : IDisposable
{
    private readonly string _dir;
    private readonly HfsStore _store;
    private readonly HfsConfigService _config;
    private readonly AccountService _accounts;
    private readonly ApiDispatcher _api;
    private readonly AdminVfsApi _admin;
    private bool _allowAdmin = true;

    public AdminVfsApiTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-admin-vfs-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _store = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        _config = new HfsConfigService(_store);
        _accounts = new AccountService(_config, new EventBus());
        _api = new ApiDispatcher
        {
            AdminAccess = (_, _) => _allowAdmin,
            AdminPossible = () => true,
        };
        _admin = new AdminVfsApi(_config, _accounts);
        _admin.Register(_api);
        SetVfs("""
        {
          "children": [
            { "name": "src", "children": [{ "name": "file.txt" }] },
            { "name": "dst" },
            { "name": "link", "url": "https://example.com" }
          ]
        }
        """);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();
    private static JsonObject Obj(string raw) => JsonNode.Parse(raw)!.AsObject();

    private void SetVfs(string raw) => _config.SetValue("vfs", Json(raw));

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

    private static JsonArray Children(JsonNode? root) => root!["root"]!["children"]!.AsArray();

    [Fact]
    public async Task GetVfs_Returns_Configured_Tree_With_Metadata()
    {
        var disk = Path.Combine(_dir, "site");
        Directory.CreateDirectory(disk);
        File.WriteAllText(Path.Combine(disk, "index.html"), "<h1>hi</h1>");
        SetVfs($$"""
        {
          "children": [
            { "name": "site", "source": {{JsonSerializer.Serialize(disk)}} }
          ]
        }
        """);

        var (status, json, _) = await CallAsync("get_vfs", new JsonObject(), "GET");

        Assert.Equal(HfsUris.HttpOk, status);
        var site = Assert.Single(Children(json).OfType<JsonObject>());
        Assert.Equal("site", site["name"]!.GetValue<string>());
        Assert.Equal("folder", site["type"]!.GetValue<string>());
        Assert.True(site["website"]!.GetValue<bool>());
        Assert.Equal(-1, site["size"]!.GetValue<long>());
    }

    [Fact]
    public async Task SetVfs_Updates_Props_And_Persists_With_Conflict_Checks()
    {
        var (status, response, _) = await CallAsync("set_vfs", new JsonObject
        {
            ["uri"] = "/src",
            ["props"] = Obj("{\"comment\":\"changed\",\"order\":3,\"can_upload\":false}"),
        });
        Assert.Equal(HfsUris.HttpOk, status);
        Assert.Equal("changed", response!["comment"]!.GetValue<string>());

        var stored = JsonNode.Parse(_config.Current.Vfs.GetRawText())!["children"]!.AsArray()
            .OfType<JsonObject>().Single(x => x["name"]!.GetValue<string>() == "src");
        Assert.Equal("changed", stored["comment"]!.GetValue<string>());
        Assert.Equal(3, stored["order"]!.GetValue<long>());
        Assert.False(stored["can_upload"]!.GetValue<bool>());

        var (badName, _, _) = await CallAsync("set_vfs", new JsonObject
        {
            ["uri"] = "/src",
            ["props"] = Obj("{\"name\":\"bad/name\"}"),
        });
        Assert.Equal(HfsUris.HttpBadRequest, badName);

        var (conflict, _, _) = await CallAsync("set_vfs", new JsonObject
        {
            ["uri"] = "/src",
            ["props"] = Obj("{\"name\":\"dst\"}"),
        });
        Assert.Equal(HfsUris.HttpConflict, conflict);

        var (missing, _, _) = await CallAsync("set_vfs", new JsonObject
        {
            ["uri"] = "/missing",
            ["props"] = new JsonObject(),
        });
        Assert.Equal(HfsUris.HttpNotFound, missing);
    }

    [Fact]
    public async Task MoveAddAndDelVfs_Manage_Tree_And_Report_Errors()
    {
        var (moved, _, _) = await CallAsync("move_vfs", new JsonObject
        {
            ["from"] = "/src/file.txt",
            ["parent"] = "/dst",
        });
        Assert.Equal(HfsUris.HttpOk, moved);

        var (_, tree, _) = await CallAsync("get_vfs", new JsonObject(), "GET");
        var src = Children(tree).OfType<JsonObject>().Single(x => x["name"]!.GetValue<string>() == "src");
        var dst = Children(tree).OfType<JsonObject>().Single(x => x["name"]!.GetValue<string>() == "dst");
        Assert.False(src.ContainsKey("children"));
        Assert.Contains(dst["children"]!.AsArray(), x => x?["name"]!.GetValue<string>() == "file.txt");

        var sourceDir = Path.Combine(_dir, "added") + Path.DirectorySeparatorChar;
        var (added, addedJson, _) = await CallAsync("add_vfs", new JsonObject
        {
            ["parent"] = "/dst",
            ["source"] = sourceDir,
            ["name"] = "new",
            ["skip_source_check"] = true,
        });
        Assert.Equal(HfsUris.HttpOk, added);
        Assert.Equal("new", addedJson!["name"]!.GetValue<string>());
        Assert.EndsWith("/new/", addedJson["link"]!.GetValue<string>());

        var (deleted, deletedJson, _) = await CallAsync("del_vfs", new JsonObject
        {
            ["uris"] = new JsonArray((JsonNode?)"/dst/file.txt", (JsonNode?)"/missing"),
        });
        Assert.Equal(HfsUris.HttpOk, deleted);
        var errors = deletedJson!["errors"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray();
        Assert.Equal([0, HfsUris.HttpNotFound], errors);

        var (rootMove, _, _) = await CallAsync("move_vfs", new JsonObject
        {
            ["from"] = "/",
            ["parent"] = "/dst",
        });
        Assert.Equal(HfsUris.HttpBadRequest, rootMove);
    }

    [Fact]
    public async Task Disk_Path_Helpers_Return_Expected_Values()
    {
        var target = Path.Combine(_dir, "created", "nested");
        var (mkdir, _, _) = await CallAsync("mkdir", new JsonObject { ["path"] = target });
        Assert.Equal(HfsUris.HttpOk, mkdir);
        Assert.True(Directory.Exists(target));

        var (_, resolved, _) = await CallAsync("resolve_path", new JsonObject
        {
            ["path"] = Path.Combine(target, "missing.txt"),
            ["closestFolder"] = true,
        });
        Assert.Equal(target, resolved!["path"]!.GetValue<string>());
        Assert.True(resolved["isFolder"]!.GetValue<bool>());

        var (cwdStatus, cwd, _) = await CallAsync("get_cwd", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpOk, cwdStatus);
        Assert.False(string.IsNullOrEmpty(cwd!["path"]!.GetValue<string>()));

        var (spacesStatus, spaces, _) = await CallAsync("get_disk_spaces", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpOk, spacesStatus);
        Assert.NotNull(spaces);
    }

    [Fact]
    public async Task GetLs_Snapshot_Lists_Disk_Entries_And_Props()
    {
        var path = Path.Combine(_dir, "ls");
        Directory.CreateDirectory(Path.Combine(path, "sub"));
        File.WriteAllText(Path.Combine(path, "a.txt"), "a");
        File.WriteAllText(Path.Combine(path, "b.log"), "b");

        var (status, json, _) = await CallAsync("get_ls", new JsonObject
        {
            ["path"] = path,
            ["fileMask"] = "*.txt",
        }, "GET");

        Assert.Equal(HfsUris.HttpOk, status);
        var list = json!["list"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Contains(list, x => x["n"]!.GetValue<string>() == "a.txt");
        Assert.Contains(list, x => x["n"]!.GetValue<string>() == "sub" && x["k"]!.GetValue<string>() == "d");
        Assert.DoesNotContain(list, x => x["n"]!.GetValue<string>() == "b.log");
        Assert.True(json!["free"] is not null && json["total"] is not null);
    }

    [Fact]
    public async Task Admin_Gate_And_Invalid_Params_Return_Errors()
    {
        var (badAdd, _, _) = await CallAsync("add_vfs", new JsonObject());
        Assert.Equal(HfsUris.HttpBadRequest, badAdd);

        var (badDel, _, _) = await CallAsync("del_vfs", new JsonObject { ["uris"] = "not-an-array" });
        Assert.Equal(HfsUris.HttpBadRequest, badDel);

        _allowAdmin = false;
        var (unauthorized, _, _) = await CallAsync("get_vfs", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpUnauthorized, unauthorized);
    }
}
