using System.Globalization;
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

public sealed class WebDavServiceTests : IDisposable
{
    private readonly string _dir;
    private readonly HfsStore _store;
    private readonly HfsConfigService _config;
    private readonly AccountService _accounts;
    private readonly FileDownloadService _downloads;
    private readonly FileBrowserService _browser;
    private readonly EventBus _events = new();
    private readonly UploadService _uploads;
    private readonly FileOpsService _fileOps;
    private readonly WebDavService _webDav;

    public WebDavServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-webdav-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "one");
        Directory.CreateDirectory(Path.Combine(_dir, "sub"));
        _store = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        _config = new HfsConfigService(_store);
        _accounts = new AccountService(_config, _events);
        _downloads = new FileDownloadService(_config, _accounts);
        _browser = new FileBrowserService(_config, _accounts, _downloads.Coordinator);
        _uploads = new UploadService(_config, _accounts, _store, _events);
        _fileOps = new FileOpsService(_config, _accounts, _store, _events);
        _webDav = new WebDavService(_config, _accounts, _browser, _uploads, _fileOps);
        SetVfs(true);
        // Existing behavioural tests exercise anonymous WebDAV access.
        _config.SetValue("force_webdav_login", Json("false"));
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private void SetVfs(bool allow)
    {
        var value = "{\"source\":" + JsonSerializer.Serialize(_dir)
            + ",\"can_read\":" + (allow ? "true" : "false")
            + ",\"can_list\":" + (allow ? "true" : "false")
            + ",\"can_upload\":" + (allow ? "true" : "false")
            + ",\"can_delete\":" + (allow ? "true" : "false") + "}";
        _config.SetValue("vfs", Json(value));
    }

    private async Task<(bool Handled, int Status, string Text, IHeaderDictionary Headers)> CallAsync(
        string method,
        string path,
        string? body = null,
        IEnumerable<KeyValuePair<string, string>>? headers = null,
        string? username = null,
        WebDavService? service = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.Host = new HostString("localhost");
        context.Response.Body = new MemoryStream();
        if (body is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentLength = bytes.Length;
        }
        if (headers is not null)
        {
            foreach (var (name, value) in headers)
                context.Request.Headers[name] = value;
        }
        var state = new HfsRequestState
        {
            Context = context,
            ClientIp = "127.0.0.1",
            Host = "localhost",
            Path = path,
            OriginalPath = path,
            Query = new JsonObject(),
            Params = new JsonObject(),
            GetOrHead = method is "GET" or "HEAD",
        };
        if (username is not null)
            state.Username = username;
        context.Items[HfsRequestState.ItemKey] = state;
        var handled = await (service ?? _webDav).HandleAsync(context, state);
        var text = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        return (handled, context.Response.StatusCode, text, context.Response.Headers);
    }

    [Fact]
    public async Task Options_Returns_Dav_Headers()
    {
        var result = await CallAsync("OPTIONS", "/");
        Assert.True(result.Handled);
        Assert.Equal(HfsUris.HttpOk, result.Status);
        Assert.Equal("1,2", result.Headers["DAV"].ToString());
        Assert.Equal("DAV", result.Headers["MS-Author-Via"].ToString());
        Assert.Contains("PROPFIND", result.Headers.Allow.ToString());
    }

    [Fact]
    public async Task Propfind_Depth_Zero_Returns_Collection_Only()
    {
        var result = await CallAsync("PROPFIND", "/", headers: [new("Depth", "0")]);
        Assert.True(result.Handled);
        Assert.Equal(HfsUris.HttpMultiStatus, result.Status);
        Assert.Contains("multistatus", result.Text);
        Assert.Contains("collection", result.Text);
        Assert.DoesNotContain("a.txt", result.Text);
    }

    [Fact]
    public async Task Propfind_Depth_One_Lists_Direct_Children()
    {
        var result = await CallAsync("PROPFIND", "/", headers: [new("Depth", "1")]);
        Assert.True(result.Handled);
        Assert.Equal(HfsUris.HttpMultiStatus, result.Status);
        Assert.Contains("a.txt", result.Text);
        Assert.Contains("sub/", result.Text);
        Assert.Contains("getcontentlength", result.Text);
    }

    [Fact]
    public async Task Propfind_Rejects_Invalid_Depth_And_Respects_Permissions()
    {
        var invalid = await CallAsync("PROPFIND", "/", headers: [new("Depth", "two")]);
        Assert.True(invalid.Handled);
        Assert.Equal(HfsUris.HttpBadRequest, invalid.Status);

        SetVfs(false);
        var denied = await CallAsync("PROPFIND", "/", headers: [new("Depth", "1")]);
        Assert.True(denied.Handled);
        Assert.Equal(HfsUris.HttpForbidden, denied.Status);
    }

    [Fact]
    public async Task Put_Creates_And_Overwrites_File()
    {
        var created = await CallAsync("PUT", "/put.txt", "first");
        Assert.True(created.Handled);
        Assert.Equal(HfsUris.HttpCreated, created.Status);
        Assert.Equal("first", await File.ReadAllTextAsync(Path.Combine(_dir, "put.txt")));

        var overwritten = await CallAsync("PUT", "/put.txt", "second");
        Assert.True(overwritten.Handled);
        Assert.Equal(HfsUris.HttpNoContent, overwritten.Status);
        Assert.Equal("second", await File.ReadAllTextAsync(Path.Combine(_dir, "put.txt")));
    }

    [Fact]
    public async Task Mkcol_And_Delete_Return_WebDav_Statuses()
    {
        var created = await CallAsync("MKCOL", "/newdir");
        Assert.True(created.Handled);
        Assert.Equal(HfsUris.HttpCreated, created.Status);
        Assert.True(Directory.Exists(Path.Combine(_dir, "newdir")));

        var duplicate = await CallAsync("MKCOL", "/newdir");
        Assert.Equal(HfsUris.HttpMethodNotAllowed, duplicate.Status);

        var deleted = await CallAsync("DELETE", "/newdir");
        Assert.True(deleted.Handled);
        Assert.Equal(HfsUris.HttpNoContent, deleted.Status);
        Assert.False(Directory.Exists(Path.Combine(_dir, "newdir")));
    }

    [Fact]
    public async Task Normal_Get_Is_Not_Handled_But_WebDav_Agent_Is_Detected()
    {
        var normal = await CallAsync("GET", "/a.txt");
        Assert.False(normal.Handled);
        Assert.True(string.IsNullOrEmpty(normal.Headers["DAV"].ToString()));

        _config.SetValue("webdav_initial_auth", Json("false"));
        var webDav = await CallAsync("GET", "/a.txt", headers: [new("User-Agent", "WebDAVFS/3.0")]);
        Assert.False(webDav.Handled);
        Assert.Equal("1,2", webDav.Headers["DAV"].ToString());
    }

    [Fact]
    public async Task Copy_Creates_File_And_Keeps_Source()
    {
        var result = await CallAsync("COPY", "/a.txt", headers: [new("Destination", "/copy.txt")]);
        Assert.True(result.Handled);
        Assert.Equal(HfsUris.HttpCreated, result.Status);
        Assert.Equal("one", await File.ReadAllTextAsync(Path.Combine(_dir, "a.txt")));
        Assert.Equal("one", await File.ReadAllTextAsync(Path.Combine(_dir, "copy.txt")));
    }

    [Fact]
    public async Task Copy_Respects_Overwrite_And_If_None_Match()
    {
        File.WriteAllText(Path.Combine(_dir, "dest.txt"), "old");

        var noOverwrite = await CallAsync("COPY", "/a.txt", headers:
        [
            new("Destination", "/dest.txt"),
            new("Overwrite", "F"),
        ]);
        Assert.Equal(HfsUris.HttpPreconditionFailed, noOverwrite.Status);

        var ifNoneMatch = await CallAsync("COPY", "/a.txt", headers:
        [
            new("Destination", "/dest.txt"),
            new("If-None-Match", "*"),
        ]);
        Assert.Equal(HfsUris.HttpPreconditionFailed, ifNoneMatch.Status);

        var overwritten = await CallAsync("COPY", "/a.txt", headers:
        [
            new("Destination", "/dest.txt"),
            new("Overwrite", "T"),
        ]);
        Assert.Equal(HfsUris.HttpNoContent, overwritten.Status);
        Assert.Equal("one", await File.ReadAllTextAsync(Path.Combine(_dir, "dest.txt")));
    }

    [Fact]
    public async Task Move_Handles_Files_And_Folders()
    {
        File.WriteAllText(Path.Combine(_dir, "move.txt"), "moved");
        var file = await CallAsync("MOVE", "/move.txt", headers: [new("Destination", "/moved.txt")]);
        Assert.Equal(HfsUris.HttpCreated, file.Status);
        Assert.False(File.Exists(Path.Combine(_dir, "move.txt")));
        Assert.True(File.Exists(Path.Combine(_dir, "moved.txt")));

        File.WriteAllText(Path.Combine(_dir, "sub", "nested.txt"), "nested");
        var folder = await CallAsync("MOVE", "/sub", headers: [new("Destination", "/sub2")]);
        Assert.Equal(HfsUris.HttpCreated, folder.Status);
        Assert.False(Directory.Exists(Path.Combine(_dir, "sub")));
        Assert.Equal("nested", await File.ReadAllTextAsync(Path.Combine(_dir, "sub2", "nested.txt")));
    }

    [Fact]
    public async Task Move_Rejects_Descendant_Destination_And_Respects_Permissions()
    {
        var descendant = await CallAsync("MOVE", "/sub", headers: [new("Destination", "/sub/inner")]);
        Assert.Equal(HfsUris.HttpConflict, descendant.Status);

        SetVfs(false);
        var denied = await CallAsync("COPY", "/a.txt", headers: [new("Destination", "/denied.txt")]);
        Assert.Equal(HfsUris.HttpForbidden, denied.Status);
    }

    [Fact]
    public async Task Destination_Accepts_Absolute_Uri()
    {
        var url = "http://localhost:8080/absolute.txt";
        var result = await CallAsync("COPY", "/a.txt", headers: [new("Destination", url)]);
        Assert.Equal(HfsUris.HttpCreated, result.Status);
        Assert.Equal("one", await File.ReadAllTextAsync(Path.Combine(_dir, "absolute.txt")));
    }

    private const string LockBody =
        "<lockinfo xmlns=\"DAV:\"><lockscope><exclusive/></lockscope><locktype><write/></locktype></lockinfo>";

    private const string UnknownPropBody =
        "<propertyupdate xmlns=\"DAV:\"><set><prop><customprop>value</customprop></prop></set></propertyupdate>";

    [Fact]
    public async Task Lock_Returns_Token_And_Guards_Write_Until_Unlock()
    {
        var locked = await CallAsync("LOCK", "/a.txt", LockBody, [new("Timeout", "Second-60")]);
        Assert.True(locked.Handled);
        Assert.Equal(HfsUris.HttpOk, locked.Status);
        Assert.Contains("lockdiscovery", locked.Text);
        var token = locked.Headers["Lock-Token"].ToString();
        Assert.StartsWith("urn:uuid:", token);

        var blocked = await CallAsync("PUT", "/a.txt", "blocked");
        Assert.Equal(HfsUris.HttpLocked, blocked.Status);

        var allowed = await CallAsync("PUT", "/a.txt", "allowed", [new("Lock-Token", token)]);
        Assert.Equal(HfsUris.HttpNoContent, allowed.Status);

        var unlocked = await CallAsync("UNLOCK", "/a.txt", headers: [new("Lock-Token", token)]);
        Assert.Equal(HfsUris.HttpNoContent, unlocked.Status);

        var after = await CallAsync("PUT", "/a.txt", "after");
        Assert.Equal(HfsUris.HttpNoContent, after.Status);
    }

    [Fact]
    public async Task Lock_Rejects_Depth_Non_Exclusive_Scope_And_Invalid_Xml()
    {
        var depth = await CallAsync("LOCK", "/a.txt", LockBody, [new("Depth", "1")]);
        Assert.Equal(HfsUris.HttpConflict, depth.Status);

        var shared = await CallAsync("LOCK", "/a.txt",
            "<lockinfo xmlns=\"DAV:\"><lockscope><shared/></lockscope><locktype><write/></locktype></lockinfo>");
        Assert.Equal(HfsUris.HttpConflict, shared.Status);

        var invalid = await CallAsync("LOCK", "/a.txt", "not xml");
        Assert.Equal(HfsUris.HttpBadRequest, invalid.Status);
    }

    [Fact]
    public async Task Duplicate_Lock_Returns_Locked_And_Refresh_Requires_Matching_Token()
    {
        var first = await CallAsync("LOCK", "/a.txt", LockBody, [new("Timeout", "Second-60")]);
        var token = first.Headers["Lock-Token"].ToString();

        var duplicate = await CallAsync("LOCK", "/a.txt", LockBody, [new("Timeout", "Second-60")]);
        Assert.Equal(HfsUris.HttpLocked, duplicate.Status);

        var refreshed = await CallAsync("LOCK", "/a.txt", headers:
        [
            new("Lock-Token", token),
            new("Timeout", "Second-120"),
        ]);
        Assert.Equal(HfsUris.HttpOk, refreshed.Status);
        Assert.Equal(token, refreshed.Headers["Lock-Token"].ToString());
        Assert.Contains("Second-120", refreshed.Text);

        var wrong = await CallAsync("LOCK", "/a.txt", headers:
        [
            new("Lock-Token", "urn:uuid:wrong"),
            new("Timeout", "Second-120"),
        ]);
        Assert.Equal(HfsUris.HttpPreconditionFailed, wrong.Status);
    }

    [Fact]
    public async Task Unlock_Validates_Token_And_Owner()
    {
        var locked = await CallAsync("LOCK", "/a.txt", LockBody, [new("Timeout", "Second-60")], "alice");
        var token = locked.Headers["Lock-Token"].ToString();

        var wrongToken = await CallAsync("UNLOCK", "/a.txt",
            headers: [new("Lock-Token", "urn:uuid:wrong")], username: "alice");
        Assert.Equal(HfsUris.HttpBadRequest, wrongToken.Status);

        var otherOwner = await CallAsync("UNLOCK", "/a.txt",
            headers: [new("Lock-Token", token)], username: "bob");
        Assert.Equal(HfsUris.HttpPreconditionFailed, otherOwner.Status);

        var missing = await CallAsync("UNLOCK", "/a.txt", username: "alice");
        Assert.Equal(HfsUris.HttpBadRequest, missing.Status);

        var unlocked = await CallAsync("UNLOCK", "/a.txt",
            headers: [new("Lock-Token", token)], username: "alice");
        Assert.Equal(HfsUris.HttpNoContent, unlocked.Status);
    }

    [Fact]
    public async Task Lock_Expires_After_Timeout()
    {
        var locked = await CallAsync("LOCK", "/a.txt", LockBody, [new("Timeout", "Second-1")]);
        Assert.Equal(HfsUris.HttpOk, locked.Status);

        var blocked = await CallAsync("PUT", "/a.txt", "blocked");
        Assert.Equal(HfsUris.HttpLocked, blocked.Status);

        await Task.Delay(TimeSpan.FromMilliseconds(1200));

        var allowed = await CallAsync("PUT", "/a.txt", "expired");
        Assert.Equal(HfsUris.HttpNoContent, allowed.Status);
    }

    [Fact]
    public async Task Delete_With_Token_Releases_Locks()
    {
        var locked = await CallAsync("LOCK", "/a.txt", LockBody, [new("Timeout", "Second-60")]);
        var token = locked.Headers["Lock-Token"].ToString();

        var deleted = await CallAsync("DELETE", "/a.txt", headers: [new("Lock-Token", token)]);
        Assert.Equal(HfsUris.HttpNoContent, deleted.Status);

        var created = await CallAsync("PUT", "/a.txt", "recreated");
        Assert.Equal(HfsUris.HttpCreated, created.Status);
    }

    [Fact]
    public async Task Proppatch_Protected_Live_Prop_Returns_Forbidden_Multistatus()
    {
        var result = await CallAsync("PROPPATCH", "/a.txt",
            "<propertyupdate xmlns=\"DAV:\"><set><prop><getetag>x</getetag></prop></set></propertyupdate>");
        Assert.True(result.Handled);
        Assert.Equal(HfsUris.HttpMultiStatus, result.Status);
        Assert.Contains("getetag", result.Text);
        Assert.Contains("403 Forbidden", result.Text);
    }

    [Fact]
    public async Task Proppatch_Unknown_Prop_Returns_Ok_Multistatus()
    {
        var result = await CallAsync("PROPPATCH", "/a.txt", UnknownPropBody);
        Assert.True(result.Handled);
        Assert.Equal(HfsUris.HttpMultiStatus, result.Status);
        Assert.Contains("customprop", result.Text);
        Assert.Contains("200 OK", result.Text);
    }

    [Fact]
    public async Task Proppatch_Updates_Windows_Last_Modified_Time()
    {
        var target = Path.Combine(_dir, "a.txt");
        var when = new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var body = "<propertyupdate xmlns=\"DAV:\"><set><prop><win32lastmodifiedtime>"
                   + when.ToString("O", CultureInfo.InvariantCulture)
                   + "</win32lastmodifiedtime></prop></set></propertyupdate>";

        var result = await CallAsync("PROPPATCH", "/a.txt", body);
        Assert.Equal(HfsUris.HttpMultiStatus, result.Status);
        Assert.Contains("200 OK", result.Text);
        Assert.Equal(when.UtcDateTime, File.GetLastWriteTimeUtc(target));
    }

    [Fact]
    public async Task Proppatch_Updates_Windows_File_Attributes()
    {
        var result = await CallAsync("PROPPATCH", "/a.txt",
            "<propertyupdate xmlns=\"DAV:\"><set><prop><win32fileattributes>0x2</win32fileattributes></prop></set></propertyupdate>");
        Assert.Equal(HfsUris.HttpMultiStatus, result.Status);
        Assert.Contains("200 OK", result.Text);
    }

    [Fact]
    public async Task Proppatch_Respects_Lock_And_Permissions()
    {
        var locked = await CallAsync("LOCK", "/a.txt", LockBody, [new("Timeout", "Second-60")], "alice");
        var token = locked.Headers["Lock-Token"].ToString();

        var blocked = await CallAsync("PROPPATCH", "/a.txt", UnknownPropBody);
        Assert.Equal(HfsUris.HttpLocked, blocked.Status);

        var unlocked = await CallAsync("UNLOCK", "/a.txt",
            headers: [new("Lock-Token", token)], username: "alice");
        Assert.Equal(HfsUris.HttpNoContent, unlocked.Status);

        SetVfs(false);
        var denied = await CallAsync("PROPPATCH", "/a.txt", UnknownPropBody);
        Assert.Equal(HfsUris.HttpForbidden, denied.Status);
    }

    [Fact]
    public async Task Force_Webdav_Login_Challenges_With_Basic_Realm()
    {
        _config.SetValue("force_webdav_login", Json("true"));

        var result = await CallAsync("PROPFIND", "/", headers:
        [
            new("Depth", "0"),
            new("User-Agent", "curl/8.5.0"),
        ]);

        Assert.True(result.Handled);
        Assert.Equal(HfsUris.HttpUnauthorized, result.Status);
        Assert.Equal(HfsUris.BasicAuthenticateHeader, result.Headers.WWWAuthenticate.ToString());
        Assert.Equal("1,2", result.Headers["DAV"].ToString());
    }

    [Fact]
    public async Task Force_Webdav_Login_Regex_Matches_Only_Configured_Agents()
    {
        _config.SetValue("force_webdav_login", Json("\"curl\""));
        _config.SetValue("webdav_initial_auth", Json("false"));

        var matched = await CallAsync("PROPFIND", "/", headers:
        [
            new("Depth", "0"),
            new("User-Agent", "curl/8.5.0"),
        ]);
        Assert.Equal(HfsUris.HttpUnauthorized, matched.Status);

        var other = await CallAsync("PROPFIND", "/", headers:
        [
            new("Depth", "0"),
            new("User-Agent", "CustomClient/1"),
        ]);
        Assert.Equal(HfsUris.HttpMultiStatus, other.Status);
    }

    [Fact]
    public async Task Webdav_Initial_Auth_Prompts_Only_Once_Per_Client()
    {
        var headers = new[] { new KeyValuePair<string, string>("Depth", "0"), new("User-Agent", "WebDAVFS/3.0") };
        var first = await CallAsync("PROPFIND", "/", headers: headers);
        var second = await CallAsync("PROPFIND", "/", headers: headers);

        Assert.Equal(HfsUris.HttpUnauthorized, first.Status);
        Assert.Equal(HfsUris.HttpMultiStatus, second.Status);
    }

    [Fact]
    public async Task Webdav_Initial_Auth_Challenges_Requests_With_Authorization_Header()
    {
        var result = await CallAsync("PROPFIND", "/", headers:
        [
            new("Depth", "0"),
            new("User-Agent", "WebDAVFS/3.0"),
            new("Authorization", "Basic YWxpY2U6d3Jvbmc="),
        ]);

        Assert.Equal(HfsUris.HttpUnauthorized, result.Status);
        Assert.Equal(HfsUris.BasicAuthenticateHeader, result.Headers.WWWAuthenticate.ToString());
    }

    [Fact]
    public async Task Authenticated_User_Skips_Webdav_Challenge()
    {
        _config.SetValue("force_webdav_login", Json("true"));

        var result = await CallAsync("PROPFIND", "/", headers: [new("Depth", "0")], username: "alice");

        Assert.Equal(HfsUris.HttpMultiStatus, result.Status);
    }

    [Fact]
    public async Task Authenticated_Webdav_Agent_Is_Remembered_For_Later_Get()
    {
        _config.SetValue("webdav_initial_auth", Json("false"));

        var webdav = await CallAsync("PROPFIND", "/", headers:
        [
            new("Depth", "0"),
            new("User-Agent", "CustomDAV/1"),
        ], username: "alice");
        Assert.Equal(HfsUris.HttpMultiStatus, webdav.Status);

        var get = await CallAsync("GET", "/a.txt", headers: [new("User-Agent", "CustomDAV/1")]);
        Assert.False(get.Handled);
        Assert.Equal("1,2", get.Headers["DAV"].ToString());
    }

    [Fact]
    public async Task Host_Pipeline_Applies_Webdav_Auth_Challenge()
    {
        HfsConfigService? cfg = null;
        await using var fixture = await HttpsFixture.CreateAsync(
            configure: config =>
            {
                cfg = config;
                var vfs = "{\"source\":" + JsonSerializer.Serialize(_dir)
                          + ",\"can_read\":true,\"can_list\":true,\"can_upload\":true,\"can_delete\":true}";
                config.SetValues(new Dictionary<string, JsonElement?>
                {
                    ["vfs"] = Json(vfs),
                    ["force_webdav_login"] = Json("false"),
                });
            },
            configureHooks: hooks =>
            {
                var accounts = new AccountService(cfg!, new EventBus());
                var downloads = new FileDownloadService(cfg!, accounts);
                var browser = new FileBrowserService(cfg!, accounts, downloads.Coordinator);
                hooks.WebDav = new WebDavService(cfg!, accounts, browser).HandleAsync;
                // Emulate the SPA shell's 405 for DAV methods on "/"; WebDAV must run first.
                hooks.GuiFiles = (ctx, _) =>
                {
                    if (ctx.Request.Method != "PROPFIND")
                        return Task.FromResult(false);
                    ctx.Response.StatusCode = HfsUris.HttpMethodNotAllowed;
                    return Task.FromResult(true);
                };
            });

        using var anonymous = new HttpRequestMessage(new HttpMethod("PROPFIND"), "/");
        anonymous.Headers.TryAddWithoutValidation("Depth", "0");
        anonymous.Headers.TryAddWithoutValidation("User-Agent", "curl/8.5.0");
        var allowed = await fixture.Http.SendAsync(anonymous);
        Assert.Equal(HfsUris.HttpMultiStatus, (int)allowed.StatusCode);

        fixture.Config.SetValue("force_webdav_login", Json("true"));
        using var challenged = new HttpRequestMessage(new HttpMethod("PROPFIND"), "/");
        challenged.Headers.TryAddWithoutValidation("Depth", "0");
        challenged.Headers.TryAddWithoutValidation("User-Agent", "curl/8.5.0");
        var denied = await fixture.Http.SendAsync(challenged);
        Assert.Equal(HfsUris.HttpUnauthorized, (int)denied.StatusCode);
        Assert.Equal(HfsUris.BasicAuthenticateHeader, denied.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task WebDav_Put_Goes_Through_Upload_Service()
    {
        var started = new List<UploadEventArgs>();
        _events.On<UploadEventArgs>("uploadStart", e => started.Add(e));

        var result = await CallAsync("PUT", "/webdav-put.txt", "content");

        Assert.True(result.Handled);
        Assert.Equal(HfsUris.HttpCreated, result.Status);
        Assert.Equal("content", File.ReadAllText(Path.Combine(_dir, "webdav-put.txt")));
        Assert.True(_uploads.GetUploadMeta("/webdav-put.txt")?.Completed);
        Assert.Single(started);
    }

    [Fact]
    public async Task WebDav_Delete_Goes_Through_Shared_Delete_And_Emits_Event()
    {
        var source = Path.Combine(_dir, "a.txt");
        _store.Set(HfsKeys.UploadOwner("/a.txt"), new UploadOwner(null, "s", "127.0.0.1",
            DateTimeOffset.UtcNow, null, null), HfsJsonContext.Default.UploadOwner);
        _store.Set(HfsKeys.FileAttr("/a.txt:uploader"),
            new UploadMeta(null, "127.0.0.1", true, true), HfsJsonContext.Default.UploadMeta);
        DescriptIon.Set(source, "comment", DescriptIon.ResolveEncoding(_config.Current.DescriptIonEncoding));
        var deleted = new List<DeleteEventArgs>();
        _events.On<DeleteEventArgs>("deleting", e => deleted.Add(e));

        var result = await CallAsync("DELETE", "/a.txt");

        Assert.True(result.Handled);
        Assert.Equal(HfsUris.HttpNoContent, result.Status);
        Assert.False(File.Exists(source));
        Assert.Null(_fileOps.GetUploadOwner("/a.txt"));
        Assert.Null(_uploads.GetUploadMeta("/a.txt"));
        Assert.Null(_fileOps.GetComment(source, _config.Current));
        Assert.Equal(source, Assert.Single(deleted).Node.Source);
    }
}
