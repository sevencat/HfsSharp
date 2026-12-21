using System.Net;
using System.Text;
using System.Text.Json;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Storage;
using Xunit;

namespace HfsSharp.Tests;

public class BasicWebServiceTests
{
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _dir;
        private readonly HfsStore _store;

        private Fixture(string dir, HfsStore store, PipelineFixture pipeline, string files)
        {
            _dir = dir;
            _store = store;
            Pipeline = pipeline;
            Files = files;
        }

        public PipelineFixture Pipeline { get; }
        public string Files { get; }

        public static async Task<Fixture> CreateAsync(
            Action<HfsConfigService>? configure = null,
            Action<CustomHtmlService>? configureCustomHtml = null,
            Action<AccountService>? configureAccounts = null)
        {
            var dir = Path.Combine(Path.GetTempPath(), "hfs-basic-web-" + Guid.NewGuid().ToString("N"));
            var files = Path.Combine(dir, "files");
            Directory.CreateDirectory(Path.Combine(files, "sub"));
            File.WriteAllText(Path.Combine(files, "root.txt"), "root");
            File.WriteAllText(Path.Combine(files, "sub", "inner.txt"), "inner");

            var store = new HfsStore(Path.Combine(dir, "ui.blite"));
            HfsConfigService? config = null;
            CustomHtmlService? customHtml = null;
            try
            {
                var pipeline = await PipelineFixture.CreateAsync(
                    cfg =>
                    {
                        config = cfg;
                        cfg.SetValue("auto_basic", Json("true"));
                        SetVfs(cfg, files);
                        configure?.Invoke(cfg);
                    },
                    hooks =>
                    {
                        var cfg = config!;
                        var events = new EventBus();
                        var accounts = new AccountService(cfg, events, new SessionStampStore(store));
                        configureAccounts?.Invoke(accounts);
                        var auth = new AuthService(cfg, events, accounts);
                        var authApi = new AuthApi(auth, cfg, accounts);
                        var downloads = new FileDownloadService(cfg, accounts);
                        var browser = new FileBrowserService(cfg, accounts, downloads.Coordinator);
                        customHtml = new CustomHtmlService(store, cfg);
                        var errors = new ErrorPageService(cfg, customHtml);
                        var basic = new BasicWebService(cfg, customHtml, browser, errors, accounts, auth, authApi);
                        hooks.Session = (context, state) =>
                        {
                            auth.LoadSession(context, state);
                            return false;
                        };
                        hooks.PrepareAuth = auth.AuthenticateAsync;
                        hooks.SessionCommit = (_, state) => auth.CommitSession(state);
                        hooks.BasicWeb = basic.HandleAsync;
                    });
                configureCustomHtml?.Invoke(customHtml!);
                return new Fixture(dir, store, pipeline, files);
            }
            catch
            {
                store.Dispose();
                try { Directory.Delete(dir, recursive: true); } catch { }
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Pipeline.DisposeAsync();
            _store.Dispose();
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private static void SetVfs(HfsConfigService config, string source, string extra = "")
    {
        var json = "{\"source\":" + JsonSerializer.Serialize(source) + extra + "}";
        config.SetValue("vfs", Json(json));
    }

    private static async Task<string> ReadAsync(HttpResponseMessage response) =>
        await response.Content.ReadAsStringAsync();

    [Fact]
    public async Task Basic_Query_Renders_Directory_Listing_With_Custom_Sections()
    {
        await using var f = await Fixture.CreateAsync(configureCustomHtml: html =>
            html.SaveSections(new Dictionary<string, string>
            {
                ["style"] = ".hfs-legacy{}",
                ["basicHeader"] = "<header id=\"basic-header\">H</header>",
                ["basicFooter"] = "<footer id=\"basic-footer\">F</footer>",
            }));

        var rootResponse = await f.Pipeline.Client.GetAsync("/?basic");
        Assert.Equal(HttpStatusCode.OK, rootResponse.StatusCode);
        Assert.Equal("text/html", rootResponse.Content.Headers.ContentType?.MediaType);
        var root = await ReadAsync(rootResponse);
        Assert.Contains("Index of /", root);
        Assert.Contains("root.txt", root);
        Assert.Contains("href=\"/root.txt\"", root);
        Assert.Contains("href=\"/sub/\"", root);
        Assert.Contains(".hfs-legacy{}", root);
        Assert.Contains("id=\"basic-header\"", root);
        Assert.Contains("id=\"basic-footer\"", root);
        Assert.DoesNotContain("HFS_BOOTSTRAP", root);

        var subResponse = await f.Pipeline.Client.GetAsync("/sub/?basic");
        Assert.Equal(HttpStatusCode.OK, subResponse.StatusCode);
        var sub = await ReadAsync(subResponse);
        Assert.Contains("Index of /sub/", sub);
        Assert.Contains("inner.txt", sub);
        Assert.Contains("href=\"/sub/inner.txt\"", sub);
        Assert.Contains("href=\"/\"", sub);
    }

    [Fact]
    public async Task Basic_Mode_Requires_Trigger_And_AutoBasic()
    {
        await using var f = await Fixture.CreateAsync();

        var modern = new HttpRequestMessage(HttpMethod.Get, "/");
        modern.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
        var modernResponse = await f.Pipeline.Client.SendAsync(modern);
        Assert.NotEqual(HttpStatusCode.OK, modernResponse.StatusCode);
        Assert.DoesNotContain("root.txt", await ReadAsync(modernResponse));

        var legacy = new HttpRequestMessage(HttpMethod.Get, "/");
        legacy.Headers.UserAgent.ParseAdd("Mozilla/4.0 (compatible; MSIE 6.0; Windows NT 5.1)");
        var legacyResponse = await f.Pipeline.Client.SendAsync(legacy);
        Assert.Equal(HttpStatusCode.OK, legacyResponse.StatusCode);
        Assert.Contains("root.txt", await ReadAsync(legacyResponse));

        await using var disabled = await Fixture.CreateAsync(
            cfg => cfg.SetValue("auto_basic", Json("false")));
        var disabledResponse = await disabled.Pipeline.Client.GetAsync("/?basic");
        Assert.NotEqual(HttpStatusCode.OK, disabledResponse.StatusCode);
        Assert.DoesNotContain("root.txt", await ReadAsync(disabledResponse));
    }

    [Fact]
    public async Task Basic_Limited_Directory_Shows_Login_Form()
    {
        var source = Path.Combine(Path.GetTempPath(), "hfs-basic-login-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "secret.txt"), "secret");
        try
        {
            await using var f = await Fixture.CreateAsync(
                cfg => SetVfs(cfg, source, ",\"can_list\":\"*\""),
                html => html.SaveSections(new Dictionary<string, string>
                {
                    ["beforeLogin"] = "<p id=\"before-login\">Sign in</p>",
                }));

            var response = await f.Pipeline.Client.GetAsync("/?basic");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await ReadAsync(response);
            Assert.Contains("<form method=\"post\"", body);
            Assert.Contains("name=\"username\"", body);
            Assert.Contains("name=\"password\"", body);
            Assert.Contains("id=\"before-login\"", body);
            Assert.DoesNotContain("secret.txt", body);
        }
        finally
        {
            try { Directory.Delete(source, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Basic_Login_Grants_Access_And_Logout_Revokes_It()
    {
        var source = Path.Combine(Path.GetTempPath(), "hfs-basic-session-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "secret.txt"), "secret");
        try
        {
            await using var f = await Fixture.CreateAsync(
                cfg => SetVfs(cfg, source, ",\"can_list\":\"*\""),
                configureAccounts: accounts =>
                    accounts.AddAccount("bob", new AccountChanges().SetPassword("secret")));

            var jar = new CookieContainer();
            using var handler = new SocketsHttpHandler { CookieContainer = jar, AllowAutoRedirect = false };
            using var client = new HttpClient(handler) { BaseAddress = new Uri(f.Pipeline.BaseUrl) };

            var before = await client.GetAsync("/?basic");
            Assert.Contains("name=\"password\"", await ReadAsync(before));

            var login = await client.PostAsync("/?basic", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["return"] = "/?basic=1",
                ["username"] = "bob",
                ["password"] = "secret",
            }));
            Assert.Equal(HttpStatusCode.Found, login.StatusCode);
            Assert.Equal("/?basic=1", login.Headers.Location?.OriginalString);

            var after = await client.GetAsync("/?basic=1");
            Assert.Equal(HttpStatusCode.OK, after.StatusCode);
            var listing = await ReadAsync(after);
            Assert.Contains("secret.txt", listing);
            Assert.Contains(">logout</a>", listing);
            Assert.DoesNotContain("name=\"password\"", listing);

            var logout = await client.GetAsync("/?basic=1&logout=1");
            Assert.Equal(HttpStatusCode.Found, logout.StatusCode);
            var final = await client.GetAsync("/?basic");
            Assert.Contains("name=\"password\"", await ReadAsync(final));
        }
        finally
        {
            try { Directory.Delete(source, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Basic_Mode_Respects_Vfs_Permissions()
    {
        var source = Path.Combine(Path.GetTempPath(), "hfs-basic-perm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(source);
        try
        {
            await using var f = await Fixture.CreateAsync(
                cfg => SetVfs(cfg, source, ",\"can_list\":false"));

            var response = await f.Pipeline.Client.GetAsync("/?basic");
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.DoesNotContain("root.txt", await ReadAsync(response));
        }
        finally
        {
            try { Directory.Delete(source, recursive: true); } catch { }
        }
    }
}
