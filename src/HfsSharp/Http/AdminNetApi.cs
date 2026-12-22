using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>
/// Admin APIs for NAT, public IPs, domain checks, UPnP mapping, self-checks and DDNS status.
/// Mirrors HFS src/api.net.ts and src/ddns.ts. All backend capabilities are injected so
/// the default build performs no external network access.
/// </summary>
public sealed class AdminNetApi
{
    private readonly INatService _nat;
    private readonly IDomainCheckService _domains;
    private readonly ISelfCheckService _selfCheck;
    private readonly IDynamicDnsService _ddns;
    private readonly OutboundProxyService? _outbound;

    public AdminNetApi(
        INatService nat,
        IDomainCheckService domains,
        ISelfCheckService selfCheck,
        IDynamicDnsService ddns,
        OutboundProxyService? outbound = null)
    {
        _nat = nat ?? throw new ArgumentNullException(nameof(nat));
        _domains = domains ?? throw new ArgumentNullException(nameof(domains));
        _selfCheck = selfCheck ?? throw new ArgumentNullException(nameof(selfCheck));
        _ddns = ddns ?? throw new ArgumentNullException(nameof(ddns));
        _outbound = outbound;
    }

    public void Register(ApiDispatcher api)
    {
        ArgumentNullException.ThrowIfNull(api);
        api.RegisterAdminJson("get_nat", GetNatAsync);
        api.RegisterAdminJson("get_public_ips", GetPublicIpsAsync);
        api.RegisterAdminJson("check_domain", CheckDomainAsync);
        api.RegisterAdminJson("map_port", MapPortAsync);
        api.RegisterAdminJson("self_check", SelfCheckAsync);
        api.RegisterAdminJson("get_outbound_proxy", GetOutboundProxyAsync);
        api.RegisterAdminJson("test_outbound_proxy", TestOutboundProxyAsync);
        api.RegisterEventStream("get_dynamic_dns_error",
            (context, _, _) => GetDynamicDnsErrorAsync(context.RequestAborted),
            admin: true);
    }

    private async Task<JsonNode?> GetNatAsync(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters)
    {
        var info = await _nat.GetInfoAsync(context.RequestAborted).ConfigureAwait(false);
        return ToJson(info);
    }

    private async Task<JsonNode?> GetPublicIpsAsync(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters)
    {
        var ips = await _nat.GetPublicIpsAsync(context.RequestAborted).ConfigureAwait(false);
        var result = new JsonArray();
        foreach (var ip in ips)
            result.Add((JsonNode?)JsonValue.Create(ip));
        return result;
    }

    private async Task<JsonNode?> CheckDomainAsync(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters)
    {
        ApiParams.AssertTypes(parameters, "string", "domain");
        var domain = ApiParams.RequireString(parameters, "domain");
        var publicIps = await _nat.GetPublicIpsAsync(context.RequestAborted).ConfigureAwait(false);
        var result = await _domains.CheckDomainAsync(domain, publicIps, context.RequestAborted).ConfigureAwait(false);
        if (!result.Success)
            throw new ApiException(result.StatusCode, result.Message);
        return new JsonObject();
    }

    private async Task<JsonNode?> MapPortAsync(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters)
    {
        ApiParams.AssertTypes(parameters, "number_undefined", "external", "internal");
        var external = ApiParams.OptionalInt(parameters, "external");
        var requestedInternal = ApiParams.OptionalInt(parameters, "internal");

        var nat = await _nat.GetInfoAsync(context.RequestAborted).ConfigureAwait(false);
        if (!nat.Upnp)
            throw new ApiException(HfsUris.HttpServiceUnavailable, "upnp failed");
        if (nat.InternalPort is null)
            throw new ApiException(HfsUris.HttpFailedDependency, "no internal port");

        var mappingInternal = requestedInternal ?? nat.InternalPort;
        var result = await _nat.MapPortAsync(external, mappingInternal, context.RequestAborted).ConfigureAwait(false);
        if (!result.Success)
            throw new ApiException(result.StatusCode, result.Message);
        return new JsonObject();
    }

