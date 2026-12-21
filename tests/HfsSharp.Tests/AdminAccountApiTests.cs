using System.Text;
using System.Text.Json.Nodes;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HfsSharp.Tests;

public sealed class AdminAccountApiTests : IDisposable
{
    private readonly string _dir;
    private readonly HfsStore _store;
    private readonly HfsConfigService _config;
    private readonly AccountService _accounts;
    private readonly SessionState _session;
    private readonly AdminAccountApi _admin;
    private readonly ApiDispatcher _api;
    private bool _allowAdmin = true;

    public AdminAccountApiTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-admin-account-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _store = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        _config = new HfsConfigService(_store);
        _accounts = new AccountService(_config, new EventBus());

        _accounts.AddAccount("group", new AccountChanges());
        _accounts.AddAccount("member", new AccountChanges()
            .SetPassword("pw")
            .SetBelongs(["group"]));
        _accounts.AddAccount("boss", new AccountChanges()
            .SetPassword("pw")
            .SetAdmin(true));
        _accounts.InvalidateAccountSessions("member");

        _session = new SessionState();
        _session.SetString("username", "member");
        _session.SetString("stamp", _accounts.Stamps.GetStamp("member") ?? "");

        _api = new ApiDispatcher
        {
            AdminAccess = (_, _) => _allowAdmin,
            AdminPossible = () => true,
        };
        _admin = new AdminAccountApi(_accounts) { Session = _ => _session };
        _admin.Register(_api);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private async Task<(int Status, JsonNode? Json, string Text)> CallAsync(
        string api, JsonObject parameters, string method = "POST", string currentUser = "member")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = "/~/api/" + api;
        context.Request.Host = new HostString("example.com");
        context.Request.Headers["x-hfs-anti-csrf"] = "1";
        context.Response.Body = new MemoryStream();
        var state = new HfsRequestState
        {
            Context = context,
            ClientIp = "203.0.113.9",
            Host = "example.com",
            Path = "/",
            OriginalPath = "/",
            Query = new JsonObject(),
            Params = parameters,
            GetOrHead = method == "GET",
            Username = currentUser,
        };
        context.Items[HfsRequestState.ItemKey] = state;
        await _api.DispatchAsync(context, state, api);
        var text = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        var json = context.Response.ContentType?.StartsWith("application/json", StringComparison.Ordinal) == true
            ? JsonNode.Parse(text)
            : null;
        return (context.Response.StatusCode, json, text);
    }

    private static List<JsonObject> Entries(JsonNode? json) =>
        json!["list"]!.AsArray().OfType<JsonObject>().ToList();

    [Fact]
    public async Task Listing_And_Details_Expose_Derived_Fields_But_No_Secrets()
    {
        var (_, usernames, _) = await CallAsync("get_usernames", new JsonObject(), "GET");
        Assert.Contains("member", usernames!["list"]!.AsArray().Select(x => x!.GetValue<string>()));

        var (_, accounts, _) = await CallAsync("get_accounts", new JsonObject(), "GET");
        var entries = Entries(accounts);
        var group = entries.Single(x => x["username"]!.GetValue<string>() == "group");
        Assert.True(group["isGroup"]!.GetValue<bool>());
        Assert.Contains("member", group["directMembers"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Contains("member", group["members"]!.AsArray().Select(x => x!.GetValue<string>()));
        foreach (var entry in entries)
        {
            Assert.False(entry.ContainsKey("password"));
            Assert.False(entry.ContainsKey("srp"));
            Assert.True(entry.ContainsKey("hasPassword"));
            if (entry["hasPassword"]!.GetValue<bool>())
                Assert.True(entry.ContainsKey("canLogin"));
            Assert.True(entry.ContainsKey("canChangePassword"));
            Assert.True(entry.ContainsKey("adminActualAccess"));
        }

        var (_, admins, _) = await CallAsync("get_admins", new JsonObject(), "GET");
        Assert.Contains("boss", admins!["list"]!.AsArray().Select(x => x!.GetValue<string>()));

        var (_, current, _) = await CallAsync("get_account", new JsonObject(), "GET");
        Assert.Equal("member", current!["username"]!.GetValue<string>());
    }

    [Fact]
    public async Task GetAccount_Returns_404_Without_Username_Or_Current_User()
    {
        var (status, _, _) = await CallAsync("get_account", new JsonObject(), "GET", currentUser: "");
        Assert.Equal(HfsUris.HttpNotFound, status);

        var (missing, _, _) = await CallAsync("get_account", new JsonObject { ["username"] = "nobody" }, "GET");
        Assert.Equal(HfsUris.HttpNotFound, missing);
    }

    [Fact]
    public async Task SetAccount_Filters_Keys_And_Preserves_Current_Session()
    {
        var sessionStampBefore = _session.GetString("stamp");

        var (status, response, _) = await CallAsync("set_account", new JsonObject
        {
            ["username"] = "member",
            ["changes"] = new JsonObject
            {
                ["notes"] = "updated",
                ["admin"] = true,
                ["password"] = "new-password",
                ["evil"] = "ignored",
            },
        });
        Assert.Equal(HfsUris.HttpOk, status);
        Assert.Equal("member", response!["username"]!.GetValue<string>());

        var account = _accounts.GetAccount("member")!;
        var serialized = _accounts.SerializeAccountForApi(account);
        Assert.Equal("updated", serialized["notes"]!.GetValue<string>());
        Assert.True(serialized["adminActualAccess"]!.GetValue<bool>());
        Assert.False(serialized.ContainsKey("evil"));
        Assert.False(serialized.ContainsKey("password"));
        Assert.False(serialized.ContainsKey("srp"));

        Assert.Equal("member", _session.GetString("username"));
        var stampAfter = _accounts.Stamps.GetStamp("member");
        Assert.False(string.IsNullOrEmpty(stampAfter));
        Assert.Equal(stampAfter, _session.GetString("stamp"));
        Assert.NotEqual(sessionStampBefore, stampAfter);
    }

    [Fact]
    public async Task AddAccount_Normalizes_Handles_Overwrite_And_Conflict()
    {
        var (status, added, _) = await CallAsync("add_account", new JsonObject
        {
            ["username"] = "New.User",
            ["password"] = "pw",
            ["notes"] = "first",
        });
        Assert.Equal(HfsUris.HttpOk, status);
        Assert.Equal("new.user", added!["username"]!.GetValue<string>());
        Assert.NotNull(_accounts.GetAccount("new.user"));

        var (conflict, _, _) = await CallAsync("add_account", new JsonObject { ["username"] = "New.User" });
        Assert.Equal(HfsUris.HttpConflict, conflict);

        var (overwritten, _, _) = await CallAsync("add_account", new JsonObject
        {
            ["username"] = "new.user",
            ["overwrite"] = true,
            ["notes"] = "second",
        });
        Assert.Equal(HfsUris.HttpOk, overwritten);
        Assert.Equal("second", _accounts.SerializeAccountForApi(_accounts.GetAccount("new.user")!)["notes"]!.GetValue<string>());

        var (badType, _, _) = await CallAsync("add_account", new JsonObject { ["username"] = 1 });
        Assert.Equal(HfsUris.HttpBadRequest, badType);
    }

    [Fact]
    public async Task DelAccount_Accepts_Single_And_Array_With_Errors()
    {
        var (single, singleJson, _) = await CallAsync("del_account", new JsonObject { ["username"] = "member" });
        Assert.Equal(HfsUris.HttpOk, single);
        Assert.Empty(singleJson!.AsObject());
        Assert.Null(_accounts.GetAccount("member"));

        var (array, arrayJson, _) = await CallAsync("del_account", new JsonObject
        {
            ["username"] = new JsonArray((JsonNode?)"group", (JsonNode?)"missing"),
        });
        Assert.Equal(HfsUris.HttpOk, array);
        Assert.Equal(HfsUris.HttpNotFound, arrayJson!["errors"]!["missing"]!.GetValue<int>());
        Assert.Null(_accounts.GetAccount("group"));

        var (badType, _, _) = await CallAsync("del_account", new JsonObject { ["username"] = true });
        Assert.Equal(HfsUris.HttpBadRequest, badType);
    }

    [Fact]
    public async Task InvalidateSessions_Renews_Account_Stamp()
    {
        var before = _accounts.Stamps.GetStamp("group");
        var (status, _, _) = await CallAsync("invalidate_sessions", new JsonObject { ["username"] = "group" });
        Assert.Equal(HfsUris.HttpOk, status);
        Assert.NotEqual(before, _accounts.Stamps.GetStamp("group"));
    }

    [Fact]
    public async Task Admin_Gate_And_Missing_Params_Return_Errors()
    {
        var (badSet, _, _) = await CallAsync("set_account", new JsonObject { ["username"] = "member" });
        Assert.Equal(HfsUris.HttpBadRequest, badSet);

        _allowAdmin = false;
        var (unauthorized, _, _) = await CallAsync("get_usernames", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpUnauthorized, unauthorized);
    }
}
