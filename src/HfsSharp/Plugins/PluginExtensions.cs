using System.Security.Cryptography;
using System.Text.Json.Nodes;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Plugins;

/// <summary>
/// Canonical HFS plugin event names. Names match the literals already emitted by
/// the core services so compiled-in plugins can subscribe without duplicating hooks.
/// </summary>
public static class PluginEventNames
{
    /// <summary>Emitted once after the plugin host starts.</summary>
    public const string App = "app";

    /// <summary>Cancellable async event before plugin middleware and core handlers.</summary>
    public const string RequestBefore = "request";

    /// <summary>Emitted after the response and middleware after-callbacks finish.</summary>
    public const string RequestAfter = "requestAfter";

    public const string Connection = "connection";
    public const string ConnectionClosed = "connectionClosed";
    public const string ConnectionNewIp = "connectionNewIp";
    public const string ConnectionUpdated = "connectionUpdated";

    public const string LoginAttempt = "attemptingLogin";
    public const string LoginAttemptFinished = "loginAttemptFinished";
    public const string FinalizingLogin = "finalizingLogin";
    public const string Login = "login";
    public const string FailedLogin = "failedLogin";
    public const string Logout = "logout";

    public const string UploadStart = "uploadStart";
    public const string UploadFinished = "uploadFinished";
    public const string FileDetails = "fileDetails";

    /// <summary>Cancellable async event before deleting a VFS node.</summary>
    public const string VfsDeleting = "deleting";
    public const string VfsGetList = "getList";
    public const string VfsDirEntry = "dirEntry";
    public const string VfsCheckPermission = "checkVfsPermission";
    public const string VfsChanged = "vfsChanged";
}

public sealed record PluginRequestEventArgs(HttpContext Context, HfsRequestState State);

/// <summary>Mutable JSON entry emitted while a directory listing is serialized.</summary>
public sealed record PluginDirEntryEventArgs(JsonObject Entry, string ListUri, string Name);

/// <summary>Mutable details payload emitted by get_file_details.</summary>
public sealed record PluginFileDetailsEventArgs(
    JsonObject Detail,
    string Uri,
    bool IsAdmin,
    UploadMeta? Upload,
    UploadOwner? Owner);

/// <summary>
/// Per-request state passed to plugin middleware. Set <see cref="Handled"/> to
/// short-circuit core handlers; set <see cref="After"/> to run a callback after
/// the core handler (or route) completes.
/// </summary>
public sealed class PluginRequestContext
{
    public PluginRequestContext(HttpContext context, HfsRequestState state, CancellationToken cancellationToken)
    {
        Context = context;
        State = state;
        CancellationToken = cancellationToken;
    }

    public HttpContext Context { get; }
    public HfsRequestState State { get; }
    public CancellationToken CancellationToken { get; }
    public bool Handled { get; set; }
    public Func<Task>? After { get; set; }
}

public delegate Task PluginMiddlewareDelegate(
    PluginRequestContext request,
    CancellationToken cancellationToken = default);

/// <summary>Returns true when the plugin has fully handled the request.</summary>
public delegate Task<bool> PluginRouteDelegate(
    HttpContext context,
    HfsRequestState state,
    CancellationToken cancellationToken = default);

public sealed record PluginMiddlewareRegistration(
    string PluginId,
    int Order,
    int Sequence,
    PluginMiddlewareDelegate Handler);

