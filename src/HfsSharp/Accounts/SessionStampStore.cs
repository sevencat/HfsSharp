using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Foundation;
using HfsSharp.Storage;

namespace HfsSharp.Accounts;

public sealed record SessionStamp(string Value, string Credentials)
{
    /// <summary>Millisecond timestamp prefix used by getSessionStamp().split('.')[0].</summary>
    public long InvalidatedAt => long.TryParse(Value.AsSpan(0, Value.IndexOf('.') is var i and >= 0 ? i : Value.Length),
        System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0;
}

/// <summary>
/// Session revocation stamps mirroring HFS's src/sessionStamp.ts: a stamp is
/// re-generated whenever an account's credentials change or sessions are invalidated;
/// sessions store the stamp they were created with and are rejected when it differs.
/// When persistent (COOKIE_SIGN_KEYS set in HFS), stamps survive restarts via the store.
/// </summary>
public sealed class SessionStampStore
{
    private const string Prefix = HfsKeys.SessionStampPrefix;
    private readonly object _sync = new();
    private readonly Dictionary<string, SessionStamp> _stamps = new(StringComparer.Ordinal);
    private readonly HfsStore? _store;
    private readonly bool _persistent;

    public SessionStampStore(HfsStore? store = null, bool persistent = false)
    {
        _store = store;
        _persistent = persistent && store is not null;
        if (store is null)
            return;
        foreach (var key in store.ScanKeys(Prefix))
        {
            if (!key.StartsWith(Prefix, StringComparison.Ordinal))
                continue;
            var username = key[Prefix.Length..];
            if (!_persistent)
            {
                try { store.Delete(key); } catch { }
                continue;
            }
            try
            {
                var text = store.GetString(key);
                if (string.IsNullOrEmpty(text))
                    continue;
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    continue;
                var stamp = doc.RootElement.TryGetProperty("stamp", out var stampEl) && stampEl.ValueKind == JsonValueKind.String
                    ? stampEl.GetString()
                    : null;
                var credentials = doc.RootElement.TryGetProperty("credentials", out var credEl) && credEl.ValueKind == JsonValueKind.String
                    ? credEl.GetString()
                    : null;
                if (stamp is null || credentials is null)
                    continue;
                _stamps[username] = new SessionStamp(stamp, credentials);
            }
            catch
            {
                // ignore malformed persisted stamps
            }
        }
    }

    public string? GetStamp(string? username)
    {
        if (string.IsNullOrEmpty(username))
            return null;
        lock (_sync)
            return _stamps.TryGetValue(username, out var record) ? record.Value : null;
    }

    public bool Renew(string? username)
    {
        if (string.IsNullOrEmpty(username))
            return false;
        lock (_sync)
        {
            if (!_stamps.TryGetValue(username, out var current))
                return false;
            SetStampLocked(username, current.Credentials);
            return true;
        }
    }

    public void Sync(IReadOnlyDictionary<string, Account> accounts)
    {
        lock (_sync)
        {
            foreach (var username in _stamps.Keys.ToList())
            {
                if (accounts.ContainsKey(username))
                    continue;
                _stamps.Remove(username);
                if (_persistent && _store is not null)
                {
                    try { _store.Delete(HfsKeys.SessionStamp(username)); } catch { }
                }
            }
            foreach (var (username, account) in accounts)
            {
                var credentials = ComputeCredentials(account);
                if (_stamps.TryGetValue(username, out var current) && current.Credentials == credentials)
                    continue;
                SetStampLocked(username, credentials);
            }
        }
    }

    private static string ComputeCredentials(Account? account)
    {
        var array = new JsonArray(
            (JsonNode?)JsonValue.Create(account?.Srp),
            (JsonNode?)JsonValue.Create(account?.Password),
            (JsonNode?)account?.Plugin?.DeepClone());
        var json = array.ToJsonString();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexStringLower(hash);
    }

    private void SetStampLocked(string username, string credentials)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var random = Random.Shared.Next(0, 1000).ToString("D3", System.Globalization.CultureInfo.InvariantCulture);
        var stamp = now.ToString(System.Globalization.CultureInfo.InvariantCulture) + "." + random;
        _stamps[username] = new SessionStamp(stamp, credentials);
        if (_persistent && _store is not null)
        {
            try { _store.SetString(HfsKeys.SessionStamp(username), JsonUtil.ToJson(new JsonObject { ["stamp"] = stamp, ["credentials"] = credentials })); }
            catch (Exception ex) { Console.Error.WriteLine("Failed to persist session stamp: " + ex.Message); }
        }
    }
}
