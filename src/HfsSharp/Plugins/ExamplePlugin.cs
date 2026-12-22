using System.Text;
using System.Text.Json.Nodes;
using HfsSharp.Http;

namespace HfsSharp.Plugins;

/// <summary>
/// Minimal compiled-in example plugin. It is registered in Program.cs but disabled
/// unless "example" is listed in enable_plugins. Enable it to inspect its config
/// schema in the admin page, call /~/example, or emit demo.ping on the event bus.
/// </summary>
public sealed class ExamplePlugin : PluginBase
{
    public const string Id = "example";

    private PluginContext? _context;

    public override PluginMetadata Metadata { get; } =
        new(Id, "Example", "1.0.0", "example.description");

    public static PluginDescriptor CreateDescriptor() => new(
        new PluginMetadata(Id, "Example", "1.0.0", "example.description"),
        "example.description",
        new PluginConfigSchema(
            [
                new PluginConfigField(
                    "message",
                    PluginConfigFieldType.String,
                    JsonValue.Create("Hello from example plugin"),
                    label: "example.message",
                    helperText: "example.message.help",
                    frontend: true),
                new PluginConfigField(
                    "rank",
                    PluginConfigFieldType.Number,
                    JsonValue.Create(1),
                    label: "example.rank",
                    min: 0,
                    max: 10),
            ],
            new PluginConfigDialog(maxWidth: "xs")));

    public override PluginDescriptor Descriptor => CreateDescriptor();

    public override void Configure(PluginExtensionRegistry extensions)
    {
        extensions.RegisterTranslations(Metadata.Id, "en", new Dictionary<string, string>
        {
            ["example.description"] = "Minimal compiled-in example plugin",
            ["example.message"] = "Message",
            ["example.message.help"] = "Text returned by the example route",
            ["example.rank"] = "Rank",
        });
        extensions.RegisterTranslations(Metadata.Id, "zh", new Dictionary<string, string>
        {
            ["example.description"] = "最小化的编译期示例插件",
            ["example.message"] = "消息",
            ["example.message.help"] = "示例路由返回的文本",
            ["example.rank"] = "级别",
        });

        extensions.Subscribe<string>(Metadata.Id, "demo.ping", message =>
            _context?.Log("example ping: " + message));

        extensions.RegisterMiddleware(Metadata.Id, (request, cancellationToken) =>
        {
            _context?.Log("example middleware: " + request.State.Path);
            return Task.CompletedTask;
        }, order: 100);

        extensions.RegisterRoute(Metadata.Id, "/~/example", async (context, state, cancellationToken) =>
        {
            var message = _context?.GetSetting("message");
            if (string.IsNullOrEmpty(message))
                message = "Hello from example plugin";
            context.Response.StatusCode = HfsUris.HttpOk;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.Body.WriteAsync(
                Encoding.UTF8.GetBytes(message), cancellationToken).ConfigureAwait(false);
            return true;
        });

        extensions.RegisterStaticAsset(
            Metadata.Id,
            "example.txt",
            Encoding.UTF8.GetBytes("example asset"),
            "text/plain; charset=utf-8");
        extensions.RegisterCustomHtmlSection(
            Metadata.Id,
            "footer",
            () => "<div data-hfs-example=\"1\"></div>");
    }

    public override Task InitializeAsync(PluginContext context, CancellationToken cancellationToken = default)
    {
        _context = context;
        return Task.CompletedTask;
    }

    public override Task UnloadAsync(CancellationToken cancellationToken = default)
    {
        _context = null;
        return Task.CompletedTask;
    }
}