public sealed record PluginRouteRegistration(
    string PluginId,
    int Order,
    int Sequence,
    string Path,
    string? Method,
    PluginRouteDelegate Handler)
{
    /// <summary>Matches an exact path or a prefix when Path ends with <c>/**</c>.</summary>
    public bool Matches(HttpContext context, HfsRequestState state)
    {
        if (Method is not null && !string.Equals(context.Request.Method, Method, StringComparison.OrdinalIgnoreCase))
            return false;
        var path = state.Path ?? "";
        if (Path.EndsWith("/**", StringComparison.Ordinal))
        {
            var prefix = Path[..^3].TrimEnd('/');
            return string.Equals(path, prefix, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase);
        }
        return string.Equals(path, Path, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Compiled-in static asset served at <c>/~/plugins/&lt;id&gt;/&lt;path&gt;</c>.</summary>
public sealed record PluginStaticAsset
{
    public PluginStaticAsset(string pluginId, string path, byte[] content, string? contentType = null)
    {
        ValidatePluginId(pluginId);
        ValidateAssetPath(path);
        ArgumentNullException.ThrowIfNull(content);
        PluginId = pluginId;
        Path = path;
        Content = content;
        ContentType = string.IsNullOrWhiteSpace(contentType) ? MimeTypes.Lookup(path) : contentType;
        ETag = "\"" + Convert.ToHexString(SHA256.HashData(content))[..16] + "\"";
    }

    public string PluginId { get; }
    public string Path { get; }
    public byte[] Content { get; }
    public string ContentType { get; }
    public string ETag { get; }

    internal static void ValidatePluginId(string pluginId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        if (!string.Equals(pluginId, pluginId.Trim(), StringComparison.Ordinal))
            throw new ArgumentException("Plugin id cannot have surrounding whitespace.", nameof(pluginId));
    }

    internal static void ValidateAssetPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var normalized = path.Replace('\\', '/').TrimStart('/');
        if (normalized.Length == 0 || normalized.Contains("..", StringComparison.Ordinal)
            || normalized.Split('/').Any(segment => segment.Length == 0))
            throw new ArgumentException("Invalid plugin asset path.", nameof(path));
    }
}

/// <summary>One plugin-provided customHtml section with a dynamic content provider.</summary>
public sealed record PluginCustomHtmlSection(string PluginId, string SectionName, Func<string> Content);

/// <summary>
/// Optional plugin contract for registering event subscriptions, middleware, routes,
/// static assets, customHtml sections and translations. <see cref="PluginHost"/> calls
/// Configure before Initialize and removes all registrations on reload or unload.
/// </summary>
public interface IPluginExtensions
{
    void Configure(PluginExtensionRegistry extensions);
}

/// <summary>
/// Compile-time registry of plugin event subscriptions, middleware and routes.
/// All registrations are explicit delegates; no reflection or dynamic loading.
/// </summary>
public sealed class PluginExtensionRegistry
{
    private readonly object _sync = new();
    private readonly List<PluginMiddlewareRegistration> _middlewares = [];
    private readonly List<PluginRouteRegistration> _routes = [];
    private readonly List<PluginStaticAsset> _assets = [];
    private readonly List<PluginCustomHtmlSection> _customHtml = [];
    private readonly Dictionary<string, List<Action>> _cleanups = new(StringComparer.OrdinalIgnoreCase);
    private readonly Action<string, string, Exception>? _onError;
    private int _sequence;

    public PluginExtensionRegistry(
        EventBus events,
        Action<string, string, Exception>? onError = null,
        HfsStore? store = null)
    {
        Events = events ?? throw new ArgumentNullException(nameof(events));
        _onError = onError;
        Store = store;
        Translations = new PluginTranslationCatalog();
    }

    public EventBus Events { get; }
    public PluginTranslationCatalog Translations { get; }
    public HfsStore? Store { get; }

    /// <summary>Returns a BLite KV namespace isolated to one plugin.</summary>
    public PluginKvStore GetKv(string pluginId)
    {
        if (Store is null)
            throw new InvalidOperationException("Plugin KV storage is not configured.");
        return new PluginKvStore(Store, pluginId);
    }

    public IReadOnlyList<PluginMiddlewareRegistration> Middlewares
    {
        get
        {
            lock (_sync)
                return _middlewares
                    .OrderBy(static entry => entry.Order)
                    .ThenBy(static entry => entry.Sequence)
                    .ToArray();
        }
    }

    public IReadOnlyList<PluginRouteRegistration> Routes
    {
        get
        {
            lock (_sync)
                return _routes
                    .OrderBy(static entry => entry.Order)
                    .ThenBy(static entry => entry.Sequence)
                    .ToArray();
        }
    }

    public IReadOnlyList<PluginStaticAsset> StaticAssets
    {
        get { lock (_sync) return [.. _assets]; }
    }

    public IReadOnlyList<string> CustomHtmlSectionNames
    {
        get
        {
            lock (_sync)
                return _customHtml.Select(static entry => entry.SectionName)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    public IReadOnlyList<string> GetCustomHtmlSections(string sectionName)
    {
        var results = new List<string>();
        PluginCustomHtmlSection[] entries;
        lock (_sync)
            entries = _customHtml
                .Where(entry => string.Equals(entry.SectionName, sectionName, StringComparison.OrdinalIgnoreCase))
                .ToArray();
        foreach (var entry in entries)
        {
            try
            {
                var content = entry.Content();
                if (!string.IsNullOrEmpty(content))
                    results.Add(content);
            }
            catch (Exception ex)
            {
                Report(entry.PluginId, "customHtml", ex);
            }
        }
        return results;
    }

    public bool TryGetStaticAsset(string pluginId, string path, out PluginStaticAsset? asset)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var normalized = path.Replace('\\', '/').TrimStart('/');
        lock (_sync)
        {
            asset = _assets.FirstOrDefault(entry =>
                string.Equals(entry.PluginId, pluginId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(entry.Path, normalized, StringComparison.OrdinalIgnoreCase));
        }
        return asset is not null;
    }

    /// <summary>Registers a compiled-in asset served from /~/plugins/&lt;id&gt;/&lt;path&gt;.</summary>
    public Action RegisterStaticAsset(
        string pluginId,
        string path,
        byte[] content,
        string? contentType = null)
    {
        var asset = new PluginStaticAsset(pluginId, path, content, contentType);
        Action unsubscribe = null!;
        unsubscribe = () =>
        {
            lock (_sync)
            {
                _assets.Remove(asset);
                RemoveCleanup(asset.PluginId, unsubscribe);
            }
        };
        lock (_sync)
        {
            _assets.Add(asset);
            AddCleanup(asset.PluginId, unsubscribe);
        }
        return unsubscribe;
    }

    /// <summary>Appends a section to customHtml output (in registration order).</summary>
    public Action RegisterCustomHtmlSection(
        string pluginId,
        string sectionName,
        Func<string> content)
    {
        PluginStaticAsset.ValidatePluginId(pluginId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);
        if (sectionName.Length > 128 || sectionName.Contains('[', StringComparison.Ordinal)
            || sectionName.Contains(']', StringComparison.Ordinal) || sectionName.Contains('\n', StringComparison.Ordinal))
            throw new ArgumentException("Invalid customHtml section name.", nameof(sectionName));
        ArgumentNullException.ThrowIfNull(content);
        var entry = new PluginCustomHtmlSection(pluginId, sectionName, content);
        Action unsubscribe = null!;
        unsubscribe = () =>
        {
            lock (_sync)
            {
                _customHtml.Remove(entry);
                RemoveCleanup(pluginId, unsubscribe);
            }
        };
        lock (_sync)
        {
            _customHtml.Add(entry);
            AddCleanup(pluginId, unsubscribe);
        }
        return unsubscribe;
    }

    public Action RegisterMiddleware(
        string pluginId,
        PluginMiddlewareDelegate handler,
        int order = 0)
    {
        ValidatePluginId(pluginId);
        ArgumentNullException.ThrowIfNull(handler);
        var entry = new PluginMiddlewareRegistration(pluginId, order, NextSequence(), handler);
        Action unsubscribe = null!;
        unsubscribe = () =>
        {
            lock (_sync)
            {
                _middlewares.Remove(entry);
                RemoveCleanup(pluginId, unsubscribe);
            }
        };
        lock (_sync)
        {
            _middlewares.Add(entry);
            AddCleanup(pluginId, unsubscribe);
        }
        return unsubscribe;
    }

    public Action RegisterRoute(
        string pluginId,
        string path,
        PluginRouteDelegate handler,
        int order = 0,
        string? method = null)
    {
        ValidatePluginId(pluginId);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(handler);
        var entry = new PluginRouteRegistration(pluginId, order, NextSequence(), path, method, handler);
        Action unsubscribe = null!;
        unsubscribe = () =>
        {
            lock (_sync)
            {
                _routes.Remove(entry);
                RemoveCleanup(pluginId, unsubscribe);
            }
        };
        lock (_sync)
        {
            _routes.Add(entry);
            AddCleanup(pluginId, unsubscribe);
        }
        return unsubscribe;
    }

    /// <summary>Subscribes a typed handler with exception isolation.</summary>
    public Action Subscribe<T>(string pluginId, string eventName, Action<T> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Subscribe(pluginId, eventName, (args, _) =>
        {
            if (args is T typed)
                handler(typed);
            return null;
        });
    }

    /// <summary>
    /// Subscribes a handler that may return <see cref="EventBus.Stop"/> or a Task.
    /// Exceptions (including async faults) are reported and never break the emit.
    /// </summary>
    public Action Subscribe(string pluginId, string eventName, HfsEventHandler handler)
    {
        ValidatePluginId(pluginId);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        ArgumentNullException.ThrowIfNull(handler);

        var busUnsubscribe = Events.On(eventName, (args, context) =>
        {
            try
            {
                return handler(args, context) switch
                {
                    Task<object?> typed => WrapTypedAsync(typed, pluginId, eventName),
                    Task task => WrapAsync(task, pluginId, eventName),
                    var result => result,
                };
            }
            catch (Exception ex)
            {
                Report(pluginId, eventName, ex);
                return null;
            }
        });

        Action unsubscribe = null!;
        unsubscribe = () =>
        {
            busUnsubscribe();
            lock (_sync)
                RemoveCleanup(pluginId, unsubscribe);
        };
        lock (_sync)
            AddCleanup(pluginId, unsubscribe);
        return unsubscribe;
    }

    /// <summary>Registers translation messages for one language and plugin.</summary>
    public void RegisterTranslations(
        string pluginId,
        string languageCode,
        IReadOnlyDictionary<string, string> messages)
    {
        Translations.Register(pluginId, languageCode, messages);
        Action unsubscribe = null!;
        unsubscribe = () =>
        {
            lock (_sync)
                RemoveCleanup(pluginId, unsubscribe);
        };
        lock (_sync)
            AddCleanup(pluginId, unsubscribe);
    }

    /// <summary>Removes every registration created by a plugin (idempotent).</summary>
    public void RemovePlugin(string pluginId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        Translations.Remove(pluginId);
        List<Action>? cleanups;
        lock (_sync)
        {
            _middlewares.RemoveAll(entry => string.Equals(entry.PluginId, pluginId, StringComparison.OrdinalIgnoreCase));
            _routes.RemoveAll(entry => string.Equals(entry.PluginId, pluginId, StringComparison.OrdinalIgnoreCase));
            _assets.RemoveAll(entry => string.Equals(entry.PluginId, pluginId, StringComparison.OrdinalIgnoreCase));
            _customHtml.RemoveAll(entry => string.Equals(entry.PluginId, pluginId, StringComparison.OrdinalIgnoreCase));
            if (!_cleanups.Remove(pluginId, out cleanups))
                return;
        }
        foreach (var cleanup in cleanups)
        {
            try { cleanup(); }
            catch { }
        }
    }

    public void Report(string pluginId, string operation, Exception error) =>
        _onError?.Invoke(pluginId, operation, error);

    private int NextSequence() => Interlocked.Increment(ref _sequence);

    private async Task<object?> WrapAsync(Task task, string pluginId, string eventName)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception ex) { Report(pluginId, eventName, ex); }
        return null;
    }

    private async Task<object?> WrapTypedAsync(Task<object?> task, string pluginId, string eventName)
    {
        try { return await task.ConfigureAwait(false); }
        catch (Exception ex)
        {
            Report(pluginId, eventName, ex);
            return null;
        }
    }

    private void AddCleanup(string pluginId, Action cleanup)
    {
        if (!_cleanups.TryGetValue(pluginId, out var list))
        {
            list = [];
            _cleanups[pluginId] = list;
        }
        list.Add(cleanup);
    }

    private void RemoveCleanup(string pluginId, Action cleanup)
    {
        if (_cleanups.TryGetValue(pluginId, out var list))
        {
            list.Remove(cleanup);
            if (list.Count == 0)
                _cleanups.Remove(pluginId);
        }
    }

    private static void ValidatePluginId(string pluginId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        if (!string.Equals(pluginId, pluginId.Trim(), StringComparison.Ordinal))
            throw new ArgumentException("Plugin id cannot have surrounding whitespace.", nameof(pluginId));
    }
}

/// <summary>
/// Executes plugin request extensions in HFS order:
/// RequestBefore event → ordered before-middleware → ordered routes → core handler →
/// reverse-order after-callbacks → RequestAfter event. Every plugin callback is
/// isolated so one failure cannot break the request or other plugins.
/// </summary>
public sealed class PluginMiddlewarePipeline
{
    private readonly PluginExtensionRegistry _registry;
    private readonly Action<string, string, Exception>? _onError;

    public PluginMiddlewarePipeline(
        PluginExtensionRegistry registry,
        Action<string, string, Exception>? onError = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _onError = onError;
    }

    public async Task InvokeAsync(
        HttpContext context,
        HfsRequestState state,
        Func<Task> next,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        var request = new PluginRequestContext(context, state, cancellationToken);
        var after = new List<(string PluginId, Func<Task> Callback)>();

        var before = await _registry.Events.EmitAsync(
            PluginEventNames.RequestBefore,
            new PluginRequestEventArgs(context, state)).ConfigureAwait(false);
        if (before.IsDefaultPrevented)
            request.Handled = true;

        if (!request.Handled)
        {
            foreach (var middleware in _registry.Middlewares)
            {
                request.After = null;
                try
                {
                    await middleware.Handler(request, cancellationToken).ConfigureAwait(false);
                    if (request.After is not null)
                        after.Add((middleware.PluginId, request.After));
                    if (request.Handled)
                        break;
                }
                catch (Exception ex)
                {
                    Report(middleware.PluginId, "middleware", ex);
                }
            }
        }

        if (!request.Handled)
            request.Handled = await TryServeStaticAssetAsync(context, state, cancellationToken).ConfigureAwait(false);

        if (!request.Handled)
        {
            foreach (var route in _registry.Routes)
            {
                if (!route.Matches(context, state))
                    continue;
                try
                {
                    if (await route.Handler(context, state, cancellationToken).ConfigureAwait(false))
                    {
                        request.Handled = true;
                        break;
                    }
                }
                catch (Exception ex)
                {
                    Report(route.PluginId, "route", ex);
                }
            }
        }

        if (!request.Handled)
            await next().ConfigureAwait(false);

        for (var i = after.Count - 1; i >= 0; i--)
        {
            try { await after[i].Callback().ConfigureAwait(false); }
            catch (Exception ex) { Report(after[i].PluginId, "after", ex); }
        }

        await _registry.Events.EmitAsync(
            PluginEventNames.RequestAfter,
            new PluginRequestEventArgs(context, state)).ConfigureAwait(false);
    }

    private async Task<bool> TryServeStaticAssetAsync(
        HttpContext context,
        HfsRequestState state,
        CancellationToken cancellationToken)
    {
        const string prefix = "/~/plugins/";
        var path = state.Path ?? "";
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || !(Microsoft.AspNetCore.Http.HttpMethods.IsGet(context.Request.Method)
                || Microsoft.AspNetCore.Http.HttpMethods.IsHead(context.Request.Method)))
            return false;

        var rest = path[prefix.Length..];
        var slash = rest.IndexOf('/');
        if (slash <= 0)
            return false;
        string pluginId;
        string assetPath;
        try
        {
            pluginId = Uri.UnescapeDataString(rest[..slash]);
            assetPath = Uri.UnescapeDataString(rest[(slash + 1)..]).Replace('\\', '/').TrimStart('/');
        }
        catch (UriFormatException)
        {
            return false;
        }
        if (assetPath.Length == 0 || assetPath.Contains("..", StringComparison.Ordinal)
            || assetPath.Split('/').Any(static segment => segment.Length == 0))
            return false;
        if (!_registry.TryGetStaticAsset(pluginId, assetPath, out var asset) || asset is null)
            return false;

        context.Response.StatusCode = HfsUris.HttpOk;
        context.Response.ContentType = asset.ContentType;
        context.Response.Headers["ETag"] = asset.ETag;
        context.Response.Headers["Cache-Control"] = "public, max-age=3600";
        context.Response.ContentLength = asset.Content.Length;
        if (Microsoft.AspNetCore.Http.HttpMethods.IsGet(context.Request.Method))
            await context.Response.Body.WriteAsync(asset.Content, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private void Report(string pluginId, string operation, Exception error)
    {
        if (_onError is not null)
            _onError(pluginId, operation, error);
        else
            _registry.Report(pluginId, operation, error);
    }
}
