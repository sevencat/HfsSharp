using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using HfsSharp.Foundation;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>
/// Admin APIs for connection monitoring, traffic counters and network checks.
/// Mirrors HFS src/api.monitor.ts and the network helpers in src/adminApis.ts.
/// </summary>
public sealed class AdminMonitorApi
{
    private readonly SecurityService _security;
    private readonly EventBus _events;
    private readonly HfsStore _store;
    private readonly TimeSpan _statsInterval;

    public AdminMonitorApi(SecurityService security, EventBus events, HfsStore store, TimeSpan? statsInterval = null)
    {
        _security = security ?? throw new ArgumentNullException(nameof(security));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _statsInterval = statsInterval is { } interval && interval > TimeSpan.Zero
            ? interval
            : TimeSpan.FromSeconds(1);
    }

    public void Register(ApiDispatcher api)
    {
        ArgumentNullException.ThrowIfNull(api);
        api.RegisterSse<JsonObject>("get_connections", GetConnections, admin: true);
        api.RegisterEventStream("get_connection_stats",
            (context, state, parameters) => GetConnectionStatsAsync(context, state, parameters, context.RequestAborted),
            admin: true);
        api.RegisterAdminJson("disconnect", DisconnectAsync);
        api.RegisterAdminJson("clear_persistent", ClearPersistentAsync);
        api.RegisterAdminJson("ip_country", IpCountryAsync);
        api.RegisterAdminJson("is_ip_blocked", IsIpBlockedAsync);
        api.RegisterAdminJson("validate_net_mask", ValidateNetMaskAsync);
    }

    private SendList<JsonObject> GetConnections(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        var monitor = _security.Connections;
        Action? off = null;
        return new SendList<JsonObject>(new SendListOptions<JsonObject>
        {
            BufferTime = TimeSpan.FromMilliseconds(10),
            DoAtStart = list =>
            {
                list.Props(new JsonObject { ["you"] = state.ClientIp });
                foreach (var info in monitor.List())
                    list.Add(ToJson(info));

                off = _events.Multi(new Dictionary<string, HfsEventHandler>(StringComparer.Ordinal)
                {
                    [ConnectionMonitor.ConnectionEvent] = (args, _) =>
                    {
                        if (args is ConnectionInfo info)
                            list.Add(ToJson(info));
                        return null;
                    },
                    [ConnectionMonitor.ConnectionClosedEvent] = (args, _) =>
                    {
                        if (args is ConnectionInfo info)
                            list.Remove(Address(info));
                        return null;
                    },
                    [ConnectionMonitor.ConnectionNewIpEvent] = (args, _) =>
                    {
                        if (args is ConnectionNewIpPayload payload)
                            list.Update(Address(payload.Info with { Ip = payload.OldIp }),
                                new JsonObject { ["ip"] = payload.Info.Ip });
                        return null;
                    },
                    [ConnectionMonitor.ConnectionUpdatedEvent] = (args, _) =>
                    {
                        if (args is ConnectionUpdatedPayload payload)
                            list.Update(Address(payload.Info), payload.Changes);
                        return null;
                    },
                });
                list.Ready();
            },
            OnEnd = _ => off?.Invoke(),
        });
    }

