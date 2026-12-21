using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>Persisted IP record written under BLite's <c>ips:</c> namespace.</summary>
public sealed record IpRecord(DateTimeOffset Ts, string? Country, long Served, long Failed);

/// <summary>
/// Port of HFS's track_ips middleware. Localhost requests are skipped and the
/// served/failed counters are flushed after the response status is known.
/// </summary>
public sealed class IpTrackingService
{
    private sealed record Pending(string Ip, string? Country, DateTimeOffset Ts, bool Tracking);

    private const string PendingItemKey = "hfs.ipTracking.pending";

    private readonly HfsConfigService _config;
    private readonly HfsStore _store;

    public IpTrackingService(HfsConfigService config, HfsStore store)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public void Begin(HttpContext context, HfsRequestState state)
    {
        var tracking = _config.Current.TrackIps && !PathUtil.IsIpLocalHost(state.ClientIp);
        if (!tracking)
            return;
        context.Items[PendingItemKey] = new Pending(
            state.ClientIp,
            string.IsNullOrEmpty(state.GeoCountry) ? null : state.GeoCountry,
            DateTimeOffset.UtcNow,
            true);
    }

    public void Complete(HttpContext context, HfsRequestState state)
    {
        if (!context.Items.Remove(PendingItemKey, out var value) || value is not Pending pending || !pending.Tracking)
            return;

        try
        {
            var failed = context.Response.StatusCode >= 400;
            var key = HfsKeys.Ips(pending.Ip);
            var previous = _store.Get(key, HfsJsonContext.Default.IpRecord);
            var record = new IpRecord(
                pending.Ts,
                string.IsNullOrEmpty(pending.Country) ? previous?.Country : pending.Country,
                (previous?.Served ?? 0) + (failed ? 0 : 1),
                (previous?.Failed ?? 0) + (failed ? 1 : 0));
            _store.Set(key, record, HfsJsonContext.Default.IpRecord);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Couldn't track IP " + pending.Ip + ": " + ex.Message);
        }
    }

    public IpRecord? Get(string ip) =>
        string.IsNullOrEmpty(ip) ? null : _store.Get(HfsKeys.Ips(ip), HfsJsonContext.Default.IpRecord);

    public IReadOnlyList<KeyValuePair<string, IpRecord>> List()
    {
        var result = new List<KeyValuePair<string, IpRecord>>();
        foreach (var key in _store.ScanKeys(HfsKeys.IpsPrefix))
        {
            if (_store.Get(key, HfsJsonContext.Default.IpRecord) is { } record)
                result.Add(new KeyValuePair<string, IpRecord>(key[HfsKeys.IpsPrefix.Length..], record));
        }
        return result;
    }

    public bool Delete(string ip)
    {
        if (string.IsNullOrEmpty(ip) || !_store.Exists(HfsKeys.Ips(ip)))
            return false;
        _store.Delete(HfsKeys.Ips(ip));
        return true;
    }

    public int DeleteBefore(DateTimeOffset ts)
    {
        var keys = _store.ScanKeys(HfsKeys.IpsPrefix).ToList();
        var count = 0;
        foreach (var key in keys)
        {
            if (_store.Get(key, HfsJsonContext.Default.IpRecord) is { } record && record.Ts <= ts)
            {
                _store.Delete(key);
                count++;
            }
        }
        return count;
    }

    public int Clear()
    {
        var keys = _store.ScanKeys(HfsKeys.IpsPrefix).ToList();
        foreach (var key in keys)
            _store.Delete(key);
        return keys.Count;
    }
}
