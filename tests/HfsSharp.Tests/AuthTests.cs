using System.Globalization;
using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Logging;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HfsSharp.Tests;

internal static class AuthTestUtil
{
    public static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    public static string Base64Url(byte[] data) =>
        Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    public static string ResponseBody(HttpContext ctx) =>
        Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray());

    public static string[] SetCookies(HttpContext ctx) =>
        ctx.Response.Headers.SetCookie.Select(h => h!).ToArray();

    public static string[] CookiePairs(HttpContext ctx) =>
        SetCookies(ctx).Select(h => h.Split(';')[0]).ToArray();

    public static string CookieHeader(HttpContext ctx) => string.Join("; ", CookiePairs(ctx));

    public static JsonObject DecodeSessionCookie(HttpContext ctx, string keyName = "hfs_http")
    {
        var main = SetCookies(ctx).First(h => h.StartsWith(keyName + "=", StringComparison.Ordinal));
        var value = main.Split(';')[0][(keyName.Length + 1)..];
        return JsonNode.Parse(Encoding.UTF8.GetString(CookieCodec.DecodeBase64Loose(value)))!.AsObject();
    }
}

internal sealed class AuthTestHarness : IDisposable
{
    public string Dir { get; }
    public HfsStore Store { get; }
    public HfsConfigService Config { get; }
    public EventBus Events { get; }
    public AccountService Accounts { get; }
    public AuthService Auth { get; }
    public AuthApi Api { get; }
    public ApiDispatcher Dispatcher { get; }
    public long Now { get; set; } = 1_800_000_000_000L;

    public AuthTestHarness(bool registerAuthApi = true)
    {
        Dir = Path.Combine(Path.GetTempPath(), "hfs-auth-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Dir);
        Store = new HfsStore(Path.Combine(Dir, "hfs.blite"));
        Config = new HfsConfigService(Store);
        Events = new EventBus();
        Accounts = new AccountService(Config, Events);
        Auth = new AuthService(Config, Events, Accounts, new AuthOptions
        {
            SigningKeys = ["k1", "k2"],
            NowMs = () => Now,
        });
        Api = new AuthApi(Auth, Config, Accounts);
        Dispatcher = new ApiDispatcher();
        if (registerAuthApi)
            Api.Register(Dispatcher);
    }

    public (DefaultHttpContext Ctx, HfsRequestState State) Request(
        string path = "/",
        string query = "",
        string method = "POST",
        string host = "localhost:8080",
        string clientIp = "127.0.0.1",
        string? cookieHeader = null,
        IDictionary<string, string>? headers = null,
        bool loadSession = true)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Request.Scheme = "http";
        ctx.Request.Host = new HostString(host);
        ctx.Request.Path = path;
        if (query.Length > 0)
            ctx.Request.QueryString = new QueryString(query);
        if (cookieHeader is not null)
            ctx.Request.Headers.Cookie = cookieHeader;
        if (headers is not null)
        {
            foreach (var (key, value) in headers)
                ctx.Request.Headers[key] = value;
        }
        ctx.Connection.RemoteIpAddress = IPAddress.TryParse(clientIp, out var ip) ? ip : IPAddress.Loopback;
        ctx.Response.Body = new MemoryStream();
        var state = new HfsRequestState
        {
            Context = ctx,
            ClientIp = clientIp,
            Host = host,
            Path = path,
            OriginalPath = path,
            OriginalUrl = path + query,
            Query = HfsRequestState.ParseQuery(ctx.Request.QueryString),
            GetOrHead = method is "GET" or "HEAD",
        };
        if (loadSession)
            Auth.LoadSession(ctx, state);
        return (ctx, state);
    }

    public void Dispose()
    {
        Store.Dispose();
        try { Directory.Delete(Dir, recursive: true); } catch { }
    }
}

public class SessionCookieTests
{
    private static DefaultHttpContext ContextWithCookies(params (string Name, string Value)[] cookies)
    {
        var ctx = new DefaultHttpContext();
        ctx.Response.Body = new MemoryStream();
        ctx.Request.Headers.Cookie = string.Join("; ", cookies.Select(c => c.Name + "=" + c.Value));
        return ctx;
    }

    [Fact]
    public void Crc32_Matches_Standard_Test_Vector()
    {
        Assert.Equal(0, Crc32.Compute(""));
        Assert.Equal(unchecked((int)0xCBF43926u), Crc32.Compute("123456789"));
        Assert.Equal(-873187034, Crc32.Compute("123456789"));
        Assert.Equal(Crc32.Compute(Encoding.UTF8.GetBytes("123456789")), Crc32.Compute("123456789"));
    }

    [Fact]
    public void CookieSigner_Signs_With_HmacSha1_Base64Url()
    {
        var expected = AuthTestUtil.Base64Url(
            HMACSHA1.HashData(Encoding.UTF8.GetBytes("key"), Encoding.UTF8.GetBytes("data")));
        Assert.Equal(expected, CookieSigner.Sign("key", "data"));
        Assert.DoesNotContain("=", expected);

        var signer = new CookieSigner(["k1", "k2"]);
        Assert.Equal(0, signer.Index("hfs_http=abc", CookieSigner.Sign("k1", "hfs_http=abc")));
        Assert.Equal(1, signer.Index("hfs_http=abc", CookieSigner.Sign("k2", "hfs_http=abc")));
        Assert.Equal(-1, signer.Index("hfs_http=abc", "bogus"));
        Assert.Equal(-1, signer.Index("hfs_http=abc", ""));

        Assert.Single(CookieSigner.FromOptions(null).Keys);
        Assert.Single(CookieSigner.FromOptions(Array.Empty<string>()).Keys);
        Assert.Equal("x", CookieSigner.FromOptions(["x"]).Keys[0]);
        var randomKey = CookieSigner.FromOptions(null).Keys[0];
        Assert.Equal(43, randomKey.Length);
        Assert.DoesNotContain("=", randomKey);
    }

