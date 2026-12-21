using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Storage;
using Xunit;

namespace HfsSharp.Tests;

public class SrpTests
{
    private static BigInteger IndependentVerifier(BigInteger salt, string password)
    {
        var inner = SHA512.HashData(Encoding.UTF8.GetBytes(password));
        var saltBytes = salt.IsZero ? new byte[] { 0 } : salt.ToByteArray(isUnsigned: true, isBigEndian: true);
        var combined = new byte[saltBytes.Length + inner.Length];
        Buffer.BlockCopy(saltBytes, 0, combined, 0, saltBytes.Length);
        Buffer.BlockCopy(inner, 0, combined, saltBytes.Length, inner.Length);
        var hash = SHA512.HashData(combined);
        var x = new BigInteger(hash, isUnsigned: true, isBigEndian: true);
        return BigInteger.ModPow(2, x, Srp.N);
    }

    [Fact]
    public void CreateVerifierAndSalt_Matches_Tssrp6a_Algorithm()
    {
        var (saltText, verifierText) = Srp.CreateVerifierAndSalt("alice", "secret");
        Assert.True(BigInteger.TryParse(saltText, out var salt));
        Assert.True(BigInteger.TryParse(verifierText, out var verifier));
        Assert.True(salt > 0);
        Assert.Equal(IndependentVerifier(salt, "secret"), verifier);

        var (salt2, verifier2) = Srp.CreateVerifierAndSalt("alice", "secret");
        Assert.NotEqual(saltText, salt2); // random salt
        Assert.NotEqual(verifierText, verifier2);
    }

    [Fact]
    public void FormatAndParseSrpInfo()
    {
        var (salt, verifier) = Srp.CreateVerifierAndSalt("bob", "pw");
        var srp = salt + "|" + verifier;
        Assert.True(Srp.TryParseSrp(srp, out var s, out var v));
        Assert.Equal(salt, s.ToString());
        Assert.Equal(verifier, v.ToString());
        Assert.Equal(srp, Srp.FormatSrpInfo(s, v));
        Assert.False(Srp.TryParseSrp("no-separator", out _, out _));
        Assert.False(Srp.TryParseSrp("|1", out _, out _));
        Assert.False(Srp.TryParseSrp("1|", out _, out _));
    }

    [Fact]
    public void CreateVerifierAndSalt_Validates_Arguments()
    {
        Assert.Throws<ArgumentException>(() => Srp.CreateVerifierAndSalt("", "pw"));
        Assert.Throws<ArgumentException>(() => Srp.CreateVerifierAndSalt("alice", null!));
    }

    [Fact]
    public void Modulus_Is_2048_Bits()
    {
        Assert.Equal(256, Srp.N.ToByteArray(isUnsigned: true, isBigEndian: true).Length);
        Assert.Equal(256, Srp.BigIntToBytes(Srp.N).Length);
    }
}

public class AccountServiceTests : IDisposable
{
    private readonly string _dir;
    private readonly HfsStore _store;
    private readonly HfsConfigService _config;
    private readonly EventBus _events;
    private readonly AccountService _accounts;

    public AccountServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-account-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _store = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        _config = new HfsConfigService(_store);
        _events = new EventBus();
        _accounts = new AccountService(_config, _events);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    [Fact]
    public void AddAccount_HashesPassword_ToSrp_And_Persists()
    {
        var account = _accounts.AddAccount("Alice", new AccountChanges().SetPassword("secret").SetAdmin(true));
        Assert.NotNull(account);
        Assert.Equal("alice", account!.Username);
        Assert.Null(account.Password);
        Assert.NotNull(account.Srp);
        Assert.True(Srp.TryParseSrp(account.Srp, out var salt, out var verifier));
        Assert.Equal(Srp.ComputeVerifier(Srp.ComputeX(salt, "secret")), verifier);
        Assert.True(account.Admin);
        Assert.True(AccountService.AccountHasPassword(account));
        Assert.True(_accounts.AccountCanLogin(account));
        Assert.True(_accounts.AccountCanLoginAdmin(account));

        // persisted in config snapshot (without plaintext password)
        var saved = _config.Current.Accounts["alice"];
        Assert.Equal(JsonValueKind.Object, saved.ValueKind);
        Assert.False(saved.TryGetProperty("password", out _));
        Assert.True(saved.TryGetProperty("srp", out _));
        Assert.True(saved.TryGetProperty("admin", out var admin) && admin.GetBoolean());
    }

