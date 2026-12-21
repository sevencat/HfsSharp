using System.Globalization;
using System.Text.Json.Nodes;
using HfsSharp.Foundation;
using HfsSharp.Logging;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>
/// Admin APIs for log information, log file download and live log subscriptions.
/// Mirrors HFS's src/api.log.ts contract, including the SendList list protocol.
/// </summary>
public sealed class AdminLogApi : IDisposable
{
    public const string ConsoleEvent = "console";
    public const string DisconnectionEvent = "disconnection";

    public static readonly IReadOnlyList<string> CurrentLogNames = ["log", "error_log"];

    private const int MaxConsoleRecords = 100_000;
    private const int ConsoleTrimCount = 1_000;
    private const int MaxDisconnectionRecords = 1_000;

    private readonly LogManager _logs;
    private readonly IpTrackingService _ips;
    private readonly EventBus _events;
    private readonly object _sync = new();
    private readonly List<JsonObject> _console = [];
    private readonly List<JsonObject> _disconnections = [];
    private readonly Action _offConsole;
    private readonly Action _offDisconnection;
    private bool _disposed;

    public AdminLogApi(LogManager logs, IpTrackingService ips, EventBus events)
    {
        _logs = logs ?? throw new ArgumentNullException(nameof(logs));
        _ips = ips ?? throw new ArgumentNullException(nameof(ips));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _offConsole = _events.On<JsonObject>(ConsoleEvent, record => Append(_console, record, MaxConsoleRecords, ConsoleTrimCount));
        _offDisconnection = _events.On<JsonObject>(DisconnectionEvent, record => Append(_disconnections, record, MaxDisconnectionRecords, 1));
    }

    public void Register(ApiDispatcher api)
    {
        ArgumentNullException.ThrowIfNull(api);
        api.RegisterAdminJson("get_log_info", GetLogInfoAsync);
        api.Register("get_log_file", GetLogFileAsync, admin: true);
        api.RegisterSse<JsonObject>("get_log", GetLog, admin: true);
    }

    /// <summary>Records a console message and emits it to live subscribers.</summary>
    public void RecordConsole(string kind, string message, DateTimeOffset? ts = null)
    {
        var record = new JsonObject
        {
            ["ts"] = FormatTimestamp(ts ?? DateTimeOffset.Now),
            ["k"] = string.IsNullOrEmpty(kind) ? "log" : kind,
            ["msg"] = message ?? "",
        };
        _events.Emit(ConsoleEvent, record);
    }

    /// <summary>Records an explicit disconnection and emits it to live subscribers.</summary>
    public void RecordDisconnection(string ip, string? reason = null, string? country = null, DateTimeOffset? ts = null)
    {
        var record = new JsonObject
        {
            ["ts"] = FormatTimestamp(ts ?? DateTimeOffset.Now),
            ["ip"] = ip ?? "",
        };
        if (!string.IsNullOrEmpty(country))
            record["country"] = country;
        if (!string.IsNullOrEmpty(reason))
            record["msg"] = reason;
        _events.Emit(DisconnectionEvent, record);
    }

    private Task<JsonNode?> GetLogInfoAsync(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        var current = new JsonObject();
        var rotated = new JsonObject();
        foreach (var writer in Writers)
        {
            current[writer.Name] = JsonValue.Create(GetFileSize(writer.Path));
            var files = new JsonArray();
            foreach (var file in writer.GetRotatedFiles())
            {
                files.Add((JsonNode)new JsonObject
                {
                    ["path"] = file.Path,
                    ["size"] = file.Size,
                });
            }
            rotated[writer.Name] = files;
        }
        return Task.FromResult<JsonNode?>(new JsonObject
        {
            ["current"] = current,
            ["rotated"] = rotated,
        });
    }

