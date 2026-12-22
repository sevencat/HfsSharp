using System.Text.Json.Nodes;
using HfsSharp.Http;

namespace HfsSharp.Plugins;

/// <summary>
/// Compiled-in descriptor for the built-in antibrute replacement. The actual
/// queueing and blocking behavior is implemented by <see cref="AntiBruteForceService"/>,
/// which honors the same enable_plugins/suspend_plugins policy as this plugin.
/// </summary>
public sealed class AntiBrutePlugin : PluginBase
{
    public const string Id = "antibrute";

    public override PluginMetadata Metadata { get; } =
        new(Id, "Anti-brute", "3.3", "antibrute.description");

    public static PluginDescriptor CreateDescriptor() => new(
        new PluginMetadata(Id, "Anti-brute", "3.3", "antibrute.description"),
        "antibrute.description",
        new PluginConfigSchema(
            [
                new PluginConfigField(
                    "increment",
                    PluginConfigFieldType.Number,
                    JsonValue.Create(5),
                    label: "antibrute.increment",
                    helperText: "antibrute.increment.help",
                    unit: "antibrute.seconds",
                    min: 1),
                new PluginConfigField(
                    "max",
                    PluginConfigFieldType.Number,
                    JsonValue.Create(60),
                    label: "antibrute.max",
                    helperText: "antibrute.max.help",
                    unit: "antibrute.seconds",
                    min: 1),
                new PluginConfigField(
                    "blockAfter",
                    PluginConfigFieldType.Number,
                    JsonValue.Create(100),
                    label: "antibrute.blockAfter",
                    helperText: "antibrute.blockAfter.help",
                    unit: "antibrute.attempts",
                    xs: 6,
                    min: 1,
                    max: 9999),
                new PluginConfigField(
                    "blockForHours",
                    PluginConfigFieldType.Number,
                    JsonValue.Create(24),
                    label: "antibrute.blockForHours",
                    unit: "antibrute.hours",
                    xs: 6,
                    min: 0),
                new PluginConfigField(
                    "exclude",
                    PluginConfigFieldType.String,
                    JsonValue.Create(""),
                    label: "antibrute.exclude",
                    helperText: "antibrute.exclude.help"),
                new PluginConfigField(
                    "maxQueuePerIp",
                    PluginConfigFieldType.Number,
                    JsonValue.Create(32),
                    label: "antibrute.maxQueuePerIp",
                    min: 1,
                    max: 9999),
                new PluginConfigField(
                    "maxQueuePerAccount",
                    PluginConfigFieldType.Number,
                    JsonValue.Create(16),
                    label: "antibrute.maxQueuePerAccount",
                    min: 1,
                    max: 9999),
                new PluginConfigField(
                    "maxQueueGlobal",
                    PluginConfigFieldType.Number,
                    JsonValue.Create(512),
                    label: "antibrute.maxQueueGlobal",
                    min: 1,
                    max: 999999),
            ],
            new PluginConfigDialog(maxWidth: "xs")));

    public override PluginDescriptor Descriptor => CreateDescriptor();

    public override void Configure(PluginExtensionRegistry extensions)
    {
        extensions.RegisterTranslations(Metadata.Id, "en", new Dictionary<string, string>
        {
            ["antibrute.description"] = "Introduce increasing delays between login attempts.",
            ["antibrute.increment"] = "Increment",
            ["antibrute.increment.help"] = "How longer user must wait for each login attempt",
            ["antibrute.max"] = "Max delay",
            ["antibrute.max.help"] = "Max seconds to delay before next login is allowed",
            ["antibrute.blockAfter"] = "Block IP after",
            ["antibrute.blockAfter.help"] = "localhost excluded",
            ["antibrute.blockForHours"] = "Block for",
            ["antibrute.exclude"] = "Exclude IPs",
            ["antibrute.exclude.help"] = "Net mask syntax",
            ["antibrute.maxQueuePerIp"] = "Max queued per IP",
            ["antibrute.maxQueuePerAccount"] = "Max queued per account",
            ["antibrute.maxQueueGlobal"] = "Max queued globally",
            ["antibrute.seconds"] = "seconds",
            ["antibrute.attempts"] = "attempts",
            ["antibrute.hours"] = "hours",
        });
        extensions.RegisterTranslations(Metadata.Id, "zh", new Dictionary<string, string>
        {
            ["antibrute.description"] = "每次登录尝试后逐步增加等待时间。",
            ["antibrute.increment"] = "递增时长",
            ["antibrute.increment.help"] = "每次登录失败后需要额外等待的时间",
            ["antibrute.max"] = "最大延迟",
            ["antibrute.max.help"] = "允许下一次登录前的最大等待秒数",
            ["antibrute.blockAfter"] = "达到次数后封禁 IP",
            ["antibrute.blockAfter.help"] = "不包含本机地址",
            ["antibrute.blockForHours"] = "封禁时长",
            ["antibrute.exclude"] = "排除 IP",
            ["antibrute.exclude.help"] = "使用掩码语法",
            ["antibrute.maxQueuePerIp"] = "每个 IP 最大排队数",
            ["antibrute.maxQueuePerAccount"] = "每个账号最大排队数",
            ["antibrute.maxQueueGlobal"] = "全局最大排队数",
            ["antibrute.seconds"] = "秒",
            ["antibrute.attempts"] = "次",
            ["antibrute.hours"] = "小时",
        });
    }

    public override Task InitializeAsync(PluginContext context, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public override Task UnloadAsync(CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}