    [Fact]
    public void ReadCookie_Parses_And_Strips_Quotes_Without_Decoding()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers.Cookie = "other=1; target=abc; empty=; quoted=\"hello world\"; axb=1; a.b=2; enc=a%20b";
        Assert.Equal("abc", CookieCodec.ReadCookie(ctx, "target"));
        Assert.Equal("", CookieCodec.ReadCookie(ctx, "empty"));
        Assert.Equal("hello world", CookieCodec.ReadCookie(ctx, "quoted"));
        Assert.Equal("2", CookieCodec.ReadCookie(ctx, "a.b"));
        Assert.Equal("a%20b", CookieCodec.ReadCookie(ctx, "enc"));
        Assert.Null(CookieCodec.ReadCookie(ctx, "missing"));
        Assert.Null(CookieCodec.ReadCookie(new DefaultHttpContext(), "hfs_http"));
    }

    [Fact]
    public void GetSigned_Validates_Resigns_And_Clears_Invalid_Signatures()
    {
        var signer = new CookieSigner(["k1", "k2"]);

        var valid = ContextWithCookies(("hfs_http", "abc"), ("hfs_http.sig", CookieSigner.Sign("k1", "hfs_http=abc")));
        Assert.Equal("abc", CookieCodec.GetSigned(valid, "hfs_http", signer, false));
        Assert.Equal(0, valid.Response.Headers.SetCookie.Count);

        var oldKey = ContextWithCookies(("hfs_http", "abc"), ("hfs_http.sig", CookieSigner.Sign("k2", "hfs_http=abc")));
        Assert.Equal("abc", CookieCodec.GetSigned(oldKey, "hfs_http", signer, false));
        var resigned = oldKey.Response.Headers.SetCookie.ToArray();
        Assert.Single(resigned);
        Assert.Equal($"hfs_http.sig={CookieSigner.Sign("k1", "hfs_http=abc")}; path=/; httponly", resigned[0]);

        var invalid = ContextWithCookies(("hfs_http", "abc"), ("hfs_http.sig", "bad"));
        Assert.Null(CookieCodec.GetSigned(invalid, "hfs_http", signer, false));
        Assert.Equal(
            ["hfs_http.sig=; path=/; expires=Thu, 01 Jan 1970 00:00:00 GMT; httponly"],
            AuthTestUtil.SetCookies(invalid));

        var invalidSecure = ContextWithCookies(("hfs_http", "abc"), ("hfs_http.sig", "bad"));
        Assert.Null(CookieCodec.GetSigned(invalidSecure, "hfs_http", signer, true));
        Assert.Equal(
            ["hfs_http.sig=; path=/; expires=Thu, 01 Jan 1970 00:00:00 GMT; secure; httponly"],
            AuthTestUtil.SetCookies(invalidSecure));

        var missingSig = ContextWithCookies(("hfs_http", "abc"));
        Assert.Null(CookieCodec.GetSigned(missingSig, "hfs_http", signer, false));
        Assert.Equal(0, missingSig.Response.Headers.SetCookie.Count);

        var missingCookie = ContextWithCookies(("hfs_http.sig", "whatever"));
        Assert.Null(CookieCodec.GetSigned(missingCookie, "hfs_http", signer, false));
        Assert.Equal(0, missingCookie.Response.Headers.SetCookie.Count);
    }

    [Fact]
    public void CookieHeaders_Match_Cookies_Package_Order()
    {
        Assert.Equal("Thu, 01 Jan 1970 00:00:00 GMT", CookieCodec.FormatHttpDate(0));
        Assert.Equal(
            "n=v; path=/; expires=Thu, 01 Jan 1970 00:00:00 GMT; samesite=lax; secure; httponly",
            CookieCodec.BuildHeader("n", "v", "/", CookieCodec.EpochCookieDate, "lax", true, true));
        Assert.Equal("n=v", CookieCodec.BuildHeader("n", "v", null, null, null, false, false));

        var signer = new CookieSigner(["k1"]);
        var ctx = new DefaultHttpContext();
        ctx.Response.Body = new MemoryStream();
        ctx.Response.Headers.Append("Set-Cookie", "hfs_http=stale; path=/");
        ctx.Response.Headers.Append("Set-Cookie", "other=1; path=/");
        CookieCodec.AppendSignedSessionCookie(ctx, "hfs_http", "abc", signer, secure: false, expiresMs: 0, overwrite: true);
        var all = ctx.Response.Headers.SetCookie.ToArray();
        Assert.Equal("other=1; path=/", all[0]);
        Assert.Equal("hfs_http=abc; path=/; expires=Thu, 01 Jan 1970 00:00:00 GMT; samesite=lax; httponly", all[1]);
        Assert.Equal(
            $"hfs_http.sig={CookieSigner.Sign("k1", "hfs_http=abc")}; path=/; expires=Thu, 01 Jan 1970 00:00:00 GMT; samesite=lax; httponly",
            all[2]);

        var expired = new DefaultHttpContext();
        expired.Response.Body = new MemoryStream();
        CookieCodec.AppendExpiredSessionCookie(expired, "hfs_http", signer, secure: true);
        var headers = expired.Response.Headers.SetCookie.ToArray();
        Assert.Equal("hfs_http=; path=/; expires=Thu, 01 Jan 1970 00:00:00 GMT; samesite=lax; secure; httponly", headers[0]);
        Assert.Equal(
            $"hfs_http.sig={CookieSigner.Sign("k1", "hfs_http=")}; path=/; expires=Thu, 01 Jan 1970 00:00:00 GMT; samesite=lax; secure; httponly",
            headers[1]);
    }

    [Fact]
    public void Base64Loose_And_Strict_Utf8_Helpers()
    {
        Assert.Equal("abc", Encoding.UTF8.GetString(CookieCodec.DecodeBase64Loose("YWJj")));
        Assert.Equal("ab", Encoding.UTF8.GetString(CookieCodec.DecodeBase64Loose("YWI=Y2M")));
        Assert.Equal("abc", Encoding.UTF8.GetString(CookieCodec.DecodeBase64Loose("YW!Jj")));
        Assert.Empty(CookieCodec.DecodeBase64Loose(""));

        Assert.True(CookieCodec.TryDecodeStrictUtf8(Encoding.UTF8.GetBytes("héllo"), out var text));
        Assert.Equal("héllo", text);
        Assert.False(CookieCodec.TryDecodeStrictUtf8([0xFF, 0xFE], out _));
    }

    [Fact]
    public void SessionJson_Truthiness_Number_And_BigInt_Conversions()
    {
        Assert.False(SessionJson.IsTruthy(null));
        Assert.False(SessionJson.IsTruthy(JsonValue.Create(false)));
        Assert.False(SessionJson.IsTruthy(JsonValue.Create(0)));
        Assert.False(SessionJson.IsTruthy(JsonValue.Create(0.0)));
        Assert.False(SessionJson.IsTruthy(JsonValue.Create("")));
        Assert.True(SessionJson.IsTruthy(JsonValue.Create("0")));
        Assert.True(SessionJson.IsTruthy(JsonValue.Create(1)));
        Assert.True(SessionJson.IsTruthy(JsonValue.Create(true)));
        Assert.True(SessionJson.IsTruthy(new JsonObject()));
        Assert.True(SessionJson.IsTruthy(new JsonArray()));

        Assert.Null(SessionJson.GetStrictString(JsonValue.Create(5)));
        Assert.Equal("x", SessionJson.GetStrictString(JsonValue.Create("x")));
        Assert.Null(SessionJson.GetStrictString(new JsonObject()));

        Assert.Equal(12.5, SessionJson.GetNumber(JsonValue.Create(12.5)));
        Assert.Equal(42.0, SessionJson.GetNumber(JsonNode.Parse("42")));
        Assert.Equal(5.0, SessionJson.GetNumber(JsonValue.Create("5")));
        Assert.Null(SessionJson.GetNumber(JsonValue.Create("not-a-number")));
        Assert.Null(SessionJson.GetNumber(null));

        static void AssertBigInt(string raw, long expected)
        {
            Assert.True(SessionJson.TryParseBigInt(JsonValue.Create(raw), out var value), raw);
            Assert.Equal(new BigInteger(expected), value);
        }
        AssertBigInt("0xff", 255);
        AssertBigInt("0b101", 5);
        AssertBigInt("0o17", 15);
        AssertBigInt("-12", -12);
        AssertBigInt("+12", 12);
        AssertBigInt(" 7 ", 7);
        AssertBigInt("", 0);
        Assert.True(SessionJson.TryParseBigInt(JsonValue.Create(true), out var one) && one == 1);
        Assert.True(SessionJson.TryParseBigInt(
            JsonValue.Create("123456789012345678901234567890"), out var big)
            && big == BigInteger.Parse("123456789012345678901234567890", CultureInfo.InvariantCulture));
        Assert.True(SessionJson.TryParseBigInt(JsonValue.Create(42L), out var l) && l == 42);
        Assert.False(SessionJson.TryParseBigInt(JsonValue.Create("abc"), out _));
        Assert.False(SessionJson.TryParseBigInt(JsonValue.Create("0x"), out _));
        Assert.False(SessionJson.TryParseBigInt(JsonValue.Create("1.5"), out _));
        Assert.False(SessionJson.TryParseBigInt(JsonNode.Parse("1.5"), out _));
        Assert.False(SessionJson.TryParseBigInt(new JsonObject(), out _));
        Assert.False(SessionJson.TryParseBigInt(null, out _));
    }
}

public class SessionHolderTests
{
    private const long Start = 1_800_000_000_000L;
    private static readonly CookieSigner Signer = new(["k1", "k2"]);

    private static DefaultHttpContext NewContext(string? cookie = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Response.Body = new MemoryStream();
        if (!string.IsNullOrEmpty(cookie))
            ctx.Request.Headers.Cookie = cookie;
        return ctx;
    }

    private static JsonObject DecodeSessionCookie(HttpContext ctx, string keyName = "hfs_http")
    {
        var main = AuthTestUtil.SetCookies(ctx)
            .First(h => h.StartsWith(keyName + "=", StringComparison.Ordinal));
        var value = main.Split(';')[0][(keyName.Length + 1)..];
        var json = Encoding.UTF8.GetString(CookieCodec.DecodeBase64Loose(value));
        return JsonNode.Parse(json)!.AsObject();
    }

    [Fact]
    public void FirstSave_And_Restore_Track_Changes_And_Renewal()
    {
        long now = Start;

        var ctxEmpty = NewContext();
        var holderEmpty = new SessionHolder(ctxEmpty, "hfs_http", Signer, secure: false, renew: true, () => now);
        Assert.Equal(0, holderEmpty.GetSession()!.Count);
        holderEmpty.Commit();
        Assert.Equal(0, ctxEmpty.Response.Headers.SetCookie.Count);

        var ctxNotAccessed = NewContext();
        var holderNotAccessed = new SessionHolder(ctxNotAccessed, "hfs_http", Signer, secure: false, renew: true, () => now);
        holderNotAccessed.Commit();
        Assert.Equal(0, ctxNotAccessed.Response.Headers.SetCookie.Count);

        var ctx1 = NewContext();
        var holder1 = new SessionHolder(ctx1, "hfs_http", Signer, secure: false, renew: true, () => now);
        holder1.GetSession()!.SetString("username", "alice");
        holder1.Commit();
        var cookies = AuthTestUtil.SetCookies(ctx1);
        Assert.Equal(2, cookies.Length);
        Assert.DoesNotContain("expires", cookies[0]);
        Assert.EndsWith("; samesite=lax; httponly", cookies[0]);
        Assert.DoesNotContain("secure", cookies[0]);
        Assert.Equal("hfs_http.sig=" + CookieSigner.Sign("k1", cookies[0].Split(';')[0]), cookies[1].Split(';')[0]);

        var json = DecodeSessionCookie(ctx1);
        Assert.Equal("alice", json["username"]!.GetValue<string>());
        Assert.Equal(now + 86_400_000L, json["_expire"]!.GetValue<long>());
        Assert.Equal(86_400_000L, json["_maxAge"]!.GetValue<long>());
        Assert.False(json.ContainsKey("_session"));

        // unchanged restored session is not re-saved
        var cookieHeader = AuthTestUtil.CookieHeader(ctx1);
        var ctx2 = NewContext(cookieHeader);
        var holder2 = new SessionHolder(ctx2, "hfs_http", Signer, secure: false, renew: true, () => now);
        Assert.Equal("alice", holder2.GetSession()!.GetString("username"));
        Assert.Equal(now + 86_400_000L, holder2.Expire);
        Assert.Equal(86_400_000L, holder2.MaxAgeMs);
        holder2.Commit();
        Assert.Equal(0, ctx2.Response.Headers.SetCookie.Count);

        // renew when less than half the max age remains
        now = Start + 13 * 3_600_000L;
        var ctx3 = NewContext(cookieHeader);
        var holder3 = new SessionHolder(ctx3, "hfs_http", Signer, secure: false, renew: true, () => now);
        Assert.Equal("alice", holder3.GetSession()!.GetString("username"));
        holder3.Commit();
        var renewed = DecodeSessionCookie(ctx3);
        Assert.Equal("alice", renewed["username"]!.GetValue<string>());
        Assert.Equal(now + 86_400_000L, renewed["_expire"]!.GetValue<long>());
        Assert.Contains("; expires=" + CookieCodec.FormatHttpDate(now + 86_400_000L), AuthTestUtil.SetCookies(ctx3)[0]);

        // changing data always saves
        var ctx4 = NewContext(cookieHeader);
        var holder4 = new SessionHolder(ctx4, "hfs_http", Signer, secure: false, renew: true, () => now);
        holder4.GetSession()!.SetString("username", "bob");
        holder4.Commit();
        Assert.Equal("bob", DecodeSessionCookie(ctx4)["username"]!.GetValue<string>());
    }