    private async Task<JsonNode?> SelfCheckAsync(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters)
    {
        ApiParams.AssertTypes(parameters, "string_undefined", "url");
        var url = NullIfEmpty(ApiParams.String(parameters, "url"));
        if (url is not null)
        {
            var single = await _selfCheck.CheckUrlAsync(url, context.RequestAborted).ConfigureAwait(false);
            if (single is null)
                throw new ApiException(HfsUris.HttpServiceUnavailable);
            return ToJson(single);
        }

        var publicIps = await _nat.GetPublicIpsAsync(context.RequestAborted).ConfigureAwait(false);
        if (publicIps.Count == 0)
            throw new ApiException(HfsUris.HttpFailedDependency, "cannot detect public ip");
        var nat = await _nat.GetInfoAsync(context.RequestAborted).ConfigureAwait(false);
        if (nat.InternalPort is null)
            throw new ApiException(HfsUris.HttpFailedDependency, "no internal port");

        var proto = string.IsNullOrEmpty(nat.Proto) ? "http" : nat.Proto;
        var results = await _selfCheck.CheckPublicAsync(publicIps, nat, proto, context.RequestAborted).ConfigureAwait(false);
        if (results.Count == 0)
            throw new ApiException(HfsUris.HttpServiceUnavailable);

        var array = new JsonArray();
        foreach (var item in results)
            array.Add((JsonNode?)ToJson(item));
        return array;
    }

    private Task<JsonNode?> GetOutboundProxyAsync(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters)
    {
        if (_outbound is null)
            throw new ApiException(HfsUris.HttpServiceUnavailable, "outbound proxy diagnostics unavailable");
        var d = _outbound.GetDiagnostics();
        return Task.FromResult<JsonNode?>(new JsonObject
        {
            ["proxy"] = d.Proxy,
            ["proxyHost"] = d.ProxyHost,
            ["proxyScheme"] = d.ProxyScheme,
            ["proxyConfigured"] = d.ProxyConfigured,
            ["proxyValid"] = d.ProxyValid,
            ["proxyError"] = d.ProxyError,
            ["outboundInterface"] = d.OutboundInterface,
            ["interfaceValid"] = d.InterfaceValid,
            ["interfaceError"] = d.InterfaceError,
            ["fromWindows"] = d.FromWindows,
        });
    }

    private async Task<JsonNode?> TestOutboundProxyAsync(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters)
    {
        if (_outbound is null)
            throw new ApiException(HfsUris.HttpServiceUnavailable, "outbound proxy diagnostics unavailable");
        ApiParams.AssertTypes(parameters, "string_undefined", "url");
        var url = NullIfEmpty(ApiParams.String(parameters, "url"));
        var result = await _outbound.TestAsync(url, context.RequestAborted).ConfigureAwait(false);
        return new JsonObject
        {
            ["success"] = result.Success,
            ["url"] = result.Url,
            ["status"] = result.StatusCode,
            ["elapsedMs"] = result.ElapsedMs,
            ["error"] = result.Error,
        };
    }

    private async IAsyncEnumerable<JsonObject> GetDynamicDnsErrorAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var item in _ddns.SubscribeAsync(cancellationToken)
                           .WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return new JsonObject
            {
                ["ts"] = item.Timestamp,
                ["error"] = item.Error,
                ["url"] = item.Url,
            };
        }
    }

    private static JsonObject ToJson(NatInfo info)
    {
        var result = new JsonObject
        {
            ["upnp"] = info.Upnp,
            ["mapped80"] = info.Mapped80,
            ["proto"] = info.Proto,
        };
        AddIfNotEmpty(result, "localIp", info.LocalIp);
        AddIfNotEmpty(result, "gatewayIp", info.GatewayIp);
        AddIfNotEmpty(result, "externalIp", info.ExternalIp);
        if (info.Mapped is not null)
            result["mapped"] = info.Mapped.DeepClone();
        if (info.InternalPort is { } internalPort)
            result["internalPort"] = internalPort;
        if (info.ExternalPort is { } externalPort)
            result["externalPort"] = externalPort;
        return result;
    }

    private static JsonObject ToJson(SelfCheckResult result) => new()
    {
        ["success"] = result.Success,
        ["service"] = result.Service,
        ["url"] = result.Url,
    };

    private static void AddIfNotEmpty(JsonObject target, string name, string? value)
    {
        if (!string.IsNullOrEmpty(value))
            target[name] = value;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
