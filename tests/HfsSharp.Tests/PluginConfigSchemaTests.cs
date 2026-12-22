using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Plugins;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HfsSharp.Tests;

public sealed class PluginConfigSchemaTests
{
    private static double Num(JsonNode? node) =>
        double.Parse(node!.ToJsonString(), CultureInfo.InvariantCulture);

    private static PluginConfigSchema SampleSchema() => new(
        [
            new PluginConfigField("increment", PluginConfigFieldType.Number,
                JsonValue.Create(5), label: "delay", helperText: "delay.help", min: 1, max: 60, unit: "seconds"),
            new PluginConfigField("exclude", PluginConfigFieldType.String, JsonValue.Create(""), label: "exclude"),
            new PluginConfigField("archives", PluginConfigFieldType.Boolean, JsonValue.Create(true), label: "archives"),
            new PluginConfigField("where", PluginConfigFieldType.Select, JsonValue.Create("menu"),
                label: "where", frontend: true,
                options: [new PluginConfigOption("list", "where.list"), new PluginConfigOption("menu", "where.menu")]),
        ],
        new PluginConfigDialog(maxWidth: "xs", sxMaxWidth: "20em"));

    [Fact]
    public void Schema_Applies_Defaults_And_Validates_Values()
    {
        var schema = SampleSchema();
        var defaults = schema.GetDefaults();
        Assert.Equal(5, Num(defaults["increment"]));
        Assert.Equal("", defaults["exclude"]!.GetValue<string>());
        Assert.True(defaults["archives"]!.GetValue<bool>());
        Assert.Equal("menu", defaults["where"]!.GetValue<string>());

        var applied = schema.ApplyDefaults(new JsonObject
        {
            ["increment"] = JsonValue.Create("12"),
            ["archives"] = JsonValue.Create("false"),
            ["unknown"] = JsonValue.Create(1),
        });
        Assert.Equal(12, Num(applied["increment"]));
        Assert.False(applied["archives"]!.GetValue<bool>());
        Assert.Equal("menu", applied["where"]!.GetValue<string>());
        Assert.Null(applied["unknown"]);

        Assert.Throws<ArgumentException>(() =>
            schema.ApplyDefaults(new JsonObject { ["increment"] = JsonValue.Create(0) }));
        Assert.Throws<ArgumentException>(() =>
            schema.ApplyDefaults(new JsonObject { ["increment"] = JsonValue.Create(61) }));
        Assert.Throws<ArgumentException>(() =>
            schema.ApplyDefaults(new JsonObject { ["where"] = JsonValue.Create("invalid") }));
        Assert.Throws<ArgumentException>(() =>
            schema.ApplyDefaults(new JsonObject { ["archives"] = JsonValue.Create("maybe") }));
    }

    [Fact]
    public void Schema_Rejects_Invalid_Definitions()
    {
        Assert.Throws<ArgumentException>(() => new PluginConfigField(
            "mode", PluginConfigFieldType.Select, options: null));
        Assert.Throws<ArgumentException>(() => new PluginConfigField(
            "mode", PluginConfigFieldType.Select,
            options: [new PluginConfigOption("a", "A"), new PluginConfigOption("a", "A")]));
        Assert.Throws<ArgumentException>(() => new PluginConfigField(
            "increment", PluginConfigFieldType.Number, min: 10, max: 1));
        Assert.Throws<ArgumentException>(() => new PluginConfigSchema(
            [new PluginConfigField("a", PluginConfigFieldType.String), new PluginConfigField("a", PluginConfigFieldType.String)]));
    }

