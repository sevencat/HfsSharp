using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using HfsSharp.Foundation;
using Xunit;

namespace HfsSharp.Tests;

public class EventBusTests
{
    [Fact]
    public void On_Emit_And_Unsubscribe()
    {
        var bus = new EventBus();
        var calls = new List<string>();
        var off = bus.On("app", new HfsEventHandler((args, _) =>
        {
            calls.Add(args as string ?? "");
            return "result";
        }));

        Assert.True(bus.AnyListener("app"));
        Assert.Equal(1, bus.ListenerCount("app"));
        var result = bus.Emit("app", "one");
        Assert.Equal(["one"], calls);
        Assert.Equal(["result"], result.Output);

        off();
        bus.Emit("app", "two");
        Assert.Equal(["one"], calls);
        Assert.False(bus.AnyListener("app"));
    }

    [Fact]
    public void Typed_Listener_And_Stop_PreventsDefault()
    {
        var bus = new EventBus();
        var seen = new List<int>();
        bus.On<int>("tick", seen.Add);
        bus.On("cancel", new HfsEventHandler((_, _) => bus.Stop));
        bus.On("cancel", new HfsEventHandler((_, _) => "other"));

        bus.Emit("tick", 42);
        Assert.Equal([42], seen);

        var result = bus.Emit("cancel");
        Assert.True(result.IsDefaultPrevented);
        Assert.Equal(["other"], result.Output);
    }

    [Fact]
    public async Task OnceAsync_CompletesOnFirstEmit()
    {
        var bus = new EventBus();
        var task = bus.OnceAsync<string>("ready");
        bus.Emit("ready", "hello");
        bus.Emit("ready", "ignored");
        Assert.Equal("hello", await task);
        Assert.False(bus.AnyListener("ready"));
    }

    [Fact]
    public async Task EmitAsync_Awaits_AsyncListeners()
    {
        var bus = new EventBus();
        var completed = false;
        bus.On("async", new HfsEventHandler((_, _) => Task.Run<object?>(async () =>
        {
            await Task.Delay(30);
            completed = true;
            return "done";
        })));

        var result = await bus.EmitAsync("async");
        Assert.True(completed);
        Assert.Equal(["done"], result.Output);
    }

    [Fact]
    public void OnListeners_NotifiesOnChanges()
    {
        var bus = new EventBus();
        var counts = new List<int>();
        var offWatcher = bus.OnListeners("evt", counts.Add);
        var off1 = bus.On("evt", new HfsEventHandler((_, _) => null));
        var off2 = bus.On("evt", new HfsEventHandler((_, _) => null));
        off1();
        off2();
        offWatcher();
        Assert.Equal([1, 2, 1, 0], counts);
    }

    [Fact]
    public void HasOtherListeners_RespectsIdentity()
    {
        var bus = new EventBus();
        HfsEventHandler mine = (_, _) => null;
        bus.On("evt", mine);
        Assert.False(bus.HasOtherListeners("evt", mine));
        bus.On("evt", new HfsEventHandler((_, _) => null));
        Assert.True(bus.HasOtherListeners("evt", mine));
    }
}

