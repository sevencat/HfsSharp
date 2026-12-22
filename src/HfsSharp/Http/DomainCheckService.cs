using System.Net;
using System.Net.Sockets;
using System.Text;
using HfsSharp.Foundation;

namespace HfsSharp.Http;

/// <summary>
/// Built-in subset of HFS's central.json (dnsServers and active selfCheckServices).
/// </summary>
public static class HfsCentralConfig
{
    public static IReadOnlyList<string> DnsServers { get; } = ["1.1.1.1", "8.8.8.8"];

    public static IReadOnlyList<SelfCheckServiceDescriptor> SelfCheckServices { get; } =
    [
        new SelfCheckServiceDescriptor(
            "https://hfstest-fkchzspt7q-ew.a.run.app?url=$URL",
            "true",
            "false"),
    ];
}

/// <summary>
/// Resolves <paramref name="domain"/> with the configured DNS servers and compares
/// the resulting IPs against the server's public IPs, mirroring HFS src/api.net.ts check_domain.
/// </summary>
public sealed class DomainCheckService : IDomainCheckService
{
    private const int DnsQueryTimeoutMs = 3_000;
    private const int OverallTimeoutMs = 7_000;
    private const int Tries = 2;

    private readonly IReadOnlyList<string> _dnsServers;
    private readonly Func<string, AddressFamily, CancellationToken, Task<IReadOnlyList<string>>> _query;
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<string>>> _systemLookup;

    public DomainCheckService(
        IReadOnlyList<string>? dnsServers = null,
        Func<string, AddressFamily, CancellationToken, Task<IReadOnlyList<string>>>? query = null,
        Func<string, CancellationToken, Task<IReadOnlyList<string>>>? systemLookup = null)
    {
        _dnsServers = dnsServers is { Count: > 0 } ? dnsServers : HfsCentralConfig.DnsServers;
        _query = query ?? ((domain, family, ct) =>
            DnsUdpResolver.QueryAsync(_dnsServers, domain, family,
                TimeSpan.FromMilliseconds(DnsQueryTimeoutMs), Tries, ct));
        _systemLookup = systemLookup ?? LookupSystemAsync;
    }

    public async Task<DomainCheckResult> CheckDomainAsync(
        string domain,
        IReadOnlyList<string> publicIps,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(OverallTimeoutMs));
        var ct = timeout.Token;

        var aTask = Start(() => _query(domain, AddressFamily.InterNetwork, ct));
        var aaaaTask = Start(() => _query(domain, AddressFamily.InterNetworkV6, ct));
        var systemTask = Start(() => _systemLookup(domain, ct));
        var a = await ObserveAsync(aTask, ct).ConfigureAwait(false);
        var aaaa = await ObserveAsync(aaaaTask, ct).ConfigureAwait(false);
        var system = await ObserveAsync(systemTask, ct).ConfigureAwait(false);

        // HFS maps ECONNREFUSED on the A resolver to 503 "cannot resolve domain".
        if (a.Error is DnsServerUnavailableException)
            return DomainCheckResult.Fail(HfsUris.HttpServiceUnavailable, "cannot resolve domain");

        var domainIps = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ips in new[] { a.Ips, aaaa.Ips, system.Ips })
        {
            if (ips is null)
                continue;
            foreach (var ip in ips)
            {
                var normalized = PathUtil.NormalizeIp(ip);
                if (normalized.Length > 0 && seen.Add(normalized))
                    domainIps.Add(normalized);
            }
        }

        if (domainIps.Count == 0)
            return DomainCheckResult.Fail(HfsUris.HttpFailedDependency, "domain not working");

        var normalizedPublicIps = publicIps.Select(PathUtil.NormalizeIp).ToList();
        foreach (var v6 in new[] { false, true })
        {
            var domainIpsThisVersion = domainIps.Where(x => IsIPv6(x) == v6).ToList();
            var ipsThisVersion = normalizedPublicIps.Where(x => IsIPv6(x) == v6).ToList();
            if (domainIpsThisVersion.Count > 0 && ipsThisVersion.Count > 0
                && !domainIpsThisVersion.Any(x => ipsThisVersion.Contains(x, StringComparer.OrdinalIgnoreCase)))
            {
                var message = $"configure your domain to point to {string.Join(", ", ipsThisVersion)} "
                    + $"(currently on {domainIpsThisVersion[0]}) – a change can take hours to be effective";
                return DomainCheckResult.Fail(HfsUris.HttpPreconditionFailed, message);
            }
        }
        return DomainCheckResult.Ok(domainIps);
    }

    private static Task<IReadOnlyList<string>> Start(Func<Task<IReadOnlyList<string>>> resolve)
    {
        try { return resolve() ?? Task.FromResult<IReadOnlyList<string>>([]); }
        catch (Exception ex) { return Task.FromException<IReadOnlyList<string>>(ex); }
    }

    private static async Task<(IReadOnlyList<string>? Ips, Exception? Error)> ObserveAsync(
        Task<IReadOnlyList<string>> task, CancellationToken cancellationToken)
    {
        try { return (await task.ConfigureAwait(false), null); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return (null, null); }
        catch (Exception ex) { return (null, ex); }
    }

    private static async Task<IReadOnlyList<string>> LookupSystemAsync(
        string domain, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(domain, cancellationToken).ConfigureAwait(false);
        return addresses.Select(x => x.ToString()).ToList();
    }

    private static bool IsIPv6(string ip) => ip.Contains(':', StringComparison.Ordinal);
}

