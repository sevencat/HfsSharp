using System.Text.Json.Nodes;
using HfsSharp.Config;
using HfsSharp.Http;

namespace HfsSharp.Plugins;

/// <summary>
/// Compile-time replacement for ref/plugins/download-counter. It records completed
/// file (and optional ZIP entry) downloads in BLite and exposes hits to directory
/// listings through the dirEntry event.
/// </summary>
public sealed class DownloadCounterPlugin : PluginBase
{
    public const string Id = "download-counter";

    private PluginContext? _context;
    private DownloadCounterService? _service;

    public override PluginMetadata Metadata { get; } =
        new(Id, "Download counter", "6.4", "download-counter.description");

    public static PluginDescriptor CreateDescriptor()
    {
        var options = new[]
        {
            new PluginConfigOption("list", "download-counter.where.list"),
            new PluginConfigOption("menu", "download-counter.where.menu"),
        };
        var fields = new[]
        {
            new PluginConfigField(
                "where",
                PluginConfigFieldType.Select,
                JsonValue.Create("menu"),
                label: "download-counter.where",
                frontend: true,
                options: options),
            new PluginConfigField(
                "archives",
                PluginConfigFieldType.Boolean,
                JsonValue.Create(true),
                label: "download-counter.archives",
                helperText: "download-counter.archives.help"),
        };
        var schema = new PluginConfigSchema(
            fields,
            new PluginConfigDialog(sxMaxWidth: "20em"));
        return new PluginDescriptor(
            new PluginMetadata(Id, "Download counter", "6.4", "download-counter.description"),
            "download-counter.description",
            schema);
    }

    public override PluginDescriptor Descriptor => CreateDescriptor();

    public override void Configure(PluginExtensionRegistry extensions)
    {
        extensions.RegisterTranslations(Metadata.Id, "en", new Dictionary<string, string>
        {
            ["download-counter.description"] = "Counts downloads for each file, and displays the total in the list or file menu",
            ["download-counter.where"] = "Where to display counter",
            ["download-counter.where.list"] = "list",
            ["download-counter.where.menu"] = "file menu",
            ["download-counter.archives"] = "Count files in zip/archives",
            ["download-counter.archives.help"] = "Count individual files downloaded inside a ZIP archive",
        });
        extensions.RegisterTranslations(Metadata.Id, "zh", new Dictionary<string, string>
        {
            ["download-counter.description"] = "统计每个文件的下载次数，并在列表或文件菜单中显示",
            ["download-counter.where"] = "计数显示位置",
            ["download-counter.where.list"] = "列表",
            ["download-counter.where.menu"] = "文件菜单",
            ["download-counter.archives"] = "统计 ZIP/归档内文件",
            ["download-counter.archives.help"] = "下载 ZIP 时分别统计归档内每个文件",
        });

        if (extensions.Store is not null)
            _service = new DownloadCounterService(
                extensions.GetKv(Id),
                () => _context?.Config ?? new HfsConfig());

        extensions.RegisterMiddleware(Id, (request, _) =>
        {
            request.After = () =>
            {
                _service?.Record(request.Context, request.State);
                return Task.CompletedTask;
            };
            return Task.CompletedTask;
        });

        extensions.Subscribe<PluginDirEntryEventArgs>(Id, PluginEventNames.VfsDirEntry, args =>
        {
            if (_service is null)
                return;
            var hits = _service.GetForEntry(args.ListUri, args.Name);
            if (hits > 0)
                args.Entry["hits"] = hits;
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
