using System.Text;
using System.Text.Json.Nodes;
using HfsSharp.Accounts;
using HfsSharp.Foundation;
using HfsSharp.Logging;
using HfsSharp.Vfs;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>
/// Per-request state corresponding to Koa's ctx.state plus the few Koa context
/// properties HFS relies on (ip, host, path, revProxyPath, safeUrl, ...).
/// Stored in <see cref="HttpContext.Items"/> under <see cref="ItemKey"/>.
/// </summary>
public sealed class HfsRequestState
{
    public const string ItemKey = "hfs.requestState";
    public const string ClientIpItemKey = "hfs.clientIp";

    public required HttpContext Context { get; init; }

    // connection / request identity
    public string ClientIp { get; set; } = "";
    public string Host { get; set; } = "";
    public string OriginalUrl { get; set; } = "";
    public string OriginalPath { get; set; } = "";
    public string Path { get; set; } = "/";
    public string SafeUrl { get; set; } = "";
    public string RevProxyPath { get; set; } = "";
    public bool GetOrHead { get; set; }
    public bool Secure { get; set; }

    // Koa-like state flags
    public bool ConsiderAsGui { get; set; }

    private bool _dontLog;
    public bool DontLog
    {
        get => _dontLog;
        set
        {
            _dontLog = value;
            if (value)
                Context.Items[AccessLogState.DontLogItemKey] = true;
            else
                Context.Items.Remove(AccessLogState.DontLogItemKey);
        }
    }

    public bool SkipFilters { get; set; }
    public bool ServeApp { get; set; }
    public bool Spam { get; set; }
    public string? Root { get; set; }
    public JsonObject? Params { get; set; }
    public JsonObject? Query { get; set; }
    public DateTimeOffset? WhenProxyDetected { get; set; }
    public string? GeoCountry { get; set; }
    public bool GeoBlocked { get; set; }

    private Account? _account;
    public Account? Account
    {
        get => _account;
        set
        {
            _account = value;
            Username = value?.Username;
        }
    }

    private string? _username;
    public string? Username
    {
        get => _username;
        set
        {
            _username = value;
            if (string.IsNullOrEmpty(value))
                Context.Items.Remove(AccessLogState.UserItemKey);
            else
                Context.Items[AccessLogState.UserItemKey] = value;
        }
    }

    public SessionHolder? SessionHolder { get; set; }
    public UrlLoginPageState? UrlLoginPage { get; set; }
    public string? PendingUrlLoginRedirect { get; set; }

    public string? FileSource { get; set; }
    public string? UploadPath { get; set; }
    public long? Length { get; set; }
    public long? UploadSize { get; set; }
    public int? Uploads { get; set; }
    public bool IncludesLastByte { get; set; }
    public JsonObject? LogExtra { get; set; }

    // download-counter plugin markers
    public VfsNode? DownloadNode { get; set; }
    public IReadOnlyList<string>? ArchiveEntryPaths { get; set; }
    public bool DownloadCounterIgnore { get; set; }

    // compression controls (ctx.compress in HFS)
    public bool CompressionDisabled { get; set; }
    public bool CompressionBypassMimeFilter { get; set; }

    // parsed body cache
    public string? RawBody { get; set; }

    public bool IsAborted =>
        Context.RequestAborted.IsCancellationRequested
        || Context.Response.HasStarted && Context.RequestAborted.IsCancellationRequested;

    public static HfsRequestState Get(HttpContext context) =>
        context.Items.TryGetValue(ItemKey, out var value) && value is HfsRequestState state
            ? state
            : throw new InvalidOperationException("HFS request state is not initialized for this request.");

    public static bool TryGet(HttpContext context, out HfsRequestState? state)
    {
        if (context.Items.TryGetValue(ItemKey, out var value) && value is HfsRequestState s)
        {
            state = s;
            return true;
        }
        state = null;
        return false;
    }

    public string? GetHeader(string name)
    {
        if (!Context.Request.Headers.TryGetValue(name, out var values))
            return null;
        return values.Count == 0 ? null : values.ToString();
    }

    public string? GetQueryValue(string key)
    {
        if (Query is null || !Query.TryGetPropertyValue(key, out var node) || node is null)
            return null;
        return node is JsonArray arr
            ? (arr.Count > 0 && arr[0] is JsonValue av && av.TryGetValue<string>(out var first) ? first : null)
            : node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node.ToJsonString();
    }

    public void MarkDontLog()
    {
        DontLog = true;
    }

    public void MarkConsiderAsGui()
    {
        ConsiderAsGui = true;
        Context.Items[AccessLogState.GuiItemKey] = true;
    }

