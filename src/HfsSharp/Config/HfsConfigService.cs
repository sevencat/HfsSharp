using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Storage;

namespace HfsSharp.Config;

public sealed record ConfigChanged(string Key, JsonElement? OldValue, JsonElement? NewValue);

public sealed class ConfigException : Exception
{
    public ConfigException(string message) : base(message) { }
    public ConfigException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Holds the current configuration, persists it in the BLite store as a single JSON
/// snapshot and notifies subscribers on changes.
/// </summary>
public sealed class HfsConfigService
{
    public const string StorageKey = HfsKeys.ConfigPrefix + "value";

    private readonly HfsStore _store;
    private readonly object _sync = new();
    private HfsConfig _current;
    private readonly Dictionary<string, List<Action<ConfigChanged>>> _keySubscribers = new();
    private readonly List<Action<IReadOnlyList<ConfigChanged>>> _anySubscribers = [];

    [ThreadStatic]
    private static HashSet<string>? _activeKeys;

    private static readonly Lazy<JsonObject> DefaultNode = new(() =>
        JsonSerializer.SerializeToNode(new HfsConfig(), HfsJsonContext.Default.HfsConfig) as JsonObject
        ?? throw new InvalidOperationException("Cannot serialize default configuration."));

    private static readonly Lazy<HashSet<string>> KnownKeys = new(() =>
        DefaultNode.Value.Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal));