    private async Task GetLogFileAsync(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        ApiParams.AssertTypes(parameters, "string_undefined", "file", "range");
        var name = ApiParams.String(parameters, "file", "log");
        var rangeText = ApiParams.String(parameters, "range", "");
        var path = ResolveLogPath(name)
            ?? throw new ApiException(HfsUris.HttpNotFound);
        if (string.IsNullOrEmpty(path))
            throw new ApiException(HfsUris.HttpNotAcceptable, "log file disabled");

        var fullPath = System.IO.Path.GetFullPath(path);
        FileInfo info;
        try
        {
            info = new FileInfo(fullPath);
            info.Refresh();
            if (!info.Exists)
                throw new ApiException(HfsUris.HttpNotFound);
        }
        catch (ApiException)
        {
            throw;
        }
        catch
        {
            throw new ApiException(HfsUris.HttpNotFound);
        }

        var parsed = FileDownloadService.ParseRange(rangeText.Length == 0 ? null : "bytes=" + rangeText, info.Length);
        if (parsed.Status >= 400)
        {
            if (parsed.ContentRange is not null)
                context.Response.Headers.ContentRange = parsed.ContentRange;
            throw new ApiException(parsed.Status, parsed.Message ?? "bad range");
        }

        var offset = 0L;
        var length = info.Length;
        if (parsed.Range is { } range)
        {
            offset = range.Start;
            length = range.Length;
            context.Response.StatusCode = HfsUris.HttpPartialContent;
            context.Response.Headers.ContentRange = $"bytes {range.Start}-{range.End}/{info.Length}";
            state.IncludesLastByte = range.End == info.Length - 1;
        }
        else
        {
            context.Response.StatusCode = HfsUris.HttpOk;
            state.IncludesLastByte = true;
        }

        state.GetOrHead = true;
        state.FileSource = fullPath;
        state.Length = length;
        var response = context.Response;
        response.ContentType = fullPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? "application/zip"
            : "text/plain; charset=utf-8";
        response.Headers.ContentDisposition = FileDownloadService.BuildContentDisposition(System.IO.Path.GetFileName(fullPath), attachment: true);
        response.Headers.AcceptRanges = "bytes";
        response.ContentLength = length;
        if (HttpMethods.IsHead(context.Request.Method))
            return;

        try
        {
            await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
                FileOptions.SequentialScan | FileOptions.Asynchronous);
            if (offset > 0)
                stream.Seek(offset, SeekOrigin.Begin);
            var remaining = length;
            var buffer = new byte[64 * 1024];
            while (remaining > 0)
            {
                var wanted = (int)Math.Min(buffer.Length, remaining);
                var read = await stream.ReadAsync(buffer.AsMemory(0, wanted), context.RequestAborted).ConfigureAwait(false);
                if (read == 0)
                    break;
                await response.Body.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted).ConfigureAwait(false);
                remaining -= read;
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // client disconnected
        }
        catch (IOException) when (response.HasStarted)
        {
            // client disconnected while the file was streaming
        }
        catch (IOException)
        {
            throw new ApiException(HfsUris.HttpNotFound);
        }
        catch (UnauthorizedAccessException)
        {
            throw new ApiException(HfsUris.HttpForbidden);
        }
    }

    private SendList<JsonObject> GetLog(HttpContext context, HfsRequestState state, JsonObject parameters)
    {
        ApiParams.AssertTypes(parameters, "string_undefined", "file");
        ApiParams.AssertTypes(parameters, "boolean_undefined", "skipInitial");
        var file = ApiParams.String(parameters, "file", "log");
        var skipInitial = ApiParams.Bool(parameters, "skipInitial");

        Action? off = null;
        return new SendList<JsonObject>(new SendListOptions<JsonObject>
        {
            BufferTime = TimeSpan.FromMilliseconds(10),
            DoAtStart = list =>
            {
                if (string.Equals(file, "disconnections", StringComparison.Ordinal))
                {
                    if (!skipInitial)
                        foreach (var record in Snapshot(_disconnections))
                            list.Add(record);
                    off = _events.On<JsonObject>(DisconnectionEvent, record => list.Add(record));
                    list.Ready();
                    return;
                }
                if (string.Equals(file, "ips", StringComparison.Ordinal))
                {
                    if (!skipInitial)
                        foreach (var (ip, record) in _ips.List())
                            list.Add(ToIpRecord(ip, record));
                    list.Ready();
                    return;
                }
                if (string.Equals(file, "console", StringComparison.Ordinal))
                {
                    if (!skipInitial)
                        foreach (var record in Snapshot(_console))
                            list.Add(record);
                    off = _events.On<JsonObject>(ConsoleEvent, record => list.Add(record));
                    list.Ready();
                    return;
                }

                var names = file.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (names.Length == 0 || names.Any(name => !CurrentLogNames.Contains(name, StringComparer.Ordinal)))
                {
                    list.Error(JsonValue.Create(HfsUris.HttpNotFound), close: true);
                    return;
                }
                var handlers = names.ToDictionary(
                    name => name,
                    name => (HfsEventHandler)((args, _) =>
                    {
                        if (args is LogEventPayload payload)
                            list.Add(ToLogRecord(payload));
                        return null;
                    }));
                off = _events.Multi(handlers);
                list.Ready();
            },
            OnEnd = _ => off?.Invoke(),
        });
    }

    private IEnumerable<RotatingLogWriter> Writers
    {
        get
        {
            yield return _logs.Access;
            yield return _logs.Error;
        }
    }

    private string? ResolveLogPath(string name)
    {
        if (string.Equals(name, _logs.Access.Name, StringComparison.Ordinal))
            return _logs.Access.Path;
        if (string.Equals(name, _logs.Error.Name, StringComparison.Ordinal))
            return _logs.Error.Path;
        foreach (var writer in Writers)
        {
            foreach (var file in writer.GetRotatedFiles())
            {
                if (string.Equals(file.Path, name, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(System.IO.Path.GetFullPath(file.Path), name, StringComparison.OrdinalIgnoreCase))
                    return file.Path;
            }
        }
        return null;
    }

    private static long GetFileSize(string path)
    {
        if (string.IsNullOrEmpty(path))
            return 0;
        try
        {
            var info = new FileInfo(path);
            info.Refresh();
            return info.Exists ? info.Length : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static JsonObject ToIpRecord(string ip, IpRecord record) => new()
    {
        ["ip"] = ip,
        ["ts"] = FormatTimestamp(record.Ts),
        ["country"] = string.IsNullOrEmpty(record.Country) ? null : JsonValue.Create(record.Country),
        ["served"] = record.Served,
        ["failed"] = record.Failed,
    };

    private static JsonObject ToLogRecord(LogEventPayload payload)
    {
        var result = new JsonObject
        {
            ["ip"] = GetClientIp(payload.Context),
            ["method"] = payload.Context.Request.Method,
            ["status"] = payload.Context.Response.StatusCode,
        };
        foreach (var kv in payload.Data)
            result[kv.Key] = kv.Value?.DeepClone();
        return result;
    }

    private static string GetClientIp(HttpContext context)
    {
        if (HfsRequestState.TryGet(context, out var state) && state is not null && !string.IsNullOrEmpty(state.ClientIp))
            return state.ClientIp;
        return HfsRequestState.NormalizeClientIp(context);
    }

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static JsonObject[] Snapshot(List<JsonObject> source)
    {
        lock (source)
            return source.Select(x => (JsonObject)x.DeepClone()).ToArray();
    }

    private static void Append(List<JsonObject> target, JsonObject record, int max, int trim)
    {
        var clone = (JsonObject)record.DeepClone();
        lock (target)
        {
            target.Add(clone);
            if (target.Count > max)
                target.RemoveRange(0, trim);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _offConsole();
        _offDisconnection();
    }
}