    public void SetLogExtra(JsonObject extra, JsonObject? parameters = null)
    {
        var merged = new JsonObject();
        if (LogExtra is not null)
        {
            foreach (var kv in LogExtra)
                merged[kv.Key] = kv.Value?.DeepClone();
        }
        foreach (var kv in extra)
            merged[kv.Key] = kv.Value?.DeepClone();
        if (parameters is not null)
            merged["params"] = parameters.DeepClone();
        LogExtra = merged;
        Context.Items[AccessLogState.ExtraItemKey] = merged;
    }

    public static string NormalizeClientIp(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address is null)
            return "127.0.0.1";
        if (address.IsIPv4MappedToIPv6)
            return address.MapToIPv4().ToString();
        return address.ToString();
    }

    public static JsonObject ParseQuery(QueryString queryString)
    {
        var result = new JsonObject();
        var text = queryString.HasValue ? queryString.Value![1..] : "";
        if (text.Length == 0)
            return result;
        foreach (var pair in text.Split('&'))
        {
            if (pair.Length == 0)
                continue;
            var eq = pair.IndexOf('=');
            var rawKey = eq < 0 ? pair : pair[..eq];
            var rawValue = eq < 0 ? "" : pair[(eq + 1)..];
            var key = DecodeQueryComponent(rawKey);
            var value = DecodeQueryComponent(rawValue);
            if (result.TryGetPropertyValue(key, out var existing))
            {
                if (existing is JsonArray array)
                {
                    array.Add((JsonNode?)JsonValue.Create(value));
                }
                else
                {
                    var list = new JsonArray();
                    list.Add(existing?.DeepClone());
                    list.Add((JsonNode?)JsonValue.Create(value));
                    result[key] = list;
                }
            }
            else
            {
                result[key] = JsonValue.Create(value);
            }
        }
        return result;
    }

    private static string DecodeQueryComponent(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value.Replace('+', ' '));
        }
        catch
        {
            return value;
        }
    }

    public static string MaskLoginInSafeUrl(string path, QueryString queryString)
    {
        var text = queryString.HasValue ? queryString.Value![1..] : "";
        if (text.Length == 0)
            return path;
        var containsLogin = false;
        var parts = text.Split('&');
        for (var i = 0; i < parts.Length; i++)
        {
            var pair = parts[i];
            var eq = pair.IndexOf('=');
            var key = eq < 0 ? pair : pair[..eq];
            if (string.Equals(Uri.UnescapeDataString(key.Replace('+', ' ')), "login", StringComparison.Ordinal))
            {
                containsLogin = true;
                parts[i] = key + "=...";
            }
        }
        return containsLogin ? path + "?" + string.Join('&', parts) : path + "?" + text;
    }

    public static string BuildOriginalUrl(HttpContext context) =>
        (context.Request.Path.HasValue ? context.Request.Path.Value! : "/") + context.Request.QueryString.Value;

    public static bool HasDirTraversal(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return false;
        // /(^|[/\\])\.\.($|[/\\])/
        var start = 0;
        while (true)
        {
            var idx = path.IndexOf("..", start, StringComparison.Ordinal);
            if (idx < 0)
                return false;
            var before = idx == 0 || path[idx - 1] is '/' or '\\';
            var after = idx + 2 >= path.Length || path[idx + 2] is '/' or '\\';
            if (before && after)
                return true;
            start = idx + 1;
        }
    }

    public static string? ValidateProxyPrefix(string? path, ref string lastProxyPrefix)
    {
        if (string.IsNullOrEmpty(path))
            return "";
        if (path == lastProxyPrefix)
            return path;
        var valid = path.StartsWith('/');
        if (valid)
        {
            var segments = path[1..].Split('/');
            foreach (var segment in segments)
            {
                var name = segment.Replace("%2e", ".", StringComparison.OrdinalIgnoreCase);
                if (name is "." or "..")
                {
                    valid = false;
                    break;
                }
                if (!IsValidPrefixSegment(segment))
                {
                    valid = false;
                    break;
                }
            }
        }
        var result = valid ? path : "";
        lastProxyPrefix = result;
        return result;
    }

    private static bool IsValidPrefixSegment(string segment)
    {
        if (segment.Length == 0)
            return false;
        var i = 0;
        while (i < segment.Length)
        {
            var c = segment[i];
            if (c == '%')
            {
                if (i + 2 >= segment.Length || !char.IsAsciiHexDigit(segment[i + 1]) || !char.IsAsciiHexDigit(segment[i + 2]))
                    return false;
                i += 3;
                continue;
            }
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '!' or '$' or '&' or '(' or ')' or '*' or '+' or ',' or ';' or '=' or ':' or '@' or '~' or '-' or '_'))
                return false;
            i++;
        }
        return true;
    }
}