/// <summary>Raised when all configured DNS servers refuse the connection.</summary>
public sealed class DnsServerUnavailableException : Exception
{
    public DnsServerUnavailableException(string message) : base(message) { }
}

/// <summary>
/// Minimal RFC 1035 UDP DNS A/AAAA resolver: no external packages, NativeAOT friendly.
/// </summary>
internal static class DnsUdpResolver
{
    public static Task<IReadOnlyList<string>> QueryAsync(
        IReadOnlyList<string> servers,
        string domain,
        AddressFamily family,
        TimeSpan timeout,
        int tries,
        CancellationToken cancellationToken) =>
        QueryTypeAsync(servers, domain, family == AddressFamily.InterNetworkV6 ? (ushort)28 : (ushort)1,
            timeout, tries, cancellationToken);

    /// <summary>Queries an arbitrary DNS record type (1=A, 28=AAAA, 5=CNAME, 6=SOA, 16=TXT).</summary>
    public static async Task<IReadOnlyList<string>> QueryTypeAsync(
        IReadOnlyList<string> servers,
        string domain,
        ushort qtype,
        TimeSpan timeout,
        int tries,
        CancellationToken cancellationToken)
    {
        var question = BuildQuery(domain, qtype, (ushort)Random.Shared.Next(1, ushort.MaxValue));
        var targets = servers
            .Select(x => IPAddress.TryParse(x, out var ip) ? ip : null)
            .Where(x => x is not null)
            .Select(x => x!)
            .ToList();
        if (targets.Count == 0)
            return [];

        var sawSocketError = false;
        foreach (var server in targets)
        {
            for (var attempt = 0; attempt < tries; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var udp = new UdpClient(server.AddressFamily);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                linked.CancelAfter(timeout);
                try
                {
                    await udp.SendAsync(question.AsMemory(), new IPEndPoint(server, 53), linked.Token)
                        .ConfigureAwait(false);
                    var response = await udp.ReceiveAsync(linked.Token).ConfigureAwait(false);
                    return ParseRecords(response.Buffer, qtype, ReadUInt16(question, 0));
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    // Per-attempt timeout; try the next server/attempt.
                }
                catch (SocketException ex)
                {
                    sawSocketError = true;
                    if (ex.SocketErrorCode is SocketError.ConnectionRefused
                        or SocketError.NetworkUnreachable or SocketError.HostUnreachable)
                    {
                        // Try other servers before reporting an unreachable DNS service.
                        continue;
                    }
                }
            }
        }
        if (sawSocketError && qtype == 1)
            throw new DnsServerUnavailableException("cannot resolve domain");
        return [];
    }

    internal static byte[] BuildQuery(string domain, AddressFamily family, ushort id) =>
        BuildQuery(domain, family == AddressFamily.InterNetworkV6 ? (ushort)28 : (ushort)1, id);

