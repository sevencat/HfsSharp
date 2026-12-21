using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HfsSharp.Config;
using HfsSharp.Foundation;

namespace HfsSharp.Logging;

/// <summary>Append-only rotating log file (Apache Common Log Format target).</summary>
public sealed class RotatingLogWriter
{
    private readonly object _sync = new();
    private readonly string _name;
    private string _path = "";
    private string _rotation = "";
    private FileStream? _stream;
    private DateTimeOffset? _lastWrite; // local time of latest write (or existing file mtime)
    private bool _closed;

    public RotatingLogWriter(string name, EventBus? events = null)
    {
        _name = name;
        Events = events;
    }

    public string Name => _name;
    public EventBus? Events { get; }

    public string Path
    {
        get
        {
            lock (_sync)
                return _path;
        }
    }

    public bool IsEnabled
    {
        get
        {
            lock (_sync)
                return !string.IsNullOrEmpty(_path);
        }
    }

    public void SetPath(string? path)
    {
        lock (_sync)
        {
            path ??= "";
            if (path == _path && (_stream is not null || path.Length == 0))
                return;
            _path = path;
            CloseStreamLocked();
            _lastWrite = null;
            if (path.Length == 0)
                return;
            try
            {
                var full = System.IO.Path.GetFullPath(path);
                if (File.Exists(full))
                    _lastWrite = new DateTimeOffset(File.GetLastWriteTime(full));
                var dir = System.IO.Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
            }
            catch (Exception ex)
            {
                Console.WriteLine("Cannot create folder for " + path + ": " + ex.Message);
                return;
            }
            TryReopenLocked();
        }
    }

    public void SetRotation(string? rotation)
    {
        lock (_sync)
            _rotation = rotation ?? "";
    }

