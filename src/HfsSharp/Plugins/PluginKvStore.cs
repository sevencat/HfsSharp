using System.Text.Json.Serialization.Metadata;
using HfsSharp.Storage;

namespace HfsSharp.Plugins;

/// <summary>
/// Per-plugin BLite key-value namespace. Keys are escaped and prefixed with the
/// plugin id so two plugins cannot read or overwrite each other's data. Values are
/// persisted in the shared <c>hfs.blite</c> file and survive reload/restart.
/// </summary>
public sealed class PluginKvStore
{
    private readonly HfsStore _store;
    private readonly string _prefix;

    public PluginKvStore(HfsStore store, string pluginId)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        ValidatePluginId(pluginId);
        _prefix = HfsKeys.PluginPrefix + "kv:" + Uri.EscapeDataString(pluginId) + ":";
    }

    public string KeyPrefix => _prefix;

    public bool Exists(string key)
    {
        ValidateKey(key);
        return _store.Exists(FullKey(key));
    }

    public byte[]? GetBytes(string key)
    {
        ValidateKey(key);
        return _store.GetBytes(FullKey(key));
    }

    public void SetBytes(string key, byte[] data, TimeSpan? ttl = null)
    {
        ValidateKey(key);
        ArgumentNullException.ThrowIfNull(data);
        _store.SetBytes(FullKey(key), data, ttl);
    }

    public string? GetString(string key)
    {
        ValidateKey(key);
        return _store.GetString(FullKey(key));
    }

    public void SetString(string key, string value)
    {
        ValidateKey(key);
        ArgumentNullException.ThrowIfNull(value);
        _store.SetString(FullKey(key), value);
    }

    public T? Get<T>(string key, JsonTypeInfo<T> typeInfo)
    {
        ValidateKey(key);
        ArgumentNullException.ThrowIfNull(typeInfo);
        return _store.Get(FullKey(key), typeInfo);
    }

    public void Set<T>(string key, T value, JsonTypeInfo<T> typeInfo)
    {
        ValidateKey(key);
        ArgumentNullException.ThrowIfNull(typeInfo);
        _store.Set(FullKey(key), value, typeInfo);
    }

    public bool Delete(string key)
    {
        ValidateKey(key);
        var full = FullKey(key);
        if (!_store.Exists(full))
            return false;
        _store.Delete(full);
        return true;
    }

    /// <summary>Returns relative (unescaped) keys under this plugin's namespace.</summary>
    public IEnumerable<string> ScanKeys(string? prefix = null)
    {
        if (prefix is not null)
            ValidateKey(prefix);
        var scanPrefix = _prefix + Uri.EscapeDataString(prefix ?? "");
        foreach (var key in _store.ScanKeys(scanPrefix))
            yield return Uri.UnescapeDataString(key[_prefix.Length..]);
    }

    public int SetMany(IEnumerable<KeyValuePair<string, byte[]>> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var normalized = new List<KeyValuePair<string, byte[]>>();
        foreach (var (key, data) in entries)
        {
            ValidateKey(key);
            ArgumentNullException.ThrowIfNull(data);
            normalized.Add(new KeyValuePair<string, byte[]>(FullKey(key), data));
        }
        return _store.SetMany(normalized);
    }

    private string FullKey(string key) => _prefix + Uri.EscapeDataString(key);

    private static void ValidatePluginId(string pluginId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        if (!string.Equals(pluginId, pluginId.Trim(), StringComparison.Ordinal))
            throw new ArgumentException("Plugin id cannot have surrounding whitespace.", nameof(pluginId));
    }

    private static void ValidateKey(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (key.Length > 512 || key.Contains('\0', StringComparison.Ordinal))
            throw new ArgumentException("Invalid plugin KV key.", nameof(key));
    }
}
