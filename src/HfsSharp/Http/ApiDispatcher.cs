using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HfsSharp.Foundation;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>
/// /~/api dispatcher mirroring HFS's apiMiddleware contract: CSRF protection,
/// method/permission checks, source-generated JSON, ApiError mapping and SSE.
/// </summary>
public sealed class ApiDispatcher
{
    private const string DefaultMethods = "GET,POST";
    private static readonly Regex BrowserUaRegex = new(
        "^(?:curl|wget|python|go-|java|axios|postman|httpie|insomnia|bruno)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Sentinel returned by a JSON handler to mirror a bare `return` (undefined body):
    /// Koa assigns ctx.body = undefined, which yields 204 No Content instead of the
    /// default 404 produced by an explicit null return.
    /// </summary>
    public static JsonNode UndefinedResult { get; } = JsonValue.Create("__hfs_api_undefined__")!;

    private sealed class Entry
    {
        public string[] Methods = [.. DefaultMethods.Split(',')];
        public bool RequiresAdmin;
        public Func<HttpContext, HfsRequestState, JsonObject, Task>? Legacy;
        public Func<HttpContext, HfsRequestState, JsonObject, Task<JsonNode?>>? Json;
        public Func<HttpContext, HfsRequestState, JsonObject, Task>? Sse;
        public Func<HttpContext, HfsRequestState, JsonObject, Task>? EventStream;
    }

    private readonly Dictionary<string, Entry> _handlers = new(StringComparer.Ordinal);

    /// <summary>ctxAdminAccess hook used by admin-marked APIs.</summary>
    public Func<HttpContext, HfsRequestState, bool>? AdminAccess { get; set; }

    /// <summary>anyAccountCanLoginAdmin hook used to build the 401 payload.</summary>
    public Func<bool>? AdminPossible { get; set; }

    public ApiDispatcher Register(
        string name,
        Func<HttpContext, HfsRequestState, JsonObject, Task> handler,
        string methods = DefaultMethods,
        bool admin = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(handler);
        _handlers[name] = new Entry { Legacy = handler, Methods = ParseMethods(methods), RequiresAdmin = admin };
        return this;
    }

    public ApiDispatcher RegisterJson(
        string name,
        Func<HttpContext, HfsRequestState, JsonObject, Task<JsonNode?>> handler,
        string methods = DefaultMethods,
        bool admin = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(handler);
        _handlers[name] = new Entry { Json = handler, Methods = ParseMethods(methods), RequiresAdmin = admin };
        return this;
    }

    public ApiDispatcher RegisterAdminJson(
        string name,
        Func<HttpContext, HfsRequestState, JsonObject, Task<JsonNode?>> handler,
        string methods = DefaultMethods) =>
        RegisterJson(name, handler, methods, admin: true);

    /// <summary>
    /// Registers a SendList-backed API. With Accept: text/event-stream it streams
    /// list operations; otherwise it returns the HFS-compatible initial snapshot.
    /// </summary>
    public ApiDispatcher RegisterSse<T>(
        string name,
        Func<HttpContext, HfsRequestState, JsonObject, SendList<T>> factory,
        SseOptions? options = null,
        string methods = DefaultMethods,
        bool admin = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(factory);
        _handlers[name] = new Entry
        {
            Methods = ParseMethods(methods),
            RequiresAdmin = admin,
            Sse = async (context, state, parameters) =>
            {
                var list = factory(context, state, parameters)
                    ?? throw new ApiException(HfsUris.HttpServerError);
                if (WantsSse(context))
                {
                    await SseWriter.WriteSseAsync(context.Response, list, options, context.RequestAborted).ConfigureAwait(false);
                    return;
                }
                var initial = await list.CollectInitialAsync(context.RequestAborted).ConfigureAwait(false);
                await list.DisposeAsync().ConfigureAwait(false);
                var result = initial.Props;
                result["list"] = initial.List;
                if (initial.Error is not null)
                    result["error"] = initial.Error;
                await WriteJsonAsync(context, result, HfsUris.HttpOk).ConfigureAwait(false);
            },
        };
        return this;
    }

    /// <summary>
    /// Registers a plain SSE event stream (one JSON object per data frame), matching
    /// HFS's async-generator APIs such as get_connection_stats.
    /// </summary>
    public ApiDispatcher RegisterEventStream(
        string name,
        Func<HttpContext, HfsRequestState, JsonObject, IAsyncEnumerable<JsonObject>> factory,
        string methods = DefaultMethods,
        bool admin = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(factory);
        _handlers[name] = new Entry
        {
            Methods = ParseMethods(methods),
            RequiresAdmin = admin,
            EventStream = async (context, state, parameters) =>
            {
                var stream = factory(context, state, parameters)
                    ?? throw new ApiException(HfsUris.HttpServerError);
                SseWriter.PrepareResponse(context.Response);
                await foreach (var value in stream.WithCancellation(context.RequestAborted).ConfigureAwait(false))
                {
                    var bytes = Encoding.UTF8.GetBytes(SseWriter.FormatData(value));
                    await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
                    await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
                }
                await context.Response.Body.WriteAsync(SseWriter.EndMarker, CancellationToken.None).ConfigureAwait(false);
                await context.Response.Body.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            },
        };
        return this;
    }

    public bool HasHandler(string name) => _handlers.ContainsKey(name);

    public async Task DispatchAsync(HttpContext context, HfsRequestState state, string apiName)
    {
        if (!state.DontLog)
            state.SetLogExtra(new JsonObject { ["api"] = apiName });

        var parameters = state.Params ?? state.Query ?? new JsonObject();
        var csrfSafe = !string.IsNullOrEmpty(state.GetHeader("x-hfs-anti-csrf"))
            || apiName.StartsWith("get_", StringComparison.Ordinal)
            || BrowserUaRegex.IsMatch(state.GetHeader("user-agent") ?? "");
        if (!csrfSafe)
        {
            await WriteTextAsync(context, HfsUris.HttpFool, "missing header x-hfs-anti-csrf:1").ConfigureAwait(false);
            return;
        }

        if (apiName.Length == 0 || !_handlers.TryGetValue(apiName, out var entry))
        {
            await WriteTextAsync(context, HfsUris.HttpBadRequest, "invalid api").ConfigureAwait(false);
            return;
        }

        if (!Allows(entry, context.Request.Method))
        {
            context.Response.Headers["Allow"] = string.Join(", ", entry.Methods);
            await WriteTextAsync(context, HfsUris.HttpMethodNotAllowed, "Method Not Allowed").ConfigureAwait(false);
            return;
        }

        if (entry.RequiresAdmin && (AdminAccess?.Invoke(context, state) ?? false) == false)
        {
            await WriteJsonAsync(context, new JsonObject
            {
                ["possible"] = AdminPossible?.Invoke() ?? false,
            }, HfsUris.HttpUnauthorized).ConfigureAwait(false);
            return;
        }

        try
        {
            if (entry.Legacy is not null)
            {
                await entry.Legacy(context, state, parameters).ConfigureAwait(false);
                return;
            }
            if (entry.Sse is not null)
            {
                await entry.Sse(context, state, parameters).ConfigureAwait(false);
                return;
            }
            if (entry.EventStream is not null)
            {
                await entry.EventStream(context, state, parameters).ConfigureAwait(false);
                return;
            }
            var result = await entry.Json!(context, state, parameters).ConfigureAwait(false);
            if (ReferenceEquals(result, UndefinedResult))
            {
                context.Response.StatusCode = HfsUris.HttpNoContent;
                return;
            }
            if (result is null)
            {
                await WriteTextAsync(context, HfsUris.HttpNotFound, "Not Found").ConfigureAwait(false);
                return;
            }
            await WriteJsonAsync(context, result, HfsUris.HttpOk).ConfigureAwait(false);
        }
        catch (ApiException ex)
        {
            if (ex.Payload is not null)
                await WriteJsonAsync(context, ex.Payload, ex.StatusCode).ConfigureAwait(false);
            else
                await WriteTextAsync(context, ex.StatusCode, ex.Message).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await WriteTextAsync(context, HfsUris.HttpServerError, "Server error").ConfigureAwait(false);
        }
    }

    private static string[] ParseMethods(string methods) =>
        methods.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToArray();

    private static bool Allows(Entry entry, string method)
    {
        // In-process callers (and DefaultHttpContext tests) may leave Method empty.
        var candidate = string.IsNullOrEmpty(method) || string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase)
            ? "GET"
            : method.ToUpperInvariant();
        return entry.Methods.Contains(candidate, StringComparer.Ordinal)
            || entry.Methods.Contains("ALL", StringComparer.Ordinal);
    }

    private static bool WantsSse(HttpContext context) =>
        context.Request.Headers.Accept.ToString().Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);

    private static async Task WriteTextAsync(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/plain; charset=utf-8";
        var bytes = Encoding.UTF8.GetBytes(message);
        context.Response.ContentLength = bytes.Length;
        if (bytes.Length > 0)
            await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task WriteJsonAsync(HttpContext context, JsonNode result, int status)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(result, HfsJsonContext.Default.JsonNode);
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength = bytes.Length;
        await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }
}