    private bool TryReopenLocked()
    {
        CloseStreamLocked();
        if (_path.Length == 0)
            return false;
        try
        {
            var full = System.IO.Path.GetFullPath(_path);
            var dir = System.IO.Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            _stream = new FileStream(full, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Cannot write log file {_path}: {ex.Message}");
            _stream = null;
            return false;
        }
    }

    public void Reopen()
    {
        lock (_sync)
            TryReopenLocked();
    }

    private void CloseStreamLocked()
    {
        if (_stream is null)
            return;
        try { _stream.Dispose(); } catch { }
        _stream = null;
    }

    /// <summary>Appends a line, rotating the file first when the rotation period elapsed.</summary>
    public void WriteLine(string line, DateTimeOffset now)
    {
        lock (_sync)
        {
            if (_closed || _path.Length == 0)
                return;
            if (_stream is null && !TryReopenLocked())
                return;

            var rotate = _rotation.Length > 0 ? char.ToLowerInvariant(_rotation[0]) : '\0';
            if (rotate is 'm' or 'd' or 'w' && _lastWrite is { } last)
            {
                var passed = (now - last).TotalMilliseconds - 3_600_000; // be pessimistic about DST changes
                var shouldRotate = rotate switch
                {
                    'm' => passed >= 31 * TimeConstants.DayMs || now.Month != last.Month,
                    'd' => passed >= TimeConstants.DayMs || now.Day != last.Day,
                    'w' => passed >= 7 * TimeConstants.DayMs || now.DayOfWeek < last.DayOfWeek,
                    _ => false,
                };
                if (shouldRotate)
                    RotateLocked(last);
            }

            if (_stream is null)
                return;
            try
            {
                var bytes = Encoding.UTF8.GetBytes(line);
                _stream.Write(bytes, 0, bytes.Length);
                _stream.Flush();
                _lastWrite = now;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Cannot write log file {_path}: {ex.Message}");
                CloseStreamLocked();
            }
        }
    }

    private void RotateLocked(DateTimeOffset last)
    {
        CloseStreamLocked();
        var path = _path;
        var ext = System.IO.Path.GetExtension(path);
        var suffix = "-" + last.LocalDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var at = path.Length - ext.Length;
        var newPath = PathUtil.StrInsert(path, at, suffix);
        try
        {
            var fullOld = System.IO.Path.GetFullPath(path);
            var fullNew = System.IO.Path.GetFullPath(newPath);
            if (File.Exists(fullOld))
            {
                File.Move(fullOld, fullNew, overwrite: true);
                var touch = last.LocalDateTime;
                _ = Task.Run(() => ZipLogFileAsync(fullNew, touch, Events));
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Log rotation failed: " + ex.Message);
        }
        TryReopenLocked();
    }

    /// <summary>Zips a rotated log file, stamps it with the rotation time and deletes the plain file.</summary>
    public static async Task ZipLogFileAsync(string path, DateTime touch, EventBus? events = null)
    {
        var zipPath = path + ".zip";
        try
        {
            await Task.Run(() =>
            {
                using var zipStream = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None);
                using var archive = new ZipArchive(zipStream, ZipArchiveMode.Create);
                archive.CreateEntryFromFile(path, System.IO.Path.GetFileName(path), CompressionLevel.Optimal);
            }).ConfigureAwait(false);
        }
        catch
        {
            try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
            throw;
        }

        try { File.SetLastWriteTime(zipPath, touch); } catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
        if (events is not null)
        {
            var payload = new JsonObject { ["path"] = path, ["zipPath"] = zipPath };
            await events.EmitAsync("logRotated", payload).ConfigureAwait(false);
        }
        try { File.Delete(path); } catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
    }

    /// <summary>Lists rotated files (`name-2*.ext` and `.zip` variants) for the get_log_info API.</summary>
    public IReadOnlyList<RotatedLogFile> GetRotatedFiles()
    {
        string path;
        lock (_sync)
            path = _path;
        if (string.IsNullOrEmpty(path))
            return [];
        string full;
        try { full = System.IO.Path.GetFullPath(path); } catch { return []; }
        var dir = System.IO.Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            return [];
        var fileName = System.IO.Path.GetFileName(full);
        var ext = System.IO.Path.GetExtension(fileName);
        var stem = fileName[..^ext.Length];
        var prefix = stem + "-2";
        var result = new List<RotatedLogFile>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, prefix + "*"))
            {
                var name = System.IO.Path.GetFileName(file);
                var isPlain = name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(ext, StringComparison.Ordinal);
                var isZip = name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(ext + ".zip", StringComparison.Ordinal);
                if (!isPlain && !isZip)
                    continue;
                var info = new FileInfo(file);
                result.Add(new RotatedLogFile(file, info.Length));
            }
        }
        catch
        {
            // ignore directory errors
        }
        result.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return result;
    }

    public void Close()
    {
        lock (_sync)
        {
            _closed = true;
            CloseStreamLocked();
        }
    }
}

public sealed record RotatedLogFile(string Path, long Size);

internal static class TimeConstants
{
    public const double DayMs = 24 * 60 * 60 * 1000.0;
}

/// <summary>Collects non-fatal error messages in debug.log with a size cap (HFS's debug.log).</summary>
public sealed class DebugLog : IDisposable
{
    private readonly object _sync = new();
    private readonly string _path;
    private readonly long _limit;
    private FileStream? _stream;
    private long _lastSizeCheck;
    private bool _reportedFailure;

    public DebugLog(string path = "debug.log", long limit = 1_000_000)
    {
        _path = path;
        _limit = limit;
        _lastSizeCheck = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        EnsureStream();
    }

    public string Path => _path;

