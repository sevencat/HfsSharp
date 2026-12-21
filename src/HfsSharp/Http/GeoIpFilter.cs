using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using HfsSharp.Config;
using HfsSharp.Foundation;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>
/// Minimal AOT-compatible reader for IP2Location BIN databases (DB1 country code).
/// Mirrors the layout used by ip2location-nodejs: 64-byte header, little-endian
/// integers, 65,536-entry index and length-prefixed strings.
/// </summary>
public sealed class GeoIpDatabase
{
    private readonly byte[] _data;
    private readonly uint _ipv4Count;
    private readonly uint _ipv4Base;
    private readonly uint _ipv6Count;
    private readonly uint _ipv6Base;
    private readonly uint _ipv4IndexBase;
    private readonly uint _ipv6IndexBase;
    private readonly int _ipv4ColumnSize;
    private readonly int _ipv6ColumnSize;
    private readonly int _countryOffset;

    private GeoIpDatabase(byte[] data)
    {
        _data = data;
        var dbType = data[0];
        var columns = data[1];
        _ipv4Count = UInt32At(5);
        _ipv4Base = UInt32At(9);
        _ipv6Count = UInt32At(13);
        _ipv6Base = UInt32At(17);
        _ipv4IndexBase = UInt32At(21);
        _ipv6IndexBase = UInt32At(25);
        if (columns < 2 || dbType == 0 || data.Length < 64)
            throw new InvalidDataException("Invalid IP2Location BIN header.");
        if (data[2] >= 21 && data[29] != 1)
            throw new InvalidDataException("Invalid IP2Location BIN product code.");
        _ipv4ColumnSize = columns * 4;
        _ipv6ColumnSize = 16 + (columns - 1) * 4;
        _countryOffset = dbType is >= 1 and <= 25 ? 0 : throw new InvalidDataException("Unsupported IP2Location database type.");
    }

    public static GeoIpDatabase? TryOpen(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;
        try
        {
            return new GeoIpDatabase(File.ReadAllBytes(path));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Failed to load geo-ip db: " + ex.Message);
            return null;
        }
    }

    public string GetCountry(string ip)
    {
        if (string.IsNullOrWhiteSpace(ip) || !IPAddress.TryParse(ip, out var address))
            return "";
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (!TryGetNumber(address, out var number, out var ipv6))
            return "";

        var count = ipv6 ? _ipv6Count : _ipv4Count;
        var baseAddress = ipv6 ? _ipv6Base : _ipv4Base;
        var columnSize = ipv6 ? _ipv6ColumnSize : _ipv4ColumnSize;
        var firstColumn = ipv6 ? 16 : 4;
        var indexBase = ipv6 ? _ipv6IndexBase : _ipv4IndexBase;
        if (count == 0 || baseAddress <= 0)
            return "";

        var low = 0u;
        var high = count - 1;
        if (indexBase > 0)
        {
            var index = (uint)(ipv6 ? number >> 112 : number >> 16);
            var indexOffset = (long)indexBase - 1 + index * 8L;
            if (indexOffset >= 0 && indexOffset + 8 <= _data.Length)
            {
                low = UInt32At((int)indexOffset);
                high = UInt32At((int)indexOffset + 4);
            }
        }

        while (low <= high)
        {
            var mid = low + ((high - low) / 2);
            var rowOffset = (long)baseAddress - 1 + mid * columnSize;
            if (rowOffset < 0 || rowOffset + columnSize + firstColumn > _data.Length)
                return "";
            var offset = (int)rowOffset;
            var from = ReadIpNumber(offset, firstColumn);
            var to = ReadIpNumber(offset + columnSize, firstColumn);
            if (number < from)
            {
                if (mid == 0) break;
                high = mid - 1;
            }
            else if (number >= to)
            {
                low = mid + 1;
            }
            else
            {
                var pointer = ReadUInt32Le(_data, offset + firstColumn + _countryOffset);
                var country = ReadString(pointer);
                return country.Length == 2 && country.All(char.IsAsciiLetterUpper) ? country : "";
            }
        }
        return "";
    }

