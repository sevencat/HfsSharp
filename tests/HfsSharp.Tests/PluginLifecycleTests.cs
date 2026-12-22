using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Plugins;
using Xunit;

namespace HfsSharp.Tests;

public sealed class PluginLifecycleTests
{
    private static PluginContext CreateContext(
        IReadOnlyDictionary<string, string>? settings = null,
        EventBus? events = null,
        IReadOnlyList<string>? enabledPlugins = null) =>
        new(() => new HfsConfig { EnablePlugins = enabledPlugins is null ? [] : [.. enabledPlugins] },
            events ?? new EventBus(), _ => { }, settings);

    private static PluginRegistration Registration(string id, Func<IPlugin> factory) =>
        new(new PluginMetadata(id, id, "1.0.0"), factory);

    [Fact]
    public void Metadata_And_Registration_Validate_Inputs()
    {
        Assert.Throws<ArgumentException>(() => new PluginMetadata(" ", "Demo", "1"));
        Assert.Throws<ArgumentException>(() => new PluginMetadata(" demo ", "Demo", "1"));
        Assert.Throws<ArgumentException>(() => new PluginMetadata("demo", "Demo", ""));
        Assert.Throws<ArgumentNullException>(() =>
            new PluginRegistration(new PluginMetadata("demo", "Demo", "1"), null!));

        var registration = Registration("contracts.validate", () => new DemoPlugin("contracts.validate"));
        Assert.Equal("contracts.validate", registration.Metadata.Id);
        Assert.Equal("1.0.0", registration.Metadata.Version);
    }

    [Fact]
    public async Task Context_Exposes_Config_Events_Log_And_Settings()
    {
        var events = new EventBus();
        PluginContext? seen = null;
        var context = CreateContext(
            new Dictionary<string, string> { ["mode"] = "test" }, events, ["context.test"]);
        context.Events.On<string>("plugin.test", message => context.Log(message));

        var plugin = new DemoPlugin("context.test", c => seen = c);
        var host = new PluginHost(context, [Registration("context.test", () => plugin)]);
        await host.StartAsync();

        Assert.Same(context, seen);
        Assert.Same(events, context.Events);
        Assert.Equal("test", context.GetSetting("mode"));
        Assert.Null(context.GetSetting("missing"));
        Assert.IsType<HfsConfig>(context.Config);
        await host.DisposeAsync();
    }

    [Fact]
    public void Manifest_Rejects_Duplicate_Ids()
    {
        var id = "contracts.manifest." + Guid.NewGuid().ToString("N");
        var first = PluginManifest.Register(
            new PluginMetadata(id, "First", "1"),
            () => new DemoPlugin(id));
        Assert.Same(first, PluginManifest.Registered.Single(item => item.Metadata.Id == id));

        Assert.Throws<InvalidOperationException>(() => PluginManifest.Register(
            new PluginMetadata(id, "Second", "2"),
            () => new DemoPlugin(id)));
    }

    [Fact]
    public async Task Host_Initializes_And_Stops_Registered_Plugins()
    {
        var first = new DemoPlugin("lifecycle.first");
        var second = new DemoPlugin("lifecycle.second");
        await using var host = new PluginHost(
            CreateContext(enabledPlugins: ["lifecycle.first", "lifecycle.second"]),
        [
            Registration("lifecycle.first", () => first),
            Registration("lifecycle.second", () => second),
        ]);

        await host.StartAsync();

        Assert.Equal(new[] { "init" }, first.Calls);
        Assert.Equal(new[] { "init" }, second.Calls);
        Assert.All(host.Statuses, status => Assert.Equal(PluginLifecycleState.Running, status.State));

        await host.StopAsync();

        Assert.Equal(new[] { "init", "unload" }, first.Calls);
        Assert.Equal(new[] { "init", "unload" }, second.Calls);
        Assert.All(host.Statuses, status => Assert.Equal(PluginLifecycleState.Stopped, status.State));
    }

    [Fact]
    public async Task Reload_Uses_Plugin_Reload_And_Context()
    {
        var plugin = new DemoPlugin("lifecycle.reload");
        var context = CreateContext(
            new Dictionary<string, string> { ["mode"] = "reload" }, enabledPlugins: ["lifecycle.reload"]);
        await using var host = new PluginHost(context, [Registration("lifecycle.reload", () => plugin)]);

        await host.StartAsync();
        var status = await host.ReloadAsync("lifecycle.reload");

        Assert.Equal(PluginLifecycleState.Running, status.State);
        Assert.Equal(new[] { "init", "reload" }, plugin.Calls);
        Assert.Same(context, plugin.Context);
        Assert.Equal("reload", plugin.Context!.GetSetting("mode"));
    }

    [Fact]
    public async Task Init_Failure_Does_Not_Block_Other_Plugins()
    {
        var good = new DemoPlugin("lifecycle.good");
        await using var host = new PluginHost(
            CreateContext(enabledPlugins: ["lifecycle.failing", "lifecycle.good"]),
        [
            Registration("lifecycle.failing", () => new FailingPlugin("lifecycle.failing")),
            Registration("lifecycle.good", () => good),
        ]);

        await host.StartAsync();

        var failed = Assert.Single(host.Statuses, status => status.Metadata.Id == "lifecycle.failing");
        Assert.Equal(PluginLifecycleState.Failed, failed.State);
        Assert.Equal("boom", failed.Error);
        Assert.Equal(
            PluginLifecycleState.Running,
            Assert.Single(host.Statuses, status => status.Metadata.Id == "lifecycle.good").State);
    }

    [Fact]
    public async Task Unknown_Reload_Throws()
    {
        await using var host = new PluginHost(CreateContext(), []);

        var error = await Assert.ThrowsAsync<PluginNotFoundException>(() => host.ReloadAsync("missing"));
        Assert.Equal("missing", error.Id);
    }

    [Fact]
    public async Task Dispose_Stops_Running_Plugins()
    {
        var plugin = new DemoPlugin("lifecycle.dispose");
        var host = new PluginHost(
            CreateContext(enabledPlugins: ["lifecycle.dispose"]),
            [Registration("lifecycle.dispose", () => plugin)]);

        await host.StartAsync();
        await host.DisposeAsync();

        Assert.Equal(new[] { "init", "unload" }, plugin.Calls);
    }

    private sealed class DemoPlugin : PluginBase
    {
        private readonly Action<PluginContext>? _onInitialize;

        public DemoPlugin(string id, Action<PluginContext>? onInitialize = null)
        {
            Metadata = new PluginMetadata(id, id, "1.0.0");
            _onInitialize = onInitialize;
        }

        public override PluginMetadata Metadata { get; }
        public List<string> Calls { get; } = [];
        public PluginContext? Context { get; private set; }

        public override Task InitializeAsync(PluginContext context, CancellationToken cancellationToken = default)
        {
            Calls.Add("init");
            Context = context;
            _onInitialize?.Invoke(context);
            return Task.CompletedTask;
        }

        public override Task UnloadAsync(CancellationToken cancellationToken = default)
        {
            Calls.Add("unload");
            return Task.CompletedTask;
        }

        public override Task ReloadAsync(PluginContext context, CancellationToken cancellationToken = default)
        {
            Calls.Add("reload");
            Context = context;
            return Task.CompletedTask;
        }
    }

    private sealed class FailingPlugin : PluginBase
    {
        public FailingPlugin(string id) => Metadata = new PluginMetadata(id, id, "1.0.0");

        public override PluginMetadata Metadata { get; }

        public override Task InitializeAsync(PluginContext context, CancellationToken cancellationToken = default) =>
            Task.FromException(new InvalidOperationException("boom"));
    }
}