    public HfsConfigService(HfsStore store, bool load = true)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _current = load ? Load() : new HfsConfig();
    }

    public HfsConfig Current => Volatile.Read(ref _current);

    /// <summary>True when the store already contained a persisted configuration snapshot at startup.</summary>
    public bool HadStoredConfig { get; private set; }

    /// <summary>True when a configuration snapshot exists in the store now.</summary>
    public bool HasPersistedConfig => HadStoredConfig || _store.Exists(StorageKey);

    /// <summary>Non-null when a persisted configuration could not be read and defaults were used instead.</summary>
    public string? LoadError { get; private set; }

    public static bool IsKnownKey(string key) => KnownKeys.Value.Contains(key);

    public static IReadOnlyCollection<string> AllKeys => KnownKeys.Value;

    /// <summary>Warning emitted when a legacy HFS <c>server_code</c> value is present but ignored.</summary>
    public const string LegacyServerCodeWarning =
        "server_code is ignored: user JavaScript execution is not supported.";

    /// <summary>Legacy server_code stays readable for compatibility but is never executed.</summary>
    public static bool NeedsLegacyServerCodeWarning(HfsConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return !string.IsNullOrWhiteSpace(config.ServerCode);
    }

    private HfsConfig Load()
    {
        var text = _store.GetString(StorageKey);
        if (string.IsNullOrWhiteSpace(text))
            return new HfsConfig();

        try
        {
            var loaded = JsonSerializer.Deserialize(text, HfsJsonContext.Default.HfsConfig);
            if (loaded is not null)
            {
                HadStoredConfig = true;
                return loaded;
            }
        }
        catch (Exception ex)
        {
            LoadError = ex.Message;
        }
        return new HfsConfig();
    }

    /// <summary>Typed update, e.g. <c>service.Update(c =&gt; c with { Port = 9000 })</c>.</summary>
    public IReadOnlyList<ConfigChanged> Update(Func<HfsConfig, HfsConfig> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);

        List<ConfigChanged> changes;
        lock (_sync)
        {
            var oldNode = ToNode(_current);
            var newConfig = mutate(_current) ?? throw new ConfigException("Configuration mutation returned null.");
            var newNode = ToNode(newConfig);
            changes = Diff(oldNode, newNode);
            if (changes.Count == 0)
                return [];

            Persist(newConfig);
            Volatile.Write(ref _current, newConfig);
        }
        Notify(changes);
        return changes;
    }

    /// <summary>
    /// Generic update used by CLI, environment variables and the admin API.
    /// A null value (or <see cref="JsonValueKind.Undefined"/>) resets the key to its default.
    /// </summary>
    public IReadOnlyList<ConfigChanged> SetValues(IReadOnlyDictionary<string, JsonElement?> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        List<ConfigChanged> changes;
        lock (_sync)
        {
            if (values.Count == 0)
                return [];

            var oldNode = ToNode(_current);
            var work = oldNode.DeepClone().AsObject();
            var defaults = DefaultNode.Value;

            foreach (var (key, value) in values)
            {
                if (!KnownKeys.Value.Contains(key))
                    throw new ConfigException($"Unknown configuration key: {key}");

                if (value is null || value.Value.ValueKind == JsonValueKind.Undefined)
                    work[key] = defaults[key]?.DeepClone();
                else
                    work[key] = JsonNode.Parse(value.Value.GetRawText());
            }

            HfsConfig newConfig;
            try
            {
                newConfig = work.Deserialize(HfsJsonContext.Default.HfsConfig)
                    ?? throw new ConfigException("Configuration deserialization returned null.");
            }
            catch (JsonException ex)
            {
                throw new ConfigException("Invalid configuration value: " + ex.Message, ex);
            }
            catch (InvalidOperationException ex)
            {
                throw new ConfigException("Invalid configuration value: " + ex.Message, ex);
            }

            var newNode = ToNode(newConfig);
            changes = Diff(oldNode, newNode);
            if (changes.Count == 0)
                return [];

            Persist(newConfig);
            Volatile.Write(ref _current, newConfig);
        }
        Notify(changes);
        return changes;
    }

    public IReadOnlyList<ConfigChanged> SetValue(string key, JsonElement? value) =>
        SetValues(new Dictionary<string, JsonElement?> { [key] = value });

    private void Persist(HfsConfig config)
    {
        var json = JsonSerializer.Serialize(config, HfsJsonContext.Default.HfsConfig);
        _store.SetString(StorageKey, json);
    }

    /// <summary>Returns the whole configuration as a name -> value map, optionally filtered.</summary>
    public Dictionary<string, JsonElement> GetWholeConfig(IEnumerable<string>? omit = null, IEnumerable<string>? only = null)
    {
        var node = ToNode(Current);
        var omitSet = omit?.ToHashSet(StringComparer.Ordinal);
        var onlySet = only?.ToHashSet(StringComparer.Ordinal);
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, value) in node)
        {
            if (omitSet?.Contains(key) == true)
                continue;
            if (onlySet is not null && !onlySet.Contains(key))
                continue;
            result[key] = ToElement(value) ?? default;
        }
        return result;
    }

    public JsonElement? GetRawValue(string key)
    {
        if (!KnownKeys.Value.Contains(key))
            throw new ConfigException($"Unknown configuration key: {key}");
        var node = ToNode(Current);
        return ToElement(node[key]);
    }

    public IDisposable Subscribe(string key, Action<ConfigChanged> callback)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(callback);
        if (!KnownKeys.Value.Contains(key))
            throw new ArgumentException($"Unknown configuration key: {key}", nameof(key));

        lock (_sync)
        {
            if (!_keySubscribers.TryGetValue(key, out var list))
            {
                list = [];
                _keySubscribers[key] = list;
            }
            list.Add(callback);
        }
        return new Unsubscriber(() =>
        {
            lock (_sync)
            {
                if (_keySubscribers.TryGetValue(key, out var list))
                    list.Remove(callback);
            }
        });
    }

    public IDisposable Subscribe(Action<IReadOnlyList<ConfigChanged>> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_sync)
            _anySubscribers.Add(callback);
        return new Unsubscriber(() =>
        {
            lock (_sync)
                _anySubscribers.Remove(callback);
        });
    }

    private void Notify(IReadOnlyList<ConfigChanged> changes)
    {
        List<Action<IReadOnlyList<ConfigChanged>>> anyCallbacks;
        lock (_sync)
            anyCallbacks = [.. _anySubscribers];

        var active = _activeKeys ??= new HashSet<string>(StringComparer.Ordinal);
        foreach (var change in changes)
        {
            if (!active.Add(change.Key))
                continue; // avoid infinite loops when a subscriber changes the same key
            try
            {
                List<Action<ConfigChanged>> keyCallbacks;
                lock (_sync)
                {
                    keyCallbacks = _keySubscribers.TryGetValue(change.Key, out var list) ? [.. list] : [];
                }
                foreach (var callback in keyCallbacks)
                {
                    try { callback(change); }
                    catch (Exception ex) { Console.Error.WriteLine($"Config subscriber failed for '{change.Key}': {ex.Message}"); }
                }
            }
            finally
            {
                active.Remove(change.Key);
            }
        }

        foreach (var callback in anyCallbacks)
        {
            try { callback(changes); }
            catch (Exception ex) { Console.Error.WriteLine($"Config subscriber failed: {ex.Message}"); }
        }
    }

    private static JsonObject ToNode(HfsConfig config) =>
        JsonSerializer.SerializeToNode(config, HfsJsonContext.Default.HfsConfig) as JsonObject
        ?? throw new InvalidOperationException("Cannot serialize configuration.");

    private static JsonElement? ToElement(JsonNode? node)
    {
        if (node is null)
            return null;
        using var doc = JsonDocument.Parse(node.ToJsonString());
        return doc.RootElement.Clone();
    }

    private static List<ConfigChanged> Diff(JsonObject oldNode, JsonObject newNode)
    {
        var changes = new List<ConfigChanged>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in oldNode) keys.Add(kv.Key);
        foreach (var kv in newNode) keys.Add(kv.Key);

        // preserve a stable order: property order of the new node first, then removed keys
        var ordered = new List<string>(newNode.Count + oldNode.Count);
        foreach (var kv in newNode) ordered.Add(kv.Key);
        foreach (var key in oldNode)
        {
            if (!newNode.ContainsKey(key.Key))
                ordered.Add(key.Key);
        }

        foreach (var key in ordered)
        {
            oldNode.TryGetPropertyValue(key, out var oldValue);
            newNode.TryGetPropertyValue(key, out var newValue);
            if (JsonNode.DeepEquals(oldValue, newValue))
                continue;
            changes.Add(new ConfigChanged(key, ToElement(oldValue), ToElement(newValue)));
        }
        return changes;
    }

    private sealed class Unsubscriber(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}
