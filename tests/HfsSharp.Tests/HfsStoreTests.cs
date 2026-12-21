using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HfsSharp.Storage;
using Xunit;

namespace HfsSharp.Tests;

public sealed record SampleConfig(string Title, int Port);

[JsonSerializable(typeof(SampleConfig))]
internal partial class TestJsonContext : JsonSerializerContext;

public class HfsStoreTests : IDisposable
{
    private readonly string _dir;

    public HfsStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string DbPath => Path.Combine(_dir, "hfs.blite");

    [Fact]
    public void String_Crud_And_PrefixScan()
    {
        using (var store = new HfsStore(DbPath))
        {
            store.SetString(HfsKeys.Config("port"), "8080");
            store.SetString(HfsKeys.Config("title"), "File server");
            store.SetString(HfsKeys.Account("admin"), "{\"admin\":true}");

            Assert.True(store.Exists(HfsKeys.Config("port")));
            Assert.Equal("8080", store.GetString(HfsKeys.Config("port")));
            Assert.Equal(["config:port", "config:title"], store.ScanKeys(HfsKeys.ConfigPrefix).OrderBy(x => x));

            store.Delete(HfsKeys.Config("title"));
            Assert.False(store.Exists(HfsKeys.Config("title")));
            Assert.Null(store.GetString(HfsKeys.Config("title")));
        }
    }

    [Fact]
    public void Json_RoundTrip_WithSourceGeneratedTypeInfo()
    {
        using var store = new HfsStore(DbPath);
        var value = new SampleConfig("Hello", 9000);
        store.Set(HfsKeys.Config("sample"), value, TestJsonContext.Default.SampleConfig);

        var loaded = store.Get(HfsKeys.Config("sample"), TestJsonContext.Default.SampleConfig);
        Assert.Equal(value, loaded);
    }

    [Fact]
    public void Data_Persists_After_Reopen()
    {
        using (var store = new HfsStore(DbPath))
        {
            store.SetBytes("config:persist", Encoding.UTF8.GetBytes("value"));
        }

        using (var store = new HfsStore(DbPath))
        {
            Assert.Equal("value", store.GetString("config:persist"));
        }
    }

    [Fact]
    public void Second_Instance_Fails_While_First_Is_Open()
    {
        using var store = new HfsStore(DbPath);
        var ex = Assert.Throws<InvalidOperationException>(() => new HfsStore(DbPath));
        Assert.Contains("already opened", ex.Message);
    }

    [Fact]
    public void Batch_And_ReplacePrefix_Are_Consistent()
    {
        using var store = new HfsStore(DbPath);
        store.SetMany(
        [
            new("plugin:a", Encoding.UTF8.GetBytes("1")),
            new("plugin:b", Encoding.UTF8.GetBytes("2")),
            new("other:x", Encoding.UTF8.GetBytes("x")),
        ]);
        string[] expected = ["1", "2"];
        Assert.Equal(expected, new[] { "plugin:a", "plugin:b" }.Select(k => store.GetString(k)));
        Assert.Equal("x", store.GetString("other:x"));

        store.ReplacePrefix(HfsKeys.PluginPrefix,
        [
            new("plugin:c", Encoding.UTF8.GetBytes("3")),
            new("ignored", Encoding.UTF8.GetBytes("bad")),
        ]);
        Assert.False(store.Exists("plugin:a"));
        Assert.Equal("3", store.GetString("plugin:c"));
        Assert.False(store.Exists("ignored"));
        Assert.Equal("x", store.GetString("other:x"));
    }

    [Fact]
    public void ImportLegacyKvJsonLines_StoresRawValues()
    {
        var legacyPath = Path.Combine(_dir, "data.kv");
        File.WriteAllLines(legacyPath,
        [
            "{\"k\":\"totalGot\",\"v\":20968}",
            "{\"k\":\"totalGotSentResetTime\",\"v\":{\"$KV$\":\"Date\",\"date\":\"2026-12-20T23:28:34.721Z\"}}",
            "",
        ], Encoding.UTF8);

        using var store = new HfsStore(DbPath);
        var imported = store.ImportLegacyKvJsonLines(legacyPath, HfsKeys.StatPrefix);
        Assert.Equal(2, imported);
        Assert.Equal("20968", store.GetString(HfsKeys.Stat("totalGot")));
        Assert.Equal(
            "{\"$KV$\":\"Date\",\"date\":\"2026-12-20T23:28:34.721Z\"}",
            store.GetString(HfsKeys.Stat("totalGotSentResetTime")));

        // idempotent without overwrite
        Assert.Equal(0, store.ImportLegacyKvJsonLines(legacyPath, HfsKeys.StatPrefix));
        Assert.Equal(2, store.ImportLegacyKvJsonLines(legacyPath, HfsKeys.StatPrefix, overwrite: true));
    }

    [Fact]
    public async Task Concurrent_Reads_And_Writes_Do_Not_Corrupt()
    {
        using var store = new HfsStore(DbPath);
        var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            for (var n = 0; n < 25; n++)
            {
                var key = $"stat:worker-{i}-{n}";
                store.SetString(key, n.ToString());
                Assert.Equal(n.ToString(), store.GetString(key));
            }
        }));
        await Task.WhenAll(tasks);
        Assert.Equal(200, store.ScanKeys("stat:").Count());
    }
}
