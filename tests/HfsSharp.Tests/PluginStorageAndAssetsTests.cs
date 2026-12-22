using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Plugins;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HfsSharp.Tests;

public sealed class PluginStorageAndAssetsTests
{
    private static (DefaultHttpContext Context, HfsRequestState State) CreateRequest(
        string path,
        string method = "GET")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.Host = new HostString("example.com");
        context.Response.Body = new MemoryStream();
        var state = new HfsRequestState
        {
            Context = context,
            Path = path,
            OriginalPath = path,
            Host = "example.com",
            GetOrHead = method is "GET" or "HEAD",
        };
        context.Items[HfsRequestState.ItemKey] = state;
        return (context, state);
    }

    [Fact]
    public void Kv_Namespaces_Are_Isolated_And_Persisted()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hfs-plugin-kv-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "hfs.blite");
        try
        {
            using (var store = new HfsStore(path))
            {
                var a = new PluginKvStore(store, "plugin-a");
                var b = new PluginKvStore(store, "plugin-b");
                Assert.Equal("plugin:kv:plugin-a:", a.KeyPrefix);
                Assert.Equal("plugin:kv:plugin-b:", b.KeyPrefix);

                a.SetString("token", "alpha");
                b.SetString("token", "beta");
                b.SetString("nested/key", "value");
                Assert.Equal("alpha", a.GetString("token"));
                Assert.Equal("beta", b.GetString("token"));
                Assert.Equal(new[] { "token" }, a.ScanKeys().ToArray());
                Assert.Equal(new[] { "nested/key", "token" }, b.ScanKeys().OrderBy(x => x).ToArray());
                Assert.True(a.Delete("token"));
                Assert.False(a.Delete("token"));
                Assert.Null(a.GetString("token"));
                Assert.Equal("beta", b.GetString("token"));
                Assert.Throws<ArgumentException>(() => a.SetString(" ", "x"));
                Assert.Throws<ArgumentException>(() => a.SetString("bad\0key", "x"));
            }

            using (var reopened = new HfsStore(path))
            {
                var b = new PluginKvStore(reopened, "plugin-b");
                Assert.Equal("beta", b.GetString("token"));
                Assert.Equal("value", b.GetString("nested/key"));
                Assert.Null(new PluginKvStore(reopened, "plugin-a").GetString("token"));
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Static_Assets_Are_Served_Only_For_The_Registered_Plugin()
    {
        var registry = new PluginExtensionRegistry(new EventBus());
        var bytes = "console.log('demo')"u8.ToArray();
        var asset = new PluginStaticAsset("demo", "main.js", bytes, "text/javascript");
        registry.RegisterStaticAsset("demo", "main.js", bytes, "text/javascript");
        var pipeline = new PluginMiddlewarePipeline(registry);

        var (context, state) = CreateRequest("/~/plugins/demo/main.js");
        var coreCalled = false;
        await pipeline.InvokeAsync(context, state, () =>
        {
            coreCalled = true;
            return Task.CompletedTask;
        });

        Assert.False(coreCalled);
        Assert.Equal(HfsUris.HttpOk, context.Response.StatusCode);
        Assert.Equal("text/javascript", context.Response.ContentType);
        Assert.Equal(bytes, ((MemoryStream)context.Response.Body).ToArray());
        Assert.Equal(asset.ETag, context.Response.Headers["ETag"].ToString());
        Assert.Equal("public, max-age=3600", context.Response.Headers["Cache-Control"].ToString());

        var (headContext, headState) = CreateRequest("/~/plugins/demo/main.js", "HEAD");
        await pipeline.InvokeAsync(headContext, headState, () => Task.CompletedTask);
        Assert.Empty(((MemoryStream)headContext.Response.Body).ToArray());
        Assert.Equal(asset.ETag, headContext.Response.Headers["ETag"].ToString());

        foreach (var path in new[] { "/~/plugins/other/main.js", "/~/plugins/demo/../main.js", "/~/plugins/demo/main.js/extra" })
        {
            var (missingContext, missingState) = CreateRequest(path);
            var reachedCore = false;
            await pipeline.InvokeAsync(missingContext, missingState, () =>
            {
                reachedCore = true;
                return Task.CompletedTask;
            });
            Assert.True(reachedCore, path);
        }
    }

    [Fact]
    public void CustomHtml_Sections_Are_Appended_And_Isolated()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hfs-plugin-html-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        using var store = new HfsStore(Path.Combine(dir, "hfs.blite"));
        var config = new HfsConfigService(store);
        var errors = new List<string>();
        var registry = new PluginExtensionRegistry(new EventBus(), (id, operation, error) =>
            errors.Add(id + ":" + operation + ":" + error.Message));
        var customHtml = new CustomHtmlService(store, config, registry);
        customHtml.SaveSections(new Dictionary<string, string> { ["afterList"] = "CORE" });

        registry.RegisterCustomHtmlSection("demo", "afterList", () => "PLUGIN-A");
        registry.RegisterCustomHtmlSection("demo", "afterList", () => "PLUGIN-B");
        registry.RegisterCustomHtmlSection("demo", "extra", () => "EXTRA");
        registry.RegisterCustomHtmlSection("bad", "afterList", () =>
            throw new InvalidOperationException("boom"));

        Assert.Equal("CORE\nPLUGIN-A\nPLUGIN-B", customHtml.GetSection("afterList"));
        var sections = customHtml.GetSections();
        Assert.Equal("CORE\nPLUGIN-A\nPLUGIN-B", sections["afterList"]);
        Assert.Equal("EXTRA", sections["extra"]);
        Assert.Contains("bad:customHtml:boom", errors);

        config.SetValues(new Dictionary<string, JsonElement?>
        {
            ["disable_custom_html"] = JsonSerializer.SerializeToElement(true),
        });
        Assert.Equal("PLUGIN-A\nPLUGIN-B", customHtml.GetSection("afterList"));
        Assert.Equal("", customHtml.GetSections()["top"]);

        registry.RemovePlugin("demo");
        Assert.Equal("", customHtml.GetSection("afterList"));
        Assert.DoesNotContain("extra", customHtml.GetSections().Keys);
    }

    [Fact]
    public async Task Host_Registers_And_Removes_Resource_Extensions()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hfs-plugin-resource-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        using var store = new HfsStore(Path.Combine(dir, "hfs.blite"));
        var plugin = new ResourcePlugin();
        var context = new PluginContext(
            () => new HfsConfig { EnablePlugins = [plugin.Metadata.Id] }, new EventBus(), _ => { }, store: store);
        await using var host = new PluginHost(context, [new PluginRegistration(plugin.Metadata, () => plugin)]);

        await host.StartAsync();
        var kv = host.Extensions.GetKv(plugin.Metadata.Id);
        Assert.Equal("value", kv.GetString("key"));
        Assert.Single(host.Extensions.StaticAssets);
        Assert.Contains("afterList", host.Extensions.CustomHtmlSectionNames);
        Assert.True(host.Extensions.TryGetStaticAsset(plugin.Metadata.Id, "main.js", out var asset));
        Assert.Equal("text/javascript", asset!.ContentType);

        await host.StopAsync();
        Assert.Empty(host.Extensions.StaticAssets);
        Assert.Empty(host.Extensions.CustomHtmlSectionNames);
        Assert.Equal("value", kv.GetString("key"));
    }

    [Fact]
    public async Task Pipeline_Serves_Assets_And_Injects_CustomHtml_Sections()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hfs-plugin-page-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        using var store = new HfsStore(Path.Combine(dir, "ui.blite"));
        try
        {
            PluginMiddlewarePipeline? pipeline = null;
            var registry = new PluginExtensionRegistry(new EventBus());
            registry.RegisterStaticAsset("demo", "main.js", "alert(1)"u8.ToArray(), "text/javascript");
            registry.RegisterCustomHtmlSection("demo", "afterList", () => "PLUGIN-SECTION");
            HfsConfigService? pageConfig = null;
            await using var fixture = await PipelineFixture.CreateAsync(
                configure: config => pageConfig = config,
                configureHooks: hooks =>
                {
                    var customHtml = new CustomHtmlService(store, pageConfig!, registry);
                    var pages = new EmbeddedGuiFiles(pageConfig!, customHtml, new LanguageService(store));
                    hooks.GuiFiles = pages.HandleAsync;
                    hooks.PluginPipeline =
                        (context, state, next, ct) => pipeline!.InvokeAsync(context, state, next, ct);
                });
            pipeline = new PluginMiddlewarePipeline(registry);

            var assetResponse = await fixture.Client.GetAsync("/~/plugins/demo/main.js");
            Assert.Equal(HfsUris.HttpOk, (int)assetResponse.StatusCode);
            Assert.Equal("text/javascript", assetResponse.Content.Headers.ContentType?.MediaType);
            Assert.Equal("alert(1)", await assetResponse.Content.ReadAsStringAsync());

            var admin = await fixture.Client.GetStringAsync("/~/admin/");
            Assert.Contains("PLUGIN-SECTION", admin, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private sealed class ResourcePlugin : PluginBase
    {
        public override PluginMetadata Metadata { get; } =
            new("resource.demo", "Resource Demo", "1.0.0");

        public override void Configure(PluginExtensionRegistry extensions)
        {
            extensions.GetKv(Metadata.Id).SetString("key", "value");
            extensions.RegisterStaticAsset(
                Metadata.Id,
                "main.js",
                "console.log('demo')"u8.ToArray(),
                "text/javascript");
            extensions.RegisterCustomHtmlSection(Metadata.Id, "afterList", () => "<div>demo</div>");
        }

        public override Task InitializeAsync(PluginContext context, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
