using System.Text.Json;
using System.Text.Json.Serialization;

namespace HfsSharp.Config;

/// <summary>
/// HFS configuration snapshot. Property names and defaults mirror the keys documented
/// in ref/hfs-3.4.3code/config.md and src/cross-const.ts (CFG).
/// </summary>
public sealed record HfsConfig
{
    [JsonPropertyName("accounts")]
    public Dictionary<string, JsonElement> Accounts { get; init; } = new();

    [JsonPropertyName("acme_domain")]
    public string AcmeDomain { get; init; } = "";

    [JsonPropertyName("acme_renew")]
    public bool AcmeRenew { get; init; }

    [JsonPropertyName("acme_challenge")]
    public string AcmeChallenge { get; init; } = "http-01";

    [JsonPropertyName("acme_dns")]
    public List<JsonElement> AcmeDns { get; init; } = [];

    [JsonPropertyName("admin_lang")]
    public string AdminLang { get; init; } = "";

    [JsonPropertyName("admin_net")]
    public string AdminNet { get; init; } = "";

    [JsonPropertyName("allowed_referer")]
    public string AllowedReferer { get; init; } = "";

    [JsonPropertyName("allowed_upload_origin")]
    public string AllowedUploadOrigin { get; init; } = "";

    [JsonPropertyName("authorization_header")]
    public bool AuthorizationHeader { get; init; } = true;

    [JsonPropertyName("auto_basic")]
    public JsonElement AutoBasic { get; init; } = ConfigJson.True;

    [JsonPropertyName("auto_check_update")]
    public bool AutoCheckUpdate { get; init; } = true;

    [JsonPropertyName("auto_play_seconds")]
    public int AutoPlaySeconds { get; init; } = 5;

    [JsonPropertyName("base_url")]
    public string BaseUrl { get; init; } = "";

    [JsonPropertyName("block")]
    public List<JsonElement> Block { get; init; } = [];

    [JsonPropertyName("cache_control_disk_files")]
    public int CacheControlDiskFiles { get; init; } = 5;

    [JsonPropertyName("cert")]
    public string Cert { get; init; } = "";

    [JsonPropertyName("comments_storage")]
    public string CommentsStorage { get; init; } = "";

    [JsonPropertyName("create-admin")]
    public string CreateAdmin { get; init; } = "";

    [JsonPropertyName("debug")]
    public bool Debug { get; init; }

    [JsonPropertyName("delete_unfinished_uploads_after")]
    public long? DeleteUnfinishedUploadsAfter { get; init; } = 86_400;

    [JsonPropertyName("descript_ion_encoding")]
    public string DescriptIonEncoding { get; init; } = "utf8";

    [JsonPropertyName("disable_custom_html")]
    public bool DisableCustomHtml { get; init; }

    [JsonPropertyName("disableTranslation")]
    public bool DisableTranslation { get; init; }

    [JsonPropertyName("dont_log_net")]
    public string DontLogNet { get; init; } = "127.0.0.1|::1";

    [JsonPropertyName("dont_overwrite_uploading")]
    public bool DontOverwriteUploading { get; init; } = true;

    [JsonPropertyName("dynamic_dns_url")]
    public string DynamicDnsUrl { get; init; } = "";

    [JsonPropertyName("enable_plugins")]
    public List<string> EnablePlugins { get; init; } = ["antibrute"];

    [JsonPropertyName("error_log")]
    public string ErrorLog { get; init; } = "logs/access-error.log";

    [JsonPropertyName("favicon")]
    public string Favicon { get; init; } = "";

    [JsonPropertyName("file_menu_on_link")]
    public bool FileMenuOnLink { get; init; } = true;

    [JsonPropertyName("file_timeout")]
    public int FileTimeout { get; init; } = 3;

    [JsonPropertyName("folders_first")]
    public bool FoldersFirst { get; init; } = true;

    [JsonPropertyName("force_address")]
    public bool ForceAddress { get; init; }

    [JsonPropertyName("force_https")]
    public bool ForceHttps { get; init; } = true;

    [JsonPropertyName("force_lang")]
    public string ForceLang { get; init; } = "";

    [JsonPropertyName("force_webdav_login")]
    public JsonElement ForceWebdavLogin { get; init; } = ConfigJson.True;

    [JsonPropertyName("geo_allow")]
    public bool? GeoAllow { get; init; }

    [JsonPropertyName("geo_allow_unknown")]
    public bool GeoAllowUnknown { get; init; }

    [JsonPropertyName("geo_enable")]
    public bool GeoEnable { get; init; }

    [JsonPropertyName("geo_ignore_net")]
    public string GeoIgnoreNet { get; init; } = "";

    [JsonPropertyName("geo_list")]
    public List<string> GeoList { get; init; } = [];

    [JsonPropertyName("ignore_proxies")]
    public bool IgnoreProxies { get; init; }

    [JsonPropertyName("invert_order")]
    public bool InvertOrder { get; init; }

    [JsonPropertyName("keep_session_alive")]
    public bool KeepSessionAlive { get; init; } = true;

    [JsonPropertyName("listen_interface")]
    public string ListenInterface { get; init; } = "";

    [JsonPropertyName("localhost_admin")]
    public bool LocalhostAdmin { get; init; } = true;

    [JsonPropertyName("log")]
    public string Log { get; init; } = "logs/access.log";

    [JsonPropertyName("log_api")]
    public bool LogApi { get; init; } = true;

    [JsonPropertyName("log_gui")]
    public bool LogGui { get; init; }

