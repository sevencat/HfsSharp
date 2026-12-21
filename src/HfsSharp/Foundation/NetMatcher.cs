using System.Collections.Concurrent;
using System.Net;

namespace HfsSharp.Foundation;

/// <summary>
/// IP network mask matcher mirroring HFS's makeNetMatcher: supports `|` separated
/// entries, `localhost`, glob-style masks, CIDR (`192.168.0.0/16`), ranges
/// (`10.0.0.1-10.0.0.9`) and a leading `!` to negate the whole mask.
/// </summary>
public static class NetMatcher
{
    private static readonly ConcurrentDictionary<string, Func<string, bool>> Cache = new(StringComparer.Ordinal);

    public static Func<string, bool> Cached(string mask, bool emptyMaskReturns = false) =>
        Cache.GetOrAdd(mask + (emptyMaskReturns ? "\u0001" : ""), _ => Compile(mask, emptyMaskReturns));

    public static Func<string, bool> Compile(string mask, bool emptyMaskReturns = false)
    {
        if (string.IsNullOrEmpty(mask))
            return _ => emptyMaskReturns;

        mask = mask.Replace(" ", "", StringComparison.Ordinal).Replace("localhost", "::1|127.0.0.1", StringComparison.Ordinal);

        var hasCidrOrRange = HasCidrOrRange(mask);
        if (!hasCidrOrRange)
        {
            if (mask.Any(c => !(char.IsAsciiHexDigit(c) || c is '.' or ':' or '*' or '?' or '|' or '(' or ')' or '!')))
                throw new ArgumentException("error in net-mask: " + mask);
            var glob = GlobMatcher.Cached(mask);
            return ip => glob.IsMatch(ip);
        }

        var parts = mask.Split('|');
        var negate = parts[0].StartsWith('!');
        if (negate)
            parts[0] = parts[0][1..];

        var rules = new List<(IPAddress Address, int Prefix, IPAddress? RangeEnd)>();
        foreach (var token in parts)
        {
            var (addressPart, prefix, rangeEnd) = ParseEntry(token, mask);
            if (!IPAddress.TryParse(addressPart, out var address))
                throw new ArgumentException("error in net-mask: " + token);
            if (rangeEnd is not null)
            {
                if (!IPAddress.TryParse(rangeEnd, out var end))
                    throw new ArgumentException("error in net-mask: " + rangeEnd);
                if (end.AddressFamily != address.AddressFamily)
                    throw new ArgumentException("error in net-mask: " + token);
                rules.Add((Normalize(address), 0, Normalize(end)));
            }
            else
            {
                rules.Add((Normalize(address), prefix, null));
            }
        }

        return ip =>
        {
            IPAddress? parsed;
            try { IPAddress.TryParse(ip, out parsed); }
            catch { parsed = null; }
            if (parsed is null)
            {
                Console.Error.WriteLine("Invalid address " + ip);
                return false;
            }
            parsed = Normalize(parsed);
            var matched = false;
            foreach (var (address, prefix, rangeEnd) in rules)
            {
                if (address.AddressFamily != parsed.AddressFamily)
                    continue;
                if (rangeEnd is not null)
                {
                    if (Compare(parsed, address) >= 0 && Compare(parsed, rangeEnd) <= 0)
                    {
                        matched = true;
                        break;
                    }
                }
                else if (InSubnet(parsed, address, prefix))
                {
                    matched = true;
                    break;
                }
            }
            return negate != matched;
        };
    }

    private static bool HasCidrOrRange(string mask)
    {
        if (mask.Contains('/', StringComparison.Ordinal))
            return true;
        // A '-' outside brackets denotes a range
        var depth = 0;
        foreach (var c in mask)
        {
            if (c == '[') depth++;
            else if (c == ']') depth = Math.Max(0, depth - 1);
            else if (c == '-' && depth == 0) return true;
        }
        return false;
    }

    private static (string Address, int Prefix, string? RangeEnd) ParseEntry(string token, string fullMask)
    {
        var slash = token.IndexOf('/');
        if (slash >= 0)
        {
            var addr = token[..slash];
            var bits = token[(slash + 1)..];
            if (!int.TryParse(bits, out var prefix) || prefix < 0)
                throw new ArgumentException("error in net-mask: " + token);
            return (addr, prefix, null);
        }
        var dash = token.IndexOf('-');
        if (dash > 0)
        {
            // IPv6 addresses contain ':' not '-', so the first dash is the range separator
            return (token[..dash], 0, token[(dash + 1)..]);
        }
        return (token, 0, null);
    }

    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool InSubnet(IPAddress address, IPAddress network, int prefix)
    {
        var a = address.GetAddressBytes();
        var b = network.GetAddressBytes();
        if (a.Length != b.Length)
            return false;
        var maxBits = a.Length * 8;
        if (prefix > maxBits)
            return false;
        var fullBytes = prefix / 8;
        var remainingBits = prefix % 8;
        for (var i = 0; i < fullBytes; i++)
            if (a[i] != b[i])
                return false;
        if (remainingBits > 0)
        {
            var mask = (byte)(0xFF << (8 - remainingBits));
            if ((a[fullBytes] & mask) != (b[fullBytes] & mask))
                return false;
        }
        return true;
    }

    private static int Compare(IPAddress a, IPAddress b)
    {
        var ba = a.GetAddressBytes();
        var bb = b.GetAddressBytes();
        for (var i = 0; i < ba.Length; i++)
        {
            var d = ba[i] - bb[i];
            if (d != 0)
                return d;
        }
        return 0;
    }
}