    private async IAsyncEnumerable<JsonObject> GetConnectionStatsAsync(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            yield return BuildStats();
            try
            {
                await Task.Delay(_statsInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private JsonObject BuildStats()
    {
        var stats = _security.Connections.GetStats();
        return new JsonObject
        {
            ["outSpeedKb"] = 0,
            ["inSpeedKb"] = 0,
            ["sent_got"] = new JsonArray(
                (JsonNode?)ReadLongStat("totalSent"),
                (JsonNode?)ReadLongStat("totalGot"),
                (JsonNode?)ReadLongStat("totalGotSentResetTime")),
            ["connections"] = stats.Connections,
            ["ips"] = stats.Ips,
        };
    }

    private Task<JsonNode?> DisconnectAsync(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        ApiParams.AssertTypes(parameters, "string_undefined", "ip");
        ApiParams.AssertTypes(parameters, "number_undefined", "port");
        ApiParams.AssertTypes(parameters, "boolean_undefined", "allButLocalhost");
        var result = _security.Connections.Disconnect(
            NullIfEmpty(ApiParams.String(parameters, "ip", "")),
            ApiParams.OptionalInt(parameters, "port"),
            ApiParams.Bool(parameters, "allButLocalhost"),
            "manual disconnection");
        return Task.FromResult<JsonNode?>(new JsonObject { ["result"] = result });
    }

    private Task<JsonNode?> ClearPersistentAsync(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        var keys = ReadStringOrArray(parameters, "k");
        _store.SetString(HfsKeys.Stat("totalGotSentResetTime"),
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
        foreach (var key in keys)
            _store.Delete(key);
        return Task.FromResult<JsonNode?>(new JsonObject());
    }

    private Task<JsonNode?> IpCountryAsync(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        var ips = ApiParams.StringArray(parameters, "ips");
        if (ips.Count == 0)
            throw new ApiException(HfsUris.HttpBadRequest, "bad ips");
        var codes = new JsonArray();
        foreach (var ip in ips)
        {
            string? code = null;
            try { code = NullIfEmpty(_security.Geo.Lookup(ip)); }
            catch { }
            codes.Add((JsonNode?)JsonValue.Create(code ?? ""));
        }
        return Task.FromResult<JsonNode?>(new JsonObject { ["codes"] = codes });
    }

    private Task<JsonNode?> IsIpBlockedAsync(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        var ips = ApiParams.StringArray(parameters, "ips");
        if (ips.Count == 0)
            throw new ApiException(HfsUris.HttpBadRequest, "bad ips");
        var blocked = new JsonArray();
        foreach (var ip in ips)
            blocked.Add((JsonNode?)JsonValue.Create(_security.Blocks.IsBlocked(ip) ? 1 : 0));
        return Task.FromResult<JsonNode?>(new JsonObject { ["blocked"] = blocked });
    }

    private static Task<JsonNode?> ValidateNetMaskAsync(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        ApiParams.AssertTypes(parameters, "string", "mask");
        var valid = true;
        try { NetMatcher.Compile(ApiParams.RequireString(parameters, "mask")); }
        catch { valid = false; }
        return Task.FromResult<JsonNode?>(new JsonObject { ["result"] = valid });
    }

    private long ReadLongStat(string name)
    {
        var text = _store.GetString(HfsKeys.Stat(name));
        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    private static JsonObject ToJson(ConnectionInfo info)
    {
        var result = new JsonObject
        {
            ["id"] = info.Id,
            ["ip"] = info.Ip,
            ["port"] = info.Port,
            ["v"] = AddressFamily(info.Ip),
            ["got"] = 0,
            ["sent"] = 0,
            ["outSpeedKb"] = 0,
            ["inSpeedKb"] = 0,
            ["country"] = info.Country,
            ["started"] = info.Started.ToString("O", CultureInfo.InvariantCulture),
        };
        if (info.Secure)
            result["secure"] = true;
        result["user"] = info.User;
        result["agent"] = info.Agent;
        result["op"] = info.Op;
        result["path"] = info.Path;
        return result;
    }

    private static JsonObject Address(ConnectionInfo info) => new()
    {
        ["ip"] = info.Ip,
        ["port"] = info.Port,
    };

    private static int AddressFamily(string ip) =>
        IPAddress.TryParse(ip, out var address) && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? 6
            : 4;

    private static List<string> ReadStringOrArray(JsonObject parameters, string name)
    {
        if (!parameters.TryGetPropertyValue(name, out var node) || node is null)
            throw new ApiException(HfsUris.HttpBadRequest, "bad " + name);
        if (node is JsonValue value && value.TryGetValue<string>(out var single))
            return [single];
        if (node is JsonArray array)
        {
            var result = new List<string>(array.Count);
            foreach (var item in array)
            {
                if (item is not JsonValue itemValue || !itemValue.TryGetValue<string>(out var text))
                    throw new ApiException(HfsUris.HttpBadRequest, "bad " + name);
                result.Add(text);
            }
            return result;
        }
        throw new ApiException(HfsUris.HttpBadRequest, "bad " + name);
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
