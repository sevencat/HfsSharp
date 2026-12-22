using System.Collections.ObjectModel;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Storage;

namespace HfsSharp.Plugins;

/// <summary>
/// Identity of a compiled-in plugin. Ids are case-insensitive and must be unique
/// within <see cref="PluginManifest"/>.
/// </summary>
public sealed record PluginMetadata
{
    public PluginMetadata(string id, string name, string version, string? description = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        if (!string.Equals(id, id.Trim(), StringComparison.Ordinal))
            throw new ArgumentException("Plugin id cannot have surrounding whitespace.", nameof(id));

        Id = id;
        Name = name;
        Version = version;
        Description = description;
    }

    public string Id { get; }
    public string Name { get; }
    public string Version { get; }
    public string? Description { get; }
}

/// <summary>
/// Services handed to a plugin during initialization. Plugins only receive the
/// current configuration snapshot, the shared event bus, a debug log writer and
/// their own settings; no runtime service locator is exposed.
/// </summary>
public sealed class PluginContext
{
    private readonly Func<HfsConfig> _config;

    public PluginContext(
        Func<HfsConfig> config,
        EventBus events,
        Action<string> log,
        IReadOnlyDictionary<string, string>? settings = null,
        HfsStore? store = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        Events = events ?? throw new ArgumentNullException(nameof(events));
        Log = log ?? throw new ArgumentNullException(nameof(log));
        Store = store;
        Settings = settings is null
            ? new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal))
            : new ReadOnlyDictionary<string, string>(
                new Dictionary<string, string>(settings, StringComparer.Ordinal));
    }

    /// <summary>Reads the latest configuration snapshot. Plugins never mutate config directly.</summary>
    public HfsConfig Config => _config();

    public EventBus Events { get; }
    public Action<string> Log { get; }
    public HfsStore? Store { get; }
    public IReadOnlyDictionary<string, string> Settings { get; }

    public string? GetSetting(string key) =>
        !string.IsNullOrEmpty(key) && Settings.TryGetValue(key, out var value) ? value : null;
}

/// <summary>
/// Contract for a C# plugin compiled into the executable. Implementations are
/// created only by <see cref="PluginManifest"/> factories; there is no JS engine,
/// assembly scanning or dynamic code generation.
/// </summary>
public interface IPlugin
{
    PluginMetadata Metadata { get; }

    Task InitializeAsync(PluginContext context, CancellationToken cancellationToken = default);

    Task UnloadAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Re-applies initialization without changing the plugin instance. The default
    /// <see cref="PluginBase"/> implementation unloads and initializes again.
    /// </summary>
    Task ReloadAsync(PluginContext context, CancellationToken cancellationToken = default);
}

/// <summary>Convenience base class whose reload is unload followed by initialize.</summary>
public abstract class PluginBase : IPlugin, IPluginExtensions, IPluginDescriptor
{
    public abstract PluginMetadata Metadata { get; }

    /// <summary>Override to expose config fields and dialog metadata to the admin page.</summary>
    public virtual PluginDescriptor Descriptor => new(Metadata);

    /// <summary>Override to register event subscriptions, middleware, routes and translations.</summary>
    public virtual void Configure(PluginExtensionRegistry extensions) { }

    public abstract Task InitializeAsync(PluginContext context, CancellationToken cancellationToken = default);

    public virtual Task UnloadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public virtual async Task ReloadAsync(PluginContext context, CancellationToken cancellationToken = default)
    {
        await UnloadAsync(cancellationToken).ConfigureAwait(false);
        await InitializeAsync(context, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// A compiled-in plugin factory. The factory is the only supported creation path;
/// adding a plugin means adding a registration call in application startup.
/// </summary>
public sealed record PluginRegistration
{
    public PluginRegistration(
        PluginMetadata metadata,
        Func<IPlugin> factory,
        Func<PluginDescriptor>? descriptorFactory = null)
    {
        Metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        Factory = factory ?? throw new ArgumentNullException(nameof(factory));
        DescriptorFactory = descriptorFactory;
    }

    public PluginMetadata Metadata { get; }
    public Func<IPlugin> Factory { get; }
    public Func<PluginDescriptor>? DescriptorFactory { get; }
}

public enum PluginLifecycleState
{
    Registered,
    Disabled,
    Initializing,
    Running,
    Reloading,
    Unloading,
    Stopped,
    Failed,
}

public sealed record PluginStatus(PluginMetadata Metadata, PluginLifecycleState State, string? Error = null);

public sealed class PluginNotFoundException : Exception
{
    public PluginNotFoundException(string id)
        : base("Plugin '" + id + "' is not registered.")
    {
        Id = id;
    }

    public string Id { get; }
}
