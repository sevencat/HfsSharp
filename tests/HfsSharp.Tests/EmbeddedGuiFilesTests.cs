using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Config;
using HfsSharp.Http;
using HfsSharp.Storage;
using Xunit;

namespace HfsSharp.Tests;

public class EmbeddedGuiFilesTests
{
    private const string PageTitle = "Test </script><script>window.PWNED=1</script>";

    private sealed class PageFixture : IAsyncDisposable
    {
        private readonly string _dir;
        private readonly HfsStore _store;

        private PageFixture(string dir, HfsStore store, PipelineFixture pipeline)
        {
            _dir = dir;
            _store = store;
            Pipeline = pipeline;
        }

        public PipelineFixture Pipeline { get; }

        public static async Task<PageFixture> CreateAsync(Action<HfsConfigService>? configure = null)
        {
            var dir = Path.Combine(Path.GetTempPath(), "hfs-embedded-pages-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var store = new HfsStore(Path.Combine(dir, "ui.blite"));
            HfsConfigService? pageConfig = null;
            CustomHtmlService? customHtml = null;
            try
            {
                var pipeline = await PipelineFixture.CreateAsync(
                    config =>
                    {
                        pageConfig = config;
                        config.SetValue("title", Json(JsonSerializer.Serialize(PageTitle)));
                        configure?.Invoke(config);
                    },
                    hooks =>
                    {
                        customHtml = new CustomHtmlService(store, pageConfig!);
                        var languages = new LanguageService(store);
                        var pages = new EmbeddedGuiFiles(pageConfig!, customHtml, languages);
                        hooks.GuiFiles = pages.HandleAsync;
                    });
                customHtml!.SaveSections(new Dictionary<string, string>
                {
                    ["style"] = ".hfs-custom { color: red; }",
                    ["script"] = "window.HFS_CUSTOM_SCRIPT = true;",
                    ["htmlHead"] = "<meta name=\"hfs-test\" content=\"head\">",
                    ["top"] = "<div id=\"hfs-top\">TOP</div>",
                    ["bottom"] = "<div id=\"hfs-bottom\">BOTTOM</div>",
                    ["afterHeader"] = "AFTER-HEADER",
                });
                return new PageFixture(dir, store, pipeline);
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

    private static string AllowHeader(HttpResponseMessage response) =>
        response.Content.Headers.TryGetValues("Allow", out var values)
            ? string.Join(", ", values)
            : response.Headers.TryGetValues("Allow", out var headers) ? string.Join(", ", headers) : "";

    private static async Task<string> ReadBodyAsync(HttpResponseMessage response)
    {
        if (!string.Equals(response.Content.Headers.ContentEncoding.ToString(), "gzip", StringComparison.OrdinalIgnoreCase))
            return await response.Content.ReadAsStringAsync();

        await using var raw = await response.Content.ReadAsStreamAsync();
        await using var gzip = new GZipStream(raw, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    private static JsonObject ExtractBootstrap(string html)
    {
        const string marker = "window.HFS_BOOTSTRAP=";
        var start = html.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0);
        start += marker.Length;
        var end = html.IndexOf(";</script>", start, StringComparison.Ordinal);
        Assert.True(end > start);
        return JsonNode.Parse(html[start..end])!.AsObject();
    }

    [Fact]
    public async Task Embedded_Pages_Serve_Bootstrap_And_CustomHtml()
    {
        await using var f = await PageFixture.CreateAsync();

        foreach (var path in new[] { "/~/admin/", "/~/admin/index.html", "/", "/~/frontend/", "/~/frontend/sub" })
        {
            var response = await f.Pipeline.Client.GetAsync(path);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"path {path} returned {response.StatusCode}");
            Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);

            var html = await ReadBodyAsync(response);
            Assert.Contains("window.HFS_BOOTSTRAP=", html);
            Assert.Contains(".hfs-custom", html);
            Assert.Contains("window.HFS_CUSTOM_SCRIPT = true;", html);
            Assert.Contains("hfs-test", html);
            Assert.Contains("id=\"hfs-top\"", html);
            Assert.Contains("id=\"hfs-bottom\"", html);
            var expectedTitle = path.StartsWith("/~/admin/", StringComparison.Ordinal) ? "HFS 管理后台" : PageTitle;
            Assert.Contains(WebUtility.HtmlEncode(expectedTitle), html);
            Assert.DoesNotContain("<script>window.PWNED=1</script>", html);

            var bootstrap = ExtractBootstrap(html);
            Assert.Equal(expectedTitle, bootstrap["title"]!.GetValue<string>());
            Assert.Equal("3.4.3", bootstrap["version"]!.GetValue<string>());
            Assert.Equal(13.73, bootstrap["apiVersion"]!.GetValue<double>());
            Assert.Equal("AFTER-HEADER", bootstrap["customHtml"]!["afterHeader"]!.GetValue<string>());
            Assert.Equal(100, bootstrap["frontendOptions"]!["page_size"]!.GetValue<int>());
            Assert.Empty(bootstrap["loadScripts"]!.AsArray());
        }
    }

    [Fact]
    public async Task Bootstrap_Exposes_Plugin_Config_With_Frontend_Defaults()
    {
        await using var f = await PageFixture.CreateAsync(config =>
            config.SetValue("plugins_config", Json("{\"download-counter\":{},\"list-uploader\":{\"display\":\"user\"}}")));

        var response = await f.Pipeline.Client.GetAsync("/~/frontend/");
        var bootstrap = ExtractBootstrap(await ReadBodyAsync(response));
        var plugins = bootstrap["plugins"]!.AsObject();
        Assert.Equal("menu", plugins["download-counter"]!["where"]!.GetValue<string>());
        Assert.Equal("user", plugins["list-uploader"]!["display"]!.GetValue<string>());
    }

    [Fact]
    public async Task Gzip_Identity_Etag_304_And_Head_Are_Supported()
    {
        await using var f = await PageFixture.CreateAsync();

        var gzipRequest = new HttpRequestMessage(HttpMethod.Get, "/~/frontend/");
        gzipRequest.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
        var gzip = await f.Pipeline.Client.SendAsync(gzipRequest);
        Assert.Equal(HttpStatusCode.OK, gzip.StatusCode);
        Assert.Equal("gzip", gzip.Content.Headers.ContentEncoding.ToString());
        Assert.Contains("Accept-Encoding", gzip.Headers.Vary.ToString());
        var cacheControl = gzip.Headers.CacheControl?.ToString() ?? "";
        Assert.Contains("no-store", cacheControl);
        Assert.Contains("no-cache", cacheControl);
        Assert.Contains("must-revalidate", cacheControl);
        var etag = gzip.Headers.ETag?.Tag;
        Assert.False(string.IsNullOrEmpty(etag));
        var html = await ReadBodyAsync(gzip);
        Assert.Contains("window.HFS_BOOTSTRAP=", html);

        var plain = await f.Pipeline.Client.GetAsync("/~/frontend/");
        Assert.Empty(plain.Content.Headers.ContentEncoding);
        Assert.Equal(html, await plain.Content.ReadAsStringAsync());

        var notModifiedRequest = new HttpRequestMessage(HttpMethod.Get, "/~/frontend/");
        notModifiedRequest.Headers.TryAddWithoutValidation("If-None-Match", etag);
        var notModified = await f.Pipeline.Client.SendAsync(notModifiedRequest);
        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
        Assert.Equal("", await notModified.Content.ReadAsStringAsync());

        var head = await f.Pipeline.Client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/~/frontend/"));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Equal(etag, head.Headers.ETag?.Tag);
        Assert.Equal("", await head.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Options_And_Disallowed_Methods_Use_Allow_Header()
    {
        await using var f = await PageFixture.CreateAsync();

        var options = await f.Pipeline.Client.SendAsync(new HttpRequestMessage(HttpMethod.Options, "/~/admin/"));
        Assert.Equal(HttpStatusCode.NoContent, options.StatusCode);
        Assert.Equal("OPTIONS, GET, HEAD", AllowHeader(options));

        var post = await f.Pipeline.Client.PostAsync("/~/admin/", new StringContent(""));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
        Assert.Equal("OPTIONS, GET, HEAD", AllowHeader(post));
    }

    [Fact]
    public async Task Reverse_Proxy_Prefix_Is_Injected_And_Frontend_Redirects()
    {
        await using var f = await PageFixture.CreateAsync(config => config.SetValue("proxies", Json("1")));

        var request = new HttpRequestMessage(HttpMethod.Get, "/~/admin/");
        request.Headers.TryAddWithoutValidation("X-Forwarded-Prefix", "/sub");
        var response = await f.Pipeline.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var bootstrap = ExtractBootstrap(await ReadBodyAsync(response));
        Assert.Equal("/sub", bootstrap["prefixUrl"]!.GetValue<string>());

        var redirectRequest = new HttpRequestMessage(HttpMethod.Get, "/~/frontend");
        redirectRequest.Headers.TryAddWithoutValidation("X-Forwarded-Prefix", "/sub");
        var redirect = await f.Pipeline.Client.SendAsync(redirectRequest);
        Assert.Equal(HttpStatusCode.Found, redirect.StatusCode);
        Assert.Equal("/sub/~/frontend/", redirect.Headers.Location?.OriginalString);
    }
}
