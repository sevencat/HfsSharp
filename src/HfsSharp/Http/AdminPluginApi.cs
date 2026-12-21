using System.Text.Json.Nodes;
using HfsSharp.Foundation;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>
/// Admin APIs for plugin management. In this build they delegate to an injected
/// <see cref="IPluginService"/> placeholder so the admin UI gets stable empty lists
/// and explicit "not enabled" responses instead of missing-handler errors.
/// </summary>
public sealed class AdminPluginApi
{
    private readonly IPluginService _plugins;

    public AdminPluginApi(IPluginService plugins) =>
        _plugins = plugins ?? throw new ArgumentNullException(nameof(plugins));

    public void Register(ApiDispatcher api)
    {
        ArgumentNullException.ThrowIfNull(api);
        api.RegisterAdminJson("get_plugin_status", GetPluginStatusAsync);
        api.RegisterSse<JsonObject>("get_plugins", GetPlugins, admin: true);
        api.RegisterSse<JsonObject>("get_plugin_updates", GetPluginUpdates, admin: true);
        api.RegisterSse<JsonObject>("get_online_plugins", GetOnlinePlugins, admin: true);
        api.RegisterSse<JsonObject>("get_plugin_log", GetPluginLog, admin: true);
        api.RegisterAdminJson("get_plugin", GetPluginAsync);
        api.RegisterAdminJson("start_plugin", StartPluginAsync);
        api.RegisterAdminJson("stop_plugin", StopPluginAsync);
        api.RegisterAdminJson("set_plugin", SetPluginAsync);
        api.RegisterAdminJson("download_plugin", DownloadPluginAsync);
        api.RegisterAdminJson("update_plugin", UpdatePluginAsync);
        api.RegisterAdminJson("uninstall_plugin", UninstallPluginAsync);
    }

    private Task<JsonNode?> GetPluginStatusAsync(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters)
    {
        var status = _plugins.GetStatus();
        return Task.FromResult<JsonNode?>(StatusJson(status));
    }

    private SendList<JsonObject> GetPlugins(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters)
    {
        var skipInitial = ApiParams.Bool(parameters, "skipInitial");
        return CreateList(
            _plugins.GetStatus(),
            skipInitial ? [] : _plugins.ListInstalled());
    }

    private SendList<JsonObject> GetPluginUpdates(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters)
    {
        var skipInitial = ApiParams.Bool(parameters, "skipInitial");
        return CreateList(
            _plugins.GetStatus(),
            skipInitial ? [] : _plugins.ListUpdates());
    }

    private SendList<JsonObject> GetOnlinePlugins(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters)
    {
        ApiParams.AssertTypes(parameters, "string_undefined", "text");
        var skipInitial = ApiParams.Bool(parameters, "skipInitial");
        var text = NullIfEmpty(ApiParams.String(parameters, "text"));
        var status = _plugins.GetStatus();
        var rows = skipInitial ? [] : _plugins.ListOnline(text);
        var list = CreateList(status, rows);
        var props = StatusJson(status);
        props["updatedAt"] = null;
        props["refreshing"] = false;
        list.Props(props);
        return list;
    }

    private SendList<JsonObject> GetPluginLog(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters)
    {
        var id = RequireId(parameters);
        var skipInitial = ApiParams.Bool(parameters, "skipInitial");
        return CreateList(
            _plugins.GetStatus(),
            skipInitial ? [] : _plugins.GetLog(id));
    }

    private Task<JsonNode?> GetPluginAsync(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters)
    {
        var id = RequireId(parameters);
        return Task.FromResult<JsonNode?>(_plugins.GetPlugin(id));
    }

    private Task<JsonNode?> StartPluginAsync(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters) =>
        RunAsync(() => _plugins.StartAsync(RequireId(parameters), context.RequestAborted));

    private Task<JsonNode?> StopPluginAsync(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters) =>
        RunAsync(() => _plugins.StopAsync(RequireId(parameters), context.RequestAborted));

    private Task<JsonNode?> SetPluginAsync(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters)
    {
        var id = RequireId(parameters);
        ApiParams.AssertTypes(parameters, "boolean_undefined", "enabled");
        ApiParams.AssertTypes(parameters, "object_undefined", "config");
        bool? enabled = null;
        if (parameters.TryGetPropertyValue("enabled", out var enabledNode)
            && enabledNode is JsonValue enabledValue
            && enabledValue.TryGetValue<bool>(out var parsedEnabled))
            enabled = parsedEnabled;
        JsonObject? config = null;
        if (parameters.TryGetPropertyValue("config", out var configNode) && configNode is JsonObject configObject)
            config = configObject;
        return RunAsync(() => _plugins.SetAsync(id, enabled, config, context.RequestAborted));
    }

    private Task<JsonNode?> DownloadPluginAsync(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters)
    {
        var id = RequireId(parameters);
        ApiParams.AssertTypes(parameters, "string_undefined", "branch");
        ApiParams.AssertTypes(parameters, "boolean_undefined", "stop");
        var branch = NullIfEmpty(ApiParams.String(parameters, "branch"));
        var stop = ApiParams.Bool(parameters, "stop");
        return RunAsync(() => _plugins.DownloadAsync(id, branch, stop, context.RequestAborted));
    }

    private Task<JsonNode?> UpdatePluginAsync(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters) =>
        RunAsync(() => _plugins.UpdateAsync(RequireId(parameters), context.RequestAborted));

    private Task<JsonNode?> UninstallPluginAsync(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters)
    {
        var id = RequireId(parameters);
        ApiParams.AssertTypes(parameters, "boolean_undefined", "deleteConfig");
        var deleteConfig = ApiParams.Bool(parameters, "deleteConfig");
        return RunAsync(() => _plugins.UninstallAsync(id, deleteConfig, context.RequestAborted));
    }

    private static SendList<JsonObject> CreateList(PluginStatusInfo status, IReadOnlyList<JsonObject> rows)
    {
        var props = StatusJson(status);
        return new SendList<JsonObject>(new SendListOptions<JsonObject>
        {
            BufferTime = TimeSpan.FromMilliseconds(10),
            DoAtStart = list =>
            {
                list.Props(props);
                foreach (var row in rows)
                    list.Add(row);
                if (!status.Enabled)
                    list.Error(status.Message);
                list.Ready();
            },
        });
    }

    private static async Task<JsonNode?> RunAsync(Func<Task<JsonObject>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (PluginDisabledException error)
        {
            throw new ApiException(HfsUris.HttpServiceUnavailable, error.Message);
        }
    }

    private static JsonObject StatusJson(PluginStatusInfo status) => new()
    {
        ["enabled"] = status.Enabled,
        ["message"] = status.Message,
        ["installed"] = status.Installed,
        ["updates"] = status.Updates,
    };

    private static string RequireId(JsonObject parameters)
    {
        ApiParams.AssertTypes(parameters, "string", "id");
        var id = ApiParams.RequireString(parameters, "id");
        if (string.IsNullOrEmpty(id))
            throw new ApiException(HfsUris.HttpBadRequest, "bad id");
        return id;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
