using System.Text.Json.Nodes;
using HfsSharp.Config;

namespace HfsSharp.Plugins;

/// <summary>
/// Compile-time replacement for ref/plugins/list-uploader. Adds a formatted
/// uploader field to get_file_details so the frontend can render IP/username/icon
/// according to the display setting.
/// </summary>
public sealed class ListUploaderPlugin : PluginBase
{
    public const string Id = "list-uploader";

    private PluginContext? _context;
    private ListUploaderService? _service;

    public override PluginMetadata Metadata { get; } =
        new(Id, "List uploader", "1.0", "list-uploader.description");

    public static PluginDescriptor CreateDescriptor()
    {
        var options = new[]
        {
            new PluginConfigOption("ip", "list-uploader.display.ip"),
            new PluginConfigOption("user", "list-uploader.display.user"),
            new PluginConfigOption("ip+user", "list-uploader.display.ipUser"),
            new PluginConfigOption("tooltip", "list-uploader.display.tooltip"),
        };
        var fields = new[]
        {
            new PluginConfigField(
                "display",
                PluginConfigFieldType.Select,
                JsonValue.Create("ip+user"),
                label: "list-uploader.display",
                frontend: true,
                options: options),
        };
        var schema = new PluginConfigSchema(
            fields,
            new PluginConfigDialog(sxMaxWidth: "20em"));
        return new PluginDescriptor(
            new PluginMetadata(Id, "List uploader", "1.0", "list-uploader.description"),
            "list-uploader.description",
            schema);
    }

    public override PluginDescriptor Descriptor => CreateDescriptor();

    public override void Configure(PluginExtensionRegistry extensions)
    {
        extensions.RegisterTranslations(Metadata.Id, "en", new Dictionary<string, string>
        {
            ["list-uploader.description"] = "Show uploader info in list",
            ["list-uploader.display"] = "Display",
            ["list-uploader.display.ip"] = "IP only",
            ["list-uploader.display.user"] = "Username only",
            ["list-uploader.display.ipUser"] = "IP + username",
            ["list-uploader.display.tooltip"] = "Icon + text on mouse over",
        });
        extensions.RegisterTranslations(Metadata.Id, "zh", new Dictionary<string, string>
        {
            ["list-uploader.description"] = "在列表中显示上传者信息",
            ["list-uploader.display"] = "显示方式",
            ["list-uploader.display.ip"] = "仅 IP",
            ["list-uploader.display.user"] = "仅用户名",
            ["list-uploader.display.ipUser"] = "IP + 用户名",
            ["list-uploader.display.tooltip"] = "图标 + 鼠标悬停文字",
        });

        _service = new ListUploaderService(() => _context?.Config ?? new HfsConfig());
        extensions.Subscribe<PluginFileDetailsEventArgs>(Id, PluginEventNames.FileDetails, args =>
        {
            var display = _service?.Build(args.Upload, args.Owner, args.IsAdmin);
            if (display is null)
                return;
            args.Detail["uploader"] = new JsonObject
            {
                ["text"] = display.Text,
                ["icon"] = true,
                ["iconOnly"] = display.IconOnly,
                ["tooltip"] = display.Tooltip,
            };
        });
    }

    public override Task InitializeAsync(PluginContext context, CancellationToken cancellationToken = default)
    {
        _context = context;
        return Task.CompletedTask;
    }

    public override Task UnloadAsync(CancellationToken cancellationToken = default)
    {
        _context = null;
        _service = null;
        return Task.CompletedTask;
    }
}
