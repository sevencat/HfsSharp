using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace HfsSharp.Http;

/// <summary>Presents and cleans up an ACME dns-01 TXT challenge for one authorization domain.</summary>
public interface IAcmeDnsSolver
{
    Task<Func<CancellationToken, Task>> PresentAsync(
        string domain,
        string txtValue,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// DNS-01 support: certificate name normalization, CNAME/SOA resolution, TXT propagation
/// polling, and http-json1 provider dispatch. Ported from src/acmeDns.ts.
/// </summary>
public sealed class AcmeDnsSolver : IAcmeDnsSolver, IDisposable
{
    private static readonly Regex Label = new(
        @"^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$",
        RegexOptions.CultureInvariant);
    private const int DnsTimeoutMs = 3_000;
    private const int DnsTries = 2;

    private readonly AcmeDnsConfig _config;
    private readonly HttpJsonDnsProvider _provider;
    private readonly Func<string, ushort, CancellationToken, Task<IReadOnlyList<string>>> _query;
    private readonly TimeSpan _pollInterval;

    public AcmeDnsSolver(
        AcmeDnsConfig config,
        HttpClient? httpClient = null,
        Func<string, ushort, CancellationToken, Task<IReadOnlyList<string>>>? query = null,
        TimeSpan? pollInterval = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        var info = AcmeDnsCatalog.Providers.FirstOrDefault(p =>
            p.Id == config.Provider && p.ConfigVersion == config.ConfigVersion);
        if (info is null || !info.Available)
            throw new InvalidOperationException("DNS provider unavailable or incompatible; update HFS or reconfigure the provider");
        if (info.Fields.Keys.Any(key => string.IsNullOrEmpty(config.Credentials.GetValueOrDefault(key))))
            throw new InvalidOperationException("Enter the DNS provider credentials");
        var recipe = AcmeDnsCatalog.FindRecipe(config.Provider, config.ConfigVersion)
            ?? throw new InvalidOperationException("DNS provider unavailable or incompatible; update HFS or reconfigure the provider");
        var endpoint = recipe.Providers.First(p => p.Id == config.Provider).Endpoint;
        _provider = new HttpJsonDnsProvider(recipe, endpoint, httpClient);
        _query = query ?? ((name, qtype, ct) =>
            DnsUdpResolver.QueryTypeAsync(HfsCentralConfig.DnsServers, name, qtype,
                TimeSpan.FromMilliseconds(DnsTimeoutMs), DnsTries, ct));
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(2);
    }

    /// <summary>Normalizes and validates certificate names, adding the apex for wildcards.</summary>
    public static IReadOnlyList<string> CertificateNames(IReadOnlyList<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var idn = new IdnMapping { AllowUnassigned = true, UseStd3AsciiRules = true };
        var normalized = new List<string>();
        foreach (var raw in names)
        {
            var name = raw.Trim().TrimEnd('.').ToLowerInvariant();
            var wildcard = name.StartsWith("*.", StringComparison.Ordinal);
            var host = wildcard ? name[2..] : name;
            var isIp = IPAddress.TryParse(host, out _);
            string ascii;
            try { ascii = isIp ? host : idn.GetAscii(host).ToLowerInvariant(); }
            catch (ArgumentException) { throw new InvalidOperationException("Invalid certificate domain"); }
            if (ascii.Length == 0 || host.Contains('*', StringComparison.Ordinal)
                || (!isIp && (!ascii.Contains('.') || ascii.Length > 253
                    || ascii.Split('.').Any(part => !Label.IsMatch(part))))
                || wildcard && isIp)
                throw new InvalidOperationException("Invalid certificate domain");
            normalized.Add(wildcard ? "*." + ascii : ascii);
        }
        if (normalized.Count == 0)
            throw new InvalidOperationException("Enter a domain for the certificate");
        return normalized.Distinct(StringComparer.Ordinal).ToList();
    }

    public async Task<Func<CancellationToken, Task>> PresentAsync(
        string domain,
        string txtValue,
        CancellationToken cancellationToken = default)
    {
        var record = await BuildChallengeRecordAsync(domain, txtValue, cancellationToken).ConfigureAwait(false);
        var cleanup = await _provider.PresentAsync(record, _config.Credentials, cancellationToken).ConfigureAwait(false);
        var timeout = _provider.PropagationTimeout is { } seconds
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromMinutes(5);
        try
        {
            await WaitForRecordAsync(record, timeout, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            try { await cleanup(CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }
        return cleanup;
    }

    /// <summary>Resolves the validation name's CNAME chain and authoritative SOA zone.</summary>
    public async Task<DnsChallengeRecord> BuildChallengeRecordAsync(
        string domain,
        string value,
        CancellationToken cancellationToken = default)
    {
        var name = "_acme-challenge." + domain.TrimStart('*', '.');
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (;;)
        {
            if (!visited.Add(name) || visited.Count >= 16)
                throw new InvalidOperationException("DNS challenge CNAME loop");
            var aliases = await QueryIgnoringMissingAsync(name, 5, cancellationToken).ConfigureAwait(false);
            if (aliases.Count == 0)
                break;
            name = aliases[0].TrimEnd('.').ToLowerInvariant();
        }
        var zone = name;
        for (;;)
        {
            var soa = await QueryIgnoringMissingAsync(zone, 6, cancellationToken).ConfigureAwait(false);
            if (soa.Count > 0)
                break;
            var dot = zone.IndexOf('.');
            if (dot < 0)
                throw new InvalidOperationException("Cannot find the authoritative DNS zone");
            zone = zone[(dot + 1)..];
        }
        var relative = name.Length > zone.Length ? name[..(name.Length - zone.Length - 1)] : "";
        return new DnsChallengeRecord(name, zone, relative, value);
    }

    /// <summary>Polls the authoritative TXT record until the expected value appears.</summary>
    public async Task WaitForRecordAsync(
        DnsChallengeRecord record,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var until = DateTimeOffset.UtcNow + timeout;
        do
        {
            var values = await QueryIgnoringMissingAsync(record.Name, 16, cancellationToken).ConfigureAwait(false);
            if (values.Any(x => string.Equals(x, record.Value, StringComparison.Ordinal)))
                return;
            var delay = TimeSpan.FromMilliseconds(Math.Min(_pollInterval.TotalMilliseconds,
                Math.Max(0, (until - DateTimeOffset.UtcNow).TotalMilliseconds)));
            if (delay <= TimeSpan.Zero)
                break;
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        } while (DateTimeOffset.UtcNow < until);
        throw new TimeoutException("Timed out waiting for the DNS TXT record to propagate");
    }

    public void Dispose() => _provider.Dispose();

    private async Task<IReadOnlyList<string>> QueryIgnoringMissingAsync(
        string name, ushort qtype, CancellationToken cancellationToken)
    {
        try { return await _query(name, qtype, cancellationToken).ConfigureAwait(false); }
        catch (DnsServerUnavailableException) { return []; }
    }
}