    [Fact]
    public void MaxAge_SessionMode_Expired_Malformed_And_Removal()
    {
        long now = Start;

        // SetMaxAge forces a save and adds the expires attribute
        var ctx = NewContext();
        var holder = new SessionHolder(ctx, "hfs_http", Signer, false, true, () => now);
        holder.GetSession();
        holder.SetMaxAge(3_600_000);
        holder.Commit();
        var json = DecodeSessionCookie(ctx);
        Assert.Equal(3_600_000L, json["_maxAge"]!.GetValue<long>());
        Assert.Equal(now + 3_600_000L, json["_expire"]!.GetValue<long>());
        Assert.Contains("; expires=" + CookieCodec.FormatHttpDate(now + 3_600_000), ctx.Response.Headers.SetCookie.ToArray()[0]);

        // session-mode cookie (maxAge: 'session')
        var sessionJson = new JsonObject { ["username"] = "bob", ["_session"] = true };
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(sessionJson.ToJsonString()));
        var sessionCookie = $"hfs_http={encoded}; hfs_http.sig={CookieSigner.Sign("k1", "hfs_http=" + encoded)}";
        var ctx2 = NewContext(sessionCookie);
        var holder2 = new SessionHolder(ctx2, "hfs_http", Signer, false, true, () => now);
        Assert.Equal("bob", holder2.GetSession()!.GetString("username"));
        Assert.True(holder2.MaxAgeSession);
        holder2.Commit();
        Assert.Equal(0, ctx2.Response.Headers.SetCookie.Count);

        var ctx2b = NewContext(sessionCookie);
        var holder2b = new SessionHolder(ctx2b, "hfs_http", Signer, false, true, () => now);
        holder2b.GetSession()!.SetString("username", "carol");
        holder2b.Commit();
        var saved = DecodeSessionCookie(ctx2b);
        Assert.Equal("carol", saved["username"]!.GetValue<string>());
        Assert.True(saved["_session"]!.GetValue<bool>());
        Assert.False(saved.ContainsKey("_expire"));
        Assert.DoesNotContain("expires", ctx2b.Response.Headers.SetCookie.ToArray()[0]);

        // expired cookie yields a new empty session without clearing the cookie
        var expiredJson = new JsonObject { ["username"] = "bob", ["_expire"] = now - 1, ["_maxAge"] = 1000 };
        var expiredEncoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(expiredJson.ToJsonString()));
        var expiredCookie = $"hfs_http={expiredEncoded}; hfs_http.sig={CookieSigner.Sign("k1", "hfs_http=" + expiredEncoded)}";
        var ctx3 = NewContext(expiredCookie);
        var holder3 = new SessionHolder(ctx3, "hfs_http", Signer, false, true, () => now);
        Assert.Equal(0, holder3.GetSession()!.Count);
        Assert.Null(holder3.GetSession()!.GetString("username"));
        holder3.Commit();
        Assert.Equal(0, ctx3.Response.Headers.SetCookie.Count);

        // malformed JSON also yields a new empty session
        var badEncoded = Convert.ToBase64String(Encoding.UTF8.GetBytes("not-json"));
        var badCookie = $"hfs_http={badEncoded}; hfs_http.sig={CookieSigner.Sign("k1", "hfs_http=" + badEncoded)}";
        var ctx4 = NewContext(badCookie);
        var holder4 = new SessionHolder(ctx4, "hfs_http", Signer, false, true, () => now);
        Assert.Equal(0, holder4.GetSession()!.Count);
        holder4.Commit();
        Assert.Equal(0, ctx4.Response.Headers.SetCookie.Count);

        // removal expires both cookies
        var ctx5 = NewContext();
        var holder5 = new SessionHolder(ctx5, "hfs_http", Signer, false, true, () => now);
        holder5.GetSession()!.SetString("username", "alice");
        holder5.SetSessionNull();
        Assert.Null(holder5.GetSession());
        holder5.Commit();
        var headers = ctx5.Response.Headers.SetCookie.ToArray();
        Assert.Equal(2, headers.Length);
        Assert.Equal("hfs_http=; path=/; expires=Thu, 01 Jan 1970 00:00:00 GMT; samesite=lax; httponly", headers[0]);
        Assert.Equal(
            $"hfs_http.sig={CookieSigner.Sign("k1", "hfs_http=")}; path=/; expires=Thu, 01 Jan 1970 00:00:00 GMT; samesite=lax; httponly",
            headers[1]);
    }

    [Fact]
    public void SetSessionObject_Replaces_Data_And_Commit_Is_Idempotent()
    {
        long now = Start;
        var ctx = NewContext();
        var holder = new SessionHolder(ctx, "hfs_http", Signer, false, true, () => now);
        holder.GetSession()!.SetString("old", "1");
        holder.SetSessionObject(new JsonObject { ["username"] = "dave" });
        holder.Commit();
        var json = DecodeSessionCookie(ctx);
        Assert.Equal("dave", json["username"]!.GetValue<string>());
        Assert.False(json.ContainsKey("old"));

        holder.Commit();
        Assert.Equal(2, ctx.Response.Headers.SetCookie.Count);
    }
}

public class AuthServiceUnitTests : IDisposable
{
    private readonly AuthTestHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public void StrictIsIp_Validates_IPv4_And_IPv6()
    {
        Assert.True(AuthService.StrictIsIp("127.0.0.1"));
        Assert.True(AuthService.StrictIsIp("10.0.0.1"));
        Assert.True(AuthService.StrictIsIp("::1"));
        Assert.True(AuthService.StrictIsIp("2001:db8::1"));
        Assert.False(AuthService.StrictIsIp(null));
        Assert.False(AuthService.StrictIsIp(""));
        Assert.False(AuthService.StrictIsIp("localhost"));
        Assert.False(AuthService.StrictIsIp("01.2.3.4"));
        Assert.False(AuthService.StrictIsIp("1.2.3"));
        Assert.False(AuthService.StrictIsIp("256.1.1.1"));
        Assert.False(AuthService.StrictIsIp("[::1]"));
        Assert.False(AuthService.StrictIsIp("fe80::1%eth0"));
        Assert.False(AuthService.StrictIsIp("1.2.3.4/24"));
        Assert.False(AuthService.StrictIsIp("1.2.3.4."));
    }

    [Fact]
    public void EscapeHtml_Matches_Hfs_Cross_Table()
    {
        Assert.Equal("abc123", AuthService.EscapeHtml("abc123"));
        Assert.Equal(
            "&#0060;a&#0032;href&#0061;&#0034;x&#0034;&#0062;&#0063;&#0061;&#0038;&#0060;&#0047;a&#0062;",
            AuthService.EscapeHtml("<a href=\"x\">?=&</a>"));
        Assert.Equal("&#0233;", AuthService.EscapeHtml("é"));
        Assert.Equal("中", AuthService.EscapeHtml("中"));
    }

