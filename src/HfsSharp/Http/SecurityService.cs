using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>
/// Composes the phase-2 security features and exposes their admin APIs. This is
/// the C# replacement for HFS's block.ts, ips.ts, connections.ts, geo.ts and the
/// antibrute plugin.
/// </summary>
public sealed class SecurityService
{
    private readonly HfsConfigService _config;
    private readonly GeoIpFilter _geo;

    public SecurityService(
        HfsConfigService config,
        EventBus events,
        AccountService accounts,
        HfsStore store,
        string? geoDatabasePath = null,
        Func<DateTimeOffset>? now = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        ArgumentNullException.ThrowIfNull(accounts);
        Blocks = new BlockingRules(config);
        Ips = new IpTrackingService(config, store);
        Connections = new ConnectionMonitor(events);
        _geo = new GeoIpFilter(config, geoDatabasePath);
        AntiBrute = new AntiBruteForceService(config, events, Blocks, accounts, now);
    }

    public BlockingRules Blocks { get; }
    public IpTrackingService Ips { get; }
    public ConnectionMonitor Connections { get; }
    public AntiBruteForceService AntiBrute { get; }
    public GeoIpFilter Geo => _geo;
    public bool HasGeoDatabase => _geo.HasDatabase;

    public void ConfigureHooks(PipelineHooks hooks)
    {
        hooks.BlockFilter = (_, state) => Blocks.IsBlocked(state.ClientIp);
        hooks.ConnectionOpened = (context, state) => Connections.Open(context, state);
        hooks.ConnectionClosed = (context, _) => Connections.Close(context);
        hooks.GeoFilter = GeoFilterAsync;
        hooks.TrackIps = (context, state) => Ips.Begin(context, state);
        hooks.TrackIpsComplete = (context, state) => Ips.Complete(context, state);
    }

    public async Task<string?> GeoFilterAsync(HttpContext context, HfsRequestState state)
    {
        var country = _geo.Classify(context, state);
        if (!string.IsNullOrEmpty(country))
            Connections.SetCountry(context, country);
        if (state.GeoBlocked)
            Connections.Abort(context, "geo-filter");
        await Task.CompletedTask.ConfigureAwait(false);
        return string.IsNullOrEmpty(country) ? null : country;
    }

    public void Register(ApiDispatcher api)
    {
        api.RegisterAdminJson("get_block", (_, state, _) =>
        {
            return Task.FromResult<JsonNode?>(SerializeBlocks());
        });
        api.RegisterAdminJson("add_block", (_, state, parameters) =>
        {
            var ip = GetString(parameters, "ip");
            if (string.IsNullOrWhiteSpace(ip))
                throw new ApiException(HfsUris.HttpBadRequest, "ip required");
            var comment = GetString(parameters, "comment");
            DateTimeOffset? expire = null;
            if (DateTimeOffset.TryParse(GetString(parameters, "expire"), CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var parsed))
                expire = parsed;
            var rule = new BlockRule(ip, comment, expire);
            Blocks.Add(rule);
            return Task.FromResult<JsonNode?>(SerializeRule(rule));
        });
        api.RegisterAdminJson("get_ips", (_, state, _) =>
        {
            var list = new JsonArray();
            foreach (var (ip, record) in Ips.List())
            {
                list.Add((JsonNode)new JsonObject
                {
                    ["ip"] = ip,
                    ["ts"] = record.Ts.ToString("o", CultureInfo.InvariantCulture),
                    ["country"] = record.Country,
                    ["served"] = record.Served,
                    ["failed"] = record.Failed,
                });
            }
            return Task.FromResult<JsonNode?>(new JsonObject { ["list"] = list });
        });
        api.RegisterAdminJson("delete_ips", (_, state, parameters) =>
        {
            var ip = GetString(parameters, "ip");
            if (!string.IsNullOrEmpty(ip))
            {
                if (!Ips.Delete(ip))
                    throw new ApiException(HfsUris.HttpNotFound);
                return Task.FromResult<JsonNode?>(new JsonObject());
            }
            var tsText = GetString(parameters, "ts");
            if (!string.IsNullOrEmpty(tsText)
                && DateTimeOffset.TryParse(tsText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var ts))
                return Task.FromResult<JsonNode?>(new JsonObject { ["n"] = Ips.DeleteBefore(ts) });
            throw new ApiException(HfsUris.HttpBadRequest);
        });
        api.RegisterAdminJson("reset_ips", (_, state, _) =>
        {
            return Task.FromResult<JsonNode?>(new JsonObject { ["n"] = Ips.Clear() });
        });
    }

    private JsonObject SerializeBlocks()
    {
        var array = new JsonArray();
        foreach (var rule in Blocks.Rules)
            array.Add((JsonNode)SerializeRule(rule));
        return new JsonObject { ["list"] = array };
    }

    private static JsonObject SerializeRule(BlockRule rule)
    {
        var result = new JsonObject
        {
            ["ip"] = rule.Ip,
            ["comment"] = rule.Comment,
            ["disabled"] = rule.Disabled,
        };
        if (rule.Expire is { } expire)
            result["expire"] = expire.ToString("o", CultureInfo.InvariantCulture);
        return result;
    }

    private static string? GetString(JsonObject parameters, string name) =>
        parameters.TryGetPropertyValue(name, out var node) && node is JsonValue value
        && value.TryGetValue<string>(out var text) ? text : null;

    private static bool GetBool(JsonObject parameters, string name) =>
        parameters.TryGetPropertyValue(name, out var node) && node is JsonValue value
        && value.TryGetValue<bool>(out var result) && result;

    private static int? GetInt(JsonObject parameters, string name)
    {
        if (!parameters.TryGetPropertyValue(name, out var node) || node is not JsonValue value)
            return null;
        if (value.TryGetValue<int>(out var number))
            return number;
        if (value.TryGetValue<string>(out var text) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }
}
