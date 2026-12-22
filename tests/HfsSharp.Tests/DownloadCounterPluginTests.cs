using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Plugins;
using HfsSharp.Storage;
using HfsSharp.Vfs;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HfsSharp.Tests;

public sealed class DownloadCounterPluginTests
{
    private sealed class Fixture : IDisposable
    {
        private readonly string _dir;

        private Fixture(string dir, HfsStore store, HfsConfig config, EventBus events)
        {
            _dir = dir;
            Store = store;
            Config = config;
            Events = events;
        }

        public HfsStore Store { get; }
        public HfsConfig Config { get; }
        public EventBus Events { get; }

        public static Fixture Create()
        {
            var dir = Path.Combine(Path.GetTempPath(), "hfs-download-counter-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return new Fixture(dir, new HfsStore(Path.Combine(dir, "hfs.blite")), new HfsConfig(), new EventBus());
        }

        public DownloadCounterService CreateService() =>
            new(new PluginKvStore(Store, DownloadCounterPlugin.Id), () => Config);

        public (DefaultHttpContext Context, HfsRequestState State) NewRequest(string path)
        {
            var context = new DefaultHttpContext();
            context.Request.Method = "GET";
            context.Request.Path = path;
            context.Request.Host = new HostString("example.com");
            context.Response.Body = new MemoryStream();
            var state = new HfsRequestState
            {
                Context = context,
                Path = path,
                OriginalPath = path,
                Host = "example.com",
                GetOrHead = true,
                IncludesLastByte = true,
            };
            context.Items[HfsRequestState.ItemKey] = state;
            return (context, state);
        }

        public void Dispose()
        {
            Store.Dispose();
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    [Fact]
    public void Descriptor_Matches_Reference_Config_And_Dialog()
    {
        var descriptor = DownloadCounterPlugin.CreateDescriptor();

        Assert.Equal(DownloadCounterPlugin.Id, descriptor.Metadata.Id);
        Assert.Equal("6.4", descriptor.Metadata.Version);
        Assert.Equal("20em", descriptor.Config!.Dialog.SxMaxWidth);
        var values = descriptor.Config.ApplyDefaults(null);
        Assert.Equal("menu", values["where"]!.GetValue<string>());
        Assert.True(values["archives"]!.GetValue<bool>());
        Assert.Equal("list", descriptor.Config.Fields.Single(x => x.Key == "where").Options[0].Value);
        Assert.Equal("menu", descriptor.Config.Fields.Single(x => x.Key == "where").Options[1].Value);
    }

    [Fact]
    public void Keys_Are_Decoded_Lowercased_And_Persisted()
    {
        using var fixture = Fixture.Create();
        var service = fixture.CreateService();

        service.Increment(DownloadCounterService.UriToKey("/Dir/File%20One.txt"));
        service.Increment(DownloadCounterService.UriToKey("/dir/file one.TXT"));

        var key = DownloadCounterService.UriToKey("/DIR/file%20one.txt");
        Assert.Equal("/dir/file one.txt", key);
        Assert.Equal(2, service.Get(key));
        Assert.Equal(2, fixture.CreateService().Get(key));

        service.Increment(DownloadCounterService.EntryKey("/list/", "FILE.TXT"));
        Assert.Equal(1, service.GetForEntry("/LIST/", "file.txt"));
        Assert.Equal(1, service.GetForEntry("/list/", "file.txt"));
    }

    [Fact]
    public async Task Middleware_Counts_Completed_File_Download_Once()
    {
        using var fixture = Fixture.Create();
        var plugin = new DownloadCounterPlugin();
        var registry = new PluginExtensionRegistry(fixture.Events, store: fixture.Store);
        plugin.Configure(registry);
        await plugin.InitializeAsync(new PluginContext(
            () => fixture.Config, fixture.Events, _ => { }, store: fixture.Store));
        var pipeline = new PluginMiddlewarePipeline(registry);

        var (context, state) = fixture.NewRequest("/files/report.txt");
        state.DownloadNode = new VfsNode();
        await pipeline.InvokeAsync(context, state, () => Task.CompletedTask);

        var service = fixture.CreateService();
        Assert.Equal(1, service.Get(DownloadCounterService.UriToKey(state.Path)));

        state.DownloadCounterIgnore = true;
        await pipeline.InvokeAsync(context, state, () => Task.CompletedTask);
        Assert.Equal(1, service.Get(DownloadCounterService.UriToKey(state.Path)));
    }

    [Fact]
    public void Archive_Counting_Honors_Config_And_Skips_Folders()
    {
        using var fixture = Fixture.Create();
        fixture.Config.PluginsConfig[DownloadCounterPlugin.Id] = Json("{\"archives\":true}");
        var service = fixture.CreateService();
        var (context, state) = fixture.NewRequest("/folder.zip");
        state.ArchiveEntryPaths = ["folder/a.txt", "folder/sub/b.txt", "folder/"];

        service.Record(context, state);

        Assert.Equal(1, service.Get(DownloadCounterService.ArchiveEntryKey(state.Path, "folder/a.txt")));
        Assert.Equal(1, service.Get(DownloadCounterService.ArchiveEntryKey(state.Path, "folder/sub/b.txt")));
        Assert.Equal(0, service.Get(DownloadCounterService.ArchiveEntryKey(state.Path, "folder/")));

        fixture.Config.PluginsConfig[DownloadCounterPlugin.Id] = Json("{\"archives\":false}");
        service.Record(context, state);
        Assert.Equal(1, service.Get(DownloadCounterService.ArchiveEntryKey(state.Path, "folder/a.txt")));
    }

    [Fact]
    public async Task DirEntry_Event_Adds_Hits_To_Listing_Json()
    {
        using var fixture = Fixture.Create();
        var plugin = new DownloadCounterPlugin();
        var registry = new PluginExtensionRegistry(fixture.Events, store: fixture.Store);
        plugin.Configure(registry);
        await plugin.InitializeAsync(new PluginContext(
            () => fixture.Config, fixture.Events, _ => { }, store: fixture.Store));

        fixture.CreateService().Increment(DownloadCounterService.EntryKey("/list/", "file.txt"));
        var entry = new JsonObject { ["n"] = "file.txt" };

        fixture.Events.Emit(
            PluginEventNames.VfsDirEntry,
            new PluginDirEntryEventArgs(entry, "/list/", "file.txt"));

        Assert.Equal(1, entry["hits"]!.GetValue<long>());
    }
}
