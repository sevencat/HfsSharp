namespace HfsSharp.Foundation;

/// <summary>
/// Thread-safe TTL cache mirroring HFS's expiringCache: values are cached for a
/// fixed TTL after creation; null results and failures are not cached; async
/// creators start the TTL when they complete successfully.
/// </summary>
public sealed class ExpiringCache<TKey, TValue> where TKey : notnull
{
    private sealed class Entry
    {
        public bool HasValue;
        public TValue? Value;
        public long ExpiresAt;
        public Task<TValue?>? Pending;
    }

    private readonly object _sync = new();
    private readonly Dictionary<TKey, Entry> _entries = new();
    private readonly TimeSpan _ttl;

    public ExpiringCache(TimeSpan ttl)
    {
        if (ttl <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(ttl), "invalid TTL");
        _ttl = ttl;
    }

    public int Count
    {
        get
        {
            lock (_sync)
                return _entries.Count;
        }
    }

    public TValue? TryGet(TKey key, Func<TKey, TValue?> creator)
    {
        ArgumentNullException.ThrowIfNull(creator);
        var now = Environment.TickCount64;
        lock (_sync)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                if (existing.HasValue)
                {
                    if (existing.ExpiresAt > now)
                        return existing.Value;
                    _entries.Remove(key);
                }
                else if (existing.Pending is null)
                {
                    _entries.Remove(key);
                }
                else
                {
                    // An async entry is in flight; fall through to create a sync result for this caller.
                }
            }

            var value = creator(key);
            if (value is null)
                return default;

            _entries[key] = new Entry
            {
                HasValue = true,
                Value = value,
                ExpiresAt = now + (long)_ttl.TotalMilliseconds,
            };
            return value;
        }
    }

    public Task<TValue?> TryGetAsync(TKey key, Func<TKey, Task<TValue?>> creator)
    {
        ArgumentNullException.ThrowIfNull(creator);
        var now = Environment.TickCount64;
        lock (_sync)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                if (existing.Pending is not null)
                    return existing.Pending;
                if (existing.HasValue && existing.ExpiresAt > now)
                    return Task.FromResult<TValue?>(existing.Value);
                _entries.Remove(key);
            }

            Task<TValue?> task;
            try
            {
                task = creator(key);
            }
            catch (Exception ex)
            {
                return Task.FromException<TValue?>(ex);
            }

            var entry = new Entry { Pending = task };
            _entries[key] = entry;
            _ = CompleteAsync(key, entry, task);
            return task;
        }
    }

    private async Task CompleteAsync(TKey key, Entry entry, Task<TValue?> task)
    {
        try
        {
            var value = await task.ConfigureAwait(false);
            lock (_sync)
            {
                if (!_entries.TryGetValue(key, out var current) || !ReferenceEquals(current, entry))
                    return;
                if (value is null)
                {
                    _entries.Remove(key);
                    return;
                }
                entry.HasValue = true;
                entry.Value = value;
                entry.ExpiresAt = Environment.TickCount64 + (long)_ttl.TotalMilliseconds;
                entry.Pending = null;
            }
        }
        catch
        {
            lock (_sync)
            {
                if (_entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
                    _entries.Remove(key);
            }
        }
    }

    public bool TryGetValue(TKey key, out TValue? value)
    {
        lock (_sync)
        {
            if (_entries.TryGetValue(key, out var entry) && entry.HasValue)
            {
                if (entry.ExpiresAt > Environment.TickCount64)
                {
                    value = entry.Value;
                    return true;
                }
                _entries.Remove(key);
            }
        }
        value = default;
        return false;
    }

    public bool Invalidate(TKey key)
    {
        lock (_sync)
            return _entries.Remove(key);
    }

    public void Clear()
    {
        lock (_sync)
            _entries.Clear();
    }
}