    internal static byte[] BuildQuery(string domain, ushort qtype, ushort id)
    {
        var labels = domain.TrimEnd('.').Split('.', StringSplitOptions.RemoveEmptyEntries);
        var buffer = new byte[12 + labels.Sum(x => x.Length + 1) + 1 + 4];
        WriteUInt16(buffer, 0, id);
        WriteUInt16(buffer, 2, 0x0100); // recursion desired
        WriteUInt16(buffer, 4, 1); // one question
        var pos = 12;
        foreach (var label in labels)
        {
            var bytes = System.Text.Encoding.ASCII.GetBytes(label);
            buffer[pos++] = (byte)bytes.Length;
            bytes.CopyTo(buffer, pos);
            pos += bytes.Length;
        }
        buffer[pos++] = 0;
        WriteUInt16(buffer, pos, qtype);
        WriteUInt16(buffer, pos + 2, 1); // class IN
        return buffer;
    }

    internal static IReadOnlyList<string> ParseAnswers(byte[] response, AddressFamily family, ushort expectedId) =>
        ParseRecords(response, family == AddressFamily.InterNetworkV6 ? (ushort)28 : (ushort)1, expectedId);

    internal static IReadOnlyList<string> ParseRecords(byte[] response, ushort qtype, ushort expectedId)
    {
        var result = new List<string>();
        if (response.Length < 12 || ReadUInt16(response, 0) != expectedId)
            return result;
        if ((ReadUInt16(response, 2) & 0x800F) != 0x8000) // response flag + no error
            return result;
        var qdCount = ReadUInt16(response, 4);
        var anCount = ReadUInt16(response, 6);
        var pos = SkipName(response, 12);
        pos += 4 * qdCount;

        for (var i = 0; i < anCount && pos >= 0; i++)
        {
            pos = SkipName(response, pos);
            if (pos < 0 || pos + 10 > response.Length)
                break;
            var type = ReadUInt16(response, pos);
            var rdLength = ReadUInt16(response, pos + 8);
            pos += 10;
            if (pos + rdLength > response.Length)
                break;
            if (type == qtype)
            {
                switch (qtype)
                {
                    case 1 or 28 when rdLength == (qtype == 1 ? 4 : 16):
                        result.Add(new IPAddress(response.AsSpan(pos, rdLength)).ToString());
                        break;
                    case 5: // CNAME
                        if (ReadName(response, pos, out var alias, out _))
                            result.Add(alias);
                        break;
                    case 6: // SOA: first field is primary name server
                        if (ReadName(response, pos, out var primary, out _))
                            result.Add(primary);
                        break;
                    case 16: // TXT: concatenated character strings
                        var sb = new StringBuilder();
                        var end = pos + rdLength;
                        var p = pos;
                        while (p < end)
                        {
                            var len = response[p++];
                            if (p + len > end)
                                break;
                            sb.Append(Encoding.UTF8.GetString(response, p, len));
                            p += len;
                        }
                        result.Add(sb.ToString());
                        break;
                }
            }
            pos += rdLength;
        }
        return result;
    }

    private static bool ReadName(byte[] packet, int pos, out string name, out int end)
    {
        var sb = new StringBuilder();
        var jumps = 0;
        end = pos;
        while (pos < packet.Length && jumps++ < 64)
        {
            var length = packet[pos];
            if (length == 0)
            {
                if (end <= pos)
                    end = pos + 1;
                name = sb.ToString().TrimEnd('.');
                return true;
            }
            if ((length & 0xC0) == 0xC0)
            {
                if (pos + 2 > packet.Length)
                    break;
                if (end <= pos)
                    end = pos + 2;
                pos = ((length & 0x3F) << 8) | packet[pos + 1];
                continue;
            }
            if ((length & 0xC0) != 0 || pos + 1 + length > packet.Length)
                break;
            sb.Append(Encoding.ASCII.GetString(packet, pos + 1, length)).Append('.');
            pos += 1 + length;
        }
        name = "";
        return false;
    }

    private static int SkipName(byte[] packet, int pos)
    {
        var jumps = 0;
        while (pos < packet.Length && jumps++ < 64)
        {
            var length = packet[pos];
            if (length == 0)
                return pos + 1;
            if ((length & 0xC0) == 0xC0)
                return pos + 2; // compressed pointer: answer data starts right after the pointer
            if ((length & 0xC0) != 0)
                return -1;
            pos += 1 + length;
        }
        return -1;
    }

    private static ushort ReadUInt16(byte[] buffer, int pos) =>
        (ushort)((buffer[pos] << 8) | buffer[pos + 1]);

    private static void WriteUInt16(byte[] buffer, int pos, ushort value)
    {
        buffer[pos] = (byte)(value >> 8);
        buffer[pos + 1] = (byte)value;
    }
}
