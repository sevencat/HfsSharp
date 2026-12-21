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

public sealed class AdminLangApiTests : IDisposable
{
    private readonly string _dir;
    private readonly HfsStore _store;
    private readonly HfsConfigService _config;
    private readonly ApiDispatcher _api;
    private readonly LanguageService _languages;

    public AdminLangApiTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-admin-lang-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _store = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        _config = new HfsConfigService(_store);
        var accounts = new AccountService(_config, new EventBus());
        _api = new ApiDispatcher
        {
            AdminAccess = (_, _) => true,
            AdminPossible = () => true,
        };
        _languages = new LanguageService(_store);
        new AdminLangApi(_languages).Register(_api);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static JsonObject Obj(string raw) => JsonNode.Parse(raw)!.AsObject();

    private async Task<(int Status, JsonNode? Json, string Text)> CallAsync(
        string api, JsonObject parameters, string method = "POST")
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
        };
        context.Items[HfsRequestState.ItemKey] = state;
        await _api.DispatchAsync(context, state, api);
        var text = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        var json = context.Response.ContentType?.StartsWith("application/json", StringComparison.Ordinal) == true
            ? JsonNode.Parse(text)
            : null;
        return (context.Response.StatusCode, json, text);
    }

    private async Task<(int Status, string Text)> CallSseAsync(string api, JsonObject parameters)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/~/api/" + api;
        context.Request.Host = new HostString("example.com");
        context.Request.Headers["x-hfs-anti-csrf"] = "1";
        context.Request.Headers.Accept = "text/event-stream";
        context.Response.Body = new MemoryStream();
        var state = new HfsRequestState
        {
            Context = context,
            ClientIp = "203.0.113.9",
            Host = "example.com",
            Path = "/",
            OriginalPath = "/",
            Query = parameters,
            GetOrHead = true,
        };
        context.Items[HfsRequestState.ItemKey] = state;
        await _api.DispatchAsync(context, state, api);
        return (context.Response.StatusCode, Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
    }

    private static List<JsonObject> Entries(JsonNode? json)
    {
        var result = new List<JsonObject>();
        foreach (var item in json!["list"]!.AsArray())
            if (item is JsonObject obj)
                result.Add(obj);
        return result;
    }

    [Fact]
    public async Task GetLangs_Snapshot_Lists_Custom_And_Embedded_Without_Translate()
    {
        _languages.Add("hfs-lang-fr.json", "{\"name\":\"French\",\"translate\":{\"home\":\"Accueil\"}}");
        _languages.Add("hfs-admin-lang-de.json", "{\"name\":\"German\",\"translate\":{\"ok\":\"OK\"}}");

        var (status, json, _) = await CallAsync("get_langs", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpOk, status);
        var entries = Entries(json);
        var fr = Assert.Single(entries, x => x["code"]!.GetValue<string>() == "fr" && !x["admin"]!.GetValue<bool>());
        Assert.False(fr["embedded"]!.GetValue<bool>());
        Assert.Equal("French", fr["name"]!.GetValue<string>());
        Assert.False(fr.ContainsKey("translate"));

        var de = Assert.Single(entries, x => x["code"]!.GetValue<string>() == "de" && x["admin"]!.GetValue<bool>());
        Assert.False(de["embedded"]!.GetValue<bool>());
        Assert.Equal("German", de["name"]!.GetValue<string>());

        var en = Assert.Single(entries, x => x["code"]!.GetValue<string>() == "en" && x["admin"]!.GetValue<bool>());
        Assert.True(en["embedded"]!.GetValue<bool>());
    }

    [Fact]
    public async Task GetLangs_Sse_Streams_Entries()
    {
        var (status, text) = await CallSseAsync("get_langs", new JsonObject());
        Assert.Equal(HfsUris.HttpOk, status);
        Assert.Contains("data:", text, StringComparison.Ordinal);
        Assert.Contains("\"code\":\"en\"", text, StringComparison.Ordinal);
        Assert.Contains("\"admin\":false", text, StringComparison.Ordinal);
        Assert.Contains("\"admin\":true", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddLangs_Validates_And_Invalidates_Admin_Cache()
    {
        _languages.Add("hfs-admin-lang-fr.json", "{\"name\":\"French\",\"translate\":{\"x\":\"y\"}}");
        var before = _languages.GetAdminLangData("fr");
        Assert.Equal("French", before["name"]!.GetValue<string>());

        var updated = "{\"name\":\"French 2\",\"translate\":{\"x\":\"z\"}}";
        var (status, _, _) = await CallAsync("add_langs", new JsonObject
        {
            ["langs"] = new JsonObject
            {
                ["hfs-admin-lang-fr.json"] = JsonValue.Create(updated)!,
                ["hfs-admin-lang-it.json"] = JsonValue.Create("{\"name\":\"Italian\",\"translate\":{\"x\":\"y\"}}")!,
            },
        });
        Assert.Equal(HfsUris.HttpOk, status);
        Assert.Equal("French 2", _languages.GetAdminLangData("fr")["name"]!.GetValue<string>());
        Assert.Equal("Italian", _languages.GetAdminLangData("it")["name"]!.GetValue<string>());

        var (badCode, _, _) = await CallAsync("add_langs", new JsonObject
        {
            ["langs"] = Obj("{\"hfs-lang-bad_code.json\":\"{\\\"translate\\\":{}}\"}"),
        });
        Assert.Equal(HfsUris.HttpBadRequest, badCode);

        var (badContent, _, _) = await CallAsync("add_langs", new JsonObject
        {
            ["langs"] = new JsonObject { ["es"] = JsonValue.Create("{\"name\":\"Spanish\"}")! },
        });
        Assert.Equal(HfsUris.HttpNotAcceptable, badContent);
    }

    [Fact]
    public async Task DelLang_Deletes_And_Invalidates_Admin_Cache()
    {
        _languages.Add("hfs-admin-lang-it.json", "{\"name\":\"Italian\",\"translate\":{\"x\":\"y\"}}");
        Assert.Equal("Italian", _languages.GetAdminLangData("it")["name"]!.GetValue<string>());

        var (status, _, _) = await CallAsync("del_lang", new JsonObject
        {
            ["code"] = "it",
            ["admin"] = true,
        });
        Assert.Equal(HfsUris.HttpOk, status);
        Assert.Equal("English", _languages.GetAdminLangData("it")["name"]!.GetValue<string>());

        var (missing, _, _) = await CallAsync("del_lang", new JsonObject
        {
            ["code"] = "it",
            ["admin"] = true,
        });
        Assert.Equal(HfsUris.HttpServerError, missing);

        var (badCode, _, _) = await CallAsync("del_lang", new JsonObject
        {
            ["code"] = "bad_code",
            ["admin"] = false,
        });
        Assert.Equal(HfsUris.HttpBadRequest, badCode);
    }
}
