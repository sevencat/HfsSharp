using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HfsSharp.Config;

namespace HfsSharp.Http;

public sealed record NetworkInterfaceAddress(string Name, IPAddress Address, bool Internal);

public sealed record ListenerStatus(
    bool Listening,
    int Port,
    int ConfiguredPort,
    string? Error = null,
    string? Busy = null)
{
    public JsonObject ToJson()
    {
        var result = new JsonObject
        {
            ["listening"] = Listening,
            ["port"] = Port,
            ["configuredPort"] = ConfiguredPort,
        };
        if (Error is not null)
            result["error"] = Error;
        if (Busy is not null)
            result["busy"] = Busy;
        return result;
    }
}

public sealed record ServerStatus(ListenerStatus Http, ListenerStatus Https);

/// <summary>
/// Ported HFS listen.ts getServerStatus / getUrls / getIps / getBaseUrlOrDefault.
/// Reads configuration on every call so admin changes take effect immediately.
/// </summary>
public sealed class ServerStatusService
{
    private static readonly Regex IgnoreInterface = new(
        @"^(lo|.*loopback.*|virtualbox.*|.*\(wsl\).*|llw\d|awdl\d|utun\d|anpi\d)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly HfsConfigService _config;
    private readonly Func<ConfigPortStatus> _portStatus;

    public ServerStatusService(HfsConfigService config, Func<ConfigPortStatus> portStatus)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _portStatus = portStatus ?? throw new ArgumentNullException(nameof(portStatus));
    }

    /// <summary>Override for network interface discovery (defaults to the OS interfaces).</summary>
    public Func<IReadOnlyList<NetworkInterfaceAddress>> Interfaces { get; set; } = ReadInterfaces;

    /// <summary>Detected external IP (HFS defaultBaseUrl.externalIp); injected by NAT/discovery tasks.</summary>
    public Func<string?>? ExternalIp { get; set; }

    public ServerStatus GetStatus()
    {
        var cfg = _config.Current;
        var ports = _portStatus();
        return new ServerStatus(
            new ListenerStatus(
                ports.HttpListening,
                ports.HttpPort > 0 ? ports.HttpPort : cfg.Port,
                cfg.Port),
            new ListenerStatus(
                ports.HttpsListening,
                ports.HttpsPort > 0 ? ports.HttpsPort : cfg.HttpsPort,
                cfg.HttpsPort,
                ports.CertificateError));
    }

    /// <summary>Sorted local (and optionally external) IPv4/IPv6 addresses, IPv4 first.</summary>
    public IReadOnlyList<string> GetIps(bool includeExternal = true)
    {
        var only = _config.Current.ListenInterface switch
        {
            "0.0.0.0" => "IPv4",
            "::" => "IPv6",
            _ => "",
        };
        var ips = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Interfaces())
        {
            if (entry.Internal || IgnoreInterface.IsMatch(entry.Name))
                continue;
            if (only.Length > 0 && !MatchesFamily(entry.Address, only))
                continue;
            var text = entry.Address.ToString();
            if (seen.Add(text))
                ips.Add(text);
        }
        var external = includeExternal ? ExternalIp?.Invoke() : null;
        if (!string.IsNullOrWhiteSpace(external))
        {
            var text = external.Trim();
            if (seen.Add(text))
                ips.Add(text);
        }
        var noLinkLocal = ips.Where(ip => !IsLinkLocal(ip)).ToList();
        var candidates = noLinkLocal.Count > 0 ? noLinkLocal : ips;
        return candidates
            .OrderBy(ip => ip.Contains(':', StringComparison.Ordinal) ? 1 : 0)
            .ToList();
    }

    /// <summary>Builds the http/https URL lists for listening protocols (default ports omitted).</summary>
    public JsonObject GetUrls(ServerStatus? status = null)
    {
        var st = status ?? GetStatus();
        var cfg = _config.Current;
        var listen = cfg.ListenInterface;
        var isSpecificHost = !string.IsNullOrWhiteSpace(listen)
            && listen is not ("*" or "0.0.0.0" or "::")
            && IPAddress.TryParse(listen, out _);
        IReadOnlyList<string> ips = isSpecificHost ? [listen] : GetIps(includeExternal: false);

        var result = new JsonObject
        {
            ["http"] = new JsonArray(),
            ["https"] = new JsonArray(),
        };
        if (st.Http.Listening)
        {
            var suffix = st.Http.Port == 80 ? "" : ":" + st.Http.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (var ip in ips)
                result["http"]!.AsArray().Add((JsonNode?)$"http://{IpForUrl(ip)}{suffix}");
        }
        if (st.Https.Listening)
        {
            var suffix = st.Https.Port == 443 ? "" : ":" + st.Https.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (var ip in ips)
                result["https"]!.AsArray().Add((JsonNode?)$"https://{IpForUrl(ip)}{suffix}");
        }
        return result;
    }

    /// <summary>Configured base_url, or the derived default (https preferred, public IP first).</summary>
    public string GetBaseUrlOrDefault(ServerStatus? status = null)
    {
        var cfg = _config.Current;
        if (!string.IsNullOrWhiteSpace(cfg.BaseUrl))
            return cfg.BaseUrl;
        var st = status ?? GetStatus();
        var https = st.Https.Listening;
        var proto = https ? "https" : "http";
        var port = cfg.MappedPort > 0
            ? cfg.MappedPort
            : https ? st.Https.Port : st.Http.Port;
        var ip = ExternalIp?.Invoke();
        if (string.IsNullOrWhiteSpace(ip))
            ip = GetIps(includeExternal: false).FirstOrDefault() ?? "localhost";
        var defaultPort = https ? 443 : 80;
        var suffix = port <= 0 || port == defaultPort
            ? ""
            : ":" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return $"{proto}://{IpForUrl(ip.Trim())}{suffix}";
    }

    public static string IpForUrl(string ip) =>
        ip.Contains(':', StringComparison.Ordinal) && !ip.StartsWith('[')
            ? "[" + ip + "]"
            : ip;

    private static bool MatchesFamily(IPAddress address, string family) =>
        family == "IPv4"
            ? address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            : address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;

    private static bool IsLinkLocal(string ip)
    {
        if (!IPAddress.TryParse(ip, out var address))
            return false;
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] == 169 && bytes[1] == 254;
        }
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80;
        }
        return false;
    }

    private static IReadOnlyList<NetworkInterfaceAddress> ReadInterfaces()
    {
        var result = new List<NetworkInterfaceAddress>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                    continue;
                foreach (var unicast in ni.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address is null
                        || unicast.Address.AddressFamily is not (
                            System.Net.Sockets.AddressFamily.InterNetwork
                            or System.Net.Sockets.AddressFamily.InterNetworkV6))
                        continue;
                    result.Add(new NetworkInterfaceAddress(
                        ni.Name,
                        unicast.Address,
                        IPAddress.IsLoopback(unicast.Address)));
                }
            }
        }
        catch
        {
            // Interface enumeration is best-effort; an empty list is a valid status payload.
        }
        return result;
    }
}
