using System.Text.Json.Nodes;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Plugins;
using Xunit;

namespace HfsSharp.Tests;

public sealed class AntiBrutePluginTests
{
    private static PluginRegistration Registration() =>
        new(new PluginMetadata(AntiBrutePlugin.Id, "Anti-brute", "3.3", "antibrute.description"),
            static () => new AntiBrutePlugin(),
            static () => AntiBrutePlugin.CreateDescriptor());

    [Fact]
    public void Descriptor_Matches_Reference_Config_And_Dialog()
    {
        var descriptor = AntiBrutePlugin.CreateDescriptor();

        Assert.Equal(AntiBrutePlugin.Id, descriptor.Metadata.Id);
        Assert.Equal("3.3", descriptor.Metadata.Version);
        Assert.Equal("antibrute.description", descriptor.Description);
        Assert.Equal("xs", descriptor.Config!.Dialog.MaxWidth);

        var values = descriptor.Config.ApplyDefaults(null);
        Assert.Equal(5, values["increment"]!.GetValue<int>());
        Assert.Equal(60, values["max"]!.GetValue<int>());
        Assert.Equal(100, values["blockAfter"]!.GetValue<int>());
        Assert.Equal(24, values["blockForHours"]!.GetValue<int>());
        Assert.Equal("", values["exclude"]!.GetValue<string>());
        Assert.Equal(32, values["maxQueuePerIp"]!.GetValue<int>());
        Assert.Equal(16, values["maxQueuePerAccount"]!.GetValue<int>());
        Assert.Equal(512, values["maxQueueGlobal"]!.GetValue<int>());

        Assert.Throws<ArgumentException>(() => descriptor.Config.ApplyDefaults(
            new JsonObject { ["increment"] = 0 }));
    }

    [Fact]
    public async Task Host_Enables_AntiBrute_By_Default_And_Admin_Sees_Descriptor()
    {
        var config = new HfsConfig();
        var context = new PluginContext(() => config, new EventBus(), _ => { });
        await using var host = new PluginHost(context, [Registration()]);

        await host.StartAsync();

        var status = Assert.Single(host.Statuses, item => item.Metadata.Id == AntiBrutePlugin.Id);
        Assert.Equal(PluginLifecycleState.Running, status.State);

        var descriptor = Assert.Single(host.GetDescriptors("zh-CN"));
        Assert.True(descriptor["enabled"]!.GetValue<bool>());
        Assert.Equal("Running", descriptor["state"]!.GetValue<string>());
        Assert.Equal("每次登录尝试后逐步增加等待时间。", descriptor["description"]!.GetValue<string>());
        Assert.Equal("最大延迟", descriptor["config"]!["max"]!["label"]!.GetValue<string>());
        Assert.Equal("秒", descriptor["config"]!["max"]!["unit"]!.GetValue<string>());
        Assert.Equal("xs", descriptor["configDialog"]!["maxWidth"]!.GetValue<string>());
    }

    [Fact]
    public async Task Host_Disables_AntiBrute_But_Keeps_Admin_Descriptor()
    {
        var config = new HfsConfig { EnablePlugins = [] };
        var context = new PluginContext(() => config, new EventBus(), _ => { });
        await using var host = new PluginHost(context, [Registration()]);

        await host.StartAsync();

        Assert.Equal(PluginLifecycleState.Disabled,
            Assert.Single(host.Statuses, item => item.Metadata.Id == AntiBrutePlugin.Id).State);
        var descriptor = Assert.Single(host.GetDescriptors("en"));
        Assert.False(descriptor["enabled"]!.GetValue<bool>());
        Assert.Equal("Disabled", descriptor["state"]!.GetValue<string>());
        Assert.Equal(100, descriptor["config"]!["blockAfter"]!["defaultValue"]!.GetValue<int>());
    }
}
