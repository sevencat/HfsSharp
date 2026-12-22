using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Config;
using HfsSharp.Storage;
using Xunit;

namespace HfsSharp.Tests;

public class ConfigTests : IDisposable
{
    private readonly string _dir;

    public ConfigTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-config-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string DbPath => Path.Combine(_dir, "hfs.blite");

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    [Fact]
    public void Defaults_Match_Hfs_Reference()
    {
        var cfg = new HfsConfig();
        Assert.Equal(80, cfg.Port);
        Assert.Equal(-1, cfg.HttpsPort);
        Assert.Equal("File server", cfg.Title);
        Assert.Equal("logs/access.log", cfg.Log);
        Assert.Equal("logs/access-error.log", cfg.ErrorLog);
        Assert.Equal(86_400, cfg.SessionDuration);
        Assert.Equal(["antibrute"], cfg.EnablePlugins);
        Assert.Equal("127.0.0.1|::1", cfg.DontLogNet);
        Assert.Equal(100, cfg.PageSize);
        Assert.Equal("name", cfg.SortBy);
        Assert.True(cfg.FoldersFirst);
        Assert.True(cfg.TitleWithPath);
        Assert.True(cfg.FileMenuOnLink);
        Assert.False(cfg.MenuAtTop);
        Assert.Equal(5, cfg.AutoPlaySeconds);
        Assert.Equal(double.PositiveInfinity, cfg.MaxKbps);
        Assert.Equal(double.PositiveInfinity, cfg.MaxKbpsPerIp);
        Assert.Equal(86_400, cfg.DeleteUnfinishedUploadsAfter);
        Assert.Equal(100, cfg.MinAvailableMb);
        Assert.Equal(24, cfg.OwnUploadDeleteHours);
        Assert.True(cfg.MaintainedDefaultsJson());
    }

    [Fact]
    public void Full_Config_Json_RoundTrip_Preserves_Infinity_And_Defaults()
    {
        var json = JsonSerializer.Serialize(new HfsConfig(), HfsJsonContext.Default.HfsConfig);
        var loaded = JsonSerializer.Deserialize(json, HfsJsonContext.Default.HfsConfig);
        Assert.NotNull(loaded);
        Assert.Equal(double.PositiveInfinity, loaded.MaxKbps);
        Assert.Equal(double.PositiveInfinity, loaded.MaxKbpsPerIp);
        Assert.Equal("admin", loaded.ShowUploader.GetString());
        Assert.Equal(JsonValueKind.True, loaded.AutoBasic.ValueKind);
        Assert.Equal(JsonValueKind.Object, loaded.Vfs.ValueKind);
    }

    [Fact]
    public void Every_Hfs_ConfigKey_Is_Represented()
    {
        foreach (var key in new[]
                 {
                     "accounts", "acme_domain", "acme_renew", "acme_challenge", "acme_dns", "admin_lang", "admin_net",
                     "allowed_referer", "authorization_header", "auto_basic", "auto_check_update", "auto_play_seconds",
                     "base_url", "block", "cache_control_disk_files", "cert", "comments_storage", "create-admin", "debug",
                     "delete_unfinished_uploads_after", "descript_ion_encoding", "disable_custom_html", "disableTranslation",
                     "dont_log_net", "dont_overwrite_uploading", "dynamic_dns_url", "enable_plugins", "error_log", "favicon",
                     "file_menu_on_link", "file_timeout", "folders_first", "force_address", "force_https", "force_lang",
                     "force_webdav_login", "geo_allow", "geo_allow_unknown", "geo_enable", "geo_ignore_net", "geo_list",
                     "ignore_proxies", "invert_order", "keep_session_alive", "listen_interface", "localhost_admin", "log",
                     "log_api", "log_gui", "log_host", "log_rotation", "log_spam", "log_spam_regex", "log_ua", "mapped_port",
                     "max_downloads", "max_downloads_per_account", "max_downloads_per_ip", "max_kbps", "max_kbps_per_ip",
                     "menu_at_top", "mime", "min_available_mb", "open_browser_at_start", "outbound_interface", "outbound_proxy",
                     "own_upload_delete_hours", "page_size", "plugins_config", "port", "private_key", "proxies", "roots",
                     "server_code", "session_duration", "share_usage_stats", "show_hidden_files", "show_uploader", "size_1024",
                     "smart_unc_folder_detection", "sort_by", "sort_numerics", "split_uploads", "suspend_plugins", "theme",
                     "tile_size", "title", "title_with_path", "track_ips", "update_to_beta", "upnp_enabled", "version", "vfs",
                     "webdav_initial_auth", "zip_calculate_size_for_seconds", "https_port",
                     "require_upload_approval_for_active_content",
                 })
        {
            Assert.True(HfsConfigService.IsKnownKey(key), $"missing config key: {key}");
        }
    }

