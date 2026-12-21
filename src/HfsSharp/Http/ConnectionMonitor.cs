using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using HfsSharp.Foundation;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>Serializable snapshot of an active Kestrel request connection.</summary>
public sealed record ConnectionInfo(
    string Id,
    string Ip,
    int Port,
    bool Secure,
    string? Country,
    DateTimeOffset Started,
    string? User,
    string? Agent,
    string? Op,
    string? Path);

public sealed record ConnectionNewIpPayload(ConnectionInfo Info, string OldIp);
public sealed record ConnectionUpdatedPayload(ConnectionInfo Info, JsonObject Changes);

/// <summary>
/// Tracks active requests so /~/api/get_connections and disconnect can inspect and
/// abort them. Kestrel does not expose a portable socket handle, so the request
/// context itself is used to abort a matching connection.
/// </summary>
public sealed class ConnectionMonitor
{
    private sealed record Entry(HttpContext Context, ConnectionInfo Info);

    public const string ConnectionEvent = "connection";
    public const string ConnectionClosedEvent = "connectionClosed";
    public const string ConnectionNewIpEvent = "connectionNewIp";
    public const string ConnectionUpdatedEvent = "connectionUpdated";

    private const string EntryItemKey = "hfs.connectionMonitor.entry";
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly EventBus? _events;

    public ConnectionMonitor(EventBus? events = null) => _events = events;

    public void Open(HttpContext context, HfsRequestState state)
    {
        var info = new ConnectionInfo(
            context.TraceIdentifier,
            state.ClientIp,
            context.Connection.RemotePort,
            context.Request.IsHttps,
            null,
            DateTimeOffset.UtcNow,
            string.IsNullOrEmpty(state.Username) ? null : state.Username,
            TrimAgent(context.Request.Headers.UserAgent.ToString()),
            InferOperation(state),
            InferPath(state));
        var entry = new Entry(context, info);
        context.Items[EntryItemKey] = entry;
        _entries[info.Id] = entry;
        _events?.Emit(ConnectionEvent, info);
    }

    public void Close(HttpContext context)
    {
        if (!context.Items.Remove(EntryItemKey, out var value) || value is not Entry entry)
            return;
        var info = entry.Info;
        if (HfsRequestState.TryGet(context, out var state) && state is not null
            && !string.IsNullOrEmpty(state.Username) && !string.Equals(info.User, state.Username, StringComparison.Ordinal))
        {
            info = info with { User = state.Username };
            _entries.TryUpdate(info.Id, entry with { Info = info }, entry);
        }
        _entries.TryRemove(info.Id, out _);
        _events?.Emit(ConnectionClosedEvent, info);
    }

    public void SetCountry(HttpContext context, string? country)
    {
        if (string.IsNullOrEmpty(country)
            || !context.Items.TryGetValue(EntryItemKey, out var value)
            || value is not Entry entry)
            return;
        if (_entries.TryGetValue(entry.Info.Id, out var current))
        {
            var updated = current with { Info = current.Info with { Country = country } };
            if (_entries.TryUpdate(entry.Info.Id, updated, current))
            {
                context.Items[EntryItemKey] = updated;
                _events?.Emit(ConnectionUpdatedEvent,
                    new ConnectionUpdatedPayload(updated.Info, new JsonObject { ["country"] = country }));
            }
        }
    }

    public void SetClientIp(HttpContext context, string newIp)
    {
        if (string.IsNullOrEmpty(newIp)
            || !context.Items.TryGetValue(EntryItemKey, out var value)
            || value is not Entry entry)
            return;
        if (!_entries.TryGetValue(entry.Info.Id, out var current))
            return;
        if (string.Equals(current.Info.Ip, newIp, StringComparison.OrdinalIgnoreCase))
            return;
        var oldIp = current.Info.Ip;
        var updated = current with { Info = current.Info with { Ip = newIp } };
        if (_entries.TryUpdate(entry.Info.Id, updated, current))
            _events?.Emit(ConnectionNewIpEvent, new ConnectionNewIpPayload(updated.Info, oldIp));
    }

    public IReadOnlyList<ConnectionInfo> List() =>
        _entries.Values.Select(x => x.Info).OrderBy(x => x.Started).ToList();

    public (int Connections, int Ips) GetStats()
    {
        var entries = _entries.Values.Select(x => x.Info).ToList();
        return (entries.Count, entries.Select(x => x.Ip).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    public int Disconnect(string? ip = null, int? port = null, bool allButLocalhost = false, string reason = "admin")
    {
        var found = _entries.Values.Where(entry =>
        {
            if (allButLocalhost)
                return !PathUtil.IsIpLocalHost(entry.Info.Ip);
            if (ip is not null && !string.Equals(ip, entry.Info.Ip, StringComparison.OrdinalIgnoreCase))
                return false;
            return port is null || port == entry.Info.Port;
        }).ToList();

        foreach (var entry in found)
        {
            RecordDisconnection(entry.Info, reason);
            try { entry.Context.Abort(); } catch { }
            entry.Context.Items.Remove(EntryItemKey);
            _entries.TryRemove(entry.Info.Id, out _);
            _events?.Emit(ConnectionClosedEvent, entry.Info);
        }
        return found.Count;
    }

    public void Abort(HttpContext context, string reason)
    {
        if (!context.Items.TryGetValue(EntryItemKey, out var value) || value is not Entry entry)
            return;
        if (!string.IsNullOrEmpty(reason))
            context.Items["hfs.disconnectionReason"] = reason;
        RecordDisconnection(entry.Info, reason);
        try { context.Abort(); } catch { }
        context.Items.Remove(EntryItemKey);
        _entries.TryRemove(entry.Info.Id, out _);
        _events?.Emit(ConnectionClosedEvent, entry.Info);
    }

    private void RecordDisconnection(ConnectionInfo info, string reason)
    {
        if (_events is null)
            return;
        var record = new JsonObject
        {
            ["ts"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["ip"] = info.Ip,
        };
        if (!string.IsNullOrEmpty(info.Country))
            record["country"] = info.Country;
        if (!string.IsNullOrEmpty(reason))
            record["msg"] = reason;
        _events.Emit(AdminLogApi.DisconnectionEvent, record);
    }

    private static string? InferOperation(HfsRequestState state)
    {
        if (!string.IsNullOrEmpty(state.UploadPath))
            return "upload";
        if (state.FileSource is not null)
            return "download";
        if (state.Query?.ContainsKey("get") == true)
            return "browsing";
        return null;
    }

    private static string? InferPath(HfsRequestState state)
    {
        if (!string.IsNullOrEmpty(state.UploadPath))
            return state.UploadPath;
        if (!string.IsNullOrEmpty(state.FileSource))
            return state.FileSource;
        return state.SafeUrl;
    }

    private static string? TrimAgent(string? agent)
    {
        if (string.IsNullOrEmpty(agent))
            return null;
        return agent.Length <= 120 ? agent : agent[..120];
    }
}
