using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HfsSharp.Config;
using HfsSharp.Http;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Plugins;

/// <summary>
/// Persistent per-file download counters backed by a plugin-scoped BLite KV store.
/// Keys mirror the original plugin: URL-decoded URI plus entry path, lowercased.
/// </summary>
public sealed class DownloadCounterService
{
    private const int MaxKeyLength = 512;
    private readonly PluginKvStore _kv;
    private readonly Func<HfsConfig> _config;

    public DownloadCounterService(PluginKvStore kv, Func<HfsConfig> config)
    {
        _kv = kv ?? throw new ArgumentNullException(nameof(kv));
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    public bool ArchivesEnabled
    {
        get
        {
            var cfg = _config();
            if (!cfg.PluginsConfig.TryGetValue(DownloadCounterPlugin.Id, out var element)
                || element.ValueKind != JsonValueKind.Object
                || !element.TryGetProperty("archives", out var value))
                return true;
            return value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String => bool.TryParse(value.GetString(), out var parsed) && parsed,
                _ => true,
            };
        }
    }

    public static string UriToKey(string uri) => Normalize(Decode(uri));

    public static string EntryKey(string listUri, string entryName) =>
        Normalize(UriToKey(listUri) + Normalize(entryName));

    public static string ArchiveEntryKey(string archiveUri, string entryPath) =>
        Normalize(UriToKey(archiveUri) + Normalize(entryPath));

    public long Get(string key)
    {
        var raw = _kv.GetString(Normalize(key));
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    public long GetForEntry(string listUri, string entryName) => Get(EntryKey(listUri, entryName));

    public void Increment(string key)
    {
        var normalized = Normalize(key);
        _kv.SetString(normalized, (Get(normalized) + 1).ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Counts a completed download from the plugin middleware after-callback.</summary>
    public void Record(HttpContext context, HfsRequestState state)
    {
        if (context.Response.StatusCode >= 300
            || state.DownloadCounterIgnore
            || state.ConsiderAsGui
            || !state.IncludesLastByte)
            return;

        if (state.DownloadNode is not null)
        {
            Increment(UriToKey(state.Path));
            return;
        }

        if (!ArchivesEnabled || state.ArchiveEntryPaths is null)
            return;
        foreach (var path in state.ArchiveEntryPaths)
        {
            if (string.IsNullOrEmpty(path) || path.EndsWith('/'))
                continue;
            Increment(ArchiveEntryKey(state.Path, path));
        }
    }

    private static string Decode(string value)
    {
        try { return Uri.UnescapeDataString(value); }
        catch (UriFormatException) { return value; }
    }

    private static string Normalize(string value)
    {
        var lower = value.ToLowerInvariant();
        return lower.Length <= MaxKeyLength
            ? lower
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(lower))).ToLowerInvariant();
    }
}
