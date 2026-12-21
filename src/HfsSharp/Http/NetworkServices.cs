using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace HfsSharp.Http;

/// <summary>
/// HFS-compatible NAT snapshot. Mirrors the shape returned by src/nat.ts getNatInfo().
/// </summary>
public sealed record NatInfo(
    bool Upnp,
    string? LocalIp,
    string? GatewayIp,
    string? ExternalIp,
    JsonNode? Mapped,
    bool Mapped80,
    int? InternalPort,
    int? ExternalPort,
    string Proto);

/// <summary>
/// Result of a UPnP port mapping attempt carrying an HFS-compatible status code.
/// </summary>
public sealed record PortMappingResult(bool Success, int StatusCode, string Message)
{
    public static PortMappingResult Ok() => new(true, 0, "");

    public static PortMappingResult Fail(int statusCode, string message) => new(false, statusCode, message);
}

/// <summary>
/// NAT and public-IP discovery. The default placeholder performs no network I/O.
/// </summary>
public interface INatService
{
    /// <summary>Returns the current NAT/UPnP snapshot.</summary>
    Task<NatInfo> GetInfoAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns the externally visible IP addresses.</summary>
    Task<IReadOnlyList<string>> GetPublicIpsAsync(CancellationToken cancellationToken = default);

    /// <summary>Creates or removes an HFS-owned UPnP mapping.</summary>
    Task<PortMappingResult> MapPortAsync(int? external, int? internalPort, CancellationToken cancellationToken = default);
}

/// <summary>
/// Default no-network NAT service. Reports UPnP unavailable and no public IPs.
/// </summary>
public sealed class PlaceholderNatService : INatService
{
    private static readonly NatInfo Empty = new(
        Upnp: false,
        LocalIp: null,
        GatewayIp: null,
        ExternalIp: null,
        Mapped: null,
        Mapped80: false,
        InternalPort: null,
        ExternalPort: null,
        Proto: "");

    public Task<NatInfo> GetInfoAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Empty);

    public Task<IReadOnlyList<string>> GetPublicIpsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public Task<PortMappingResult> MapPortAsync(
        int? external,
        int? internalPort,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(PortMappingResult.Fail(HfsUris.HttpServiceUnavailable, "upnp failed"));
}

/// <summary>
/// Result of checking that a domain points at this server.
/// </summary>
public sealed record DomainCheckResult(bool Success, int StatusCode, string Message, IReadOnlyList<string> Ips)
{
    public static DomainCheckResult Ok(IReadOnlyList<string> ips) => new(true, 0, "", ips);

    public static DomainCheckResult Fail(int statusCode, string message) => new(false, statusCode, message, []);
}

/// <summary>
/// Domain resolution check used by check_domain. Implementations may inject custom DNS logic.
/// </summary>
public interface IDomainCheckService
{
    /// <summary>
    /// Checks <paramref name="domain"/> against <paramref name="publicIps"/>.
    /// Failures carry the HFS status code and message expected by the admin UI.
    /// </summary>
    Task<DomainCheckResult> CheckDomainAsync(
        string domain,
        IReadOnlyList<string> publicIps,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default no-network domain check. Reports HFS's failed-dependency error.
/// </summary>
public sealed class PlaceholderDomainCheckService : IDomainCheckService
{
    public Task<DomainCheckResult> CheckDomainAsync(
        string domain,
        IReadOnlyList<string> publicIps,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(DomainCheckResult.Fail(HfsUris.HttpFailedDependency, "domain not working"));
}

/// <summary>
/// One external self-check result, matching src/selfCheck.ts.
/// </summary>
public sealed record SelfCheckResult(bool Success, string Service, string Url);

/// <summary>
/// Server reachability self-check used by the self_check API.
/// </summary>
public interface ISelfCheckService
{
    /// <summary>Checks a single explicit URL.</summary>
    Task<SelfCheckResult?> CheckUrlAsync(string url, CancellationToken cancellationToken = default);

    /// <summary>Checks the server through public entry points derived from NAT info.</summary>
    Task<IReadOnlyList<SelfCheckResult>> CheckPublicAsync(
        IReadOnlyList<string> publicIps,
        NatInfo nat,
        string proto,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default no-network self-check. Returns no results so the API maps them to 503.
/// </summary>
public sealed class PlaceholderSelfCheckService : ISelfCheckService
{
    public Task<SelfCheckResult?> CheckUrlAsync(string url, CancellationToken cancellationToken = default) =>
        Task.FromResult<SelfCheckResult?>(null);

    public Task<IReadOnlyList<SelfCheckResult>> CheckPublicAsync(
        IReadOnlyList<string> publicIps,
        NatInfo nat,
        string proto,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SelfCheckResult>>([]);
}

/// <summary>
/// Last dynamic-DNS update attempt, matching src/ddns.ts DynamicDnsResult.
/// </summary>
public sealed record DynamicDnsResult(string Timestamp, string Error, string Url);

/// <summary>
/// Stream of dynamic-DNS update results. The stream stays open for live updates.
/// </summary>
public interface IDynamicDnsService
{
    /// <summary>Most recent result, if any; sent immediately to new subscribers.</summary>
    DynamicDnsResult? LastResult { get; }

    /// <summary>Subscribes to current and future update results.</summary>
    IAsyncEnumerable<DynamicDnsResult> SubscribeAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Default no-network DDNS service exposing one stable placeholder result.
/// </summary>
public sealed class PlaceholderDynamicDnsService : IDynamicDnsService
{
    public DynamicDnsResult? LastResult { get; } = new(
        Timestamp: DateTimeOffset.UtcNow.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        Error: "dynamic DNS not configured",
        Url: "");

    public async IAsyncEnumerable<DynamicDnsResult> SubscribeAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (LastResult is { } last)
            yield return last;
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}