    [Fact]
    public void Accounts_Survive_Restart_From_Blite()
    {
        var restartDir = Path.Combine(_dir, "restart");
        Directory.CreateDirectory(restartDir);
        var dbPath = Path.Combine(restartDir, "hfs.blite");

        using (var store1 = new HfsStore(dbPath))
        {
            var config1 = new HfsConfigService(store1);
            var service1 = new AccountService(config1, new EventBus());
            service1.AddAccount("group", new AccountChanges().SetAdmin(true));
            service1.AddAccount("bob", new AccountChanges().SetPassword("pw").SetBelongs(["group"]).SetString("notes", "hello"));
        }

        using (var store2 = new HfsStore(dbPath))
        {
            var config2 = new HfsConfigService(store2);
            Assert.True(config2.HadStoredConfig);
            var service2 = new AccountService(config2, new EventBus());
            var bob = service2.GetAccount("Bob");
            Assert.NotNull(bob);
            Assert.NotNull(bob!.Srp);
            Assert.Equal("hello", bob.Notes);
            Assert.Equal(["group"], bob.Belongs);
            var group = service2.GetAccount("GROUP");
            Assert.NotNull(group);
            Assert.True(group!.Admin);
            Assert.True(service2.AccountCanLoginAdmin(bob)); // inherited admin from group
            Assert.False(AccountService.AccountHasLoginMethod(group)); // group has no credentials
            Assert.True(service2.AnyAccountCanLoginAdmin());
            // only bob can actually log in (group has no credentials), so bob is the admin account
            Assert.Equal(["bob"], service2.GetAdmins());
        }
    }

    [Fact]
    public void Duplicate_Add_Ignored_Unless_UpdateExisting()
    {
        var first = _accounts.AddAccount("carol", new AccountChanges().SetPassword("one"));
        Assert.NotNull(first);
        var duplicate = _accounts.AddAccount("CAROL", new AccountChanges().SetPassword("two"));
        Assert.Null(duplicate);
        Assert.Single(_accounts.GetUsernames());

        var updated = _accounts.AddAccount("carol", new AccountChanges().SetPassword("two"), updateExisting: true);
        Assert.Same(first, updated);
        Assert.True(Srp.TryParseSrp(updated!.Srp, out var salt, out var verifier));
        Assert.Equal(Srp.ComputeVerifier(Srp.ComputeX(salt, "two")), verifier);

        Assert.Null(_accounts.AddAccount("__proto__", null));
        Assert.Null(_accounts.AddAccount("constructor", null));
    }

    [Fact]
    public void UpdateAccount_FalsyValues_ClearFields()
    {
        var account = _accounts.AddAccount("dave", new AccountChanges()
            .SetPassword("pw")
            .SetBool("ignore_limits", true)
            .SetString("redirect", "/home")
            .SetString("notes", "n"))!;
        Assert.True(account.IgnoreLimits);
        Assert.Equal("/home", account.Redirect);

        _accounts.UpdateAccount(account, new AccountChanges()
            .SetBool("ignore_limits", false)
            .SetString("redirect", null)
            .SetString("notes", ""));
        Assert.False(account.IgnoreLimits);
        Assert.Null(account.Redirect);
        Assert.Null(account.Notes);
        Assert.DoesNotContain("redirect", account.ToJson().Select(kv => kv.Key));
    }

    [Fact]
    public void UpdateAccount_Rename_UpdatesReferences_And_EmitsEvent()
    {
        _accounts.AddAccount("group1", null);
        var frank = _accounts.AddAccount("frank", new AccountChanges().SetPassword("pw").SetBelongs(["group1"]))!;

        var renamedEvents = new List<JsonObject>();
        var off = _events.Subscribe<JsonObject>("accountRenamed", renamedEvents.Add);

        _accounts.UpdateAccount(frank, new AccountChanges().SetUsername("Franklin"));
        Assert.Equal("franklin", frank.Username);
        Assert.True(_accounts.GetAccount("frank") is null);
        Assert.Same(frank, _accounts.GetAccount("FRANKLIN"));
        var ev = Assert.Single(renamedEvents);
        Assert.Equal("frank", ev["from"]!.GetValue<string>());
        Assert.Equal("franklin", ev["to"]!.GetValue<string>());
        off();

        // renaming to an existing username throws
        _accounts.AddAccount("george", new AccountChanges().SetPassword("x"));
        Assert.Throws<AccountException>(() => _accounts.UpdateAccount(frank, new AccountChanges().SetUsername("george")));
    }

