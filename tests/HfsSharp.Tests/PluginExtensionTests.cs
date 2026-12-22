using System.Net;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Plugins;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HfsSharp.Tests;

public sealed class PluginExtensionTests
{
    private static (DefaultHttpContext Context, HfsRequestState State) CreateRequest(
        string path = "/",
        string method = "GET")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.Host = new HostString("example.com");
        context.Response.Body = new MemoryStream();
        var state = new HfsRequestState
        {
            Context = context,
            Path = path,
            OriginalPath = path,
            Host = "example.com",
        };
        context.Items[HfsRequestState.ItemKey] = state;
        return (context, state);
    }

    [Fact]
    public async Task Events_Run_In_Order_And_Isolate_Sync_And_Async_Failures()
    {
        var events = new EventBus();
        var calls = new List<string>();
        var errors = new List<string>();
        var registry = new PluginExtensionRegistry(events, (id, operation, error) =>
            errors.Add(id + ":" + operation + ":" + error.Message));

        var off1 = registry.Subscribe<string>("p1", "demo", _ =>
        {
            calls.Add("p1");
            throw new InvalidOperationException("sync boom");
        });
        HfsEventHandler failingAsync = (_, _) => FailAsync();
        var off2 = registry.Subscribe("p2", "demo", failingAsync);
        var off3 = registry.Subscribe<string>("p3", "demo", _ => calls.Add("p3"));

        await events.EmitAsync("demo", "value");

        Assert.Equal(new[] { "p1", "p2", "p3" }, calls);
        Assert.Contains("p1:demo:sync boom", errors);
        Assert.Contains("p2:demo:async boom", errors);

        off1();
        off2();
        off3();
        await events.EmitAsync("demo", "value");
        Assert.Equal(3, calls.Count);

        async Task FailAsync()
        {
            await Task.Yield();
            calls.Add("p2");
            throw new InvalidOperationException("async boom");
        }
    }

    [Fact]
    public async Task Middleware_Before_And_After_Run_In_Order_And_Isolate_Failures()
    {
        var events = new EventBus();
        var calls = new List<string>();
        var errors = new List<string>();
        events.On(PluginEventNames.RequestBefore, (_, _) =>
        {
            calls.Add("event:before");
            return null;
        });
        events.On(PluginEventNames.RequestAfter, (_, _) =>
        {
            calls.Add("event:after");
            return null;
        });

        var registry = new PluginExtensionRegistry(events);
        registry.RegisterMiddleware("p1", (request, _) =>
        {
            calls.Add("before:p1");
            request.After = () =>
            {
                calls.Add("after:p1");
                return Task.CompletedTask;
            };
            return Task.CompletedTask;
        }, order: 10);
        registry.RegisterMiddleware("p2", (request, _) =>
        {
            calls.Add("before:p2");
            request.After = () =>
            {
                calls.Add("after:p2");
                return Task.CompletedTask;
            };
            throw new InvalidOperationException("boom");
        }, order: 0);
        registry.RegisterMiddleware("p3", (request, _) =>
        {
            calls.Add("before:p3");
            request.After = () =>
            {
                calls.Add("after:p3");
                throw new InvalidOperationException("after boom");
            };
            return Task.CompletedTask;
        }, order: 5);

        var pipeline = new PluginMiddlewarePipeline(registry, (id, operation, error) =>
            errors.Add(id + ":" + operation + ":" + error.Message));
        var (context, state) = CreateRequest();

        await pipeline.InvokeAsync(context, state, () =>
        {
            calls.Add("core");
            return Task.CompletedTask;
        });

        Assert.Equal(
            new[]
            {
                "event:before", "before:p2", "before:p3", "before:p1",
                "core", "after:p1", "after:p3", "event:after",
            },
            calls);
        Assert.Equal(new[] { "p2:middleware:boom", "p3:after:after boom" }, errors);
    }

    [Fact]
    public async Task Route_Matches_Method_And_Prefix_And_ShortCircuits_Core()
    {
        var calls = new List<string>();
        var registry = new PluginExtensionRegistry(new EventBus());
        registry.RegisterMiddleware("m", (_, _) =>
        {
            calls.Add("before");
            return Task.CompletedTask;
        });
        registry.RegisterRoute("prefix", "/demo/**", (_, _, _) =>
        {
            calls.Add("route:prefix");
            return Task.FromResult(true);
        }, method: "GET");
        registry.RegisterRoute("later", "/demo/**", (_, _, _) =>
        {
            calls.Add("route:later");
            return Task.FromResult(true);
        }, order: 10);

        var pipeline = new PluginMiddlewarePipeline(registry);
        var (context, state) = CreateRequest("/demo/files/a.txt", "GET");
        await pipeline.InvokeAsync(context, state, () =>
        {
            calls.Add("core");
            return Task.CompletedTask;
        });

        Assert.Equal(new[] { "before", "route:prefix" }, calls);

        calls.Clear();
        var (postContext, postState) = CreateRequest("/demo/files/a.txt", "POST");
        await pipeline.InvokeAsync(postContext, postState, () =>
        {
            calls.Add("core");
            return Task.CompletedTask;
        });

        Assert.Equal(new[] { "before", "route:later" }, calls);
    }

    [Fact]
    public async Task Route_Exceptions_Are_Isolated_And_Next_Route_Handles()
    {
        var calls = new List<string>();
        var errors = new List<string>();
        var registry = new PluginExtensionRegistry(new EventBus());
        registry.RegisterRoute("bad", "/fail", (_, _, _) =>
            throw new InvalidOperationException("route boom"), order: -1);
        registry.RegisterRoute("good", "/fail", (_, _, _) =>
        {
            calls.Add("good");
            return Task.FromResult(true);
        }, order: 0);

        var pipeline = new PluginMiddlewarePipeline(registry, (id, operation, error) =>
            errors.Add(id + ":" + operation + ":" + error.Message));
        var (context, state) = CreateRequest("/fail");
        await pipeline.InvokeAsync(context, state, () =>
        {
            calls.Add("core");
            return Task.CompletedTask;
        });

        Assert.Equal(new[] { "good" }, calls);
        Assert.Equal(new[] { "bad:route:route boom" }, errors);
    }

    [Fact]
    public async Task RequestBefore_PreventDefault_ShortCircuits_Middleware_And_Core()
    {
        var calls = new List<string>();
        var events = new EventBus();
        events.On(PluginEventNames.RequestBefore, (_, emit) =>
        {
            calls.Add("before-event");
            emit.PreventDefault();
            return null;
        });
        events.On(PluginEventNames.RequestAfter, (_, _) =>
        {
            calls.Add("after-event");
            return null;
        });

        var registry = new PluginExtensionRegistry(events);
        registry.RegisterMiddleware("m", (_, _) =>
        {
            calls.Add("middleware");
            return Task.CompletedTask;
        });
        var pipeline = new PluginMiddlewarePipeline(registry);
        var (context, state) = CreateRequest();

        await pipeline.InvokeAsync(context, state, () =>
        {
            calls.Add("core");
            return Task.CompletedTask;
        });

        Assert.Equal(new[] { "before-event", "after-event" }, calls);
    }

    [Fact]
    public async Task Host_Configures_And_Removes_Extensions_On_Reload_And_Unload()
    {
        var events = new EventBus();
        var plugin = new ExtensionPlugin();
        var context = new PluginContext(
            () => new HfsConfig { EnablePlugins = [plugin.Metadata.Id] }, events, _ => { });
        await using var host = new PluginHost(
            context,
            [new PluginRegistration(plugin.Metadata, () => plugin)]);

        await host.StartAsync();
        Assert.Single(host.Extensions.Middlewares);
        Assert.Single(host.Extensions.Routes);
        Assert.Equal(1, events.ListenerCount("demo.ping"));

        await host.ReloadAsync(plugin.Metadata.Id);
        Assert.Single(host.Extensions.Middlewares);
        Assert.Single(host.Extensions.Routes);
        Assert.Equal(1, events.ListenerCount("demo.ping"));

        await host.StopAsync();
        Assert.Empty(host.Extensions.Middlewares);
        Assert.Empty(host.Extensions.Routes);
        Assert.Equal(0, events.ListenerCount("demo.ping"));
    }

    [Fact]
    public async Task Pipeline_Invokes_Plugin_Middleware_And_After_Callbacks()
    {
        PluginMiddlewarePipeline? pipeline = null;
        await using var fixture = await PipelineFixture.CreateAsync(
            configureHooks: hooks => hooks.PluginPipeline =
                (context, state, next, ct) => pipeline!.InvokeAsync(context, state, next, ct));

        var calls = new List<string>();
        var registry = new PluginExtensionRegistry(fixture.Events);
        fixture.Events.On(PluginEventNames.RequestBefore, (_, _) =>
        {
            calls.Add("before-event");
            return null;
        });
        fixture.Events.On(PluginEventNames.RequestAfter, (_, _) =>
        {
            calls.Add("after-event");
            return null;
        });
        registry.RegisterMiddleware("integration", (request, _) =>
        {
            calls.Add("before-middleware");
            request.After = () =>
            {
                fixture.Events.Emit("integration.after", null);
                return Task.CompletedTask;
            };
            return Task.CompletedTask;
        });
        fixture.Events.On("integration.after", (_, _) =>
        {
            calls.Add("after-middleware");
            return null;
        });
        pipeline = new PluginMiddlewarePipeline(registry);

        var response = await fixture.Client.GetAsync("/plugin-missing");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(
            new[] { "before-event", "before-middleware", "after-middleware", "after-event" },
            calls);
    }

    private sealed class ExtensionPlugin : PluginBase
    {
        public override PluginMetadata Metadata { get; } =
            new("extensions.host", "Extensions", "1.0.0");

        public override void Configure(PluginExtensionRegistry extensions)
        {
            extensions.RegisterMiddleware(Metadata.Id, (_, _) => Task.CompletedTask);
            extensions.RegisterRoute(Metadata.Id, "/ext", (_, _, _) => Task.FromResult(true));
            extensions.Subscribe<string>(Metadata.Id, "demo.ping", _ => { });
        }

        public override Task InitializeAsync(PluginContext context, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