public class ExpiringCacheTests
{
    [Fact]
    public void TryGet_Caches_And_Expires()
    {
        var cache = new ExpiringCache<string, string>(TimeSpan.FromMilliseconds(80));
        var calls = 0;
        string? Creator(string k) { calls++; return k + "#" + calls; }

        Assert.Equal("a#1", cache.TryGet("a", Creator));
        Assert.Equal("a#1", cache.TryGet("a", Creator));
        Assert.Equal(1, calls);

        Thread.Sleep(120);
        Assert.Equal("a#2", cache.TryGet("a", Creator));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Null_Result_Is_Not_Cached()
    {
        var cache = new ExpiringCache<string, string>(TimeSpan.FromSeconds(5));
        var calls = 0;
        string? Creator(string k) { calls++; return null; }
        Assert.Null(cache.TryGet("missing", Creator));
        Assert.Null(cache.TryGet("missing", Creator));
        Assert.Equal(2, calls);
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void Invalidate_Removes_Entry()
    {
        var cache = new ExpiringCache<string, int>(TimeSpan.FromSeconds(5));
        cache.TryGet("x", _ => 1);
        Assert.True(cache.TryGetValue("x", out var value) && value == 1);
        Assert.True(cache.Invalidate("x"));
        Assert.False(cache.TryGetValue("x", out _));
    }

    [Fact]
    public async Task Async_Creator_Ttl_Starts_After_Completion_And_Failures_Are_Not_Cached()
    {
        var cache = new ExpiringCache<string, string>(TimeSpan.FromMilliseconds(100));
        var calls = 0;
        async Task<string?> Creator(string k)
        {
            calls++;
            await Task.Delay(30);
            if (calls == 1)
                throw new InvalidOperationException("boom");
            return "ok";
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.TryGetAsync("k", Creator))!;
        Assert.Equal("ok", await cache.TryGetAsync("k", Creator));
        Assert.Equal("ok", await cache.TryGetAsync("k", Creator));
        Assert.Equal(2, calls);
    }
}

public class AsyncDebouncerTests
{
    [Fact]
    public async Task Burst_Coalesces_To_Last_Call()
    {
        var calls = 0;
        var debouncer = new AsyncDebouncer<int>(async () =>
        {
            Interlocked.Increment(ref calls);
            await Task.Delay(10);
            return calls;
        }, new DebounceOptions { Wait = TimeSpan.FromMilliseconds(50) });

        var tasks = Enumerable.Range(0, 5).Select(_ => debouncer.InvokeAsync()).ToArray();
        var results = await Task.WhenAll(tasks);
        Assert.Equal(1, calls);
        Assert.All(results, r => Assert.Equal(1, r));
    }

    [Fact]
    public async Task Calls_Do_Not_Overlap()
    {
        var active = 0;
        var maxActive = 0;
        var debouncer = new AsyncDebouncer<int>(async () =>
        {
            var current = Interlocked.Increment(ref active);
            maxActive = Math.Max(maxActive, current);
            await Task.Delay(60);
            Interlocked.Decrement(ref active);
            return current;
        });

        var first = debouncer.InvokeAsync();
        await Task.Delay(10);
        var second = debouncer.InvokeAsync();
        await Task.WhenAll(first, second);
        Assert.Equal(1, maxActive);
    }

    [Fact]
    public async Task Retain_Returns_Cached_Result()
    {
        var calls = 0;
        var debouncer = new AsyncDebouncer<int>(() =>
        {
            calls++;
            return Task.FromResult(calls);
        }, new DebounceOptions { Retain = TimeSpan.FromSeconds(5) });

        Assert.Equal(1, await debouncer.InvokeAsync());
        Assert.Equal(1, await debouncer.InvokeAsync());
        Assert.Equal(1, calls);

        debouncer.ClearRetain();
        Assert.Equal(2, await debouncer.InvokeAsync());
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Cancel_Returns_Default()
    {
        var debouncer = new AsyncDebouncer<int>(async () =>
        {
            await Task.Delay(10);
            return 7;
        }, new DebounceOptions { Wait = TimeSpan.FromSeconds(5), Cancelable = true });

        var task = debouncer.InvokeAsync();
        debouncer.Cancel();
        Assert.Equal(0, await task);
    }
}

public class ThrottlingTests
{
    [Fact]
    public async Task TokenBucket_Waits_For_Tokens()
    {
        var bucket = new TokenBucket(1000); // 1000 bytes/s
        var sw = Stopwatch.StartNew();
        await bucket.RemoveTokensAsync(1000); // consumes the full initial bucket
        Assert.True(sw.ElapsedMilliseconds < 200, $"initial consumption took {sw.ElapsedMilliseconds}ms");

        sw.Restart();
        await bucket.RemoveTokensAsync(300);
        Assert.True(sw.ElapsedMilliseconds >= 200, $"expected wait, elapsed {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task ThrottleGroup_Uses_Parent_And_UpdateLimit()
    {
        var parent = new ThrottleGroup(20); // 20 KB/s = 20000 B/s
        var child = new ThrottleGroup(double.PositiveInfinity, parent);
        Assert.Equal(2000, child.SuggestChunkSize());

        child.UpdateLimit(10); // 10000 B/s -> min bucket child 10000 => chunk 1000
        Assert.Equal(1000, child.SuggestChunkSize());
        Assert.Equal(10000, child.LimitBytesPerSecond);

        parent.UpdateLimit(double.PositiveInfinity);
        Assert.Equal(1000, child.SuggestChunkSize());
        await child.ConsumeAsync(0);
    }

    [Fact]
    public async Task ThrottledStream_Reads_All_Bytes_And_Reports_Sent()
    {
        var data = Enumerable.Range(0, 5000).Select(i => (byte)(i % 251)).ToArray();
        using var source = new MemoryStream(data);
        var group = new ThrottleGroup(double.PositiveInfinity);
        using var stream = new ThrottledStream(source, group);
        long sentEvents = 0;
        stream.Sent += n => sentEvents += n;

        var output = new MemoryStream();
        await stream.CopyToAsync(output);
        Assert.Equal(data, output.ToArray());
        Assert.Equal(data.Length, stream.TotalSent);
        Assert.Equal(data.Length, sentEvents);
    }

    [Fact]
    public void LimitedReadStream_Stops_At_Limit()
    {
        using var source = new MemoryStream(Encoding.ASCII.GetBytes("abcdefghij"));
        using var limited = new LimitedReadStream(source, 4);
        using var reader = new StreamReader(limited);
        Assert.Equal("abcd", reader.ReadToEnd());
    }

    [Fact]
    public void KeyedConcurrencyLimiter_Enforces_Max()
    {
        var limiter = new KeyedConcurrencyLimiter<string>();
        var lease1 = limiter.Acquire("ip1", 2)!;
        var lease2 = limiter.Acquire("ip1", 2)!;
        Assert.Equal(2, limiter.Count("ip1"));
        Assert.Null(limiter.Acquire("ip1", 2));
        Assert.NotNull(limiter.Acquire("other", 2));
        lease1.Dispose();
        Assert.Equal(1, limiter.Count("ip1"));
        var lease3 = limiter.Acquire("ip1", 2);
        Assert.NotNull(lease3);
        lease2.Dispose();
        lease3!.Dispose();
        Assert.Equal(0, limiter.Count("ip1"));

        // max <= 0 means unlimited
        var unlimited = Enumerable.Range(0, 5).Select(_ => limiter.Acquire("open", 0)).ToArray();
        Assert.All(unlimited, Assert.NotNull);
        Assert.Equal(5, limiter.Count("open"));
    }
}