    [Fact]
    public void Belongs_Normalization_RemovesMissing_And_SingleStringAccepted()
    {
        _accounts.AddAccount("team", null);
        var account = _accounts.AddAccount("henry", new AccountChanges().SetPassword("pw").SetString("belongs", "team"))!;
        Assert.Equal(["team"], account.Belongs);

        var withMissing = _accounts.AddAccount("ivan", new AccountChanges().SetPassword("pw").SetBelongs(["team", "nobody"]))!;
        Assert.Equal(["team"], withMissing.Belongs);
    }

    [Fact]
    public void Belongs_Cycles_Are_Removed()
    {
        _accounts.AddAccount("a", new AccountChanges().SetPassword("pw").SetBelongs(["b"]));
        _accounts.AddAccount("b", new AccountChanges().SetPassword("pw").SetBelongs(["a"]));
        var a = _accounts.GetAccount("a")!;
        var b = _accounts.GetAccount("b")!;
        var remaining = (a.Belongs?.Count ?? 0) + (b.Belongs?.Count ?? 0);
        Assert.True(remaining <= 1, $"cycle should be broken, remaining edges: {remaining}");

        // self-reference is a cycle too
        var self = _accounts.AddAccount("self", new AccountChanges().SetPassword("pw").SetBelongs(["self"]))!;
        Assert.Null(self.Belongs);
    }

    [Fact]
    public void DelAccount_Removes_Account_And_References()
    {
        _accounts.AddAccount("grp", null);
        var member = _accounts.AddAccount("jack", new AccountChanges().SetPassword("pw").SetBelongs(["grp"]))!;
        Assert.True(_accounts.DelAccount("GRP"));
        Assert.Null(_accounts.GetAccount("grp"));
        Assert.Null(member.Belongs);
        Assert.False(_accounts.DelAccount("grp"));
        Assert.Contains("jack", _accounts.GetUsernames());
    }

    [Fact]
    public void Inheritance_GroupLookup_And_BelongsTo()
    {
        _accounts.AddAccount("base", new AccountChanges().SetAdmin(true).SetBool("ignore_limits", true));
        _accounts.AddAccount("mid", new AccountChanges().SetBelongs(["base"]).SetString("redirect", "/mid"));
        var leaf = _accounts.AddAccount("leaf", new AccountChanges().SetPassword("pw").SetBelongs(["mid"]))!;

        // own property first, then ancestors BFS
        Assert.Equal("/mid", _accounts.GetStringFromAccount(leaf, a => string.IsNullOrEmpty(a.Redirect) ? null : a.Redirect));
        Assert.True(_accounts.GetBoolFromAccount(leaf, a => a.Admin ? true : a.IgnoreLimits ? true : null));
        Assert.True(_accounts.AccountCanLoginAdmin(leaf));

        Assert.Contains("leaf", _accounts.ExpandUsername("leaf"));
        Assert.Contains("mid", _accounts.ExpandUsername("leaf"));
        Assert.Contains("base", _accounts.ExpandUsername("leaf"));
        Assert.True(_accounts.CtxBelongsTo("leaf", ["base"]));
        Assert.False(_accounts.CtxBelongsTo("other", ["base"]));
        Assert.False(_accounts.CtxBelongsTo(null, ["base"]));
        Assert.False(_accounts.CtxBelongsTo("", ["base"]));
    }

    [Fact]
    public void Disabled_Account_Blocked_Login_And_Stops_Inheritance()
    {
        _accounts.AddAccount("admins", new AccountChanges().SetAdmin(true).SetDisabled(true));
        var user = _accounts.AddAccount("kate", new AccountChanges().SetPassword("pw").SetBelongs(["admins"]))!;

        // disabled parent is skipped for inheritance and makes the account disabled (all groups disabled)
        Assert.True(_accounts.AccountIsDisabled(user));
        Assert.False(_accounts.AccountCanLogin(user));
        Assert.False(_accounts.AccountCanLoginAdmin(user));
        Assert.False(_accounts.CtxBelongsTo("kate", ["admins"]));

        // own properties of a disabled account are still considered by getFromAccount
        _accounts.AddAccount("solo", new AccountChanges().SetPassword("pw").SetAdmin(true).SetDisabled(true));
        var solo = _accounts.GetAccount("solo")!;
        Assert.True(_accounts.AccountIsDisabled(solo));
        Assert.False(_accounts.AccountCanLoginAdmin(solo));
    }

    [Fact]
    public void Expired_Account_IsDisabled()
    {
        var account = _accounts.AddAccount("old", new AccountChanges().SetPassword("pw").SetExpire(DateTimeOffset.UtcNow.AddMinutes(-1)))!;
        Assert.True(_accounts.AccountIsDisabled(account));
        var fresh = _accounts.AddAccount("new", new AccountChanges().SetPassword("pw").SetExpire(DateTimeOffset.UtcNow.AddDays(1)))!;
        Assert.False(_accounts.AccountIsDisabled(fresh));

        _accounts.UpdateAccount(fresh, new AccountChanges().SetExpire(null));
        Assert.Null(fresh.Expire);
    }

