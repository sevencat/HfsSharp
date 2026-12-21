using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace HfsSharp.Foundation;

/// <summary>Path, IP and text helpers ported from HFS's cross.ts.</summary>
public static class PathUtil
{
    private const string ReservedUriChars = ";/?:@&=+$#";

    public static string PathEncode(string s, bool all = false)
    {
        if (all)
        {
            var sb = new StringBuilder(s.Length);
            for (var i = 0; i < s.Length; i++)
            {
                var c = s[i];
                if (IsEncodeUriUnreserved(c))
                {
                    sb.Append(c);
                    continue;
                }
                if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                {
                    var rune = char.ConvertToUtf32(c, s[i + 1]);
                    AppendUtf8Percent(sb, rune);
                    i++;
                    continue;
                }
                if (c == '#')
                {
                    sb.Append("%23");
                    continue;
                }
                AppendUtf8Percent(sb, c);
            }
            return sb.ToString();
        }

        var result = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c is ':' or '&' or '#' or '\'' or '"' or '%' or '?' or '\\' or ' ')
                result.Append('%').Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
            else
                result.Append(c);
        }
        return result.ToString();
    }

    private static bool IsEncodeUriUnreserved(char c) =>
        c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9')
            or ';' or ',' or '/' or '?' or ':' or '@' or '&' or '=' or '+' or '$' or '-' or '_' or '.' or '!' or '~' or '*' or '\'' or '(' or ')';

    private static void AppendUtf8Percent(StringBuilder sb, int codePoint)
    {
        Span<byte> buffer = stackalloc byte[4];
        var count = new Rune(codePoint).EncodeToUtf8(buffer);
        for (var i = 0; i < count; i++)
            sb.Append('%').Append(buffer[i].ToString("X2", CultureInfo.InvariantCulture));
    }

    /// <summary>Decodes percent escapes like JS decodeURI (reserved characters stay encoded), then turns %23 into #.</summary>
    public static string PathDecode(string s)
    {
        var result = new StringBuilder(s.Length);
        var pending = new List<byte>();
        var i = 0;
        while (i < s.Length)
        {
            if (s[i] == '%' && i + 2 < s.Length && IsHex(s[i + 1]) && IsHex(s[i + 2]))
            {
                var b = (byte)((HexValue(s[i + 1]) << 4) | HexValue(s[i + 2]));
                if (b < 0x80 && ReservedUriChars.Contains((char)b))
                {
                    FlushPending();
                    result.Append(s, i, 3);
                }
                else
                {
                    pending.Add(b);
                }
                i += 3;
                continue;
            }
            FlushPending();
            result.Append(s[i]);
            i++;
        }
        FlushPending();
        return result.ToString().Replace("%23", "#", StringComparison.Ordinal);

        void FlushPending()
        {
            if (pending.Count == 0)
                return;
            result.Append(Encoding.UTF8.GetString(pending.ToArray()));
            pending.Clear();
        }
    }

    public static string SafeDecodeUriComponent(string s, string? fallback = null)
    {
        try
        {
            return Uri.UnescapeDataString(s);
        }
        catch
        {
            return fallback ?? s;
        }
    }

    public static string PathDecodeSegments(string s, Func<string, string>? map = null)
    {
        map ??= static x => x;
        var parts = s.Split('/');
        for (var i = 0; i < parts.Length; i++)
            parts[i] = map(SafeDecodeUriComponent(parts[i])).Replace("/", "%2F", StringComparison.Ordinal);
        return string.Join('/', parts);
    }

    public static string NormalizeVfsPath(string root)
    {
        if (string.IsNullOrEmpty(root))
            return "";
        var collapsed = root.Replace("//", "/", StringComparison.Ordinal);
        while (collapsed.Contains("//", StringComparison.Ordinal))
            collapsed = collapsed.Replace("//", "/", StringComparison.Ordinal);
        return EnforceFinal("/", EnforceStarting("/", collapsed));
    }

    public static bool HasFinalSlash(string s) => s.EndsWith('/') || s.EndsWith('\\');

    public static string EnforceFinal(string sub, string s = "", bool evenEmpty = false) =>
        (s.Length > 0 ? !s.EndsWith(sub, StringComparison.Ordinal) : evenEmpty) ? s + sub : s;

    public static string RemoveFinal(string sub, string s) =>
        s.EndsWith(sub, StringComparison.Ordinal) ? s[..^sub.Length] : s;

    public static string EnforceStarting(string sub, string s = "", bool evenEmpty = false) =>
        (s.Length > 0 ? !s.StartsWith(sub, StringComparison.Ordinal) : evenEmpty) ? sub + s : s;

    public static string RemoveStarting(string sub, string s) =>
        s.StartsWith(sub, StringComparison.Ordinal) ? s[sub.Length..] : s;

    public static string Join(string a, string b, string joiner = "/")
    {
        if (string.IsNullOrEmpty(b))
            return a;
        if (string.IsNullOrEmpty(a))
            return b;
        var ends = a.EndsWith(joiner, StringComparison.Ordinal);
        var starts = b.StartsWith(joiner, StringComparison.Ordinal);
        return a + (!ends && !starts ? joiner + b : ends && starts ? b[1..] : b);
    }

    public static string StrInsert(string s, int at, string insert, int remove = 0)
    {
        at = Math.Clamp(at, 0, s.Length);
        var removeCount = Math.Min(remove, s.Length - at);
        return s[..at] + insert + s[(at + removeCount)..];
    }

    public static (string First, string Second) SplitAt(string sub, string all)
    {
        var i = all.IndexOf(sub, StringComparison.Ordinal);
        return i < 0 ? (all, "") : (all[..i], all[(i + sub.Length)..]);
    }

    public static string StringAfter(string sub, string all)
    {
        var i = all.IndexOf(sub, StringComparison.Ordinal);
        return i < 0 ? "" : all[(i + sub.Length)..];
    }

    public static string StringBefore(string sub, string all, bool returnEmptyWhenSubIsMissing = true)
    {
        var i = all.IndexOf(sub, StringComparison.Ordinal);
        return i >= 0 ? all[..i] : returnEmptyWhenSubIsMissing ? "" : all;
    }

    public static string NormalizeHost(string host)
    {
        if (host.Length == 0)
            return host;
        if (host[0] == '[')
        {
            var end = host.IndexOf(']');
            return end > 0 ? host[1..end] : host;
        }
        var colon = host.IndexOf(':');
        return colon < 0 ? host : host[..colon];
    }

    public static bool IsIpLocalHost(string ip) =>
        ip == "::1" || ip.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) || ip.Equals("::ffff:127.0.0.1", StringComparison.OrdinalIgnoreCase);

    public static bool IsIp(string address)
    {
        foreach (var c in address)
        {
            if (!(char.IsAsciiHexDigit(c) || c is '.' or ':' or '[' or ']'))
                return false;
        }
        return address.Length > 0;
    }

    public static string NormalizeIp(string ip)
    {
        if (string.IsNullOrEmpty(ip) || !IsIp(ip))
            return ip;
        var candidate = ip;
        if (candidate.StartsWith('[') && candidate.EndsWith(']'))
            candidate = candidate[1..^1];
        if (!IPAddress.TryParse(candidate, out var address))
            return ip;
        if (address.IsIPv4MappedToIPv6)
            return address.MapToIPv4().ToString();
        return address.ToString().ToLowerInvariant();
    }

    public static bool IsIpLan(string ip)
    {
        var normalized = NormalizeIp(ip);
        return normalized.StartsWith("10.", StringComparison.Ordinal)
            || IsInRange(normalized, "172.16.0.0", "172.31.255.255")
            || normalized.StartsWith("192.168.", StringComparison.Ordinal)
            || normalized.StartsWith("169.254.", StringComparison.Ordinal)
            || (normalized.Length >= 3 && normalized[0] is 'f' or 'F' && normalized[1] is 'c' or 'd' or 'C' or 'D' && normalized[2] == ':')
            || (normalized.StartsWith("fe", StringComparison.OrdinalIgnoreCase) && normalized.Length >= 4 && "89abAB".Contains(normalized[2]));
    }

    private static bool IsInRange(string ip, string start, string end)
    {
        if (!IPAddress.TryParse(ip, out var a) || !IPAddress.TryParse(start, out var s) || !IPAddress.TryParse(end, out var e))
            return false;
        return Compare(a, s) >= 0 && Compare(a, e) <= 0;
    }

    private static int Compare(IPAddress a, IPAddress b)
    {
        var ba = a.GetAddressBytes();
        var bb = b.GetAddressBytes();
        if (ba.Length != bb.Length)
            return ba.Length - bb.Length;
        for (var i = 0; i < ba.Length; i++)
        {
            var d = ba[i] - bb[i];
            if (d != 0)
                return d;
        }
        return 0;
    }

    public static string IpForUrl(string ip)
    {
        if (ip.StartsWith('['))
            return ip;
        var first = ip.IndexOf(':');
        return first >= 0 && ip.IndexOf(':', first + 1) >= 0 ? "[" + ip + "]" : ip;
    }

    public static string NormalizeFilenameForPlatform(string name, string platform)
    {
        var cased = platform is "win32" or "darwin" ? name.ToLowerInvariant() : name;
        return platform == "darwin" ? cased.Normalize(NormalizationForm.FormC) : cased;
    }

    public static string ToAsciiEquivalent(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c <= 0x7F && c != '?')
                sb.Append(c);
        }
        return sb.ToString();
    }

    private static bool IsHex(char c) => char.IsAsciiHexDigit(c);

    private static int HexValue(char c) =>
        c is >= '0' and <= '9' ? c - '0'
        : c is >= 'a' and <= 'f' ? c - 'a' + 10
        : c - 'A' + 10;
}