    private void EnsureStream()
    {
        if (_stream is not null)
            return;
        try
        {
            var full = System.IO.Path.GetFullPath(_path);
            var dir = System.IO.Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            _stream = new FileStream(full, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        }
        catch
        {
            if (!_reportedFailure)
            {
                _reportedFailure = true;
                Console.WriteLine("Cannot create debug.log");
            }
        }
    }

    public void Write(string message)
    {
        lock (_sync)
        {
            EnsureStream();
            if (_stream is null)
                return;
            try
            {
                var now = DateTimeOffset.Now;
                var line = FormatUtil.FormatTimestamp(now) + " - " + message + "\n";
                var bytes = Encoding.UTF8.GetBytes(line);
                _stream.Write(bytes, 0, bytes.Length);
                _stream.Flush();
                var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (nowMs - _lastSizeCheck >= 24 * 60 * 60 * 1000)
                {
                    _lastSizeCheck = nowMs;
                    if (_stream.Length >= _limit)
                    {
                        _stream.Dispose();
                        _stream = null;
                        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_path)) ?? "";
                        var oldPath = System.IO.Path.Combine(dir, "old-" + System.IO.Path.GetFileName(_path));
                        try { File.Move(_path, oldPath, overwrite: true); } catch { }
                        EnsureStream();
                    }
                }
            }
            catch
            {
                try { _stream?.Dispose(); } catch { }
                _stream = null;
            }
        }
    }

    public void Error(string message)
    {
        Console.Error.WriteLine(message);
        Write(message);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            try { _stream?.Dispose(); } catch { }
            _stream = null;
        }
    }
}

