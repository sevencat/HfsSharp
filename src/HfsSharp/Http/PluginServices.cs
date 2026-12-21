using System.Text.Json.Nodes;

namespace HfsSharp.Http;

/// <summary>Stable messages used by the no-plugin placeholder build.</summary>
public static class PluginServiceMessages
{
    public const string Disabled = "plugins are not enabled in this build";
}

/// <summary>Thrown by placeholder mutations so the API can map a stable, non-500 error.</summary>
public sealed class PluginDisabledException : Exception
{
    public PluginDisabledException() : base(PluginServiceMessages.Disabled) { }
}

public sealed record PluginStatusInfo(bool Enabled, string Message, int Installed, int Updates);

/// <summary>
/// Replacement point for the future C# plugin system. The default implementation
/// exposes a stable disabled state and empty collections, with no runtime or I/O.
/// </summary>
public interface IPluginService
{
    PluginStatusInfo GetStatus();

    IReadOnlyList<JsonObject> ListInstalled();

    IReadOnlyList<JsonObject> ListUpdates();

    IReadOnlyList<JsonObject> ListOnline(string? text);

    IReadOnlyList<JsonObject> GetLog(string id);

    JsonObject GetPlugin(string id);

    Task<JsonObject> StartAsync(string id, CancellationToken cancellationToken = default);

    Task<JsonObject> StopAsync(string id, CancellationToken cancellationToken = default);

    Task<JsonObject> SetAsync(
        string id,
        bool? enabled,
        JsonObject? config,
        CancellationToken cancellationToken = default);

    Task<JsonObject> DownloadAsync(
        string id,
        string? branch,
        bool stop,
        CancellationToken cancellationToken = default);

    Task<JsonObject> UpdateAsync(string id, CancellationToken cancellationToken = default);

    Task<JsonObject> UninstallAsync(
        string id,
        bool deleteConfig,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// No-network plugin placeholder. Lists are empty; mutations report a stable
/// "plugins are not enabled" error instead of failing with 500.
/// </summary>
public sealed class PlaceholderPluginService : IPluginService
{
    public PluginStatusInfo GetStatus() =>
        new(false, PluginServiceMessages.Disabled, 0, 0);

    public IReadOnlyList<JsonObject> ListInstalled() => [];

    public IReadOnlyList<JsonObject> ListUpdates() => [];

    public IReadOnlyList<JsonObject> ListOnline(string? text) => [];

    public IReadOnlyList<JsonObject> GetLog(string id) => [];

    public JsonObject GetPlugin(string id) => new()
    {
        ["enabled"] = false,
        ["config"] = new JsonObject(),
        ["message"] = PluginServiceMessages.Disabled,
    };

    public Task<JsonObject> StartAsync(string id, CancellationToken cancellationToken = default) =>
        Task.FromException<JsonObject>(new PluginDisabledException());

    public Task<JsonObject> StopAsync(string id, CancellationToken cancellationToken = default) =>
        Task.FromException<JsonObject>(new PluginDisabledException());

    public Task<JsonObject> SetAsync(
        string id,
        bool? enabled,
        JsonObject? config,
        CancellationToken cancellationToken = default) =>
        Task.FromException<JsonObject>(new PluginDisabledException());

    public Task<JsonObject> DownloadAsync(
        string id,
        string? branch,
        bool stop,
        CancellationToken cancellationToken = default) =>
        Task.FromException<JsonObject>(new PluginDisabledException());

    public Task<JsonObject> UpdateAsync(string id, CancellationToken cancellationToken = default) =>
        Task.FromException<JsonObject>(new PluginDisabledException());

    public Task<JsonObject> UninstallAsync(
        string id,
        bool deleteConfig,
        CancellationToken cancellationToken = default) =>
        Task.FromException<JsonObject>(new PluginDisabledException());
}