    [Fact]
    public void LoginMethod_And_ChangePassword_Flags()
    {
        var group = _accounts.AddAccount("group", null)!;
        Assert.False(AccountService.AccountHasLoginMethod(group));
        Assert.False(_accounts.AccountCanLogin(group));

        var auto = _accounts.AddAccount("auto", new AccountChanges().SetString("auto_login_net", "127.0.0.1"))!;
        Assert.True(AccountService.AccountHasLoginMethod(auto));
        Assert.True(_accounts.AccountCanLogin(auto));

        var plugin = _accounts.AddAccount("plug", new AccountChanges().SetNode("plugin", new JsonObject { ["id"] = "p", ["auth"] = true }))!;
        Assert.True(AccountService.AccountHasLoginMethod(plugin));
        Assert.True(_accounts.AccountCanLogin(plugin));

        var restricted = _accounts.AddAccount("nochange", new AccountChanges().SetPassword("pw").SetBool("disable_password_change", true))!;
        Assert.False(_accounts.AccountCanChangePassword(restricted));
        Assert.True(_accounts.AccountCanChangePassword(auto));
        Assert.False(_accounts.AccountCanChangePassword(null));

        // inherited disable_password_change from a group
        _accounts.AddAccount("nopwgroup", new AccountChanges().SetBool("disable_password_change", true));
        var member = _accounts.AddAccount("member", new AccountChanges().SetPassword("pw").SetBelongs(["nopwgroup"]))!;
        Assert.False(_accounts.AccountCanChangePassword(member));
    }

    [Fact]
    public void External_Config_Accounts_Are_Loaded_And_Normalized()
    {
        _config.SetValue("accounts", Json("{\"Admin\":{\"password\":\"topsecret\",\"admin\":true},\"group\":null,\"weird\":{\"belongs\":[\"ghost\"]}}"));
        Assert.True(_accounts.GetAccount("admin") is not null);
        Assert.True(_accounts.GetAccount("ADMIN") is not null);
        var admin = _accounts.GetAccount("admin")!;
        Assert.True(admin.Admin);
        Assert.Null(admin.Password);
        Assert.NotNull(admin.Srp);
        Assert.True(_accounts.AccountCanLoginAdmin(admin));
        Assert.NotNull(_accounts.GetAccount("group"));
        var weird = _accounts.GetAccount("weird")!;
        Assert.Null(weird.Belongs);

        // normalized back into config (plaintext gone, keys lowercase)
        var saved = _config.Current.Accounts;
        Assert.True(saved.ContainsKey("admin"));
        Assert.False(saved.ContainsKey("Admin"));
        Assert.False(saved["admin"].TryGetProperty("password", out _));
        Assert.True(saved["admin"].TryGetProperty("srp", out _));
    }

    [Fact]
    public void CreateAdmin_Config_Triggers_Account_Creation()
    {
        _config.SetValue("create-admin", Json("\"initial-secret\""));
        var admin = _accounts.GetAccount("admin");
        Assert.NotNull(admin);
        Assert.True(admin!.Admin);
        Assert.True(Srp.TryParseSrp(admin.Srp, out var salt, out var verifier));
        Assert.Equal(Srp.ComputeVerifier(Srp.ComputeX(salt, "initial-secret")), verifier);
        Assert.Equal("", _config.Current.CreateAdmin); // trigger cleared

        // setting again updates the password
        _config.SetValue("create-admin", Json("\"second-secret\""));
        Assert.True(Srp.TryParseSrp(admin.Srp, out salt, out verifier));
        Assert.Equal(Srp.ComputeVerifier(Srp.ComputeX(salt, "second-secret")), verifier);
    }

    [Fact]
    public void SessionStamps_Sync_Renew_And_Invalidated_Value()
    {
        var account = _accounts.AddAccount("lucy", new AccountChanges().SetPassword("pw"))!;
        var stamp1 = _accounts.Stamps.GetStamp("lucy");
        Assert.NotNull(stamp1);
        Assert.True(_accounts.InvalidateAccountSessions("lucy"));
        var stamp2 = _accounts.Stamps.GetStamp("lucy");
        Assert.NotNull(stamp2);
        Assert.NotEqual(stamp1, stamp2);
        Assert.False(_accounts.InvalidateAccountSessions("nobody"));

        var invalidated = _accounts.GetSessionInvalidatedValue("lucy");
        Assert.NotNull(invalidated);
        Assert.Equal(long.Parse(stamp2!.Split('.')[0]), invalidated!.GetValue<long>());

        // password change regenerates the stamp
        _accounts.UpdateAccount(account, new AccountChanges().SetPassword("newpw"));
        var stamp3 = _accounts.Stamps.GetStamp("lucy");
        Assert.NotEqual(stamp2, stamp3);

        // deleting removes the stamp
        _accounts.DelAccount("lucy");
        Assert.Null(_accounts.Stamps.GetStamp("lucy"));
        Assert.Null(_accounts.GetSessionInvalidatedValue("lucy"));
    }
}