    [Fact]
    public async Task ClearTextLogin_Emits_Events_And_Verifies_Srp()
    {
        _h.Accounts.AddAccount("alice", new AccountChanges().SetPassword("secret"));
        var events = new List<(string Name, AuthEventArgs? Args)>();
        foreach (var name in new[] { "attemptingLogin", "clearTextLogin", "failedLogin", "loginAttemptFinished", "login", "logout" })
        {
            var captured = name;
            _h.Events.On(captured, new HfsEventHandler((args, _) =>
            {
                events.Add((captured, args as AuthEventArgs));
                return null;
            }));
        }

        var (_, state) = _h.Request();
        Assert.Null(await _h.Auth.ClearTextLoginAsync(state, "alice", "", "api"));
        Assert.Empty(events);

        Assert.Null(await _h.Auth.ClearTextLoginAsync(state, "alice", "wrong", "api"));
        Assert.Equal(
            ["attemptingLogin", "clearTextLogin", "failedLogin", "loginAttemptFinished"],
            events.Select(e => e.Name).ToArray());
        Assert.Equal("alice", events[0].Args!.Username);
        Assert.Equal("api", events[1].Args!.Via);
        Assert.Equal("wrong", events[1].Args!.Password);
        Assert.Equal("alice", events[2].Args!.Username);
        Assert.False(events[3].Args!.Success);

        events.Clear();
        var ok = await _h.Auth.ClearTextLoginAsync(state, "alice", "secret", "api");
        Assert.NotNull(ok);
        Assert.Equal("alice", ok!.Username);
        Assert.Equal(["attemptingLogin", "clearTextLogin", "loginAttemptFinished"], events.Select(e => e.Name).ToArray());
        Assert.True(events[2].Args!.Success);
        Assert.Equal("api", events[2].Args!.Via);

        // SRP verification result is cached
        Assert.NotNull(await _h.Auth.SrpCheckAsync("alice", "secret"));
        Assert.Null(await _h.Auth.SrpCheckAsync("alice", "nope"));
        Assert.Null(await _h.Auth.SrpCheckAsync(null, "secret"));
        Assert.Null(await _h.Auth.SrpCheckAsync("alice", ""));
        Assert.Null(await _h.Auth.SrpCheckAsync("ghost", "secret"));
    }

    [Fact]
    public async Task ClearTextLogin_Can_Be_Prevented_By_Plugin()
    {
        _h.Accounts.AddAccount("alice", new AccountChanges().SetPassword("secret"));
        var names = new List<string>();
        var off = _h.Events.On("attemptingLogin", new HfsEventHandler((_, _) =>
        {
            names.Add("attemptingLogin");
            return _h.Events.Stop;
        }));
        _h.Events.On("clearTextLogin", new HfsEventHandler((_, _) => { names.Add("clearTextLogin"); return null; }));
        _h.Events.On("loginAttemptFinished", new HfsEventHandler((_, _) => { names.Add("loginAttemptFinished"); return null; }));

        var (_, state) = _h.Request();
        Assert.Null(await _h.Auth.ClearTextLoginAsync(state, "alice", "secret", "url"));
        off();
        Assert.Equal(["attemptingLogin", "loginAttemptFinished"], names);
    }

    [Fact]
    public async Task SetLoggedIn_Manages_Session_And_Handles_Rejections()
    {
        _h.Accounts.AddAccount("alice", new AccountChanges().SetPassword("secret"));
        var logins = new List<string>();
        _h.Events.On("login", new HfsEventHandler((_, _) => { logins.Add("login"); return null; }));
        _h.Events.On("logout", new HfsEventHandler((_, _) => { logins.Add("logout"); return null; }));

        var (ctx, state) = _h.Request();
        await _h.Auth.SetLoggedInAsync(state, "alice");
        Assert.Equal("alice", state.Account!.Username);
        var session = _h.Auth.GetSession(state)!;
        Assert.Equal("alice", session.GetString("username"));
        Assert.Equal("127.0.0.1", session.GetString("ip"));
        Assert.Equal(_h.Accounts.Stamps.GetStamp("alice"), session.GetString("stamp"));
        Assert.Equal(["login"], logins);

        await _h.Auth.SetLoggedInAsync(state, null);
        Assert.Null(state.Account);
        Assert.Null(_h.Auth.GetSession(state));
        Assert.Equal(["login", "logout"], logins);
        _h.Auth.CommitSession(state);
        var headers = ctx.Response.Headers.SetCookie.ToArray();
        Assert.Equal(2, headers.Length);
        Assert.Equal("hfs_http=; path=/; expires=Thu, 01 Jan 1970 00:00:00 GMT; samesite=lax; httponly", headers[0]);
        Assert.StartsWith("hfs_http.sig=", headers[1]);

        // unknown username does not log in nor throw
        var (_, unknownState) = _h.Request();
        await _h.Auth.SetLoggedInAsync(unknownState, "ghost");
        Assert.Null(unknownState.Account);
        Assert.Null(_h.Auth.GetSession(unknownState)!.GetString("username"));

        // finalizingLogin returning a string rejects the login
        var offNope = _h.Events.On("finalizingLogin", new HfsEventHandler((_, _) => "nope"));
        var (_, deniedState) = _h.Request();
        var denied = await Assert.ThrowsAsync<ApiException>(() => _h.Auth.SetLoggedInAsync(deniedState, "alice"));
        Assert.Equal(401, denied.StatusCode);
        Assert.Equal("nope", denied.Message);
        Assert.Null(deniedState.Account);
        Assert.Null(_h.Auth.GetSession(deniedState)!.GetString("username"));
        offNope();

        // default-prevented finalizingLogin denies with the default message
        _h.Events.On("finalizingLogin", new HfsEventHandler((_, _) => _h.Events.Stop));
        var (_, preventedState) = _h.Request();
        var prevented = await Assert.ThrowsAsync<ApiException>(() => _h.Auth.SetLoggedInAsync(preventedState, "alice"));
        Assert.Equal(401, prevented.StatusCode);
        Assert.Equal("Login denied", prevented.Message);

        // no session after removal leads to 500 "session"
        var (_, noSessionState) = _h.Request();
        _h.Auth.SetSessionNull(noSessionState);
        var noSession = await Assert.ThrowsAsync<ApiException>(() => _h.Auth.SetLoggedInAsync(noSessionState, "alice"));
        Assert.Equal(500, noSession.StatusCode);
        Assert.Equal("session", noSession.Message);
    }

    [Fact]
    public async Task Authenticate_Restores_Session_And_Invalidates_On_Stamp_Change()
    {
        _h.Accounts.AddAccount("alice", new AccountChanges().SetPassword("secret"));
        var (ctx1, state1) = _h.Request();
        await _h.Auth.SetLoggedInAsync(state1, "alice");
        _h.Auth.CommitSession(state1);
        var cookieHeader = AuthTestUtil.CookieHeader(ctx1);

        var (ctx2, state2) = _h.Request(cookieHeader: cookieHeader, method: "GET");
        Assert.True(await _h.Auth.AuthenticateAsync(ctx2, state2));
        Assert.Equal("alice", state2.Account!.Username);
        Assert.True(string.IsNullOrEmpty(ctx2.Response.Headers["x-username"].ToString()));

        // changing credentials invalidates the session stamp
        _h.Accounts.UpdateAccount(_h.Accounts.GetAccount("alice")!, new AccountChanges().SetPassword("changed"));
        var (ctx3, state3) = _h.Request(cookieHeader: cookieHeader, method: "GET");
        Assert.True(await _h.Auth.AuthenticateAsync(ctx3, state3));
        Assert.Null(state3.Account);
        var s3 = _h.Auth.GetSession(state3)!;
        Assert.Null(s3.GetString("username"));
        Assert.Null(s3.GetString("stamp"));
    }

    [Fact]
    public async Task Authenticate_Http_Header_And_AutoLoginNet()
    {
        _h.Accounts.AddAccount("bob", new AccountChanges().SetPassword("secret"));
        var (ctx, state) = _h.Request(method: "GET", headers: new Dictionary<string, string>
        {
            ["Authorization"] = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("bob:secret")),
        });
        Assert.True(await _h.Auth.AuthenticateAsync(ctx, state));
        Assert.Equal("bob", state.Account!.Username);
        Assert.Equal("bob", ctx.Response.Headers["x-username"].ToString());
        Assert.Equal("bob", _h.Auth.GetSession(state)!.GetString("username"));

        var viaValues = new List<string?>();
        _h.Events.On("finalizingLogin", new HfsEventHandler((args, _) =>
        {
            viaValues.Add((args as AuthEventArgs)?.Via);
            return null;
        }));
        _h.Accounts.AddAccount("bot", new AccountChanges().SetPassword("x").SetString("auto_login_net", "127.0.0.0/8"));

        var (ctx2, state2) = _h.Request(method: "GET", host: "localhost:8080", clientIp: "127.0.0.1");
        Assert.True(await _h.Auth.AuthenticateAsync(ctx2, state2));
        Assert.Equal("bot", state2.Account?.Username);
        Assert.Equal("net", viaValues.Last());

        // non-local host without base_url or matching root is rejected (DNS rebinding protection)
        var (ctx3, state3) = _h.Request(method: "GET", host: "evil.example.com", clientIp: "203.0.113.9");
        Assert.True(await _h.Auth.AuthenticateAsync(ctx3, state3));
        Assert.Null(state3.Account);

