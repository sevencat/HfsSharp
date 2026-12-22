using System.Text;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Plugins;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HfsSharp.Tests;

public sealed class ExamplePluginTests
{
    private static (DefaultHttpContext Context, HfsRequestState State) CreateRequest(string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = path;
        context.Request.Host = new HostString("example.com");
        context.Response.Body = new MemoryStream();
        var state = new HfsRequestState
        {
            Context = context,
            Path = path,
            OriginalPath = path,
            Host = "example.com",
            GetOrHead = true,
        };
        context.Items[HfsRequestState.ItemKey] = state;
        return (context, state);
    }

    private static PluginRegistration Registration() =>
        new(new PluginMetadata(ExamplePlugin.Id, "Example", "1.0.0", "example.description"),
            static () => new ExamplePlugin(),
            static () => ExamplePlugin.CreateDescriptor());

    [Fact]
    public void Policy_Uses_EnablePlugins_And_SuspendSwitch()
    {
        Assert.False(PluginManifestPolicy.IsEnabled(new HfsConfig(), ExamplePlugin.Id));
        Assert.True(PluginManifestPolicy.IsEnabled(
            new HfsConfig { EnablePlugins = ["EXAMPLE"] }, ExamplePlugin.Id));
        Assert.False(PluginManifestPolicy.IsEnabled(
            new HfsConfig { EnablePlugins = ["example"], SuspendPlugins = true }, ExamplePlugin.Id));
        Assert.Throws<ArgumentException>(() =>
            PluginManifestPolicy.IsEnabled(new HfsConfig(), " "));
    }

    [Fact]
    public async Task Host_Disables_Example_By_Default_But_Admin_Sees_Descriptor()
    {
        var config = new HfsConfig();
        var context = new PluginContext(() => config, new EventBus(), _ => { });
        await using var host = new PluginHost(context, [Registration()]);

        await host.StartAsync();

        var status = Assert.Single(host.Statuses, item => item.Metadata.Id == ExamplePlugin.Id);
        Assert.Equal(PluginLifecycleState.Disabled, status.State);
        Assert.Empty(host.Extensions.Middlewares);
        Assert.Empty(host.Extensions.StaticAssets);

        var descriptor = Assert.Single(host.GetDescriptors("en"));
        Assert.Equal(ExamplePlugin.Id, descriptor["id"]!.GetValue<string>());
        Assert.False(descriptor["enabled"]!.GetValue<bool>());
        Assert.Equal("Disabled", descriptor["state"]!.GetValue<string>());
        Assert.Equal("xs", descriptor["configDialog"]!["maxWidth"]!.GetValue<string>());
    }

    [Fact]
    public async Task Host_Enables_Example_With_Localized_Descriptor_And_Extensions()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hfs-example-plugin-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        using var store = new HfsStore(Path.Combine(dir, "hfs.blite"));
        try
        {
            var config = new HfsConfig { EnablePlugins = ["example"] };
            var context = new PluginContext(() => config, new EventBus(), _ => { }, store: store);
            await using var host = new PluginHost(context, [Registration()]);

            await host.StartAsync();

            var status = Assert.Single(host.Statuses, item => item.Metadata.Id == ExamplePlugin.Id);
            Assert.Equal(PluginLifecycleState.Running, status.State);
            Assert.Contains(host.Extensions.Middlewares, item => item.PluginId == ExamplePlugin.Id);
            Assert.True(host.Extensions.TryGetStaticAsset(ExamplePlugin.Id, "example.txt", out _));
            Assert.Contains("footer", host.Extensions.CustomHtmlSectionNames);
            Assert.True(host.Extensions.Translations.Version > 0);

            var descriptor = Assert.Single(host.GetDescriptors("zh-CN"));
            Assert.True(descriptor["enabled"]!.GetValue<bool>());
            Assert.Equal("最小化的编译期示例插件", descriptor["description"]!.GetValue<string>());
            Assert.Equal("消息", descriptor["config"]!["message"]!["label"]!.GetValue<string>());
            Assert.Equal("示例路由返回的文本", descriptor["config"]!["message"]!["helperText"]!.GetValue<string>());
            Assert.Equal("级别", descriptor["config"]!["rank"]!["label"]!.GetValue<string>());

            var customHtml = new CustomHtmlService(store, new HfsConfigService(store), host.Extensions);
            Assert.Contains("data-hfs-example", customHtml.GetSection("footer"), StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Example_Route_And_Asset_Work_When_Enabled()
    {
        var config = new HfsConfig { EnablePlugins = ["example"] };
        var context = new PluginContext(() => config, new EventBus(), _ => { });
        await using var host = new PluginHost(context, [Registration()]);
        await host.StartAsync();
        var pipeline = new PluginMiddlewarePipeline(host.Extensions);

        var (routeContext, routeState) = CreateRequest("/~/example");
        var coreCalled = false;
        await pipeline.InvokeAsync(routeContext, routeState, () =>
        {
            coreCalled = true;
            return Task.CompletedTask;
        });
        Assert.False(coreCalled);
        Assert.Equal(HfsUris.HttpOk, routeContext.Response.StatusCode);
        Assert.Equal("Hello from example plugin",
            Encoding.UTF8.GetString(((MemoryStream)routeContext.Response.Body).ToArray()));

        var (assetContext, assetState) = CreateRequest("/~/plugins/example/example.txt");
        await pipeline.InvokeAsync(assetContext, assetState, () => Task.CompletedTask);
        Assert.Equal("example asset",
            Encoding.UTF8.GetString(((MemoryStream)assetContext.Response.Body).ToArray()));
    }

    [Fact]
    public async Task Host_Stops_Example_And_Removes_All_Extensions()
    {
        var config = new HfsConfig { EnablePlugins = ["example"] };
        var context = new PluginContext(() => config, new EventBus(), _ => { });
        await using var host = new PluginHost(context, [Registration()]);

        await host.StartAsync();
        await host.StopAsync();

        Assert.Empty(host.Extensions.Middlewares);
        Assert.Empty(host.Extensions.StaticAssets);
        Assert.Empty(host.Extensions.CustomHtmlSectionNames);
        Assert.Equal(PluginLifecycleState.Stopped,
            Assert.Single(host.Statuses, item => item.Metadata.Id == ExamplePlugin.Id).State);
    }
}