public class WhoPermissionTests : IDisposable
{
    private readonly string _dir;
    private readonly HfsStore _store;
    private readonly HfsConfigService _config;
    private readonly EventBus _events;
    private readonly AccountService _accounts;
    private readonly WhoEvaluator _who;

    public WhoPermissionTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-who-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _store = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        _config = new HfsConfigService(_store);
        _events = new EventBus();
        _accounts = new AccountService(_config, _events);
        _who = new WhoEvaluator(_accounts, _events);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    [Fact]
    public void Parse_All_Who_Forms()
    {
        Assert.Equal(WhoKind.Anyone, WhoValue.Parse(Json("true"))!.Kind);
        Assert.Equal(WhoKind.NoOne, WhoValue.Parse(Json("false"))!.Kind);
        Assert.Equal(WhoKind.AnyAccount, WhoValue.Parse(Json("\"*\""))!.Kind);
        Assert.Equal(WhoKind.Admin, WhoValue.Parse(Json("\"admin\""))!.Kind);
        Assert.Equal(WhoKind.Invalid, WhoValue.Parse(Json("\"someone\""))!.Kind);
        Assert.Null(WhoValue.Parse(null));
        Assert.Null(WhoValue.Parse(Json("null")));

        var users = WhoValue.Parse(Json("[\"Frank\",\"PETER\"]"))!;
        Assert.Equal(WhoKind.Users, users.Kind);
        Assert.Equal(["frank", "peter"], users.Usernames);

        var perm = WhoValue.Parse(Json("\"can_read\""))!;
        Assert.Equal(WhoKind.Permission, perm.Kind);
        Assert.Equal("can_read", perm.PermissionKey);
        Assert.Equal(WhoKind.Invalid, WhoValue.Parse(Json("\"can_read\""), allowPermission: false)!.Kind);

        var obj = WhoValue.Parse(Json("{\"this\":false,\"children\":\"admin\"}"))!;
        Assert.Equal(WhoKind.Object, obj.Kind);
        Assert.Equal(WhoKind.NoOne, obj.This!.Kind);
        Assert.Equal(WhoKind.Admin, obj.Children!.Kind);

        Assert.Equal(WhoKind.Invalid, WhoValue.Parse(Json("123"))!.Kind);
        Assert.Equal(WhoKind.Invalid, WhoValue.Parse(Json("[true]"))!.Kind);
    }

    [Fact]
    public void CheckSimple_Covers_All_Who_Kinds()
    {
        Assert.True(_who.CheckSimple(WhoValue.Anyone, null, false).IsAllowed);
        Assert.Equal(403, _who.CheckSimple(WhoValue.NoOne, "alice", true).Code);
        Assert.Equal(401, _who.CheckSimple(WhoValue.AnyAccount, null, false).Code);
        Assert.True(_who.CheckSimple(WhoValue.AnyAccount, "alice", false).IsAllowed);
        Assert.Equal(401, _who.CheckSimple(WhoValue.Admin, "alice", false).Code);
        Assert.True(_who.CheckSimple(WhoValue.Admin, "alice", true).IsAllowed);

        var users = WhoValue.Users(["frank", "peter"]);
        _accounts.AddAccount("frank", new AccountChanges().SetPassword("pw"));
        _accounts.AddAccount("peter", new AccountChanges().SetPassword("pw"));
        Assert.True(_who.CheckSimple(users, "frank", false).IsAllowed);
        Assert.Equal(401, _who.CheckSimple(users, "alice", false).Code);
        Assert.Equal(401, _who.CheckSimple(users, null, false).Code);
        Assert.Equal(-1, _who.CheckSimple(WhoValue.Invalid, "frank", false).Code);
        Assert.Equal(-1, _who.CheckSimple(null, "frank", false).Code);
    }

