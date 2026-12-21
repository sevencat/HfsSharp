using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using BLite.Core;
using BLite.Core.KeyValue;

namespace HfsSharp.Storage;

/// <summary>
/// Single-file persistent store backed by BLite's key-value engine.
/// One <see cref="HfsStore"/> instance is expected per process; a lock file
/// prevents two processes from opening the same database concurrently.
/// </summary>
public sealed class HfsStore : IDisposable
{
    private readonly string _lockPath;
    private FileStream? _lockStream;
    private BLiteEngine? _engine;
    private IBLiteKvStore? _kv;
    private bool _disposed;

    public HfsStore(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        DatabasePath = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        _lockPath = DatabasePath + ".lock";
        AcquireLock();

        try
        {
            _engine = new BLiteEngine(DatabasePath);
            _kv = _engine.KvStore;
        }
        catch
        {
            ReleaseLock();
            throw;
        }
    }

    public string DatabasePath { get; }

    private IBLiteKvStore Kv => _kv ?? throw new ObjectDisposedException(nameof(HfsStore));

    private void AcquireLock()
    {
        try
        {
            _lockStream = new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException($"Database '{DatabasePath}' is already opened by another process.", ex);
        }
    }

    private void ReleaseLock()
    {
        if (_lockStream is not null)
        {
            try { _lockStream.Dispose(); } catch { }
            _lockStream = null;
            try { File.Delete(_lockPath); } catch { }
        }
    }

    public bool Exists(string key) => Kv.Exists(key);

    public long? GetLength(string key) => Kv.Get(key)?.LongLength;

    public byte[]? GetBytes(string key) => Kv.Get(key);

    public void SetBytes(string key, byte[] data, TimeSpan? ttl = null)
    {
        if (ttl is { } t)
            Kv.Set(key, data, t);
        else
            Kv.Set(key, data);
    }

    public string? GetString(string key)
    {
        var bytes = Kv.Get(key);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    public void SetString(string key, string value) => Kv.Set(key, Encoding.UTF8.GetBytes(value));

    public T? Get<T>(string key, JsonTypeInfo<T> typeInfo)
    {
        var bytes = Kv.Get(key);
        return bytes is null ? default : JsonSerializer.Deserialize(bytes, typeInfo);
    }

    public void Set<T>(string key, T value, JsonTypeInfo<T> typeInfo) =>
        Kv.Set(key, JsonSerializer.SerializeToUtf8Bytes(value, typeInfo));

    public void Delete(string key) => Kv.Delete(key);

    public IEnumerable<string> ScanKeys(string? prefix = null) =>
        prefix is null || prefix.Length == 0 ? Kv.ScanKeys() : Kv.ScanKeys(prefix);

    /// <summary>Atomically applies a set of writes as a single BLite batch.</summary>
    public int SetMany(IEnumerable<KeyValuePair<string, byte[]>> entries)
    {
        var batch = Kv.Batch();
        var count = 0;
        foreach (var entry in entries)
        {
            batch.Set(entry.Key, entry.Value);
            count++;
        }
        if (count > 0)
            batch.Execute();
        return count;
    }

    /// <summary>Replaces all entries with the given prefix in one batch.</summary>
    public void ReplacePrefix(string prefix, IEnumerable<KeyValuePair<string, byte[]>> entries)
    {
        var existing = ScanKeys(prefix).ToList();
        var batch = Kv.Batch();
        foreach (var key in existing)
            batch.Delete(key);
        foreach (var entry in entries)
        {
            if (entry.Key.StartsWith(prefix, StringComparison.Ordinal))
                batch.Set(entry.Key, entry.Value);
        }
        batch.Execute();
    }

    /// <summary>
    /// Imports a legacy HFS JSON-lines kv file (e.g. data.kv / ips.kv), where each
    /// non-empty line is <c>{"k":"name","v":...}</c>. Values are stored verbatim as
    /// UTF-8 JSON under <paramref name="keyPrefix"/>.
    /// </summary>
    public int ImportLegacyKvJsonLines(string filePath, string keyPrefix, bool overwrite = false)
    {
        if (!File.Exists(filePath))
            return 0;

        var imported = 0;
        using var reader = new StreamReader(filePath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                continue;
            if (!root.TryGetProperty("k", out var kEl) || kEl.ValueKind != JsonValueKind.String)
                continue;
            if (!root.TryGetProperty("v", out var vEl))
                continue;

            var key = keyPrefix + kEl.GetString();
            if (!overwrite && Kv.Exists(key))
                continue;

            Kv.Set(key, Encoding.UTF8.GetBytes(vEl.GetRawText()));
            imported++;
        }
        return imported;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try { _engine?.Dispose(); } catch { }
        _engine = null;
        _kv = null;

        ReleaseLock();
    }
}
