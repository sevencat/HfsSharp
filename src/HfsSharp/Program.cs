using HfsSharp;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Logging;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http.Json;

var startup = ConfigStartup.Parse(args);

if (startup.ShowVersion)
{
    Console.WriteLine(HfsInfo.Version);
    return 0;
}
if (startup.ShowHelp)
{
    PrintHelp();
    return 0;
}

Directory.CreateDirectory(startup.WorkingDirectory);
Environment.CurrentDirectory = startup.WorkingDirectory;

Console.WriteLine("HFS ~ HTTP File Server (HfsSharp)");
Console.WriteLine("License https://www.gnu.org/licenses/gpl-3.0.txt");
Console.WriteLine("Version " + HfsInfo.Version);
Console.WriteLine("Working directory (cwd) " + startup.WorkingDirectory);

using var store = new HfsStore(Path.Combine(startup.WorkingDirectory, "hfs.blite"));
var config = new HfsConfigService(store);
if (config.LoadError is not null)
    Console.Error.WriteLine($"Failed to load configuration, using defaults: {config.LoadError}");
ConfigStartup.ApplyTo(config, startup);

var current = config.Current;
FormatUtil.DefaultK = current.Size1024 ? 1024 : 1000;
config.Subscribe(_ => FormatUtil.DefaultK = config.Current.Size1024 ? 1024 : 1000);

var events = new EventBus();
using var logs = new LogManager(config, events);
var cookieSigningKeys = Environment.GetEnvironmentVariable("COOKIE_SIGN_KEYS");
var stamps = new SessionStampStore(store, persistent: cookieSigningKeys is not null);
var accounts = new AccountService(config, events, stamps);
var api = new ApiDispatcher
{
    AdminAccess = (_, state) => AdminAccessPolicy.CtxAdminAccess(state, config.Current, accounts, state.Account),
    AdminPossible = () => accounts.AnyAccountCanLoginAdmin(),
};
var security = new SecurityService(config, events, accounts, store);
HfsHost? configHost = null;
var customHtml = new CustomHtmlService(store, config);
var errorPages = new ErrorPageService(config, customHtml);
var configApi = new AdminConfigApi(config, store.DatabasePath, () => customHtml.GetText());
configApi.PortStatus = () => ConfigPortStatus.FromHost(configHost, config.Current);
configApi.Register(api);
var systemApi = new AdminSystemApi(config, accounts, store.DatabasePath, customHtml);
systemApi.PortStatus = () => ConfigPortStatus.FromHost(configHost, config.Current);
systemApi.Addresses = () => configHost?.Addresses ?? [];
systemApi.Register(api);
var languages = new LanguageService(store);
var langApi = new AdminLangApi(languages);
langApi.Register(api);
using var adminLogApi = new AdminLogApi(logs, security.Ips, events);
adminLogApi.Register(api);
var adminVfsApi = new AdminVfsApi(config, accounts);
adminVfsApi.Register(api);
var windowsIntegrationApi = new AdminWindowsIntegrationApi(
    new WindowsShellIntegration(new WindowsShellRegistry()))
{
    PortStatus = () => ConfigPortStatus.FromHost(configHost, config.Current),
};
windowsIntegrationApi.Register(api);
NotificationApi.Register(api, events);
var auth = new AuthService(config, events, accounts, new AuthOptions
{
    SigningKeys = cookieSigningKeys?.Split(','),
});
var adminAccountApi = new AdminAccountApi(accounts)
{
    Session = auth.GetSession,
};
adminAccountApi.Register(api);
var adminMonitorApi = new AdminMonitorApi(security, events, store);
adminMonitorApi.Register(api);
var adminNetApi = new AdminNetApi(
    new PlaceholderNatService(),
    new PlaceholderDomainCheckService(),
    new PlaceholderSelfCheckService(),
    new PlaceholderDynamicDnsService());
adminNetApi.Register(api);
var adminCertApi = new AdminCertApi(
    new PlaceholderAcmeService(config, events),
    new FileCertificateStore(config));
adminCertApi.Register(api);
var adminPluginApi = new AdminPluginApi(new PlaceholderPluginService());
adminPluginApi.Register(api);
var authApi = new AuthApi(auth, config, accounts);
authApi.Register(api);
var embeddedGuiFiles = new EmbeddedGuiFiles(
    config,
    customHtml,
    languages,
    new EmbeddedGuiFilesOptions
    {
        SessionFactory = state => authApi.RefreshSessionAsync(state),
    });
var downloads = new FileDownloadService(config, accounts);
var browser = new FileBrowserService(config, accounts, downloads.Coordinator);
browser.Register(api);
downloads.Browser = browser;
var uploads = new UploadService(config, accounts, store);
uploads.CleanupUnfinishedUploads();
var fileOps = new FileOpsService(config, accounts, store);
fileOps.Register(api);
browser.Ops = fileOps;
var basicWeb = new BasicWebService(config, customHtml, browser, errorPages, accounts, auth, authApi);
var webDav = new WebDavService(config, accounts, browser);
security.Register(api);

var hooks = new PipelineHooks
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
    BasicWeb = (context, state) => basicWeb.HandleAsync(context, state),
    GuiFiles = (context, state) => embeddedGuiFiles.HandleAsync(context, state),
    WebDav = (context, state) => webDav.HandleAsync(context, state),
    ErrorPage = (context, state, status) => errorPages.SendAsync(context, state, status),
    SharedFiles = async (context, state) =>
        await uploads.HandleAsync(context, state).ConfigureAwait(false)
        || await downloads.ServeSharedFilesAsync(context, state).ConfigureAwait(false),
};
security.ConfigureHooks(hooks);

await using var host = HfsHost.Create(new HfsHostOptions
{
    Config = config,
    Events = events,
    Logs = logs,
    Api = api,
    Hooks = hooks,
});
configHost = host;

try
{
    await host.RunAsync();
}
catch (IOException ex)
{
    Console.Error.WriteLine("Server error: " + ex.Message);
    return 1;
}

return 0;

static void PrintHelp()
{
    Console.WriteLine("HFS ~ HTTP File Server (HfsSharp) " + HfsInfo.Version);
    Console.WriteLine("Usage: hfs [--cwd DIR] [--config FILE] [--NAME VALUE]...");
    Console.WriteLine("  --cwd DIR       working directory (default: exe dir if writable, else ~/.hfs)");
    Console.WriteLine("  --config FILE   configuration path (legacy compatibility)");
    Console.WriteLine("  --NAME VALUE    set configuration key NAME (JSON syntax, plain string fallback)");
    Console.WriteLine("  --version       print version and exit");
    Console.WriteLine("  --debug         enable debug output");
    Console.WriteLine("Environment variables HFS_<NAME> set configuration keys at startup.");
}

namespace HfsSharp
{
    public static class HfsInfo
    {
        public const string Version = "3.4.3";
    }
}
