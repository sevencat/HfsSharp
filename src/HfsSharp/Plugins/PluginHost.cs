using System.Text.Json.Nodes;
using HfsSharp.Config;

namespace HfsSharp.Plugins;

/// <summary>
/// Compile-time plugin manifest. Registration is explicit code executed at startup;
/// no plugin directory, package feed, reflection or assembly loading is involved.
/// </summary>
public static class PluginManifest
{
    private static readonly object Sync = new();
    private static readonly Dictionary<string, PluginRegistration> Items = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<PluginRegistration> Registered
    {
        get
        {
            lock (Sync)
                return [.. Items.Values];
        }
    }

    public static PluginRegistration Register(
        PluginMetadata metadata,
        Func<IPlugin> factory,
        Func<PluginDescriptor>? descriptorFactory = null)
    {
        var registration = new PluginRegistration(metadata, factory, descriptorFactory);
        lock (Sync)
        {
            if (Items.ContainsKey(metadata.Id))
                throw new InvalidOperationException("Plugin '" + metadata.Id + "' is already registered.");
            Items.Add(metadata.Id, registration);
        }
        return registration;
    }

    public static bool TryGet(string id, out PluginRegistration? registration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        lock (Sync)
            return Items.TryGetValue(id, out registration);
    }
}

/// <summary>
/// Compile-time plugin enablement policy. Mirrors HFS <c>enable_plugins</c> and
/// <c>suspend_plugins</c>: a plugin runs only when explicitly listed and the
/// global suspend switch is off.
/// </summary>
public static class PluginManifestPolicy
{
    public static bool IsEnabled(HfsConfig config, string pluginId)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        if (config.SuspendPlugins)
            return false;
        return config.EnablePlugins.Any(id =>
            string.Equals(id, pluginId, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Drives initialization, reload and unload for the compiled-in plugin manifest.
/// A plugin failure is recorded in <see cref="Statuses"/> and never prevents other
/// plugins from initializing or the server from starting.
/// </summary>
public sealed class PluginHost : IAsyncDisposable
{
    private readonly PluginContext _context;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _statusSync = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _started;

    public PluginHost(PluginContext context, IReadOnlyList<PluginRegistration>? registrations = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        Extensions = new PluginExtensionRegistry(
            context.Events,
            (id, operation, error) => context.Log($"plugin {id} {operation} failed: {error.Message}"),
            context.Store);
        var list = registrations ?? PluginManifest.Registered;
        foreach (var registration in list)
        {
            if (registration is null)
                throw new ArgumentException("Plugin registrations cannot contain null entries.", nameof(registrations));
            if (!_entries.TryAdd(registration.Metadata.Id, new Entry(registration)))
                throw new InvalidOperationException("Duplicate plugin id '" + registration.Metadata.Id + "'.");
        }
    }

    public PluginExtensionRegistry Extensions { get; }
    public PluginTranslationCatalog Translations => Extensions.Translations;

    public IReadOnlyList<PluginStatus> Statuses
    {
        get
        {
            lock (_statusSync)
                return _entries.Values.Select(static entry => entry.Status).ToArray();
        }
    }

    /// <summary>
    /// Admin-visible descriptors for every compiled-in plugin, including disabled
    /// ones. Labels are resolved for the requested language.
    /// </summary>
    public IReadOnlyList<JsonObject> GetDescriptors(string languageCode = "en")
    {
        lock (_statusSync)
            return _entries.Values
                .Select(entry => BuildDescriptorJson(entry, languageCode))
                .ToArray();
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_started)
                return;
            foreach (var entry in _entries.Values)
            {
                if (!PluginManifestPolicy.IsEnabled(_context.Config, entry.Registration.Metadata.Id))
                {
                    SetState(entry, PluginLifecycleState.Disabled, null);
                    continue;
                }
                await InitializeEntryAsync(entry, cancellationToken).ConfigureAwait(false);
            }
            _started = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var entry in _entries.Values)
            {
                var instance = entry.Instance;
                if (instance is null)
                    continue;

                SetState(entry, PluginLifecycleState.Unloading, null);
                try
                {
                    await instance.UnloadAsync(cancellationToken).ConfigureAwait(false);
                    SetState(entry, PluginLifecycleState.Stopped, null);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    SetState(entry, PluginLifecycleState.Stopped, "cancelled");
                    throw;
                }
                catch (Exception ex)
                {
                    SetState(entry, PluginLifecycleState.Failed, ex.Message);
                }
                finally
                {
                    Extensions.RemovePlugin(entry.Registration.Metadata.Id);
                    entry.Instance = null;
                }
            }
        }
        finally
        {
            _started = false;
            _gate.Release();
        }
    }

