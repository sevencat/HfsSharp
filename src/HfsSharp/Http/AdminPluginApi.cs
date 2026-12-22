using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Plugins;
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
    private readonly PluginHost? _host;
    private readonly HfsConfigService? _config;

    public AdminPluginApi(IPluginService plugins, PluginHost? host = null, HfsConfigService? config = null)
    {
        _plugins = plugins ?? throw new ArgumentNullException(nameof(plugins));
        _host = host;
        _config = config;
    }

    public void Register(ApiDispatcher api)
    {
        ArgumentNullException.ThrowIfNull(api);
        api.RegisterAdminJson("get_plugin_status", GetPluginStatusAsync);
        api.RegisterAdminJson("get_plugin_schemas", GetPluginSchemasAsync);
        api.RegisterSse<JsonObject>("get_plugins", GetPlugins, admin: true);
        api.RegisterSse<JsonObject>("get_plugin_log", GetPluginLog, admin: true);
        api.RegisterAdminJson("get_plugin", GetPluginAsync);
        api.RegisterAdminJson("start_plugin", StartPluginAsync);
        api.RegisterAdminJson("stop_plugin", StopPluginAsync);
        api.RegisterAdminJson("set_plugin", SetPluginAsync);
    }

    private Task<JsonNode?> GetPluginStatusAsync(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters)
    {
        var status = _plugins.GetStatus();
        return Task.FromResult<JsonNode?>(StatusJson(status));
    }

    /// <summary>
    /// Read-only catalog of compiled-in plugin descriptors, config schemas, dialog
    /// metadata and language-resolved labels for the admin page.
    /// </summary>
    private Task<JsonNode?> GetPluginSchemasAsync(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters)
    {
        ApiParams.AssertTypes(parameters, "string_undefined", "lang");
        var lang = ApiParams.String(parameters, "lang");
        if (string.IsNullOrEmpty(lang))
            lang = "en";
        var list = new JsonArray();
        if (_host is not null)
            foreach (var descriptor in _host.GetDescriptors(lang))
                list.Add((JsonNode?)descriptor);
        var result = StatusJson(_plugins.GetStatus());
        result["list"] = list;
        return Task.FromResult<JsonNode?>(result);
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

    private async Task<JsonNode?> SetPluginAsync(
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

        if (_config is null)
            return await RunAsync(() => _plugins.SetAsync(id, enabled, config, context.RequestAborted))
                .ConfigureAwait(false);

        if (!PluginManifest.TryGet(id, out _))
            throw new ApiException(HfsUris.HttpNotFound, "unknown plugin");

        var values = new Dictionary<string, JsonElement?>();
        if (config is not null)
        {
            var all = new JsonObject();
            foreach (var (key, value) in _config.Current.PluginsConfig)
                all[key] = JsonNode.Parse(value.GetRawText());
            all[id] = config.DeepClone();
            values["plugins_config"] = ToElement(all);
        }
        if (enabled is not null)
        {
            var ids = _config.Current.EnablePlugins
                .Where(item => !string.Equals(item, id, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (enabled.Value)
                ids.Add(id);
            var array = new JsonArray();
            foreach (var item in ids)
                array.Add((JsonNode?)JsonValue.Create(item));
            values["enable_plugins"] = ToElement(array);
        }
        if (values.Count > 0)
            _config.SetValues(values);
        if (_host is not null)
            await _host.ReloadAsync(id, context.RequestAborted).ConfigureAwait(false);
        return new JsonObject { ["ok"] = true };
    }

    private static JsonElement ToElement(JsonNode node)
    {
        using var doc = JsonDocument.Parse(node.ToJsonString());
        return doc.RootElement.Clone();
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
    };

    private static string RequireId(JsonObject parameters)
    {
        ApiParams.AssertTypes(parameters, "string", "id");
        var id = ApiParams.RequireString(parameters, "id");
        if (string.IsNullOrEmpty(id))
            throw new ApiException(HfsUris.HttpBadRequest, "bad id");
        return id;
    }
}