    private uint UInt32At(int offset) =>
        offset >= 0 && offset + 4 <= _data.Length ? ReadUInt32Le(_data, offset) : 0;

    private UInt128 ReadIpNumber(int offset, int size)
    {
        if (size == 4)
            return BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(offset, 4));
        var result = UInt128.Zero;
        for (var i = 0; i < 16; i++)
            result |= (UInt128)_data[offset + i] << (8 * i);
        return result;
    }

    private string ReadString(uint position)
    {
        var offset = (int)position;
        if (offset < 0 || offset >= _data.Length)
            return "";
        var length = _data[offset];
        if (length == 0 || offset + 1 + length > _data.Length)
            return "";
        return Encoding.UTF8.GetString(_data, offset + 1, length);
    }

    private static uint ReadUInt32Le(byte[] data, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));

    private static bool TryGetNumber(IPAddress address, out UInt128 number, out bool ipv6)
    {
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            number = BinaryPrimitives.ReadUInt32BigEndian(bytes);
            ipv6 = false;
            return true;
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = address.GetAddressBytes();
            number = UInt128.Zero;
            for (var i = 0; i < 16; i++)
                number = (number << 8) | bytes[i];
            ipv6 = true;
            return true;
        }
        number = UInt128.Zero;
        ipv6 = false;
        return false;
    }
}

/// <summary>
/// Applies HFS's geo_enable / geo_list / geo_allow / geo_allow_unknown policy
/// using an IP2Location BIN database. Missing or invalid databases are treated as
/// "unknown country" so allow_unknown can decide the policy.
/// </summary>
public sealed class GeoIpFilter
{
    private readonly HfsConfigService _config;
    private readonly GeoIpDatabase? _database;
    private readonly ConcurrentDictionary<string, string> _cache = new(StringComparer.OrdinalIgnoreCase);
    private string? _ignoreMask;
    private Func<string, bool> _ignore = _ => false;

    public GeoIpFilter(HfsConfigService config, string? databasePath = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _database = GeoIpDatabase.TryOpen(string.IsNullOrWhiteSpace(databasePath) ? "geo_ip.bin" : databasePath);
    }

    public bool HasDatabase => _database is not null;

    public bool ShouldClassify(string ip) =>
        _config.Current.GeoEnable
        && !PathUtil.IsIpLocalHost(ip)
        && !PathUtil.IsIpLan(ip)
        && !IgnoreMatcher()(ip);

    public string Lookup(string ip)
    {
        if (_database is null || string.IsNullOrEmpty(ip))
            return "";
        if (_cache.TryGetValue(ip, out var cached))
            return cached;
        var country = _database.GetCountry(ip);
        if (_cache.Count > 1000)
            _cache.Clear();
        _cache[ip] = country;
        return country;
    }

    /// <summary>Returns the classified country and sets <see cref="HfsRequestState.GeoBlocked"/> when policy denies.</summary>
    public string Classify(HttpContext context, HfsRequestState state)
    {
        var cfg = _config.Current;
        if (!ShouldClassify(state.ClientIp))
            return "";
        var country = Lookup(state.ClientIp);

        if (cfg.GeoAllow is bool allow)
        {
            if (country.Length == 0)
            {
                if (!cfg.GeoAllowUnknown)
                    state.GeoBlocked = true;
            }
            else if (cfg.GeoList.Contains(country, StringComparer.OrdinalIgnoreCase) != allow)
            {
                state.GeoBlocked = true;
            }
        }
        return country;
    }

    private Func<string, bool> IgnoreMatcher()
    {
        var mask = _config.Current.GeoIgnoreNet;
        if (!string.Equals(mask, _ignoreMask, StringComparison.Ordinal))
        {
            _ignoreMask = mask;
            _ignore = string.IsNullOrEmpty(mask) ? _ => false : NetMatcher.Cached(mask);
        }
        return _ignore;
    }
}