    [JsonPropertyName("log_host")]
    public bool LogHost { get; init; }

    [JsonPropertyName("log_rotation")]
    public string LogRotation { get; init; } = "weekly";

    [JsonPropertyName("log_spam")]
    public bool LogSpam { get; init; }

    [JsonPropertyName("log_spam_regex")]
    public string LogSpamRegex { get; init; } = @"wlwmanifest.xml$|\.(php|asp)$|cgi|robots.txt$";

    [JsonPropertyName("log_ua")]
    public bool LogUa { get; init; }

    [JsonPropertyName("mapped_port")]
    public int MappedPort { get; init; }

    [JsonPropertyName("max_downloads")]
    public int MaxDownloads { get; init; }

    [JsonPropertyName("max_downloads_per_account")]
    public int MaxDownloadsPerAccount { get; init; }

    [JsonPropertyName("max_downloads_per_ip")]
    public int MaxDownloadsPerIp { get; init; }

    [JsonPropertyName("max_kbps")]
    public double MaxKbps { get; init; } = double.PositiveInfinity;

    [JsonPropertyName("max_kbps_per_ip")]
    public double MaxKbpsPerIp { get; init; } = double.PositiveInfinity;

    [JsonPropertyName("menu_at_top")]
    public bool MenuAtTop { get; init; }

    [JsonPropertyName("mime")]
    public Dictionary<string, string> Mime { get; init; } = new();

    [JsonPropertyName("min_available_mb")]
    public int MinAvailableMb { get; init; } = 100;

    [JsonPropertyName("open_browser_at_start")]
    public bool OpenBrowserAtStart { get; init; } = true;

    [JsonPropertyName("outbound_interface")]
    public string OutboundInterface { get; init; } = "";

    [JsonPropertyName("outbound_proxy")]
    public string OutboundProxy { get; init; } = "";

    [JsonPropertyName("own_upload_delete_hours")]
    public int OwnUploadDeleteHours { get; init; } = 24;

    [JsonPropertyName("page_size")]
    public int PageSize { get; init; } = 100;

    [JsonPropertyName("plugins_config")]
    public Dictionary<string, JsonElement> PluginsConfig { get; init; } = new();

    [JsonPropertyName("port")]
    public int Port { get; init; } = 80;

    [JsonPropertyName("private_key")]
    public string PrivateKey { get; init; } = "";

    [JsonPropertyName("proxies")]
    public int Proxies { get; init; }

    [JsonPropertyName("require_upload_approval_for_active_content")]
    public bool RequireUploadApprovalForActiveContent { get; init; } = true;

    [JsonPropertyName("roots")]
    public Dictionary<string, string> Roots { get; init; } = new();

    [JsonPropertyName("server_code")]
    public string ServerCode { get; init; } = "";

    [JsonPropertyName("session_duration")]
    public int SessionDuration { get; init; } = 86_400;

    [JsonPropertyName("share_usage_stats")]
    public bool ShareUsageStats { get; init; }

    [JsonPropertyName("show_hidden_files")]
    public bool ShowHiddenFiles { get; init; }

    [JsonPropertyName("show_uploader")]
    public JsonElement ShowUploader { get; init; } = ConfigJson.AdminWho;

    [JsonPropertyName("size_1024")]
    public bool Size1024 { get; init; }

    [JsonPropertyName("smart_unc_folder_detection")]
    public bool SmartUncFolderDetection { get; init; }

    [JsonPropertyName("sort_by")]
    public string SortBy { get; init; } = "name";

    [JsonPropertyName("sort_numerics")]
    public bool SortNumerics { get; init; }

    [JsonPropertyName("split_uploads")]
    public double SplitUploads { get; init; }

    [JsonPropertyName("suspend_plugins")]
    public bool SuspendPlugins { get; init; }

    [JsonPropertyName("theme")]
    public string Theme { get; init; } = "";

    [JsonPropertyName("tile_size")]
    public int TileSize { get; init; }

    [JsonPropertyName("title")]
    public string Title { get; init; } = "File server";

    [JsonPropertyName("title_with_path")]
    public bool TitleWithPath { get; init; } = true;

    [JsonPropertyName("track_ips")]
    public bool TrackIps { get; init; } = true;

    [JsonPropertyName("update_to_beta")]
    public bool UpdateToBeta { get; init; }

    [JsonPropertyName("upnp_enabled")]
    public bool UpnpEnabled { get; init; } = true;

    [JsonPropertyName("version")]
    public string Version { get; init; } = HfsInfo.Version;

    [JsonPropertyName("vfs")]
    public JsonElement Vfs { get; init; } = ConfigJson.EmptyObject;

    [JsonPropertyName("webdav_initial_auth")]
    public JsonElement WebdavInitialAuth { get; init; } = ConfigJson.WebdavWho;

    [JsonPropertyName("zip_calculate_size_for_seconds")]
    public int ZipCalculateSizeForSeconds { get; init; } = 5;

    [JsonPropertyName("https_port")]
    public int HttpsPort { get; init; } = -1;
}

internal static class ConfigJson
{
    public static readonly JsonElement True = Parse("true");
    public static readonly JsonElement False = Parse("false");
    public static readonly JsonElement EmptyObject = Parse("{}");
    public static readonly JsonElement AdminWho = Parse("\"admin\"");
    public static readonly JsonElement WebdavWho = Parse("\"WebDAVFS\"");

    public static JsonElement String(string value) => Parse(JsonSerializer.Serialize(value, HfsJsonContext.Default.String));

    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}