    [Fact]
    public void CheckSimple_Users_Uses_Inherited_Username()
    {
        _accounts.AddAccount("team", null);
        _accounts.AddAccount("frank", new AccountChanges().SetPassword("pw").SetBelongs(["team"]));
        var who = WhoValue.Users(["team"]);
        Assert.True(_who.CheckSimple(who, "frank", false).IsAllowed);
        Assert.Equal(401, _who.CheckSimple(who, "other", false).Code);
    }

    [Fact]
    public void CheckVfs_Uses_Defaults_When_Node_Permission_Absent()
    {
        WhoValue? None(string _) => null;
        Assert.True(_who.CheckVfs(None, PermissionKeys.CanRead, null, false).IsAllowed);
        Assert.True(_who.CheckVfs(None, PermissionKeys.CanSee, "user", false).IsAllowed);
        Assert.True(_who.CheckVfs(None, PermissionKeys.CanList, "user", false).IsAllowed);
        Assert.True(_who.CheckVfs(None, PermissionKeys.CanArchive, "user", false).IsAllowed);
        Assert.Equal(401, _who.CheckVfs(None, PermissionKeys.CanUpload, "user", false).Code);
        Assert.True(_who.CheckVfs(None, PermissionKeys.CanUpload, "admin", true).IsAllowed);
        Assert.Equal(401, _who.CheckVfs(None, PermissionKeys.CanDelete, "user", false).Code);
        Assert.True(_who.CheckVfs(None, PermissionKeys.CanDelete, "admin", true).IsAllowed);
    }

    [Fact]
    public void CheckVfs_Resolves_Permission_References_And_This_Wrappers()
    {
        _accounts.AddAccount("bob", new AccountChanges().SetPassword("pw"));
        _accounts.AddAccount("alice", new AccountChanges().SetPassword("pw"));
        var perms = new Dictionary<string, WhoValue?>
        {
            [PermissionKeys.CanRead] = WhoValue.Users(["bob"]),
            [PermissionKeys.CanSee] = WhoValue.Permission(PermissionKeys.CanRead),
            [PermissionKeys.CanList] = WhoValue.Permission(PermissionKeys.CanSee),
        };
        WhoValue? Lookup(string key) => perms.GetValueOrDefault(key);
        Assert.True(_who.CheckVfs(Lookup, PermissionKeys.CanList, "bob", false).IsAllowed);
        Assert.Equal(401, _who.CheckVfs(Lookup, PermissionKeys.CanList, "alice", false).Code);

        // explicit false overrides default; {this:false, children:true} -> this is used
        var overridePerms = new Dictionary<string, WhoValue?>
        {
            [PermissionKeys.CanRead] = WhoValue.Parse(Json("{\"this\":false,\"children\":true}")),
        };
        WhoValue? OverrideLookup(string key) => overridePerms.GetValueOrDefault(key);
        Assert.Equal(403, _who.CheckVfs(OverrideLookup, PermissionKeys.CanRead, "alice", true).Code);
    }

    [Fact]
    public void CheckVfs_Detects_Permission_Reference_Loops()
    {
        var perms = new Dictionary<string, WhoValue?>
        {
            [PermissionKeys.CanRead] = WhoValue.Permission(PermissionKeys.CanSee),
            [PermissionKeys.CanSee] = WhoValue.Permission(PermissionKeys.CanRead),
        };
        WhoValue? Lookup(string key) => perms.GetValueOrDefault(key);
        Assert.Equal(500, _who.CheckVfs(Lookup, PermissionKeys.CanRead, "alice", true).Code);
    }

    [Fact]
    public void CheckVfs_Plugin_Listener_Can_Override_Result()
    {
        var off = _events.On("checkVfsPermission", new HfsEventHandler((args, _) =>
        {
            return args is VfsPermissionEvent ev && ev.Permission == PermissionKeys.CanRead ? 418 : null;
        }));
        WhoValue? None(string _) => null;
        Assert.Equal(418, _who.CheckVfs(None, PermissionKeys.CanRead, null, false).Code);
        off();
        Assert.True(_who.CheckVfs(None, PermissionKeys.CanRead, null, false).IsAllowed);
    }

    [Fact]
    public void Config_Who_Descriptors_Parse_From_HfsConfig()
    {
        var cfg = new HfsConfig();
        Assert.Equal(WhoKind.Admin, WhoValue.ParseConfig(cfg.ShowUploader)!.Kind);
        Assert.Equal(WhoKind.Anyone, WhoValue.ParseConfig(cfg.AutoBasic)!.Kind);
        // WebDAV user-agent regex string is not a Who descriptor in the JS sense
        Assert.Equal(WhoKind.Invalid, WhoValue.ParseConfig(cfg.WebdavInitialAuth)!.Kind);

        // an arbitrary Who array from configuration
        var users = WhoValue.ParseConfig(Json("[\"frank\",\"peter\"]"))!;
        Assert.Equal(WhoKind.Users, users.Kind);
        Assert.Equal(["frank", "peter"], users.Usernames);
    }
}