        _h.Config.SetValue("base_url", AuthTestUtil.Json("\"http://my.example.com\""));
        var (ctx4, state4) = _h.Request(method: "GET", host: "my.example.com", clientIp: "127.0.0.1");
        Assert.True(await _h.Auth.AuthenticateAsync(ctx4, state4));
        Assert.Equal("bot", state4.Account?.Username);
    }

    [Fact]
    public async Task Authenticate_UrlLogin_Confirmation_And_Redirect()
    {
        _h.Accounts.AddAccount("alice", new AccountChanges().SetPassword("secret"));
        var navHeaders = new Dictionary<string, string>
        {
            ["sec-fetch-mode"] = "navigate",
            ["sec-fetch-site"] = "cross-site",
        };

        var (ctx1, state1) = _h.Request(path: "/file", query: "?login=alice:secret", method: "GET", headers: navHeaders);
        Assert.True(await _h.Auth.AuthenticateAsync(ctx1, state1));
        Assert.Null(state1.Account);
        Assert.NotNull(state1.UrlLoginPage);
        Assert.Equal(new UrlLoginPageState("/file", "alice"), state1.UrlLoginPage);
        Assert.Equal(200, ctx1.Response.StatusCode);

        await _h.Auth.RenderUrlLoginPageAsync(ctx1, state1, state1.UrlLoginPage!);
        Assert.Equal(200, ctx1.Response.StatusCode);
        Assert.Equal("text/html; charset=utf-8", ctx1.Response.ContentType);
        Assert.Equal("no-store", ctx1.Response.Headers["Cache-Control"].ToString());
        Assert.Equal("no-referrer", ctx1.Response.Headers["Referrer-Policy"].ToString());
        Assert.Equal("DENY", ctx1.Response.Headers["X-Frame-Options"].ToString());
        var html = AuthTestUtil.ResponseBody(ctx1);
        Assert.Contains("Confirm", html);
        Assert.Contains("alice", html);
        Assert.Contains("history.replaceState", html);

        var pending = _h.Auth.GetSession(state1)!.GetObject("urlLoginConfirmation");
        Assert.NotNull(pending);
        var token = pending!["token"]!.GetValue<string>();
        Assert.Equal("alice", pending["username"]!.GetValue<string>());
        Assert.Contains(token, html);
        Assert.Equal(_h.Now + 300_000L, pending["expires"]!.GetValue<long>());

        _h.Auth.CommitSession(state1);
        var pageCookie = AuthTestUtil.CookieHeader(ctx1);
        Assert.Contains("hfs_http=", pageCookie);

        // confirmed request logs in and redirects to the clean URL
        var (ctx2, state2) = _h.Request(
            path: "/file",
            query: "?login=alice:secret&login_confirm=" + token,
            method: "GET",
            cookieHeader: pageCookie,
            headers: navHeaders);
        Assert.False(await _h.Auth.AuthenticateAsync(ctx2, state2));
        Assert.Equal(302, ctx2.Response.StatusCode);
        Assert.Equal("/file", ctx2.Response.Headers.Location.ToString());
        Assert.Equal("alice", state2.Account!.Username);
        Assert.Equal("alice", _h.Auth.GetSession(state2)!.GetString("username"));
        _h.Auth.CommitSession(state2);
        var loggedIn = AuthTestUtil.DecodeSessionCookie(ctx2);
        Assert.Equal("alice", loggedIn["username"]!.GetValue<string>());

        // same-origin/default flow does not require confirmation
        var (ctx3, state3) = _h.Request(path: "/file", query: "?login=alice:secret", method: "GET");
        Assert.False(await _h.Auth.AuthenticateAsync(ctx3, state3));
        Assert.Equal(302, ctx3.Response.StatusCode);
        Assert.Equal("/file", ctx3.Response.Headers.Location.ToString());
        Assert.Equal("alice", state3.Account!.Username);

        // bad credentials without confirmation redirect to the clean URL without logging in
        var (ctx4, state4) = _h.Request(path: "/file", query: "?login=alice:wrong", method: "GET");
        Assert.False(await _h.Auth.AuthenticateAsync(ctx4, state4));
        Assert.Equal(302, ctx4.Response.StatusCode);
        Assert.Null(state4.Account);

        // invalid-credentials page rendering
        var (ctx5, state5) = _h.Request(method: "GET");
        await _h.Auth.RenderUrlLoginPageAsync(ctx5, state5, new UrlLoginPageState("/x", null));
        var errorHtml = AuthTestUtil.ResponseBody(ctx5);
        Assert.Contains("Invalid", errorHtml);
        Assert.Contains("Continue", errorHtml);
        Assert.DoesNotContain("login_confirm", errorHtml);
    }

    [Fact]
    public void EnforceSessionIp_Clears_Login_On_Ip_Change_Unless_Allowed()
    {
        var (_, state) = _h.Request();
        var s = _h.Auth.GetSession(state)!;
        s.SetString("username", "alice");
        s.SetString("ip", "10.0.0.1");
        _h.Auth.EnforceSessionIp(state);
        Assert.Null(s.GetString("username"));
        Assert.Equal("127.0.0.1", s.GetString("ip"));

        var (_, state2) = _h.Request();
        var s2 = _h.Auth.GetSession(state2)!;
        s2.SetString("username", "alice");
        s2.SetString("ip", "10.0.0.1");
        s2.SetBool("allow_session_ip_change", true);
        _h.Auth.EnforceSessionIp(state2);
        Assert.Equal("alice", s2.GetString("username"));
        Assert.Equal("10.0.0.1", s2.GetString("ip"));

        var (_, state3) = _h.Request();
        var s3 = _h.Auth.GetSession(state3)!;
        s3.SetString("username", "alice");
        _h.Auth.EnforceSessionIp(state3);
        Assert.Equal("127.0.0.1", s3.GetString("ip"));
        Assert.Equal("alice", s3.GetString("username"));
    }

    [Fact]
    public void FailAllowNet_Matches_Configured_Mask_And_SrpServerStep1_Validates()
    {
        _h.Accounts.AddAccount("lan", new AccountChanges().SetPassword("pw").SetString("allow_net", "10.0.0.0/8"));
        var account = _h.Accounts.GetAccount("lan")!;
        var (_, allowed) = _h.Request(clientIp: "10.1.2.3");
        Assert.False(_h.Auth.FailAllowNet(allowed, account));
        var (_, denied) = _h.Request(clientIp: "127.0.0.1");
        Assert.True(_h.Auth.FailAllowNet(denied, account));
        var open = _h.Accounts.AddAccount("open", new AccountChanges().SetPassword("pw"))!;
        Assert.False(_h.Auth.FailAllowNet(denied, open));

        Assert.Equal(406, Assert.Throws<ApiException>(() => _h.Auth.SrpServerStep1(new Account { Username = "x", Srp = "abc" })).StatusCode);
        Assert.Equal(406, Assert.Throws<ApiException>(() => _h.Auth.SrpServerStep1(new Account { Username = "x" })).StatusCode);
        Assert.Equal(406, Assert.Throws<ApiException>(() => _h.Auth.SrpServerStep1(new Account { Username = "x", Srp = "1|" })).StatusCode);
        Assert.Equal(406, Assert.Throws<ApiException>(() => _h.Auth.SrpServerStep1(new Account { Username = "x", Srp = "1|zz" })).StatusCode);
    }
}

