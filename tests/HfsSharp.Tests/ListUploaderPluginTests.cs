using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Plugins;
using Xunit;

namespace HfsSharp.Tests;

public sealed class ListUploaderPluginTests
{
    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private static HfsConfig ConfigWithDisplay(string display) => new()
    {
        PluginsConfig = new Dictionary<string, JsonElement>
        {
            [ListUploaderPlugin.Id] = Json("{\"display\":\"" + display + "\"}"),
        },
    };

    private static UploadOwner Owner(string? username = "alice", string? ip = "203.0.113.9") =>
        new(username, "session-1", ip, DateTimeOffset.UtcNow, null, null);

    [Fact]
    public void Descriptor_Matches_Reference_Display_Options()
    {
        var descriptor = ListUploaderPlugin.CreateDescriptor();

        Assert.Equal(ListUploaderPlugin.Id, descriptor.Metadata.Id);
        Assert.Equal("1.0", descriptor.Metadata.Version);
        Assert.Equal("20em", descriptor.Config!.Dialog.SxMaxWidth);
        var field = Assert.Single(descriptor.Config.Fields);
        Assert.Equal("display", field.Key);
        Assert.Equal("ip+user", field.DefaultValue!.GetValue<string>());
        Assert.True(field.Frontend);
        Assert.Equal(["ip", "user", "ip+user", "tooltip"], field.Options.Select(x => x.Value));
    }

    [Theory]
    [InlineData("ip", true, "203.0.113.9", false)]
    [InlineData("user", true, "alice", false)]
    [InlineData("ip+user", true, "203.0.113.9 (alice)", false)]
    [InlineData("tooltip", true, "203.0.113.9 (alice)", true)]
    public void Build_Uses_Display_Mode_For_Admin(string display, bool isAdmin, string expected, bool iconOnly)
    {
        var service = new ListUploaderService(() => ConfigWithDisplay(display));

        var result = service.Build(null, Owner(), isAdmin);

        Assert.NotNull(result);
        Assert.Equal(expected, result!.Text);
        Assert.Equal(iconOnly, result.IconOnly);
        Assert.Contains("Uploader", result.Tooltip, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_Hides_Ip_From_Non_Admin_And_Uses_Owner_Fallback()
    {
        var service = new ListUploaderService(() => ConfigWithDisplay("ip+user"));

        var result = service.Build(null, Owner(), isAdmin: false);

        Assert.NotNull(result);
        Assert.Equal("alice", result!.Text);
        Assert.False(result.IconOnly);

        var ipOnly = new ListUploaderService(() => ConfigWithDisplay("ip"))
            .Build(null, Owner(), isAdmin: false);
        Assert.Null(ipOnly);
    }

    [Fact]
    public async Task FileDetails_Event_Adds_Formatted_Uploader_Field()
    {
        var events = new EventBus();
        var config = ConfigWithDisplay("ip+user");
        var plugin = new ListUploaderPlugin();
        var registry = new PluginExtensionRegistry(events);
        plugin.Configure(registry);
        await plugin.InitializeAsync(new PluginContext(() => config, events, _ => { }));

        var detail = new JsonObject();
        events.Emit(PluginEventNames.FileDetails,
            new PluginFileDetailsEventArgs(detail, "/file.txt", true, null, Owner()));

        var uploader = detail["uploader"];
        Assert.NotNull(uploader);
        Assert.Equal("203.0.113.9 (alice)", uploader!["text"]!.GetValue<string>());
        Assert.True(uploader["icon"]!.GetValue<bool>());
        Assert.False(uploader["iconOnly"]!.GetValue<bool>());
    }
}
