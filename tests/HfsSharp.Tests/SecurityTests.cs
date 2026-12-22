using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HfsSharp.Tests;

public class SecurityTests
{
    private sealed class Fixture : IDisposable
    {
        private readonly string _dir;

        private Fixture(string dir, HfsStore store, HfsConfigService config, EventBus events, AccountService accounts, SecurityService security)
        {
            _dir = dir;
            Store = store;
            Config = config;
            Events = events;
            Accounts = accounts;
            Security = security;
        }

        public HfsStore Store { get; }
        public HfsConfigService Config { get; }
        public EventBus Events { get; }
        public AccountService Accounts { get; }
        public SecurityService Security { get; }

        public static Fixture Create(string? geoDatabasePath = null)
        {
            var dir = Path.Combine(Path.GetTempPath(), "hfs-security-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var store = new HfsStore(Path.Combine(dir, "hfs.blite"));
            var config = new HfsConfigService(store);
            config.SetValues(new Dictionary<string, JsonElement?>
            {
                ["force_https"] = Json("false"),
                ["log"] = Json("\"\""),
                ["error_log"] = Json("\"\""),
                ["log_rotation"] = Json("\"\""),
            });
            var events = new EventBus();
            var accounts = new AccountService(config, events);
            var security = new SecurityService(config, events, accounts, store, geoDatabasePath);
            return new Fixture(dir, store, config, events, accounts, security);
        }

        public void Dispose()
        {
            Store.Dispose();
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private static DefaultHttpContext NewContext(string ip, int port = 12345)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        context.Connection.RemotePort = port;
        context.Request.Method = "GET";
        context.Request.Host = new HostString(ip);
        return context;
    }

    private static HfsRequestState NewState(HttpContext context, string ip, string? username = null)
    {
        var state = new HfsRequestState { Context = context, ClientIp = ip, Host = ip };
        if (username is not null)
            state.Username = username;
        context.Items[HfsRequestState.ItemKey] = state;
        return state;
    }

    [Fact]
    public void Block_Rules_Match_Netmask_And_Persist()
    {
        using var f = Fixture.Create();
        f.Config.SetValue("block", Json("[{\"ip\":\"203.0.113.0/24\",\"comment\":\"test\"}]"));

        Assert.True(f.Security.Blocks.IsBlocked("203.0.113.7"));
        Assert.False(f.Security.Blocks.IsBlocked("198.51.100.7"));

        using var doc = JsonDocument.Parse(f.Config.GetRawValue("block")!.Value.GetRawText());
        Assert.Single(doc.RootElement.EnumerateArray());

        f.Security.Blocks.Add(new BlockRule("198.51.100.7", "From antibrute plugin"));
        Assert.True(f.Security.Blocks.IsBlocked("198.51.100.7"));
        using var persisted = JsonDocument.Parse(f.Config.GetRawValue("block")!.Value.GetRawText());
        Assert.Equal(2, persisted.RootElement.GetArrayLength());
    }

    [Fact]
    public void Track_Ips_Persists_Served_And_Failed()
    {
        using var f = Fixture.Create();
        var ctx1 = NewContext("203.0.113.5");
        var state1 = NewState(ctx1, "203.0.113.5");
        f.Security.Ips.Begin(ctx1, state1);
        ctx1.Response.StatusCode = HfsUris.HttpOk;
        f.Security.Ips.Complete(ctx1, state1);

        var ctx2 = NewContext("203.0.113.5");
        var state2 = NewState(ctx2, "203.0.113.5");
        f.Security.Ips.Begin(ctx2, state2);
        ctx2.Response.StatusCode = HfsUris.HttpServerError;
        f.Security.Ips.Complete(ctx2, state2);

        var record = Assert.Single(f.Security.Ips.List()).Value;
        Assert.Equal(1, record.Served);
        Assert.Equal(1, record.Failed);

        var reloaded = new IpTrackingService(f.Config, f.Store).Get("203.0.113.5");
        Assert.NotNull(reloaded);
        Assert.Equal(1, reloaded!.Failed);
        Assert.True(f.Security.Ips.Delete("203.0.113.5"));
        Assert.Empty(f.Security.Ips.List());
    }

    [Fact]
    public async Task Geo_Filter_Classifies_Country_And_Applies_Policy()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hfs-geo-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var binPath = Path.Combine(dir, "geo_ip.bin");
        WriteGeoBin(binPath);
        try
        {
            using var f = Fixture.Create(binPath);
            Assert.True(f.Security.HasGeoDatabase);
            f.Config.SetValues(new Dictionary<string, JsonElement?>
            {
                ["geo_enable"] = Json("true"),
                ["geo_allow"] = Json("true"),
                ["geo_list"] = Json("[\"US\"]"),
                ["geo_allow_unknown"] = Json("false"),
            });

            var allowedCtx = NewContext("203.0.113.5");
            var allowed = NewState(allowedCtx, "203.0.113.5");
            f.Security.Connections.Open(allowedCtx, allowed);
            var country = await f.Security.GeoFilterAsync(allowedCtx, allowed);
            Assert.Equal("US", country);
            Assert.False(allowed.GeoBlocked);
            Assert.Equal("US", Assert.Single(f.Security.Connections.List()).Country);

            var unknownCtx = NewContext("192.0.2.1");
            var unknown = NewState(unknownCtx, "192.0.2.1");
            Assert.Null(await f.Security.GeoFilterAsync(unknownCtx, unknown));
            Assert.True(unknown.GeoBlocked);

            f.Config.SetValue("geo_list", Json("[\"DE\"]"));
            var blockedCtx = NewContext("203.0.113.5");
            var blocked = NewState(blockedCtx, "203.0.113.5");
            Assert.Equal("US", await f.Security.GeoFilterAsync(blockedCtx, blocked));
            Assert.True(blocked.GeoBlocked);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Anti_Brute_Delays_Attempts_And_Blocks_Repeated_Failures()
    {
        using var f = Fixture.Create();
        f.Config.SetValue("plugins_config", Json("{\"antibrute\":{\"increment\":0.02,\"max\":0.05,\"blockAfter\":2,\"blockForHours\":1}}"));

        var ctx = NewContext("203.0.113.77");
        var state = NewState(ctx, "203.0.113.77", "nobody");
        var args = new AuthEventArgs { Ctx = ctx, State = state, Username = "nobody", Via = "api" };

        f.Events.Emit("failedLogin", args);
        var sw = Stopwatch.StartNew();
        var result = await f.Events.EmitAsync("attemptingLogin", args);
        sw.Stop();
        Assert.False(result.IsDefaultPrevented);
        Assert.True(sw.ElapsedMilliseconds >= 10, $"Expected login delay, got {sw.ElapsedMilliseconds} ms");
        Assert.True(ctx.Response.Headers.ContainsKey("x-anti-brute-force"));
        f.Events.Emit("loginAttemptFinished", new AuthEventArgs
        {
            Ctx = ctx,
            State = state,
            Username = "nobody",
            Via = "api",
            Success = false,
        });

        f.Events.Emit("failedLogin", args);
        f.Events.Emit("failedLogin", args);
        Assert.True(f.Security.Blocks.IsBlocked("203.0.113.77"));
        Assert.Contains(f.Security.Blocks.Rules, x => x.Comment == "From antibrute plugin");
    }

    [Fact]
    public async Task Anti_Brute_Is_Inactive_When_Plugin_Is_Disabled()
    {
        using var f = Fixture.Create();
        f.Config.SetValue("enable_plugins", Json("[]"));
        f.Config.SetValue("plugins_config", Json("{\"antibrute\":{\"increment\":0.02,\"max\":0.05,\"blockAfter\":1}}"));
        Assert.False(f.Security.AntiBrute.Enabled);

        var ctx = NewContext("203.0.113.78");
        var state = NewState(ctx, "203.0.113.78", "nobody");
        var args = new AuthEventArgs { Ctx = ctx, State = state, Username = "nobody", Via = "api" };

        f.Events.Emit("failedLogin", args);
        var sw = Stopwatch.StartNew();
        var result = await f.Events.EmitAsync("attemptingLogin", args);
        sw.Stop();

        Assert.False(result.IsDefaultPrevented);
        Assert.True(sw.ElapsedMilliseconds < 10, $"Disabled plugin delayed login by {sw.ElapsedMilliseconds} ms");
        Assert.False(ctx.Response.Headers.ContainsKey("x-anti-brute-force"));
        Assert.DoesNotContain(f.Security.Blocks.Rules, x => x.Comment == "From antibrute plugin");
    }

    [Fact]
    public void Connection_Monitor_Lists_And_Disconnects()
    {
        using var f = Fixture.Create();
        var ctx = NewContext("203.0.113.9", 4444);
        var state = NewState(ctx, "203.0.113.9", "alice");
        f.Security.Connections.Open(ctx, state);

        var info = Assert.Single(f.Security.Connections.List());
        Assert.Equal("203.0.113.9", info.Ip);
        Assert.Equal(4444, info.Port);
        Assert.Equal("alice", info.User);
        var stats = f.Security.Connections.GetStats();
        Assert.Equal(1, stats.Connections);
        Assert.Equal(1, stats.Ips);

        Assert.Equal(1, f.Security.Connections.Disconnect(ip: "203.0.113.9", port: 4444));
        Assert.Empty(f.Security.Connections.List());
    }

    [Fact]
    public async Task Security_Apis_Require_Admin_And_Reset_Ip_Records()
    {
        using var f = Fixture.Create();
        var seedCtx = NewContext("203.0.113.5");
        var seedState = NewState(seedCtx, "203.0.113.5");
        f.Security.Ips.Begin(seedCtx, seedState);
        f.Security.Ips.Complete(seedCtx, seedState);

        var api = new ApiDispatcher
        {
            AdminAccess = (_, state) => AdminAccessPolicy.CtxAdminAccess(
                state, f.Config.Current, f.Accounts, state.Account),
            AdminPossible = () => f.Accounts.AnyAccountCanLoginAdmin(),
        };
        f.Security.Register(api);

        var ctx = NewContext("127.0.0.1");
        ctx.Request.Headers["x-hfs-anti-csrf"] = "1";
        var state = NewState(ctx, "127.0.0.1");
        state.Params = new JsonObject();
        await api.DispatchAsync(ctx, state, "reset_ips");
        Assert.Equal(HfsUris.HttpOk, ctx.Response.StatusCode);
        Assert.Empty(f.Security.Ips.List());

        var deniedCtx = NewContext("203.0.113.20");
        deniedCtx.Request.Headers["x-hfs-anti-csrf"] = "1";
        deniedCtx.Request.Host = new HostString("example.com");
        var denied = NewState(deniedCtx, "203.0.113.20");
        denied.Host = "example.com";
        denied.Params = new JsonObject();
        await api.DispatchAsync(deniedCtx, denied, "reset_ips");
        Assert.Equal(HfsUris.HttpUnauthorized, deniedCtx.Response.StatusCode);
    }

    private static void WriteGeoBin(string path)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write);
        var header = new byte[64];
        header[0] = 1;  // DB1
        header[1] = 2;  // country short + long
        header[29] = 1; // product code
        WriteUInt32Le(header, 5, 2);  // IPv4 record count
        WriteUInt32Le(header, 9, 65); // records start at 1-based position 65
        stream.Write(header);

        WriteRecord(stream, "198.51.100.0", 84);
        WriteRecord(stream, "203.0.113.0", 87);
        WriteUInt32Le(stream, IpToUInt32("203.0.114.0")); // implicit ipTo of the last record
        stream.WriteByte(2);
        stream.Write(Encoding.UTF8.GetBytes("DE"));
        stream.WriteByte(2);
        stream.Write(Encoding.UTF8.GetBytes("US"));
    }

    private static void WriteRecord(Stream stream, string from, int countryPointer)
    {
        Span<byte> buffer = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buffer[..4], IpToUInt32(from));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buffer[4..], (uint)countryPointer);
        stream.Write(buffer);
    }

    private static void WriteUInt32Le(Stream stream, uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
        stream.Write(buffer);
    }

    private static uint IpToUInt32(string ip)
    {
        var parts = ip.Split('.');
        uint value = 0;
        foreach (var part in parts)
            value = (value << 8) | uint.Parse(part);
        return value;
    }

    private static void WriteUInt32Le(byte[] data, int offset, uint value) =>
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset, 4), value);
}