    [Fact]
    public void SetValues_Persists_And_Reloads()
    {
        using (var store = new HfsStore(DbPath))
        {
            var service = new HfsConfigService(store);
            var changes = service.SetValues(new Dictionary<string, JsonElement?>
            {
                ["port"] = Json("9000"),
                ["title"] = Json("\"My Files\""),
                ["enable_plugins"] = Json("[\"download-counter\"]"),
                ["show_hidden_files"] = Json("true"),
            });
            Assert.Equal(4, changes.Count);
            Assert.Equal(9000, service.Current.Port);
            Assert.Equal("My Files", service.Current.Title);
            Assert.Equal(["download-counter"], service.Current.EnablePlugins);
            Assert.True(service.Current.ShowHiddenFiles);
        }

        using (var store = new HfsStore(DbPath))
        {
            var service = new HfsConfigService(store);
            Assert.True(service.HadStoredConfig);
            Assert.Equal(9000, service.Current.Port);
            Assert.Equal("My Files", service.Current.Title);
        }
    }

    [Fact]
    public void Legacy_Server_Code_Is_Read_And_Flagged_For_Warning()
    {
        using var store = new HfsStore(DbPath);
        var service = new HfsConfigService(store);
        service.SetValue("server_code", Json("\"echo(1)\""));

        Assert.Equal("echo(1)", service.Current.ServerCode);
        Assert.True(HfsConfigService.NeedsLegacyServerCodeWarning(service.Current));
        Assert.False(HfsConfigService.NeedsLegacyServerCodeWarning(new HfsConfig()));
    }

    [Fact]
    public void SetValues_Unknown_Key_Throws_And_State_Unchanged()
    {
        using var store = new HfsStore(DbPath);
        var service = new HfsConfigService(store);
        Assert.Throws<ConfigException>(() => service.SetValues(new Dictionary<string, JsonElement?>
        {
            ["port"] = Json("9001"),
            ["does_not_exist"] = Json("1"),
        }));
        Assert.Equal(80, service.Current.Port);
    }

    [Fact]
    public void SetValues_Invalid_Type_Throws_And_State_Unchanged()
    {
        using var store = new HfsStore(DbPath);
        var service = new HfsConfigService(store);
        Assert.Throws<ConfigException>(() => service.SetValues(new Dictionary<string, JsonElement?>
        {
            ["port"] = Json("\"not-a-number\""),
        }));
        Assert.Equal(80, service.Current.Port);
        Assert.False(store.Exists(HfsConfigService.StorageKey));
    }

    [Fact]
    public void Null_Resets_Key_To_Default()
    {
        using var store = new HfsStore(DbPath);
        var service = new HfsConfigService(store);
        service.SetValue("title", Json("\"Changed\""));
        Assert.Equal("Changed", service.Current.Title);
        var changes = service.SetValue("title", null);
        Assert.Single(changes);
        Assert.Equal("File server", service.Current.Title);
    }

    [Fact]
    public void Subscribers_Receive_Changes_And_Can_Unsubscribe()
    {
        using var store = new HfsStore(DbPath);
        var service = new HfsConfigService(store);
        var received = new List<ConfigChanged>();
        var all = 0;
        var sub = service.Subscribe("port", received.Add);
        var allSub = service.Subscribe(_ => all++);

        service.SetValues(new Dictionary<string, JsonElement?>
        {
            ["port"] = Json("8081"),
            ["title"] = Json("\"X\""),
        });
        Assert.Single(received);
        Assert.Equal("port", received[0].Key);
        Assert.Equal(80, received[0].OldValue!.Value.GetInt32());
        Assert.Equal(8081, received[0].NewValue!.Value.GetInt32());
        Assert.Equal(1, all);

        sub.Dispose();
        service.SetValue("port", Json("8082"));
        Assert.Single(received);
        Assert.Equal(2, all);
        allSub.Dispose();
    }

    [Fact]
    public void Typed_Update_Uses_With_Expression_And_Persists()
    {
        using var store = new HfsStore(DbPath);
        var service = new HfsConfigService(store);
        var changes = service.Update(c => c with { Port = 8088, Title = "Updated" });
        Assert.Equal(2, changes.Count);
        Assert.Equal(8088, service.Current.Port);
        Assert.Equal("Updated", service.Current.Title);

        using var store2 = new HfsStore(Path.Combine(_dir, "other.blite"));
        var service2 = new HfsConfigService(store2);
        Assert.Equal(80, service2.Current.Port);
    }

    [Fact]
    public void GetWholeConfig_Applies_Omit_And_Only()
    {
        using var store = new HfsStore(DbPath);
        var service = new HfsConfigService(store);
        var only = service.GetWholeConfig(only: ["port", "version"]);
        Assert.Equal(2, only.Count);
        Assert.Equal(80, only["port"].GetInt32());
        Assert.Equal("3.4.3", only["version"].GetString());

        var omitted = service.GetWholeConfig(omit: ["port"]);
        Assert.False(omitted.ContainsKey("port"));
        Assert.True(omitted.ContainsKey("https_port"));
    }