public class AuthApiUnitTests : IDisposable
{
    private readonly AuthTestHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task Login_Returns_Session_Fields_And_Refresh_Omits_Conditionals()
    {
        _h.Accounts.AddAccount("alice", new AccountChanges().SetPassword("secret"));
        var (_, state) = _h.Request(host: "example.com", clientIp: "203.0.113.9");
        state.Params = new JsonObject { ["username"] = "alice", ["password"] = "secret" };
        var result = (await _h.Api.LoginAsync(state, state.Params))!.AsObject();
        Assert.Equal("alice", result["username"]!.GetValue<string>());
        Assert.False(result.ContainsKey("redirect"));
        Assert.False(result.ContainsKey("isAdmin"));
        Assert.False(result.ContainsKey("adminUrl"));
        Assert.True(result["canChangePassword"]!.GetValue<bool>());
        Assert.False(result.ContainsKey("requireChangePassword"));
        Assert.False(result.ContainsKey("accountExp"));
        Assert.False(string.IsNullOrEmpty(result["exp"]!.GetValue<string>()));
        Assert.Equal(["alice"], result["expandedUsername"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.NotNull(state.Account);
        Assert.Equal("alice", _h.Auth.GetSession(state)!.GetString("username"));

        var refresh = await _h.Api.RefreshSessionAsync(state);
        Assert.Equal("alice", refresh["username"]!.GetValue<string>());
        var idBefore = _h.Auth.GetSession(state)!.GetString("sessionId");
        Assert.False(string.IsNullOrEmpty(idBefore));
        await _h.Api.RefreshSessionAsync(state);
        Assert.Equal(idBefore, _h.Auth.GetSession(state)!.GetString("sessionId"));

        _h.Accounts.AddAccount("root", new AccountChanges()
            .SetPassword("pw")
            .SetAdmin(true)
            .SetString("redirect", "/admin-home")
            .SetBool("require_password_change", true));
        var (_, adminState) = _h.Request();
        adminState.Params = new JsonObject { ["username"] = "root", ["password"] = "pw" };
        var adminResult = (await _h.Api.LoginAsync(adminState, adminState.Params))!.AsObject();
        Assert.Equal("/admin-home", adminResult["redirect"]!.GetValue<string>());
        Assert.True(adminResult["isAdmin"]!.GetValue<bool>());
        Assert.Equal("/~/admin/", adminResult["adminUrl"]!.GetValue<string>());
        Assert.True(adminResult["requireChangePassword"]!.GetValue<bool>());

        // missing or badly typed username
        var (_, badState) = _h.Request();
        var missing = await Assert.ThrowsAsync<ApiException>(() => _h.Api.LoginAsync(badState, new JsonObject { ["password"] = "pw" }));
        Assert.Equal(400, missing.StatusCode);
        Assert.Equal("", missing.Message);
        var badType = await Assert.ThrowsAsync<ApiException>(() => _h.Api.LoginAsync(badState, new JsonObject { ["username"] = 5 }));
        Assert.Equal(400, badType.StatusCode);
        Assert.Equal("bad username", badType.Message);

        // wrong password
        var (_, wrongState) = _h.Request();
        var wrong = await Assert.ThrowsAsync<ApiException>(() => _h.Api.LoginAsync(
            wrongState, new JsonObject { ["username"] = "alice", ["password"] = "bad" }));
        Assert.Equal(401, wrong.StatusCode);
        Assert.Equal("", wrong.Message);
        Assert.Null(wrongState.Account);

        // disabled account
        _h.Accounts.AddAccount("dis", new AccountChanges().SetPassword("pw").SetDisabled(true));
        var (_, disState) = _h.Request();
        var disabled = await Assert.ThrowsAsync<ApiException>(() => _h.Api.LoginAsync(
            disState, new JsonObject { ["username"] = "dis", ["password"] = "pw" }));
        Assert.Equal(401, disabled.StatusCode);
        Assert.Equal("Account disabled", disabled.Message);
    }

    [Fact]
    public async Task Login_Finalizing_Rejection_Propagates_Message()
    {
        _h.Accounts.AddAccount("alice", new AccountChanges().SetPassword("secret"));
        _h.Events.On("finalizingLogin", new HfsEventHandler((_, _) => "not allowed"));
        var (_, state) = _h.Request();
        var ex = await Assert.ThrowsAsync<ApiException>(() => _h.Api.LoginAsync(
            state, new JsonObject { ["username"] = "alice", ["password"] = "secret" }));
        Assert.Equal(401, ex.StatusCode);
        Assert.Equal("not allowed", ex.Message);
        Assert.Null(state.Account);
    }

    [Fact]
    public async Task LoginSrp_Full_Handshake_And_Errors()
    {
        _h.Accounts.AddAccount("alice", new AccountChanges().SetPassword("secret"));
        var attempts = new List<AuthEventArgs>();
        _h.Events.On("loginAttemptFinished", new HfsEventHandler((args, _) =>
        {
            attempts.Add((AuthEventArgs)args!);
            return null;
        }));

        var (_, state) = _h.Request(host: "example.com", clientIp: "203.0.113.9");
        state.Params = new JsonObject { ["username"] = "alice" };
        var step1 = (await _h.Api.LoginSrp1Async(state, state.Params))!.AsObject();
        var loggingIn = _h.Auth.GetSession(state)!.GetObject("loggingIn");
        Assert.NotNull(loggingIn);
        Assert.Equal("alice", loggingIn!["username"]!.GetValue<string>());
        Assert.Equal(_h.Accounts.Stamps.GetStamp("alice"), loggingIn["stamp"]!.GetValue<string>());

        var client = SrpClientSession.Step1("alice", "secret");
        var clientStep2 = client.Step2(
            BigInteger.Parse(step1["salt"]!.GetValue<string>(), CultureInfo.InvariantCulture),
            BigInteger.Parse(step1["pubKey"]!.GetValue<string>(), CultureInfo.InvariantCulture));
        state.Params = new JsonObject
        {
            ["pubKey"] = clientStep2.A.ToString(CultureInfo.InvariantCulture),
            ["proof"] = clientStep2.M1.ToString(CultureInfo.InvariantCulture),
        };
        var step2 = (await _h.Api.LoginSrp2Async(state, state.Params))!.AsObject();
        client.Step3(BigInteger.Parse(step2["proof"]!.GetValue<string>(), CultureInfo.InvariantCulture));
        Assert.Equal("alice", step2["username"]!.GetValue<string>());
        Assert.False(step2.ContainsKey("isAdmin"));
        Assert.Equal("alice", state.Account!.Username);
        Assert.Null(_h.Auth.GetSession(state)!.GetObject("loggingIn"));
        Assert.Single(attempts);
        Assert.Equal("srp", attempts[0].Via);
        Assert.True(attempts[0].Success);

        // replaying loginSrp2 without a pending loggingIn is a conflict
        var replay = await Assert.ThrowsAsync<ApiException>(() => _h.Api.LoginSrp2Async(state, state.Params));
        Assert.Equal(409, replay.StatusCode);

        // unknown user: handshake works with a fake account, bad proof fails with a logged 401
        var (_, ghostState) = _h.Request();
        var ghostStep1 = (await _h.Api.LoginSrp1Async(ghostState, new JsonObject { ["username"] = "ghost" }))!.AsObject();
        Assert.True(BigInteger.Parse(ghostStep1["salt"]!.GetValue<string>(), CultureInfo.InvariantCulture) > 0);
        ghostState.Params = new JsonObject { ["pubKey"] = "1", ["proof"] = "2" };
        var badProof = await Assert.ThrowsAsync<ApiException>(() => _h.Api.LoginSrp2Async(ghostState, ghostState.Params));
        Assert.Equal(401, badProof.StatusCode);
        Assert.False(ghostState.DontLog);
        Assert.Equal("ghost", ghostState.LogExtra!["u"]!.GetValue<string>());
        Assert.Null(ghostState.Account);
        Assert.Equal("srp", attempts.Last().Via);
        Assert.False(attempts.Last().Success);

        // malformed proof becomes 401, not 500
        var (_, ghostState2) = _h.Request();
        await _h.Api.LoginSrp1Async(ghostState2, new JsonObject { ["username"] = "ghost" });
        var malformed = await Assert.ThrowsAsync<ApiException>(() => _h.Api.LoginSrp2Async(
            ghostState2, new JsonObject { ["pubKey"] = "1", ["proof"] = "not-a-number" }));
        Assert.Equal(401, malformed.StatusCode);

        // disabled account is rejected at loginSrp1 with logging enabled
        _h.Accounts.AddAccount("dis", new AccountChanges().SetPassword("pw").SetDisabled(true));
        var (_, disState) = _h.Request();
        var disabled = await Assert.ThrowsAsync<ApiException>(() => _h.Api.LoginSrp1Async(
            disState, new JsonObject { ["username"] = "dis" }));
        Assert.Equal(401, disabled.StatusCode);
        Assert.Equal("Account disabled", disabled.Message);
        Assert.False(disState.DontLog);
        Assert.Equal("dis", disState.LogExtra!["u"]!.GetValue<string>());

        var empty = await Assert.ThrowsAsync<ApiException>(() => _h.Api.LoginSrp1Async(disState, new JsonObject { ["username"] = "" }));
        Assert.Equal(400, empty.StatusCode);
        var badName = await Assert.ThrowsAsync<ApiException>(() => _h.Api.LoginSrp1Async(disState, new JsonObject { ["username"] = 1 }));
        Assert.Equal(400, badName.StatusCode);
        Assert.Equal("bad username", badName.Message);

        // attemptingLogin prevention produces the undefined sentinel
        _h.Events.On("attemptingLogin", new HfsEventHandler((_, _) => _h.Events.Stop));
        var (_, preventedState) = _h.Request();
        var prevented = await _h.Api.LoginSrp1Async(preventedState, new JsonObject { ["username"] = "alice" });
        Assert.Same(ApiDispatcher.UndefinedResult, prevented);
    }

    [Fact]
    public async Task Logout_Expires_Session_And_Throws_401()
    {
        _h.Accounts.AddAccount("alice", new AccountChanges().SetPassword("secret"));
        var (ctx, state) = _h.Request();
        state.Params = new JsonObject { ["username"] = "alice", ["password"] = "secret" };
        await _h.Api.LoginAsync(state, state.Params);
        Assert.NotNull(state.Account);

        var ex = await Assert.ThrowsAsync<ApiException>(() => _h.Api.LogoutAsync(state, new JsonObject()));
        Assert.Equal(401, ex.StatusCode);
        Assert.Equal("", ex.Message);
        Assert.Null(state.Account);
        Assert.Null(_h.Auth.GetSession(state));

        _h.Auth.CommitSession(state);
        var cookies = ctx.Response.Headers.SetCookie.ToArray();
        Assert.Equal(2, cookies.Length);
        Assert.Contains("expires=Thu, 01 Jan 1970 00:00:00 GMT", cookies[0]);
        Assert.StartsWith("hfs_http.sig=", cookies[1]);
        Assert.Contains("expires=Thu, 01 Jan 1970 00:00:00 GMT", cookies[1]);
    }

    [Fact]
    public async Task ChangeSrp_Checks_Permissions_And_Refreshes_Session_Stamp()
    {
        var alice = _h.Accounts.AddAccount("alice", new AccountChanges()
            .SetPassword("secret")
            .SetBool("require_password_change", true))!;
        _h.Accounts.AddAccount("bob", new AccountChanges().SetPassword("pw"));

        var (_, state) = _h.Request();
        await _h.Auth.SetLoggedInAsync(state, "alice");
        Assert.True(alice.RequirePasswordChange);
        var oldStamp = _h.Accounts.Stamps.GetStamp("alice");
        await Task.Delay(3);
        var result = await _h.Api.ChangeSrpAsync(state, new JsonObject
        {
            ["username"] = "alice",
            ["salt"] = "123",
            ["verifier"] = "456",
        });
        Assert.Empty(result!.AsObject());
        Assert.Equal("123|456", _h.Accounts.GetAccount("alice")!.Srp);
        Assert.False(_h.Accounts.GetAccount("alice")!.RequirePasswordChange);
        var newStamp = _h.Accounts.Stamps.GetStamp("alice");
        Assert.NotEqual(oldStamp, newStamp);
        Assert.Equal(newStamp, _h.Auth.GetSession(state)!.GetString("stamp"));

        var missing = await Assert.ThrowsAsync<ApiException>(() => _h.Api.ChangeSrpAsync(state, new JsonObject
        {
            ["username"] = "alice",
            ["salt"] = "",
            ["verifier"] = "456",
        }));
        Assert.Equal(400, missing.StatusCode);
        Assert.Equal("missing parameters", missing.Message);

        // non-admin remote account cannot change another account's SRP
        var (_, bobState) = _h.Request(host: "example.com", clientIp: "203.0.113.9");
        await _h.Auth.SetLoggedInAsync(bobState, "bob");
        var denied = await Assert.ThrowsAsync<ApiException>(() => _h.Api.ChangeSrpAsync(bobState, new JsonObject
        {
            ["username"] = "alice",
            ["salt"] = "1",
            ["verifier"] = "2",
        }));
        Assert.Equal(401, denied.StatusCode);
        Assert.Equal("", denied.Message);
        Assert.Equal("123|456", _h.Accounts.GetAccount("alice")!.Srp);

        // admins may change any account
        _h.Accounts.AddAccount("root", new AccountChanges().SetPassword("pw").SetAdmin(true));
        var (_, rootState) = _h.Request(host: "example.com", clientIp: "203.0.113.9");
        await _h.Auth.SetLoggedInAsync(rootState, "root");
        await _h.Api.ChangeSrpAsync(rootState, new JsonObject
        {
            ["username"] = "alice",
            ["salt"] = "7",
            ["verifier"] = "8",
        });
        Assert.Equal("7|8", _h.Accounts.GetAccount("alice")!.Srp);
    }
}

public class ApiDispatcherTests : IDisposable
{
    private readonly AuthTestHarness _h = new(registerAuthApi: false);

    public void Dispose() => _h.Dispose();

    private static Dictionary<string, string> Csrf => new() { ["x-hfs-anti-csrf"] = "1" };

    [Fact]
    public async Task Dispatch_Maps_Results_And_Errors_Like_Koa()
    {
        _h.Dispatcher.RegisterJson("echo", (_, _, parameters) =>
            Task.FromResult<JsonNode?>(new JsonObject { ["echo"] = parameters["x"]?.DeepClone() }));
        _h.Dispatcher.RegisterJson("nil", (_, _, _) => Task.FromResult<JsonNode?>(null));
        _h.Dispatcher.RegisterJson("undef", (_, _, _) => Task.FromResult<JsonNode?>(ApiDispatcher.UndefinedResult));
        _h.Dispatcher.RegisterJson("teapot", (_, _, _) => throw new ApiException(HfsUris.HttpFool, "teapot"));
        _h.Dispatcher.RegisterJson("empty", (_, _, _) => throw new ApiException(HfsUris.HttpUnauthorized));
        _h.Dispatcher.RegisterJson("boom", (_, _, _) => throw new InvalidOperationException("boom"));

        var (ctx, state) = _h.Request(method: "POST", headers: Csrf);
        state.Params = new JsonObject { ["x"] = "hi" };
        await _h.Dispatcher.DispatchAsync(ctx, state, "echo");
        Assert.Equal(200, ctx.Response.StatusCode);
        Assert.Equal("application/json; charset=utf-8", ctx.Response.ContentType);
        Assert.Equal("{\"echo\":\"hi\"}", AuthTestUtil.ResponseBody(ctx));
        Assert.Equal("echo", state.LogExtra!["api"]!.GetValue<string>());

        var (nilCtx, nilState) = _h.Request(method: "POST", headers: Csrf);
        await _h.Dispatcher.DispatchAsync(nilCtx, nilState, "nil");
        Assert.Equal(404, nilCtx.Response.StatusCode);
        Assert.Equal("text/plain; charset=utf-8", nilCtx.Response.ContentType);
        Assert.Equal("Not Found", AuthTestUtil.ResponseBody(nilCtx));
        Assert.Equal(9, nilCtx.Response.ContentLength);

        var (undefCtx, undefState) = _h.Request(method: "POST", headers: Csrf);
        await _h.Dispatcher.DispatchAsync(undefCtx, undefState, "undef");
        Assert.Equal(204, undefCtx.Response.StatusCode);
        Assert.Equal("", AuthTestUtil.ResponseBody(undefCtx));

        var (teapotCtx, teapotState) = _h.Request(method: "POST", headers: Csrf);
        await _h.Dispatcher.DispatchAsync(teapotCtx, teapotState, "teapot");
        Assert.Equal(418, teapotCtx.Response.StatusCode);
        Assert.Equal("teapot", AuthTestUtil.ResponseBody(teapotCtx));

        var (emptyCtx, emptyState) = _h.Request(method: "POST", headers: Csrf);
        await _h.Dispatcher.DispatchAsync(emptyCtx, emptyState, "empty");
        Assert.Equal(401, emptyCtx.Response.StatusCode);
        Assert.Equal(0, emptyCtx.Response.ContentLength);
        Assert.Equal("", AuthTestUtil.ResponseBody(emptyCtx));

        var (boomCtx, boomState) = _h.Request(method: "POST", headers: Csrf);
        await _h.Dispatcher.DispatchAsync(boomCtx, boomState, "boom");
        Assert.Equal(500, boomCtx.Response.StatusCode);
        Assert.Equal("Server error", AuthTestUtil.ResponseBody(boomCtx));

        // CSRF guard and unknown API
        var (noCsrfCtx, noCsrfState) = _h.Request(method: "POST");
        await _h.Dispatcher.DispatchAsync(noCsrfCtx, noCsrfState, "echo");
        Assert.Equal(418, noCsrfCtx.Response.StatusCode);
        Assert.Equal("missing header x-hfs-anti-csrf:1", AuthTestUtil.ResponseBody(noCsrfCtx));

        var (unknownCtx, unknownState) = _h.Request(method: "POST", headers: Csrf);
        await _h.Dispatcher.DispatchAsync(unknownCtx, unknownState, "nope");
        Assert.Equal(400, unknownCtx.Response.StatusCode);
        Assert.Equal("invalid api", AuthTestUtil.ResponseBody(unknownCtx));
    }
}

internal sealed class AuthServerFixture : IAsyncDisposable
{
    private readonly string _dir;
    private readonly HfsStore _store;
    private readonly LogManager _logs;
    private readonly HfsHost _host;

    private AuthServerFixture(string dir, HfsStore store, HfsConfigService config, EventBus events, LogManager logs,
        HfsHost host, HttpClient client, int port, AccountService accounts, AuthService auth)
    {
        _dir = dir;
        _store = store;
        _logs = logs;
        _host = host;
        Config = config;
        Events = events;
        Accounts = accounts;
        Auth = auth;
        Client = client;
        Port = port;
    }

    public HfsConfigService Config { get; }
    public EventBus Events { get; }
    public AccountService Accounts { get; }
    public AuthService Auth { get; }
    public HttpClient Client { get; }
    public int Port { get; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";

    private static int GetFreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public static async Task<AuthServerFixture> CreateAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hfs-auth-server-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var store = new HfsStore(Path.Combine(dir, "hfs.blite"));
        var config = new HfsConfigService(store);
        var port = GetFreePort();
        config.SetValues(new Dictionary<string, JsonElement?>
        {
            ["port"] = AuthTestUtil.Json(port.ToString(CultureInfo.InvariantCulture)),
            ["https_port"] = AuthTestUtil.Json("-1"),
            ["listen_interface"] = AuthTestUtil.Json("\"127.0.0.1\""),
            ["force_https"] = AuthTestUtil.Json("false"),
            ["log"] = AuthTestUtil.Json("\"" + Path.Combine(dir, "logs", "access.log").Replace("\\", "\\\\") + "\""),
            ["error_log"] = AuthTestUtil.Json("\"" + Path.Combine(dir, "logs", "access-error.log").Replace("\\", "\\\\") + "\""),
            ["log_rotation"] = AuthTestUtil.Json("\"\""),
            ["dont_log_net"] = AuthTestUtil.Json("\"\""),
            ["open_browser_at_start"] = AuthTestUtil.Json("false"),
        });

        var events = new EventBus();
        var logs = new LogManager(config, events, enableDebugLog: false);
        var stamps = new SessionStampStore(store, persistent: true);
        var accounts = new AccountService(config, events, stamps);
        var api = new ApiDispatcher();
        var auth = new AuthService(config, events, accounts, new AuthOptions
        {
            SigningKeys = ["test-key-1", "test-key-2"],
        });
        var authApi = new AuthApi(auth, config, accounts);
        authApi.Register(api);

        var host = HfsHost.Create(new HfsHostOptions
        {
            Config = config,
            Events = events,
            Logs = logs,
            Api = api,
            Hooks = new PipelineHooks
            {
                Session = (context, state) =>
                {
                    auth.LoadSession(context, state);
                    return false;
                },
                PrepareAuth = auth.AuthenticateAsync,
                EnforceSessionIp = (_, state) => auth.EnforceSessionIp(state),
                UrlLoginPage = (context, state, page) => auth.RenderUrlLoginPageAsync(context, state, page),
                SessionCommit = (_, state) => auth.CommitSession(state),
                AdminAccess = (context, state) => AdminAccessPolicy.CtxAdminAccess(state, config.Current, accounts, state.Account),
            },
        });
        try
        {
            await host.StartAsync();
        }
        catch
        {
            await host.DisposeAsync();
            logs.Dispose();
            store.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { }
            throw;
        }
        var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromSeconds(15),
        };
        return new AuthServerFixture(dir, store, config, events, logs, host, client, port, accounts, auth);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _host.DisposeAsync();
        _logs.Dispose();
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }
}

public class AuthPipelineIntegrationTests
{
    private static HttpRequestMessage Api(string name, string? cookie = null, string? json = null, string? host = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/~/api/" + name);
        if (json is not null)
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        req.Headers.TryAddWithoutValidation("x-hfs-anti-csrf", "1");
        if (cookie is not null)
            req.Headers.TryAddWithoutValidation("Cookie", cookie);
        if (host is not null)
            req.Headers.Host = host;
        return req;
    }