/// <summary>Recognizes network errors that should not be reported as server failures.</summary>
public static class ErrorClassifier
{
    public static bool IsIgnorable(Exception? ex)
    {
        while (ex is not null)
        {
            if (ex is OperationCanceledException or ObjectDisposedException)
                return true;
            if (ex is IOException io)
            {
                var msg = io.Message;
                if (msg.Contains("connection", StringComparison.OrdinalIgnoreCase)
                    || msg.Contains("pipe", StringComparison.OrdinalIgnoreCase)
                    || msg.Contains("forcibly closed", StringComparison.OrdinalIgnoreCase)
                    || msg.Contains("aborted", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            ex = ex.InnerException;
        }
        return false;
    }
}

/// <summary>Snapshot of log-related configuration compiled for fast filtering.</summary>
public sealed class LoggingOptions
{
    public string Rotation { get; init; } = "weekly";
    public Func<string, bool> DontLogNet { get; init; } = _ => false;
    public bool LogUa { get; init; }
    public bool LogSpam { get; init; }
    public Regex? SpamRegex { get; init; }
    public bool LogHost { get; init; }
    public bool LogGui { get; init; }
    public bool LogApi { get; init; } = true;
    public bool Debug { get; init; }
}

/// <summary>Per-request state collected by the access-log middleware (stored in HttpContext.Items).</summary>
public sealed class AccessLogState
{
    public const string ItemKey = "hfs.accessLogState";
    public const string UserItemKey = "hfs.username";
    public const string ExtraItemKey = "hfs.logExtra";
    public const string SafeUrlItemKey = "hfs.safeUrl";
    public const string LengthItemKey = "hfs.length";
    public const string DontLogItemKey = "hfs.dontLog";
    public const string GuiItemKey = "hfs.considerAsGui";
    public const string GeoCountryItemKey = "hfs.geoCountry";
    public const string VfsNodeItemKey = "hfs.vfsNode";
    public const string UploadSizeItemKey = "hfs.uploadSize";
    public const string UploadsItemKey = "hfs.uploads";
    public const string IncludesLastByteItemKey = "hfs.includesLastByte";
    public const string SpamItemKey = "hfs.spam";

    public DateTimeOffset StartTime { get; init; } = DateTimeOffset.Now;
    public string? UserAtStart { get; init; }
    public int _completed; // atomic guard
}

/// <summary>Manages access/error logs, config subscriptions and log formatting.</summary>
public sealed class LogManager : IDisposable
{
    private readonly HfsConfigService _config;
    private readonly EventBus _events;
    private volatile LoggingOptions _options;
    private LoggingOptions _lastBuilt = new();
    private string? _lastLogPath;
    private string? _lastErrorPath;

    public LogManager(HfsConfigService config, EventBus events, bool enableDebugLog = true)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        Access = new RotatingLogWriter("log", events);
        Error = new RotatingLogWriter("error_log", events);
        Debug = enableDebugLog ? new DebugLog() : null;
        _options = BuildOptions(config.Current);
        Refresh();
        config.Subscribe(_ => Refresh());
    }

    public RotatingLogWriter Access { get; }
    public RotatingLogWriter Error { get; }
    public DebugLog? Debug { get; }

    public LoggingOptions Options => _options;

    public Regex? CompileSpamRegex(string? pattern)
    {
        if (string.IsNullOrEmpty(pattern))
            return null;
        try
        {
            return new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine("Invalid log_spam_regex: " + ex.Message);
            return null;
        }
    }

    private LoggingOptions BuildOptions(HfsConfig cfg) => new()
    {
        Rotation = cfg.LogRotation,
        DontLogNet = NetMatcher.Compile(cfg.DontLogNet),
        LogUa = cfg.LogUa,
        LogSpam = cfg.LogSpam,
        SpamRegex = CompileSpamRegex(cfg.LogSpamRegex),
        LogHost = cfg.LogHost,
        LogGui = cfg.LogGui,
        LogApi = cfg.LogApi,
        Debug = cfg.Debug,
    };

    private void Refresh()
    {
        var cfg = _config.Current;
        _options = BuildOptions(cfg);
        if (cfg.Log != _lastLogPath)
        {
            _lastLogPath = cfg.Log;
            Access.SetRotation(_options.Rotation);
            Access.SetPath(cfg.Log);
        }
        else
        {
            Access.SetRotation(_options.Rotation);
        }
        if (cfg.ErrorLog != _lastErrorPath)
        {
            _lastErrorPath = cfg.ErrorLog;
            Error.SetRotation(_options.Rotation);
            Error.SetPath(cfg.ErrorLog);
        }
        else
        {
            Error.SetRotation(_options.Rotation);
        }
        _lastBuilt = _options;
        if (_options.Debug)
            Console.WriteLine("Access log file: " + (string.IsNullOrEmpty(cfg.Log) ? "disabled" : cfg.Log));
    }

    public IReadOnlyDictionary<string, IReadOnlyList<RotatedLogFile>> GetRotatedFiles() => new Dictionary<string, IReadOnlyList<RotatedLogFile>>
    {
        [Access.Name] = Access.GetRotatedFiles(),
        [Error.Name] = Error.GetRotatedFiles(),
    };

    public static string FormatDateForLog(DateTimeOffset value)
    {
        var local = value.LocalDateTime;
        var offset = value.Offset;
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        var abs = offset.Duration();
        var offsetText = sign + abs.Hours.ToString("00", CultureInfo.InvariantCulture) + abs.Minutes.ToString("00", CultureInfo.InvariantCulture);
        return $"{local.Day:00}/{local.ToString("MMM", CultureInfo.InvariantCulture)}/{local.Year:0000}:{local:HH:mm:ss} {offsetText}";
    }

    public async Task CompleteRequestAsync(HttpContext context, AccessLogState state, Func<HttpContext, Task<bool>>? vfsNodeExists = null)
    {
        if (Interlocked.Exchange(ref state._completed, 1) != 0)
            return;

        var opts = _options;
        var response = context.Response;
        var request = context.Request;
        var method = request.Method;
        var path = request.Path.Value ?? "/";
        var originalUrl = path + request.QueryString.Value;
        var aborted = context.RequestAborted.IsCancellationRequested;
        if (aborted)
            MergeExtra(context, new JsonObject { ["aborted"] = true });

        if (opts.Debug && !GetBoolItem(context, AccessLogState.DontLogItemKey))
            Console.WriteLine($"{response.StatusCode} {method} {originalUrl} {(aborted ? "(aborted)" : "")}");

        var spamDetected = false;
        if (!opts.LogSpam)
        {
            if (originalUrl.Contains("{.exec|", StringComparison.Ordinal))
            {
                spamDetected = true;
            }
            else if (opts.SpamRegex is { } regex)
            {
                bool regexMatch;
                try { regexMatch = regex.IsMatch(path); }
                catch (RegexMatchTimeoutException) { regexMatch = false; }
                if (regexMatch && (response.StatusCode == 404 || response.StatusCode == 307))
                {
                    if (response.StatusCode == 404)
                        spamDetected = true;
                    else
                    {
                        var hasNode = false;
                        if (vfsNodeExists is not null)
                        {
                            try { hasNode = await vfsNodeExists(context).ConfigureAwait(false); }
                            catch { hasNode = false; }
                        }
                        else if (context.Items.TryGetValue(AccessLogState.VfsNodeItemKey, out var nodeObj))
                            hasNode = nodeObj is not null && !Equals(nodeObj, false);
                        if (!hasNode)
                            spamDetected = true;
                    }
                }
            }
        }
        if (spamDetected)
        {
            context.Items[AccessLogState.SpamItemKey] = true;
            _events.Emit("spam", context);
            return;
        }

        if (GetBoolItem(context, AccessLogState.DontLogItemKey))
            return;
        if (GetBoolItem(context, AccessLogState.GuiItemKey) && !opts.LogGui)
            return;

        var ip = NormalizeClientIp(context);
        if (opts.DontLogNet(ip))
            return;

        var status = response.StatusCode;
        var isError = status >= 400;
        var writer = isError ? Error : Access;
        if (!writer.IsEnabled)
            return;

        var beforeLogResult = _events.Emit("beforeLog", context);
        if (beforeLogResult.IsDefaultPrevented)
            return;

        var now = DateTimeOffset.Now;
        var user = context.Items.TryGetValue(AccessLogState.UserItemKey, out var userObj) && userObj is string currentUser && currentUser.Length > 0
            ? currentUser
            : state.UserAtStart ?? "-";

        long? length = null;
        if (context.Items.TryGetValue(AccessLogState.LengthItemKey, out var lengthObj))
        {
            if (lengthObj is long l) length = l;
            else if (lengthObj is int i) length = i;
            else if (lengthObj is string ls && long.TryParse(ls, out var parsed)) length = parsed;
        }
        else if (response.ContentLength is { } contentLength)
        {
            length = contentLength;
        }

        var uri = context.Items.TryGetValue(AccessLogState.SafeUrlItemKey, out var safeUrl) && safeUrl is string s && s.Length > 0
            ? s
            : originalUrl;

        var durationMs = Math.Max(0.001, (now - state.StartTime).TotalMilliseconds);
        var durationSec = durationMs / 1000.0;
        var extra = context.Items.TryGetValue(AccessLogState.ExtraItemKey, out var extraObj) && extraObj is JsonObject existing
            ? (JsonObject)existing.DeepClone()
            : new JsonObject();

        var isDownload = context.Items.ContainsKey(AccessLogState.VfsNodeItemKey)
            && !string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase)
            && status < 400;
        if (isDownload && length is { } dlLength)
        {
            var len = Math.Max(0, dlLength);
            var speed = (long)Math.Round(len / durationSec);
            extra["speed"] = speed;
            if (GetBoolItem(context, AccessLogState.IncludesLastByteItemKey)
                && context.Items.TryGetValue(AccessLogState.VfsNodeItemKey, out var completedObj) && completedObj is true)
                extra["dl"] = 1;
        }
        if (context.Items.TryGetValue(AccessLogState.UploadSizeItemKey, out var upObj) && TryGetLong(upObj, out var uploadSize))
        {
            if (context.Items.TryGetValue(AccessLogState.UploadsItemKey, out var uploadsObj))
                extra["ul"] = ToJsonNode(uploadsObj);
            extra["size"] = uploadSize;
            extra["speed"] = (long)Math.Round(uploadSize / durationSec);
        }
        if (context.Items.TryGetValue(AccessLogState.GeoCountryItemKey, out var geoObj) && geoObj is string geo && geo.Length > 0)
            extra["country"] = geo;
        if (opts.LogUa)
        {
            var ua = request.Headers.UserAgent.ToString();
            if (!string.IsNullOrEmpty(ua))
                extra["ua"] = ua;
        }
        if (opts.LogHost)
        {
            var host = request.Host.Value;
            if (!string.IsNullOrEmpty(host))
                extra["host"] = host;
        }

        var extraText = extra.Count == 0 ? "" : JsonUtil.QuoteJsonString(JsonUtil.ToJson(extra));
        var httpVersion = ExtractHttpVersion(request.Protocol);
        var line = string.Format(CultureInfo.InvariantCulture,
            "{0} - {1} [{2}] \"{3} {4} HTTP/{5}\" {6} {7} {8}\n",
            ip,
            string.IsNullOrEmpty(user) ? "-" : user,
            FormatDateForLog(now),
            method,
            uri,
            httpVersion,
            status,
            length?.ToString(CultureInfo.InvariantCulture) ?? "-",
            extraText);

        writer.WriteLine(line, now);

        if (_events.AnyListener(writer.Name))
        {
            var payload = new JsonObject
            {
                ["length"] = length,
                ["user"] = user,
                ["ts"] = now.ToString("O", CultureInfo.InvariantCulture),
                ["uri"] = uri,
                ["extra"] = extra.DeepClone(),
            };
            _events.Emit(writer.Name, new LogEventPayload(context, payload));
        }
    }

    internal static void MergeExtra(HttpContext context, JsonObject extra)
    {
        if (context.Items.TryGetValue(AccessLogState.ExtraItemKey, out var existing) && existing is JsonObject obj)
        {
            foreach (var kv in extra)
                obj[kv.Key] = kv.Value?.DeepClone();
        }
        else
        {
            context.Items[AccessLogState.ExtraItemKey] = extra;
        }
    }

    public static void SetLogExtra(HttpContext context, JsonObject extra, JsonObject? parameters = null)
    {
        var merged = (JsonObject)extra.DeepClone();
        if (parameters is not null)
            merged["params"] = parameters.DeepClone();
        MergeExtra(context, merged);
    }

    private static bool GetBoolItem(HttpContext context, string key) =>
        context.Items.TryGetValue(key, out var value) && value is true;

    private static string NormalizeClientIp(HttpContext context)
    {
        if (context.Items.TryGetValue(Http.HfsRequestState.ClientIpItemKey, out var resolved) && resolved is string ip && ip.Length > 0)
            return ip;
        var address = context.Connection.RemoteIpAddress;
        if (address is null)
            return "127.0.0.1";
        if (address.IsIPv4MappedToIPv6)
            return address.MapToIPv4().ToString();
        return address.ToString();
    }

    private static string ExtractHttpVersion(string? protocol)
    {
        if (string.IsNullOrEmpty(protocol))
            return "1.1";
        return protocol.StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase) ? protocol[5..] : protocol;
    }

    private static bool TryGetLong(object? value, out long result)
    {
        switch (value)
        {
            case long l: result = l; return true;
            case int i: result = i; return true;
            case short s: result = s; return true;
            case byte b: result = b; return true;
            case string str when long.TryParse(str, out var parsed): result = parsed; return true;
            default: result = 0; return false;
        }
    }

    private static JsonNode? ToJsonNode(object? value) => value switch
    {
        null => null,
        JsonNode node => node.DeepClone(),
        bool b => JsonValue.Create(b),
        int i => JsonValue.Create(i),
        long l => JsonValue.Create(l),
        double d => JsonValue.Create(d),
        decimal m => JsonValue.Create(m),
        string s => JsonValue.Create(s),
        _ => JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture)),
    };

    public void Close()
    {
        Access.Close();
        Error.Close();
        Debug?.Dispose();
    }

    public void Dispose() => Close();
}

public sealed record LogEventPayload(HttpContext Context, JsonObject Data);