    [Fact]
    public void Descriptor_And_Dialog_Resolve_Language_And_Metadata()
    {
        var catalog = new PluginTranslationCatalog();
        catalog.Register("demo", "en", new Dictionary<string, string>
        {
            ["demo.desc"] = "Demo plugin",
            ["delay"] = "Delay",
            ["delay.help"] = "Seconds to wait",
            ["seconds"] = "seconds",
            ["where"] = "Where",
            ["where.list"] = "List",
            ["where.menu"] = "File menu",
            ["exclude"] = "Exclude IPs",
            ["archives"] = "Count archives",
            ["dialog.title"] = "Demo settings",
        });
        catalog.Register("demo", "zh", new Dictionary<string, string>
        {
            ["demo.desc"] = "示例插件",
            ["delay"] = "延迟",
            ["delay.help"] = "等待秒数",
            ["seconds"] = "秒",
            ["where"] = "显示位置",
            ["where.list"] = "列表",
            ["where.menu"] = "文件菜单",
            ["exclude"] = "排除 IP",
            ["archives"] = "统计压缩包",
            ["dialog.title"] = "示例设置",
        });

        var descriptor = new PluginDescriptor(
            new PluginMetadata("demo", "Demo", "1.0.0", "demo.desc"),
            "demo.desc",
            new PluginConfigSchema(SampleSchema().Fields,
                new PluginConfigDialog(maxWidth: "xs", sxMaxWidth: "20em", title: "dialog.title")));

        var zh = descriptor.ToJson("zh-CN", catalog);
        Assert.Equal("demo", zh["id"]!.GetValue<string>());
        Assert.Equal("1.0.0", zh["version"]!.GetValue<string>());
        Assert.Equal("示例插件", zh["description"]!.GetValue<string>());
        Assert.Equal("延迟", zh["config"]!["increment"]!["label"]!.GetValue<string>());
        Assert.Equal("等待秒数", zh["config"]!["increment"]!["helperText"]!.GetValue<string>());
        Assert.Equal("秒", zh["config"]!["increment"]!["unit"]!.GetValue<string>());
        Assert.Equal(5, Num(zh["config"]!["increment"]!["defaultValue"]));
        Assert.Equal(1, Num(zh["config"]!["increment"]!["min"]));
        Assert.Equal("文件菜单", zh["config"]!["where"]!["options"]![1]!["label"]!.GetValue<string>());
        Assert.True(zh["config"]!["where"]!["frontend"]!.GetValue<bool>());
        Assert.Equal("xs", zh["configDialog"]!["maxWidth"]!.GetValue<string>());
        Assert.Equal("20em", zh["configDialog"]!["sx"]!["maxWidth"]!.GetValue<string>());
        Assert.Equal("示例设置", zh["configDialog"]!["title"]!.GetValue<string>());

        var fallback = descriptor.ToJson("fr", catalog);
        Assert.Equal("Demo plugin", fallback["description"]!.GetValue<string>());
        Assert.Equal("Delay", fallback["config"]!["increment"]!["label"]!.GetValue<string>());
    }

    [Fact]
    public void Translation_Catalog_Falls_Back_Formats_And_Merges()
    {
        var catalog = new PluginTranslationCatalog();
        catalog.Register("demo", "en", new Dictionary<string, string>
        {
            ["greet"] = "Hello {name}",
            ["onlyEn"] = "English",
        });
        catalog.Register("demo", "zh", new Dictionary<string, string>
        {
            ["greet"] = "你好 {name}",
        });

        Assert.Equal("你好 Alice", catalog.Translate(
            "demo", "zh-CN", "greet",
            parameters: new Dictionary<string, string> { ["name"] = "Alice" }));
        Assert.Equal("English", catalog.Translate("demo", "zh-CN", "onlyEn"));
        Assert.Equal("missing", catalog.Translate("demo", "zh-CN", "missing"));

        var pack = new JsonObject();
        catalog.MergeInto(pack, "zh-CN");
        Assert.Equal("你好 {name}", pack["translate"]!["plugin.demo.greet"]!.GetValue<string>());
        Assert.Equal("English", pack["translate"]!["plugin.demo.onlyEn"]!.GetValue<string>());

        catalog.Remove("demo");
        Assert.Null(catalog.TryTranslate("demo", "zh", "greet"));
    }

