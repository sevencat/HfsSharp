using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>
/// Adapter for update checks. The current build ships a no-op implementation;
/// real GitHub/local update handling can be plugged in later.
/// </summary>
public interface IUpdateAdapter
{
    Task<JsonObject> CheckUpdateAsync(CancellationToken cancellationToken = default);
    Task<JsonObject> GetOtherVersionsAsync(CancellationToken cancellationToken = default);
    Task<JsonObject> UpdateAsync(string? tag, CancellationToken cancellationToken = default);
}

/// <summary>Explicit placeholder adapter: no updates are available or performed.</summary>
public sealed class NoopUpdateAdapter : IUpdateAdapter
{
    public Task<JsonObject> CheckUpdateAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new JsonObject { ["options"] = new JsonArray() });

    public Task<JsonObject> GetOtherVersionsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new JsonObject { ["options"] = new JsonArray() });

    public Task<JsonObject> UpdateAsync(string? tag, CancellationToken cancellationToken = default) =>
        Task.FromResult(new JsonObject());
}

/// <summary>
/// Admin APIs for custom HTML, server status and update-check placeholders.
/// </summary>
public sealed class AdminSystemApi
{
    private readonly HfsConfigService _config;
    private readonly AccountService _accounts;
    private readonly string _configPath;
    private readonly CustomHtmlService _customHtml;
    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;

    public Func<ConfigPortStatus> PortStatus { get; set; }
    public Func<IReadOnlyList<string>> Addresses { get; set; } = () => [];
    public IUpdateAdapter Updates { get; set; } = new NoopUpdateAdapter();
    public AcmeRenewalService? Renewal { get; set; }
    public ServerStatusService ServerStatus { get; }

    public AdminSystemApi(
        HfsConfigService config,
        AccountService accounts,
        string configPath,
        CustomHtmlService customHtml,
        ServerStatusService? serverStatus = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        _configPath = Path.GetFullPath(configPath);
        _customHtml = customHtml ?? throw new ArgumentNullException(nameof(customHtml));
        PortStatus = () => new ConfigPortStatus(false, false, config.Current.Port, config.Current.HttpsPort);
        ServerStatus = serverStatus ?? new ServerStatusService(config, () => PortStatus());
    }

    public void Register(ApiDispatcher api)
    {
        ArgumentNullException.ThrowIfNull(api);
        api.RegisterAdminJson("get_custom_html", GetCustomHtmlAsync);
        api.RegisterAdminJson("set_custom_html", SetCustomHtmlAsync);
        api.RegisterAdminJson("get_status", GetStatusAsync);
        api.RegisterAdminJson("check_update", CheckUpdateAsync);
        api.RegisterAdminJson("get_other_versions", GetOtherVersionsAsync);
        api.RegisterAdminJson("update", UpdateAsync);
        api.RegisterAdminJson("wait_project_info", WaitProjectInfoAsync);
    }

    private Task<JsonNode?> GetCustomHtmlAsync(HttpContext context, HfsRequestState state, JsonObject p)
    {
        var sections = new JsonObject();
        foreach (var name in CustomHtmlService.SectionNames)
            sections[name] = "";
        foreach (var (name, value) in _customHtml.GetSections())
            sections[name] = value;
        return Task.FromResult<JsonNode?>(new JsonObject
        {
            ["enabled"] = _customHtml.Enabled,
            ["sections"] = sections,
        });
    }

    private Task<JsonNode?> SetCustomHtmlAsync(HttpContext context, HfsRequestState state, JsonObject p)
    {
        ApiParams.AssertTypes(p, "object", "sections");
        if (p["sections"] is not JsonObject input)
            throw new ApiException(HfsUris.HttpBadRequest, "bad sections");
        var sections = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, node) in input)
        {
            if (node is null)
                continue;
            if (node is not JsonValue value || !value.TryGetValue<string>(out var text))
                throw new ApiException(HfsUris.HttpBadRequest, "bad section " + name);
            sections[name] = text;
        }
        _customHtml.SaveSections(sections);
        return Task.FromResult<JsonNode?>(new JsonObject());
    }

    private Task<JsonNode?> GetStatusAsync(HttpContext context, HfsRequestState state, JsonObject p)
    {
        var cfg = _config.Current;
        var ports = PortStatus().ToJson(cfg);
        var status = ServerStatus.GetStatus();
        var urls = ServerStatus.GetUrls(status);
        var ips = new JsonArray();
        foreach (var ip in ServerStatus.GetIps(includeExternal: false))
            ips.Add((JsonNode?)JsonValue.Create(ip));
        var roots = new JsonObject();
        foreach (var (mask, source) in cfg.Roots)
            roots[mask] = source;

        using var process = Process.GetCurrentProcess();
        return Task.FromResult<JsonNode?>(new JsonObject
        {
            ["started"] = _started.ToString("o", CultureInfo.InvariantCulture),
            ["build"] = BuildTimestamp(),
            ["version"] = HfsInfo.Version,
            ["apiVersion"] = 13.73,
            ["compatibleApiVersion"] = 1,
            ["http"] = status.Http.ToJson(),
            ["https"] = status.Https.ToJson(),
            ["certificateError"] = ports["certificateError"]?.DeepClone(),
            ["platform"] = PlatformName(),
            ["cwd"] = Directory.GetCurrentDirectory(),
            ["configFile"] = _configPath,
            ["urls"] = urls,
            ["ips"] = ips,
            ["connectionAddress"] = state.ClientIp,
            ["baseUrl"] = ServerStatus.GetBaseUrlOrDefault(status),
            ["roots"] = roots,
            ["anyAccountCanLoginAdmin"] = _accounts.AnyAccountCanLoginAdmin(),
            ["updatePossible"] = false,
            ["previousVersionAvailable"] = false,
            ["autoCheckUpdateResult"] = null,
            ["alerts"] = new JsonArray(),
            ["proxyDetected"] = state.WhenProxyDetected is not null,
            ["cloudflareDetected"] = false,
            ["ram"] = process.WorkingSet64,
            ["acmeRenewError"] = Renewal?.Error,
            ["blacklistedInstalledPlugins"] = new JsonArray(),
            ["frpDetected"] = false,
        });
    }

    private async Task<JsonNode?> CheckUpdateAsync(HttpContext context, HfsRequestState state, JsonObject p) =>
        await Updates.CheckUpdateAsync(context.RequestAborted).ConfigureAwait(false);

    private async Task<JsonNode?> GetOtherVersionsAsync(HttpContext context, HfsRequestState state, JsonObject p) =>
        await Updates.GetOtherVersionsAsync(context.RequestAborted).ConfigureAwait(false);

    private async Task<JsonNode?> UpdateAsync(HttpContext context, HfsRequestState state, JsonObject p)
    {
        ApiParams.AssertTypes(p, "string_undefined", "tag");
        return await Updates.UpdateAsync(ApiParams.String(p, "tag"), context.RequestAborted).ConfigureAwait(false);
    }

    private static Task<JsonNode?> WaitProjectInfoAsync(HttpContext context, HfsRequestState state, JsonObject p) =>
        Task.FromResult<JsonNode?>(new JsonObject());

    private static string PlatformName() =>
        OperatingSystem.IsWindows() ? "win32"
        : OperatingSystem.IsLinux() ? "linux"
        : OperatingSystem.IsMacOS() ? "darwin"
        : "unknown";

    private static string BuildTimestamp()
    {
        var path = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
            return File.GetCreationTimeUtc(path).ToString("o", CultureInfo.InvariantCulture);
        return DateTimeOffset.UnixEpoch.ToString("o", CultureInfo.InvariantCulture);
    }
}
