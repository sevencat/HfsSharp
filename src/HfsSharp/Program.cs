using HfsSharp;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Logging;
using HfsSharp.Plugins;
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
if (HfsConfigService.NeedsLegacyServerCodeWarning(current))
{
    Console.Error.WriteLine("Warning: " + HfsConfigService.LegacyServerCodeWarning);
    logs.Error.WriteLine("Warning: " + HfsConfigService.LegacyServerCodeWarning, DateTimeOffset.Now);
}
PluginManifest.Register(
    new PluginMetadata(AntiBrutePlugin.Id, "Anti-brute", "3.3", "antibrute.description"),
    static () => new AntiBrutePlugin(),
    static () => AntiBrutePlugin.CreateDescriptor());
PluginManifest.Register(
    new PluginMetadata(DownloadCounterPlugin.Id, "Download counter", "6.4", "download-counter.description"),
    static () => new DownloadCounterPlugin(),
    static () => DownloadCounterPlugin.CreateDescriptor());
PluginManifest.Register(
    new PluginMetadata(ListUploaderPlugin.Id, "List uploader", "1.0", "list-uploader.description"),
    static () => new ListUploaderPlugin(),
    static () => ListUploaderPlugin.CreateDescriptor());
PluginManifest.Register(
    new PluginMetadata(ExamplePlugin.Id, "Example", "1.0.0", "example.description"),
    static () => new ExamplePlugin(),
    static () => ExamplePlugin.CreateDescriptor());
await using var pluginHost = new PluginHost(
    new PluginContext(() => config.Current, events, line => logs.Debug?.Write(line), store: store));
await pluginHost.StartAsync();
foreach (var status in pluginHost.Statuses.Where(static status => status.Error is not null))
    logs.Debug?.Write($"plugin {status.Metadata.Id} failed: {status.Error}");
var pluginPipeline = new PluginMiddlewarePipeline(
    pluginHost.Extensions,
    (id, operation, error) => logs.Debug?.Write($"plugin {id} {operation} failed: {error.Message}"));
var outbound = new OutboundProxyService(config, log: line => logs.Debug?.Write(line));
if (!config.HadStoredConfig)
    outbound.TryDetectWindowsProxy();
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
var customHtml = new CustomHtmlService(store, config, pluginHost.Extensions);
var errorPages = new ErrorPageService(config, customHtml);
var configApi = new AdminConfigApi(config, store.DatabasePath, () => customHtml.GetText());
configApi.PortStatus = () => ConfigPortStatus.FromHost(configHost, config.Current);
configApi.Register(api);
var systemApi = new AdminSystemApi(config, accounts, store.DatabasePath, customHtml);
systemApi.PortStatus = () => ConfigPortStatus.FromHost(configHost, config.Current);
systemApi.Addresses = () => configHost?.Addresses ?? [];
systemApi.Register(api);
var languages = new LanguageService(store, pluginHost.Translations);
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
var natService = new UpnpNatService(config, systemApi.ServerStatus);
var domainCheckService = new DomainCheckService();
var selfCheckService = new SelfCheckService(outboundClientFactory: family => outbound.CreateClient(family));
await using var dynamicDns = new DynamicDnsService(config, natService, outbound, log: line => logs.Debug?.Write(line));
var adminNetApi = new AdminNetApi(
    natService,
    domainCheckService,
    selfCheckService,
    dynamicDns,
    outbound);
adminNetApi.Register(api);
dynamicDns.Start();
var certificateStore = new FileCertificateStore(config);
var acmeChallenges = new AcmeChallengeStore();
var acmeService = new AcmeService(
    config,
    events,
    certificateStore,
    acmeChallenges,
    new AcmeServiceOptions
    {
        Handler = outbound.CreateHandler(),
        DnsSolverFactory = dnsConfig => new AcmeDnsSolver(dnsConfig, outbound.CreateClient()),
    },
    log: line => logs.Debug?.Write(line));
await using var renewalService = new AcmeRenewalService(
    acmeService,
    certificateStore,
    events,
    log: line => logs.Debug?.Write(line));
systemApi.Renewal = renewalService;
var adminCertApi = new AdminCertApi(acmeService, certificateStore);
adminCertApi.Register(api);
var adminPluginApi = new AdminPluginApi(new PlaceholderPluginService(), pluginHost, config);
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
var browser = new FileBrowserService(config, accounts, downloads.Coordinator, events);
browser.Register(api);
downloads.Browser = browser;
var uploads = new UploadService(config, accounts, store, events);
uploads.CleanupUnfinishedUploads();
var fileOps = new FileOpsService(config, accounts, store, events);
fileOps.Register(api);
browser.Ops = fileOps;
var basicWeb = new BasicWebService(config, customHtml, browser, errorPages, accounts, auth, authApi);
var webDav = new WebDavService(config, accounts, browser, uploads, fileOps);
security.Register(api);

var hooks = new PipelineHooks
{
    Session = (context, state) =>
    {
        auth.LoadSession(context, state);
        return false;
    },
    SelfCheck = selfCheckService.TryHandle,
    Acme = (context, state) => acmeChallenges.TryHandle(context, state),
    PluginPipeline = pluginPipeline.InvokeAsync,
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
        || await fileOps.HandleHttpDeleteAsync(context, state).ConfigureAwait(false)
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
events.Emit(PluginEventNames.App, pluginHost);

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
