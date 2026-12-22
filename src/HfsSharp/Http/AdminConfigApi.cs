using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Config;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>Port state returned after a random-port (0) configuration change.</summary>
public sealed record ConfigPortStatus(
    bool HttpListening,
    bool HttpsListening,
    int HttpPort,
    int HttpsPort,
    string? CertificateError = null)
{
    public static ConfigPortStatus FromHost(HfsHost? host, HfsConfig config)
    {
        var httpListening = false;
        var httpPort = config.Port;
        foreach (var address in host?.Addresses ?? [])
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)
                || !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
                continue;
            httpListening = true;
            httpPort = uri.Port;
            break;
        }
        var httpsPort = host?.HttpsPort ?? config.HttpsPort;
        return new ConfigPortStatus(httpListening, host?.HttpsPort is not null, httpPort, httpsPort, host?.CertificateError);
    }

    public JsonObject ToJson(HfsConfig config) => new()
    {
        ["http"] = new JsonObject
        {
            ["listening"] = HttpListening,
            ["port"] = HttpPort,
            ["configuredPort"] = config.Port,
        },
        ["https"] = new JsonObject
        {
            ["listening"] = HttpsListening,
            ["port"] = HttpsPort,
            ["configuredPort"] = config.HttpsPort,
        },
        ["certificateError"] = CertificateError,
    };
}

/// <summary>
/// Admin configuration APIs ported from HFS adminApis.ts. The configuration
/// snapshot is stored in BLite; its textual form is JSON rather than YAML.
/// </summary>
public sealed class AdminConfigApi
{
    private readonly HfsConfigService _config;
    private readonly string _configPath;
    private readonly Func<string> _customHtmlText;

    /// <summary>Live port state; injected after host startup for random-port changes.</summary>
    public Func<ConfigPortStatus>? PortStatus { get; set; }

    public AdminConfigApi(HfsConfigService config, string configPath, Func<string>? customHtmlText = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        _configPath = Path.GetFullPath(configPath);
        _customHtmlText = customHtmlText ?? (() => "");
    }

    public void Register(ApiDispatcher api)
    {
        ArgumentNullException.ThrowIfNull(api);
        api.RegisterAdminJson("get_config", GetConfigAsync);
        api.RegisterAdminJson("set_config", SetConfigAsync);
        api.RegisterAdminJson("get_config_text", GetConfigTextAsync);
        api.RegisterAdminJson("set_config_text", SetConfigTextAsync);
    }

    private Task<JsonNode?> GetConfigAsync(HttpContext context, HfsRequestState state, JsonObject p)
    {
        IReadOnlyList<string>? omit = p["omit"] is null ? null : ApiParams.StringArray(p, "omit");
        IReadOnlyList<string>? only = p["only"] is null ? null : ApiParams.StringArray(p, "only");
        var values = _config.GetWholeConfig(omit, only);
        var result = new JsonObject();
        foreach (var (key, value) in values)
            result[key] = value.ValueKind is JsonValueKind.Undefined ? null : JsonNode.Parse(value.GetRawText());
        return Task.FromResult<JsonNode?>(result);
    }

    private async Task<JsonNode?> SetConfigAsync(HttpContext context, HfsRequestState state, JsonObject p)
    {
        ApiParams.AssertTypes(p, "object", "values");
        if (p["values"] is not JsonObject values)
            throw new ApiException(HfsUris.HttpBadRequest, "bad values");
        var converted = new Dictionary<string, JsonElement?>(StringComparer.Ordinal);
        foreach (var (key, node) in values)
            converted[key] = node is null ? null : JsonDocument.Parse(node.ToJsonString()).RootElement.Clone();

        try
        {
            _config.SetValues(converted);
        }
        catch (ConfigException ex)
        {
            throw new ApiException(HfsUris.HttpBadRequest, ex.Message);
        }

        var randomHttp = IsZero(converted, "port");
        var randomHttps = IsZero(converted, "https_port");
        if (randomHttp || randomHttps)
        {
            var status = await WaitForPortsAsync(randomHttp, randomHttps, context.RequestAborted).ConfigureAwait(false);
            return status.ToJson(_config.Current);
        }
        return new JsonObject();
    }

    private Task<JsonNode?> GetConfigTextAsync(HttpContext context, HfsRequestState state, JsonObject p)
    {
        var relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), _configPath);
        var text = JsonSerializer.Serialize(_config.Current, HfsJsonContext.Default.HfsConfig);
        return Task.FromResult<JsonNode?>(new JsonObject
        {
            ["path"] = relative,
            ["fullPath"] = _configPath,
            ["text"] = text,
            ["customHtml"] = _customHtmlText(),
        });
    }

    private Task<JsonNode?> SetConfigTextAsync(HttpContext context, HfsRequestState state, JsonObject p)
    {
        ApiParams.AssertTypes(p, "string", "text");
        var text = ApiParams.String(p, "text");
        HfsConfig loaded;
        try
        {
            loaded = JsonSerializer.Deserialize(text, HfsJsonContext.Default.HfsConfig)
                ?? throw new JsonException("empty configuration");
        }
        catch (JsonException ex)
        {
            throw new ApiException(HfsUris.HttpBadRequest, "invalid config text: " + ex.Message);
        }
        try
        {
            _config.Update(_ => loaded);
        }
        catch (ConfigException ex)
        {
            throw new ApiException(HfsUris.HttpBadRequest, ex.Message);
        }
        return Task.FromResult<JsonNode?>(new JsonObject());
    }

    private async Task<ConfigPortStatus> WaitForPortsAsync(
        bool http, bool https, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var status = PortStatus?.Invoke()
                ?? throw new ApiException(HfsUris.HttpServerError, "something went wrong changing ports");
            if ((!http || status.HttpListening) && (!https || status.HttpsListening))
                return status;
            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }
        throw new ApiException(HfsUris.HttpServerError, "something went wrong changing ports");
    }

    private static bool IsZero(IReadOnlyDictionary<string, JsonElement?> values, string key) =>
        values.TryGetValue(key, out var value)
        && value is { ValueKind: JsonValueKind.Number } element
        && element.TryGetInt32(out var number) && number == 0;
}