public class AccountApiTests : IDisposable
{
    private readonly string _dir;
    private readonly HfsStore _store;
    private readonly HfsConfigService _config;
    private readonly EventBus _events;
    private readonly AccountService _accounts;
    private readonly AccountApi _api;

    public AccountApiTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-accountapi-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _store = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        _config = new HfsConfigService(_store);
        _events = new EventBus();
        _accounts = new AccountService(_config, _events);
        _api = new AccountApi(_accounts);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    [Fact]
    public void Add_Get_List_And_Admins_RoundTrip()
    {
        var added = _api.AddAccount("Admin", false, new JsonObject { ["password"] = "pw", ["admin"] = true });
        Assert.Equal("admin", added["username"]!.GetValue<string>());

        var usernames = _api.GetUsernames();
        Assert.Equal(["admin"], usernames["list"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());

        var account = _api.GetAccount("ADMIN", null);
        Assert.Equal("admin", account["username"]!.GetValue<string>());
        Assert.True(account["hasPassword"]!.GetValue<bool>());
        Assert.True(account["admin"]!.GetValue<bool>());
        Assert.True(account["adminActualAccess"]!.GetValue<bool>());
        Assert.True(account["canLogin"]!.GetValue<bool>());
        Assert.False(account["isGroup"]!.GetValue<bool>());
        Assert.True(account["canChangePassword"]!.GetValue<bool>());
        Assert.False(account.ContainsKey("password"));
        Assert.False(account.ContainsKey("srp"));
        Assert.NotNull(account["invalidated"]);

        // currentUsername fallback when username omitted
        var me = _api.GetAccount(null, "admin");
        Assert.Equal("admin", me["username"]!.GetValue<string>());

        Assert.Equal(["admin"], _api.GetAdmins()["list"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());

        var all = _api.GetAccounts();
        Assert.Single(all["list"]!.AsArray());
    }

    [Fact]
    public void AddAccount_Conflict_And_Overwrite()
    {
        _api.AddAccount("frank", false, new JsonObject { ["password"] = "pw" });
        var conflict = Assert.Throws<ApiException>(() => _api.AddAccount("frank", false, new JsonObject { ["password"] = "new" }));
        Assert.Equal(409, conflict.StatusCode);

        var overwritten = _api.AddAccount("frank", true, new JsonObject { ["password"] = "new", ["notes"] = "v2" });
        Assert.Equal("frank", overwritten["username"]!.GetValue<string>());
        var account = _accounts.GetAccount("frank")!;
        Assert.Equal("v2", account.Notes);
        Assert.True(Srp.TryParseSrp(account.Srp, out var salt, out var verifier));
        Assert.Equal(Srp.ComputeVerifier(Srp.ComputeX(salt, "new")), verifier);

        var invalid = Assert.Throws<ApiException>(() => _api.AddAccount("", false, null));
        Assert.Equal(400, invalid.StatusCode);
    }

    [Fact]
    public void SetAccount_Applies_Allowed_Keys_Only_And_Reports_NotFound()
    {
        _accounts.AddAccount("gina", new AccountChanges().SetPassword("pw"));
        _api.SetAccount("gina", new JsonObject
        {
            ["admin"] = true,
            ["notes"] = "changed",
            ["srp"] = "1|2",          // not an allowed API key
            ["bogus"] = "x",          // ignored
        });
        var gina = _accounts.GetAccount("gina")!;
        Assert.True(gina.Admin);
        Assert.Equal("changed", gina.Notes);
        Assert.True(_accounts.AccountCanLoginAdmin(gina));
        Assert.NotEqual("1|2", gina.Srp);

        var notFound = Assert.Throws<ApiException>(() => _api.SetAccount("nobody", new JsonObject { ["notes"] = "x" }));
        Assert.Equal(400, notFound.StatusCode);
        var getNotFound = Assert.Throws<ApiException>(() => _api.GetAccount("nobody", null));
        Assert.Equal(404, getNotFound.StatusCode);
    }

    [Fact]
    public void Group_Serialization_Shows_Members()
    {
        _accounts.AddAccount("staff", null);
        _accounts.AddAccount("helper", new AccountChanges().SetPassword("pw").SetBelongs(["staff"]));
        _accounts.AddAccount("boss", new AccountChanges().SetPassword("pw").SetBelongs(["helper"]));

        var staff = _api.GetAccount("staff", null);
        Assert.True(staff["isGroup"]!.GetValue<bool>());
        Assert.False(staff["adminActualAccess"]!.GetValue<bool>());
        Assert.False(staff.ContainsKey("canLogin"));
        Assert.Equal(["helper"], staff["directMembers"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
        Assert.Equal(["boss", "helper"], staff["members"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
    }

    [Fact]
    public void DelAccount_Single_And_Array_Forms()
    {
        _api.AddAccount("a1", false, new JsonObject { ["password"] = "pw" });
        _api.AddAccount("a2", false, new JsonObject { ["password"] = "pw" });

        var missing = Assert.Throws<ApiException>(() => _api.DelAccount(Json("\"nobody\"")));
        Assert.Equal(404, missing.StatusCode);

        var result = _api.DelAccount(Json("[\"a1\",\"ghost\"]"));
        var errors = result["errors"]!.AsObject();
        Assert.Equal(404, errors["ghost"]!.GetValue<int>());
        Assert.False(errors.ContainsKey("a1"));
        Assert.Null(_accounts.GetAccount("a1"));

        Assert.Empty(_api.DelAccount(Json("\"a2\"")).AsObject());
        Assert.Null(_accounts.GetAccount("a2"));
    }

    [Fact]
    public void InvalidateSessions_Changes_Invalidated_Timestamp()
    {
        _api.AddAccount("hank", false, new JsonObject { ["password"] = "pw" });
        var before = _api.GetAccount("hank", null)["invalidated"]?.GetValue<long>();
        Thread.Sleep(5);
        _api.InvalidateSessions("hank");
        var after = _api.GetAccount("hank", null)["invalidated"]!.GetValue<long>();
        Assert.True(after >= before);
    }
}

public class AdminAccessPolicyTests
{
    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private static HfsRequestState State(string ip, string host, DateTimeOffset? whenProxyDetected = null)
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        return new HfsRequestState
        {
            Context = context,
            ClientIp = ip,
            Host = host,
            WhenProxyDetected = whenProxyDetected,
        };
    }

    [Fact]
    public void Localhost_Admin_Access_Requires_No_Account_Unless_Proxied()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hfs-admin-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        using var store = new HfsStore(Path.Combine(dir, "hfs.blite"));
        var config = new HfsConfigService(store);
        var accounts = new AccountService(config, new EventBus());
        var cfg = config.Current;

        var direct = State("127.0.0.1", "localhost:8080");
        Assert.True(AdminAccessPolicy.CtxAdminAccess(direct, cfg, accounts, null));

        // proxied loopback report is not trusted
        var proxied = State("127.0.0.1", "localhost", DateTimeOffset.UtcNow);
        Assert.True(AdminAccessPolicy.PreventAdminAccess(proxied, cfg));
        Assert.False(AdminAccessPolicy.CtxAdminAccess(proxied, cfg, accounts, null));

        // DNS-rebinding host is rejected for localhost administration
        var badHost = State("127.0.0.1", "evil.example.com");
        Assert.False(AdminAccessPolicy.CtxAdminAccess(badHost, cfg, accounts, null));

        // remote without account is rejected
        var remote = State("203.0.113.5", "example.com");
        Assert.False(AdminAccessPolicy.CtxAdminAccess(remote, cfg, accounts, null));

        // admin account grants access from remote
        var admin = accounts.AddAccount("root", new AccountChanges().SetPassword("pw").SetAdmin(true))!;
        Assert.True(AdminAccessPolicy.CtxAdminAccess(remote, cfg, accounts, admin));

        // localhost_admin=false disables direct localhost exemption
        config.SetValue("localhost_admin", Json("false"));
        Assert.False(AdminAccessPolicy.CtxAdminAccess(direct, config.Current, accounts, null));
        Assert.True(AdminAccessPolicy.CtxAdminAccess(direct, config.Current, accounts, admin));

        // admin_net restricts remote admin access
        config.SetValues(new Dictionary<string, JsonElement?>
        {
            ["localhost_admin"] = Json("true"),
            ["admin_net"] = Json("\"10.0.0.0/8\""),
        });
        var lan = State("10.1.2.3", "example.com");
        Assert.False(AdminAccessPolicy.PreventAdminAccess(lan, config.Current));
        Assert.True(AdminAccessPolicy.PreventAdminAccess(remote, config.Current));
        Assert.False(AdminAccessPolicy.CtxAdminAccess(remote, config.Current, accounts, admin));
        Assert.True(AdminAccessPolicy.CtxAdminAccess(lan, config.Current, accounts, admin));

        try { Directory.Delete(dir, true); } catch { }
    }
}
