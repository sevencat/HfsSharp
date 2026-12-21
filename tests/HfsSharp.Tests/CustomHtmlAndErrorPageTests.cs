using System.Text;
using System.Text.Json;
using HfsSharp.Config;
using HfsSharp.Http;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HfsSharp.Tests;

public class CustomHtmlAndErrorPageTests
{
    private sealed class Fixture : IDisposable
    {
        private readonly string _dir;

        public Fixture()
        {
            _dir = Path.Combine(Path.GetTempPath(), "hfs-custom-html-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            Store = new HfsStore(Path.Combine(_dir, "ui.blite"));
            Config = new HfsConfigService(Store);
            CustomHtml = new CustomHtmlService(Store, Config);
        }

        public HfsStore Store { get; }
        public HfsConfigService Config { get; }
        public CustomHtmlService CustomHtml { get; }

        public void Dispose()
        {
            Store.Dispose();
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private static JsonElement JsonString(string value) => Json(JsonSerializer.Serialize(value));

    [Fact]
    public void CustomHtml_Ignores_Unknown_Sections_And_Honors_Disable_Flag()
    {
        using var f = new Fixture();
        f.Store.SetString(HfsKeys.CustomHtmlKey,
            "[style]\n.known{}\n[evil]\nSHOULD_NOT_APPEAR\n[404]\n<h1>missing</h1>\n");

        var sections = f.CustomHtml.GetSections();
        Assert.Equal(".known{}", sections["style"]);
        Assert.Equal("<h1>missing</h1>", sections["404"]);
        Assert.False(sections.ContainsKey("evil"));
        Assert.Equal("", f.CustomHtml.GetSection("evil"));

        f.Config.SetValue("disable_custom_html", Json("true"));
        var active = f.CustomHtml.GetActiveSections();
        Assert.Equal("", active["style"]);
        Assert.Equal("", active["404"]);
        Assert.Equal("", f.CustomHtml.GetSection("style"));
    }

    [Fact]
    public void SaveSections_Drops_Unknown_Names()
    {
        using var f = new Fixture();
        f.CustomHtml.SaveSections(new Dictionary<string, string>
        {
            ["style"] = "body{color:red}",
            ["evil"] = "SHOULD_NOT_BE_STORED",
        });

        var text = f.Store.GetString(HfsKeys.CustomHtmlKey) ?? "";
        Assert.Contains("[style]", text, StringComparison.Ordinal);
        Assert.DoesNotContain("[evil]", text, StringComparison.Ordinal);
        Assert.DoesNotContain("SHOULD_NOT_BE_STORED", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ErrorPage_Renders_Custom_Sections_And_Escapes_Untrusted_Values()
    {
        var context = new DefaultHttpContext();
        using var body = new MemoryStream();
        context.Response.Body = body;

        var sections = new Dictionary<string, string>
        {
            ["style"] = "body{color:red}",
            ["script"] = "window.HFS_TEST = true;",
            ["htmlHead"] = "<meta name=\"hfs-test\" content=\"head\">",
            ["basicHeader"] = "<header id=\"basic-header\">H</header>",
            ["403"] = "<p id=\"custom-403\">denied</p>",
            ["basicFooter"] = "<footer id=\"basic-footer\">F</footer>",
        };
        await HfsErrorPages.SendAsync(
            context, 403, "/sub/", "T </title><script>alert(1)</script>", "/icon.png?a=1&b=2", sections);

        Assert.Equal(403, context.Response.StatusCode);
        Assert.Equal("text/html; charset=utf-8", context.Response.ContentType);
        var html = Encoding.UTF8.GetString(body.ToArray());
        Assert.Contains("<title>T &lt;/title&gt;&lt;script&gt;alert(1)&lt;/script&gt;</title>", html);
        Assert.DoesNotContain("<script>alert(1)</script>", html);
        Assert.Contains("href=\"/icon.png?a=1&amp;b=2\"", html);
        Assert.Contains("href=\"/sub/\"", html);
        Assert.Contains("body{color:red}", html);
        Assert.Contains("window.HFS_TEST = true;", html);
        Assert.Contains("name=\"hfs-test\"", html);
        Assert.Contains("id=\"basic-header\"", html);
        Assert.Contains("id=\"custom-403\"", html);
        Assert.Contains("id=\"basic-footer\"", html);
    }

    [Fact]
    public async Task ErrorPageService_Honors_Disable_Flag_And_Uses_Default_Message()
    {
        using var f = new Fixture();
        f.Config.SetValue("title", JsonString("<script>alert(1)</script>"));
        f.Config.SetValue("disable_custom_html", Json("true"));
        f.CustomHtml.SaveSections(new Dictionary<string, string>
        {
            ["404"] = "<p id=\"custom-404\">missing</p>",
        });

        var context = new DefaultHttpContext();
        using var body = new MemoryStream();
        context.Response.Body = body;
        var state = new HfsRequestState { Context = context };
        var service = new ErrorPageService(f.Config, f.CustomHtml);

        await service.SendAsync(context, state, 404);

        Assert.Equal(404, context.Response.StatusCode);
        var html = Encoding.UTF8.GetString(body.ToArray());
        Assert.Contains("Not found", html);
        Assert.DoesNotContain("id=\"custom-404\"", html);
        Assert.DoesNotContain("<script>alert(1)</script>", html);
    }
}