    [Fact]
    public void LanguageService_Merges_Plugin_Translations_And_Refreshes()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hfs-plugin-lang-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        using var store = new HfsStore(Path.Combine(dir, "hfs.blite"));
        try
        {
            var catalog = new PluginTranslationCatalog();
            var languages = new LanguageService(store, catalog);
            Assert.Empty(languages.GetAdminLangData("zh")["translate"]!.AsObject());

            catalog.Register("demo", "zh", new Dictionary<string, string> { ["delay"] = "延迟" });
            Assert.Equal("延迟", languages.GetAdminLangData("zh")["translate"]!["plugin.demo.delay"]!.GetValue<string>());

            catalog.Remove("demo");
            Assert.Null(languages.GetAdminLangData("zh")["translate"]!["plugin.demo.delay"]);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Host_Exposes_Descriptors_And_Cleans_Up_Translations()
    {
        var plugin = new ConfiguredPlugin();
        var context = new PluginContext(
            () => new HfsConfig { EnablePlugins = [plugin.Metadata.Id] }, new EventBus(), _ => { });
        await using var host = new PluginHost(
            context,
            [new PluginRegistration(plugin.Metadata, () => plugin, static () => new ConfiguredPlugin().Descriptor)]);
        await host.StartAsync();

        var descriptors = host.GetDescriptors("zh-CN");
        Assert.Single(descriptors);
        Assert.Equal("延迟", descriptors[0]!["config"]!["delay"]!["label"]!.GetValue<string>());
        Assert.Equal("延迟", host.Translations.Translate(plugin.Metadata.Id, "zh-CN", "delay"));

        await host.StopAsync();
        var stopped = Assert.Single(host.GetDescriptors("zh-CN"));
        Assert.Equal("Stopped", stopped["state"]!.GetValue<string>());
        Assert.False(stopped["enabled"]!.GetValue<bool>());
        Assert.Equal("delay", stopped["config"]!["delay"]!["label"]!.GetValue<string>());
        Assert.Null(host.Translations.TryTranslate(plugin.Metadata.Id, "zh", "delay"));
    }

    [Fact]
    public async Task AdminApi_GetPluginSchemas_Returns_Localized_Descriptors()
    {
        var plugin = new ConfiguredPlugin();
        var context = new PluginContext(
            () => new HfsConfig { EnablePlugins = [plugin.Metadata.Id] }, new EventBus(), _ => { });
        await using var host = new PluginHost(
            context,
            [new PluginRegistration(plugin.Metadata, () => plugin, static () => new ConfiguredPlugin().Descriptor)]);
        await host.StartAsync();

        var api = new ApiDispatcher
        {
            AdminAccess = (_, _) => true,
            AdminPossible = () => true,
        };
        new AdminPluginApi(new PlaceholderPluginService(), host).Register(api);

        var http = new DefaultHttpContext();
        http.Request.Method = "GET";
        http.Request.Path = "/~/api/get_plugin_schemas";
        http.Request.Host = new HostString("example.com");
        http.Request.Headers["x-hfs-anti-csrf"] = "1";
        http.Response.Body = new MemoryStream();
        var parameters = new JsonObject { ["lang"] = "zh" };
        var state = new HfsRequestState
        {
            Context = http,
            ClientIp = "192.0.2.10",
            Host = "example.com",
            Path = "/",
            OriginalPath = "/",
            Query = parameters,
            Params = parameters,
            GetOrHead = true,
        };
        http.Items[HfsRequestState.ItemKey] = state;
        await api.DispatchAsync(http, state, "get_plugin_schemas");

        var text = Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray());
        var json = JsonNode.Parse(text)!;
        Assert.Equal(HfsUris.HttpOk, http.Response.StatusCode);
        Assert.False(json["enabled"]!.GetValue<bool>());
        var list = json["list"]!.AsArray();
        Assert.Single(list);
        Assert.Equal(plugin.Metadata.Id, list[0]!["id"]!.GetValue<string>());
        Assert.True(list[0]!["enabled"]!.GetValue<bool>());
        Assert.Equal("Running", list[0]!["state"]!.GetValue<string>());
        Assert.Equal("延迟", list[0]!["config"]!["delay"]!["label"]!.GetValue<string>());
    }

    private sealed class ConfiguredPlugin : PluginBase
    {
        public override PluginMetadata Metadata { get; } =
            new("configured.demo", "Configured Demo", "1.0.0", "demo.desc");

        public override PluginDescriptor Descriptor => new(Metadata, "demo.desc",
            new PluginConfigSchema(
                [
                    new PluginConfigField("delay", PluginConfigFieldType.Number,
                        JsonValue.Create(5), label: "delay", helperText: "delay.help", min: 1, max: 60, unit: "seconds"),
                ],
                new PluginConfigDialog(maxWidth: "xs")));

        public override void Configure(PluginExtensionRegistry extensions)
        {
            extensions.RegisterTranslations(Metadata.Id, "en", new Dictionary<string, string>
            {
                ["demo.desc"] = "Configured demo",
                ["delay"] = "Delay",
                ["delay.help"] = "Seconds to wait",
                ["seconds"] = "seconds",
            });
            extensions.RegisterTranslations(Metadata.Id, "zh", new Dictionary<string, string>
            {
                ["demo.desc"] = "已配置示例",
                ["delay"] = "延迟",
                ["delay.help"] = "等待秒数",
                ["seconds"] = "秒",
            });
        }

        public override Task InitializeAsync(PluginContext context, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