    public async Task<PluginStatus> ReloadAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!_entries.TryGetValue(id, out var entry))
            throw new PluginNotFoundException(id);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!PluginManifestPolicy.IsEnabled(_context.Config, entry.Registration.Metadata.Id))
            {
                Extensions.RemovePlugin(entry.Registration.Metadata.Id);
                SetState(entry, PluginLifecycleState.Disabled, null);
                return Snapshot(entry);
            }

            if (entry.Instance is not null)
            {
                SetState(entry, PluginLifecycleState.Reloading, null);
                try
                {
                    Extensions.RemovePlugin(entry.Registration.Metadata.Id);
                    ConfigureExtensions(entry, entry.Instance);
                    await entry.Instance.ReloadAsync(_context, cancellationToken).ConfigureAwait(false);
                    SetState(entry, PluginLifecycleState.Running, null);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    SetState(entry, PluginLifecycleState.Stopped, "cancelled");
                    throw;
                }
                catch (Exception ex)
                {
                    SetState(entry, PluginLifecycleState.Failed, ex.Message);
                }
            }
            else
            {
                await InitializeEntryAsync(entry, cancellationToken).ConfigureAwait(false);
            }
            return Snapshot(entry);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _gate.Dispose();
    }

    private async Task InitializeEntryAsync(Entry entry, CancellationToken cancellationToken)
    {
        SetState(entry, PluginLifecycleState.Initializing, null);
        IPlugin? instance = null;
        try
        {
            instance = entry.Registration.Factory();
            if (instance is null)
                throw new InvalidOperationException("Plugin factory returned null.");
            if (!string.Equals(instance.Metadata.Id, entry.Registration.Metadata.Id, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Plugin factory returned a different id.");

            entry.Instance = instance;
            ConfigureExtensions(entry, instance);
            await instance.InitializeAsync(_context, cancellationToken).ConfigureAwait(false);
            SetState(entry, PluginLifecycleState.Running, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Extensions.RemovePlugin(entry.Registration.Metadata.Id);
            await CleanupFailedInstanceAsync(instance).ConfigureAwait(false);
            entry.Instance = null;
            SetState(entry, PluginLifecycleState.Stopped, "cancelled");
            throw;
        }
        catch (Exception ex)
        {
            Extensions.RemovePlugin(entry.Registration.Metadata.Id);
            await CleanupFailedInstanceAsync(instance).ConfigureAwait(false);
            entry.Instance = null;
            SetState(entry, PluginLifecycleState.Failed, ex.Message);
        }
    }

    private void ConfigureExtensions(Entry entry, IPlugin instance)
    {
        if (instance is IPluginExtensions configurable)
            configurable.Configure(Extensions);
    }

    private static async Task CleanupFailedInstanceAsync(IPlugin? instance)
    {
        if (instance is null)
            return;
        try
        {
            await instance.UnloadAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort cleanup: the original initialization failure is the status error.
        }
    }

    private void SetState(Entry entry, PluginLifecycleState state, string? error)
    {
        lock (_statusSync)
        {
            entry.State = state;
            entry.Error = error;
        }
    }

    private PluginStatus Snapshot(Entry entry)
    {
        lock (_statusSync)
            return entry.Status;
    }

    private JsonObject BuildDescriptorJson(Entry entry, string languageCode)
    {
        var described = entry.Instance as IPluginDescriptor;
        var descriptor = described is not null
            ? described.Descriptor
            : entry.Registration.DescriptorFactory?.Invoke()
                ?? new PluginDescriptor(entry.Registration.Metadata);
        var json = descriptor.ToJson(languageCode, Translations);
        json["enabled"] = entry.State == PluginLifecycleState.Running;
        json["state"] = entry.State.ToString();
        return json;
    }

    private sealed class Entry
    {
        public Entry(PluginRegistration registration) => Registration = registration;

        public PluginRegistration Registration { get; }
        public IPlugin? Instance { get; set; }
        public PluginLifecycleState State { get; set; } = PluginLifecycleState.Registered;
        public string? Error { get; set; }
        public PluginStatus Status => new(Registration.Metadata, State, Error);
    }
}
