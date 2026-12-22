using System.Text.Json.Nodes;

namespace HfsSharp.Http;

/// <summary>Stable messages used by the legacy plugin API placeholder.</summary>
public static class PluginServiceMessages
{
    public const string Disabled = "plugins are not enabled in this build";
}

/// <summary>Thrown by placeholder mutations so the API can map a stable, non-500 error.</summary>
public sealed class PluginDisabledException : Exception
{
    public PluginDisabledException() : base(PluginServiceMessages.Disabled) { }
}

public sealed record PluginStatusInfo(bool Enabled, string Message, int Installed);

/// <summary>
/// Legacy /~/api plugin surface. Runtime plugins are compiled into the assembly
/// through <c>PluginManifest</c>; there is no plugin directory, Node.js loader or
/// online repository. The default implementation exposes empty local collections.
/// </summary>
public interface IPluginService
{
    PluginStatusInfo GetStatus();

    IReadOnlyList<JsonObject> ListInstalled();

    IReadOnlyList<JsonObject> GetLog(string id);

    JsonObject GetPlugin(string id);

    Task<JsonObject> StartAsync(string id, CancellationToken cancellationToken = default);

    Task<JsonObject> StopAsync(string id, CancellationToken cancellationToken = default);

    Task<JsonObject> SetAsync(
        string id,
        bool? enabled,
        JsonObject? config,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Compatibility placeholder for the legacy plugin API. Local lists are empty;
/// mutations report a stable "plugins are not enabled" error instead of failing
/// with 500.
/// </summary>
public sealed class PlaceholderPluginService : IPluginService
{
    public PluginStatusInfo GetStatus() =>
        new(false, PluginServiceMessages.Disabled, 0);

    public IReadOnlyList<JsonObject> ListInstalled() => [];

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
}