    [Fact]
    public void Cli_Args_Parse_Config_Overrides_And_Special_Flags()
    {
        var opts = ConfigStartup.Parse(
            ["--port", "18080", "--title=My Server", "--show_hidden_files", "--server_code", "echo(1)", "--debug", "--cwd", "data"],
            env: new Dictionary<string, string?>(),
            currentDirectory: _dir,
            exeDirectory: _dir,
            homeDirectory: _dir);

        Assert.Equal(Path.Combine(_dir, "data"), opts.WorkingDirectory);
        Assert.Equal(18080, opts.CliValues["port"].GetInt32());
        Assert.Equal("My Server", opts.CliValues["title"].GetString());
        Assert.True(opts.CliValues["show_hidden_files"].GetBoolean());
        Assert.Equal("echo(1)", opts.CliValues["server_code"].GetString());
        Assert.True(opts.CliValues["debug"].GetBoolean());

        var version = ConfigStartup.Parse(["--version"], env: new Dictionary<string, string?>());
        Assert.True(version.ShowVersion);
    }

    [Fact]
    public void Env_Values_Map_Underscore_To_Hyphen()
    {
        var opts = ConfigStartup.Parse(
            [],
            env: new Dictionary<string, string?>
            {
                ["HFS_PORT"] = "18081",
                ["HFS_CREATE_ADMIN"] = "secret",
                ["HFS_ENABLE_PLUGINS"] = "[\"antibrute\",\"download-counter\"]",
                ["HFS_UNRELATED_KEY"] = "ignored",
            },
            exeDirectory: _dir,
            homeDirectory: _dir);

        Assert.Equal(18081, opts.EnvValues["port"].GetInt32());
        Assert.Equal("secret", opts.EnvValues["create-admin"].GetString());
        Assert.Equal(["antibrute", "download-counter"], opts.EnvValues["enable_plugins"].EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.False(opts.EnvValues.ContainsKey("UNRELATED_KEY"));
    }

    [Fact]
    public void ApplyTo_Cli_Overrides_Env_And_Bootstrap_Only_Applies_To_Empty_Config()
    {
        using var store = new HfsStore(DbPath);
        var service = new HfsConfigService(store);

        var opts = ConfigStartup.Parse(
            ["--port", "9000"],
            env: new Dictionary<string, string?>
            {
                ["HFS_PORT"] = "8000",
                ["HFS_TITLE"] = "FromEnv",
            },
            exeDirectory: _dir,
            homeDirectory: _dir);
        ConfigStartup.ApplyTo(service, opts);
        Assert.Equal(9000, service.Current.Port);
        Assert.Equal("FromEnv", service.Current.Title);

        // HFS_ENV_BOOTSTRAP: environment is ignored when stored config exists, CLI still applies
        var bootstrap = ConfigStartup.Parse(
            ["--title", "CliTitle"],
            env: new Dictionary<string, string?>
            {
                ["HFS_ENV_BOOTSTRAP"] = "true",
                ["HFS_TITLE"] = "EnvIgnored",
                ["HFS_PORT"] = "7000",
            },
            exeDirectory: _dir,
            homeDirectory: _dir);
        Assert.True(bootstrap.EnvBootstrap);
        ConfigStartup.ApplyTo(service, bootstrap);
        Assert.Equal("CliTitle", service.Current.Title);
        Assert.Equal(9000, service.Current.Port);
    }

    [Fact]
    public void ApplyTo_Bootstrap_Applies_Env_When_No_Stored_Config()
    {
        using var store = new HfsStore(DbPath);
        var service = new HfsConfigService(store);
        var opts = ConfigStartup.Parse(
            [],
            env: new Dictionary<string, string?>
            {
                ["HFS_ENV_BOOTSTRAP"] = "1",
                ["HFS_PORT"] = "7001",
            },
            exeDirectory: _dir,
            homeDirectory: _dir);
        ConfigStartup.ApplyTo(service, opts);
        Assert.Equal(7001, service.Current.Port);
    }

    [Fact]
    public void WorkingDirectory_Resolution()
    {
        var emptyHome = Path.Combine(_dir, "home");
        var exe = Path.Combine(_dir, "exe");
        Directory.CreateDirectory(emptyHome);
        Directory.CreateDirectory(exe);

        var writable = ConfigStartup.Parse([], env: new Dictionary<string, string?>(), exeDirectory: exe, homeDirectory: emptyHome, isWritable: _ => true);
        Assert.Equal(exe, writable.WorkingDirectory);

        var readOnly = ConfigStartup.Parse([], env: new Dictionary<string, string?>(), exeDirectory: exe, homeDirectory: emptyHome, isWritable: _ => false);
        Assert.Equal(Path.Combine(emptyHome, ".hfs"), readOnly.WorkingDirectory);

        var explicitCwd = ConfigStartup.Parse(["--cwd", "custom"], env: new Dictionary<string, string?>(), currentDirectory: _dir, exeDirectory: exe, homeDirectory: emptyHome, isWritable: _ => true);
        Assert.Equal(Path.Combine(_dir, "custom"), explicitCwd.WorkingDirectory);
    }
}

internal static class ConfigTestExtensions
{
    public static bool MaintainedDefaultsJson(this HfsConfig config)
    {
        var node = JsonSerializer.SerializeToNode(config, HfsJsonContext.Default.HfsConfig) as JsonObject;
        return node is not null && node.Count >= 90;
    }
}