    private static string CookieHeader(HttpResponseMessage response)
    {
        Assert.True(response.Headers.TryGetValues("Set-Cookie", out var values), "missing Set-Cookie");
        return string.Join("; ", values.Select(v => v.Split(';')[0]));
    }

    [Fact]
    public async Task LoginSrp_Full_Flow_Over_Http_And_Logout()
    {
        await using var f = await AuthServerFixture.CreateAsync();
        f.Accounts.AddAccount("alice", new AccountChanges().SetPassword("secret"));
        f.Accounts.AddAccount("root", new AccountChanges().SetPassword("pw").SetAdmin(true));

        var r1 = await f.Client.SendAsync(Api("loginSrp1", json: "{\"username\":\"alice\"}", host: "example.com"));
        Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
        Assert.Equal("application/json; charset=utf-8", r1.Content.Headers.ContentType?.ToString());
        var step1 = JsonNode.Parse(await r1.Content.ReadAsStringAsync())!.AsObject();
        var preLoginCookie = CookieHeader(r1);
        Assert.Contains("hfs_http=", preLoginCookie);
        Assert.Contains("hfs_http.sig=", preLoginCookie);

        var client = SrpClientSession.Step1("alice", "secret");
        var step2 = client.Step2(
            BigInteger.Parse(step1["salt"]!.GetValue<string>(), CultureInfo.InvariantCulture),
            BigInteger.Parse(step1["pubKey"]!.GetValue<string>(), CultureInfo.InvariantCulture));

        var r2 = await f.Client.SendAsync(Api("loginSrp2", preLoginCookie,
            "{\"pubKey\":\"" + step2.A.ToString(CultureInfo.InvariantCulture)
            + "\",\"proof\":\"" + step2.M1.ToString(CultureInfo.InvariantCulture) + "\"}", host: "example.com"));
        Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
        var loginResult = JsonNode.Parse(await r2.Content.ReadAsStringAsync())!.AsObject();
        client.Step3(BigInteger.Parse(loginResult["proof"]!.GetValue<string>(), CultureInfo.InvariantCulture));
        Assert.Equal("alice", loginResult["username"]!.GetValue<string>());
        Assert.False(loginResult.ContainsKey("isAdmin"));
        var loggedInCookie = CookieHeader(r2);

        var r3 = await f.Client.SendAsync(Api("refresh_session", loggedInCookie, host: "example.com"));
        Assert.Equal(HttpStatusCode.OK, r3.StatusCode);
        var refresh = JsonNode.Parse(await r3.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("alice", refresh["username"]!.GetValue<string>());
        Assert.True(refresh["canChangePassword"]!.GetValue<bool>());
        Assert.False(refresh.ContainsKey("isAdmin"));

        // admin login exposes isAdmin and adminUrl
        var adminLogin = await f.Client.SendAsync(Api("login", json: "{\"username\":\"root\",\"password\":\"pw\"}"));
        Assert.Equal(HttpStatusCode.OK, adminLogin.StatusCode);
        var adminCookie = CookieHeader(adminLogin);
        var adminRefreshResp = await f.Client.SendAsync(Api("refresh_session", adminCookie));
        Assert.Equal(HttpStatusCode.OK, adminRefreshResp.StatusCode);
        var adminRefresh = JsonNode.Parse(await adminRefreshResp.Content.ReadAsStringAsync())!.AsObject();
        Assert.True(adminRefresh["isAdmin"]!.GetValue<bool>());
        Assert.Equal("/~/admin/", adminRefresh["adminUrl"]!.GetValue<string>());

        // wrong password is a plain 401 without body
        var wrong = await f.Client.SendAsync(Api("login", json: "{\"username\":\"alice\",\"password\":\"bad\"}"));
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal("", await wrong.Content.ReadAsStringAsync());

        // logout expires the cookies and answers 401
        var logout = await f.Client.SendAsync(Api("logout", loggedInCookie, host: "example.com"));
        Assert.Equal(HttpStatusCode.Unauthorized, logout.StatusCode);
        Assert.Equal("", await logout.Content.ReadAsStringAsync());
        Assert.True(logout.Headers.TryGetValues("Set-Cookie", out var expiredCookies));
        Assert.Contains(expiredCookies!, h => h.StartsWith("hfs_http=;", StringComparison.Ordinal)
            && h.Contains("expires=Thu, 01 Jan 1970 00:00:00 GMT", StringComparison.Ordinal));
        Assert.Contains(expiredCookies!, h => h.StartsWith("hfs_http.sig=", StringComparison.Ordinal)
            && h.Contains("expires=Thu, 01 Jan 1970 00:00:00 GMT", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UrlLogin_CrossSite_Navigation_Shows_Confirm_Page_And_Logs_In()
    {
        await using var f = await AuthServerFixture.CreateAsync();
        f.Accounts.AddAccount("alice", new AccountChanges().SetPassword("secret"));

        var first = new HttpRequestMessage(HttpMethod.Get, "/file?login=alice:secret");
        first.Headers.TryAddWithoutValidation("sec-fetch-mode", "navigate");
        first.Headers.TryAddWithoutValidation("sec-fetch-site", "cross-site");
        var r1 = await f.Client.SendAsync(first);
        Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
        Assert.Equal("text/html; charset=utf-8", r1.Content.Headers.ContentType?.ToString());
        Assert.Equal("no-store", r1.Headers.CacheControl?.ToString());
        var html = await r1.Content.ReadAsStringAsync();
        Assert.Contains("Confirm", html);
        var pageCookie = CookieHeader(r1);

        var marker = "login_confirm','";
        var idx = html.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(idx > 0, "confirmation token not found in page");
        var start = idx + marker.Length;
        var token = html[start..html.IndexOf('\'', start)];

        var second = new HttpRequestMessage(HttpMethod.Get, "/file?login=alice:secret&login_confirm=" + token);
        second.Headers.TryAddWithoutValidation("sec-fetch-mode", "navigate");
        second.Headers.TryAddWithoutValidation("sec-fetch-site", "cross-site");
        second.Headers.TryAddWithoutValidation("Cookie", pageCookie);
        var r2 = await f.Client.SendAsync(second);
        Assert.Equal(HttpStatusCode.Found, r2.StatusCode);
        Assert.Equal("/file", r2.Headers.Location?.ToString());
        var loggedInCookie = CookieHeader(r2);
        var checkResp = await f.Client.SendAsync(Api("refresh_session", loggedInCookie));
        Assert.Equal(HttpStatusCode.OK, checkResp.StatusCode);
        var check = JsonNode.Parse(await checkResp.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("alice", check["username"]!.GetValue<string>());

        // without cross-site navigation headers the URL login is immediate
        var direct = new HttpRequestMessage(HttpMethod.Get, "/file?login=alice:secret");
        var directResp = await f.Client.SendAsync(direct);
        Assert.Equal(HttpStatusCode.Found, directResp.StatusCode);
        Assert.Equal("/file", directResp.Headers.Location?.ToString());
        var directCookie = CookieHeader(directResp);
        var directCheckResp = await f.Client.SendAsync(Api("refresh_session", directCookie));
        var directCheck = JsonNode.Parse(await directCheckResp.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("alice", directCheck["username"]!.GetValue<string>());
    }
}
