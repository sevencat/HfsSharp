using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Logging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HfsSharp.Http;

public sealed class HfsHostOptions
{
    public required HfsConfigService Config { get; init; }
    public required EventBus Events { get; init; }
    public required LogManager Logs { get; init; }
    public ApiDispatcher? Api { get; init; }
    public PipelineHooks? Hooks { get; init; }
    public bool EnableHealthEndpoint { get; init; } = true;
    public int ApiBodyMaxBytes { get; init; } = HfsPipeline.DefaultApiBodyMaxBytes;
    public Action<WebApplicationBuilder>? ConfigureBuilder { get; init; }
}

/// <summary>
/// ASP.NET Core Kestrel host for the HFS request pipeline. Configures HTTP and
/// optional HTTPS listeners from the HFS configuration and exposes lifecycle
/// operations for the CLI entry point and integration tests.
/// </summary>
public sealed class HfsHost : IAsyncDisposable
{
    /// <summary>Emitted once when the HTTPS listener is bound and ready.</summary>
    public const string HttpsReadyEvent = "httpsReady";

    private readonly WebApplication _app;
    private readonly List<string> _addresses = [];
    private readonly CertificateProviderRef _certificateProviderRef;
    private int? _httpsPort;
    private bool _httpsReadyEmitted;

    private HfsHost(
        WebApplication app,
        PipelineHooks hooks,
        HfsHostOptions options,
        string? certificateError,
        CertificateProviderRef certificateProviderRef)
    {
        _app = app;
        Hooks = hooks;
        Options = options;
        CertificateError = certificateError;
        _certificateProviderRef = certificateProviderRef;
    }

    public PipelineHooks Hooks { get; }
    public HfsHostOptions Options { get; }

    /// <summary>Reason the HTTPS listener could not start, if configured but unusable.</summary>
    public string? CertificateError { get; }
    public ApiDispatcher Api => _app.Services.GetRequiredService<ApiDispatcher>();
    public IServiceProvider Services => _app.Services;

    public IReadOnlyList<string> Addresses => _addresses;

    /// <summary>Port the HTTPS listener actually bound to, if any.</summary>
    public int? HttpsPort => _httpsPort;

    public static HfsHost Create(HfsHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var hooks = options.Hooks ?? new PipelineHooks();
        var api = options.Api ?? new ApiDispatcher();
        var cfg = options.Config.Current;

        var builder = WebApplication.CreateSlimBuilder(Array.Empty<string>());
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(json =>
        {
            json.SerializerOptions.TypeInfoResolverChain.Insert(0, HfsJsonContext.Default);
        });
        builder.Services.AddSingleton(options.Config);
        builder.Services.AddSingleton(options.Events);
        builder.Services.AddSingleton(options.Logs);
        builder.Services.AddSingleton(api);
        builder.Services.AddSingleton(hooks);

        var hostRef = new HostState();
        var certificateProviderRef = new CertificateProviderRef();
        hooks.HttpsWorkingPort ??= () => hostRef.Value?.HttpsPort;
        string? certificateError = null;

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AllowSynchronousIO = true;
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestHeadersTotalSize = 32768;
            kestrel.Limits.MaxRequestLineSize = 32768;
            kestrel.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(30);
            kestrel.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(1);
            kestrel.Limits.MaxRequestBodySize = null;

            var listenAddress = ResolveListenAddress(cfg.ListenInterface);
            if (cfg.Port != HfsUris.PortDisabled)
                Listen(kestrel, listenAddress, cfg.Port, httpsCert: null);

            HttpsCertificateProvider? certificateProvider = null;
            if (cfg.HttpsPort >= 0)
            {
                certificateProvider = new HttpsCertificateProvider(options.Config);
                var error = certificateProvider.GetInitialError();
                if (error is null)
                    Listen(kestrel, listenAddress, cfg.HttpsPort, httpsCert: null, provider: certificateProvider);
                else
                {
                    certificateProvider.Dispose();
                    certificateProvider = null;
                    certificateError = error ?? "unknown certificate error";
                    Console.Error.WriteLine("Failed to create https server: check your private key and certificate (" + certificateError + ")");
                }
            }
            certificateProviderRef.Value = certificateProvider;
        });

        var pipeline = new HfsPipeline(options.Config, options.Events, options.Logs, api, hooks, options.EnableHealthEndpoint, options.ApiBodyMaxBytes);
        builder.Services.AddSingleton(pipeline);

        options.ConfigureBuilder?.Invoke(builder);

        var app = builder.Build();
        app.Run(context => app.Services.GetRequiredService<HfsPipeline>().InvokeAsync(context));

        var host = new HfsHost(app, hooks, options, certificateError, certificateProviderRef);
        hostRef.Value = host;
        return host;
    }

    private static void Listen(
        Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions kestrel,
        IPAddress? address,
        int port,
        X509Certificate2? httpsCert,
        HttpsCertificateProvider? provider = null)
    {
        void ConfigureHttps(Microsoft.AspNetCore.Server.Kestrel.Https.HttpsConnectionAdapterOptions https)
        {
            if (provider is not null)
                https.ServerCertificateSelector = (_, _) => provider.GetCertificate();
            else if (httpsCert is not null)
                https.ServerCertificate = httpsCert;
        }

        var useHttps = provider is not null || httpsCert is not null;
        if (address is null)
        {
            if (useHttps)
                kestrel.ListenAnyIP(port, listen => listen.UseHttps(ConfigureHttps));
            else
                kestrel.ListenAnyIP(port);
        }
        else
        {
            if (useHttps)
                kestrel.Listen(address, port, listen => listen.UseHttps(ConfigureHttps));
            else
                kestrel.Listen(address, port);
        }
    }

    private static IPAddress? ResolveListenAddress(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value is "0.0.0.0" or "::" or "*")
            return null;
        return IPAddress.TryParse(value, out var parsed) ? parsed : null;
    }

    /// <summary>Loads cert/private_key from PEM paths, PEM text, or a PKCS#12 bundle.</summary>
    public static bool TryLoadCertificate(HfsConfig cfg, out X509Certificate2? certificate, out string? error)
    {
        certificate = null;
        error = null;
        if (string.IsNullOrWhiteSpace(cfg.Cert))
        {
            error = "missing cert";
            return false;
        }
        if (cfg.HttpsPort >= 0 && string.IsNullOrWhiteSpace(cfg.PrivateKey) && !IsPkcs12(cfg.Cert))
        {
            error = "missing private key";
            return false;
        }

        try
        {
            if (IsPkcs12(cfg.Cert))
            {
                var data = File.Exists(cfg.Cert)
                    ? File.ReadAllBytes(cfg.Cert)
                    : Convert.FromBase64String(cfg.Cert.Trim());
                // Windows SChannel cannot use ephemeral keys with SslStream; use the default key set.
                certificate = X509CertificateLoader.LoadPkcs12(data, null);
                return true;
            }

            var certText = ReadMaterial(cfg.Cert, out var certError);
            if (certText is null)
            {
                error = certError ?? "cannot read cert";
                return false;
            }
            var keyText = ReadMaterial(cfg.PrivateKey, out var keyError);
            if (keyText is null)
            {
                error = keyError ?? "cannot read private key";
                return false;
            }

            var created = X509Certificate2.CreateFromPem(certText, keyText);
            if (OperatingSystem.IsWindows())
            {
                // Re-import through PKCS#12: SslStream/SChannel rejects ephemeral keys, so the key
                // must live in a (temporary) key container (standard Windows PEM-to-SslStream workaround).
                var p12 = created.Export(X509ContentType.Pkcs12);
                created.Dispose();
                certificate = X509CertificateLoader.LoadPkcs12(p12, null);
            }
            else
            {
                certificate = created;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool IsPkcs12(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase) || trimmed.EndsWith(".p12", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static string? ReadMaterial(string value, out string? error)
    {
        error = null;
        if (string.IsNullOrEmpty(value))
        {
            error = "empty";
            return null;
        }
        if (value.Contains('\n'))
            return value;
        try
        {
            if (File.Exists(value))
                return File.ReadAllText(value);
            error = "cannot read " + value;
            return null;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _app.StartAsync(cancellationToken).ConfigureAwait(false);
        RefreshBoundAddresses();
        if (_httpsPort is not null && !_httpsReadyEmitted)
        {
            _httpsReadyEmitted = true;
            Options.Events.Emit(HttpsReadyEvent, this);
        }
    }

    /// <summary>
    /// Starts the host, waits until shutdown is requested and stops it. Uses
    /// <see cref="StartAsync"/> internally so bound addresses (and the actual HTTPS
    /// port used by force_https) are available before requests are served.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        await StartAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _app.WaitForShutdownAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _app.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    private void RefreshBoundAddresses()
    {
        _addresses.Clear();
        _httpsPort = null;
        var server = _app.Services.GetService<IServer>();
        var feature = server?.Features.Get<IServerAddressesFeature>();
        if (feature is not null)
        {
            foreach (var address in feature.Addresses)
                _addresses.Add(address);
        }
        foreach (var address in _addresses)
        {
            if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
            {
                _httpsPort = uri.Port;
                break;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await _app.DisposeAsync().ConfigureAwait(false); }
        catch { }
        _certificateProviderRef.Value?.Dispose();
        _certificateProviderRef.Value = null;
    }

    private sealed class HostState
    {
        public HfsHost? Value;
    }

    private sealed class CertificateProviderRef
    {
        public HttpsCertificateProvider? Value;
    }
}

/// <summary>
/// Supplies the TLS certificate for each Kestrel handshake, reloading it when
/// cert/private_key or their files change so ACME-issued certificates go live
/// without restarting the HTTPS listener.
/// </summary>
public sealed class HttpsCertificateProvider : IDisposable
{
    private readonly HfsConfigService _config;
    private readonly object _sync = new();
    private readonly List<(string Key, X509Certificate2 Certificate)> _cache = [];
    private bool _disposed;

    public HttpsCertificateProvider(HfsConfigService config) =>
        _config = config ?? throw new ArgumentNullException(nameof(config));

    /// <summary>Returns the startup certificate load failure, if any.</summary>
    public string? GetInitialError()
    {
        var cfg = _config.Current;
        if (!HfsHost.TryLoadCertificate(cfg, out var certificate, out var error))
            return error ?? "unknown certificate error";
        certificate?.Dispose();
        return null;
    }

    public X509Certificate2? GetCertificate()
    {
        var cfg = _config.Current;
        var key = BuildCacheKey(cfg);
        lock (_sync)
        {
            if (_disposed)
                return null;
            foreach (var entry in _cache)
            {
                if (entry.Key == key)
                    return entry.Certificate;
            }
            if (!HfsHost.TryLoadCertificate(cfg, out var loaded, out _) || loaded is null)
                return _cache.Count > 0 ? _cache[^1].Certificate : null;
            _cache.Add((key, loaded));
            while (_cache.Count > 2)
            {
                var retired = _cache[0];
                _cache.RemoveAt(0);
                try { retired.Certificate.Dispose(); } catch { }
            }
            return loaded;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (var (_, certificate) in _cache)
            {
                try { certificate.Dispose(); } catch { }
            }
            _cache.Clear();
        }
    }

    private static string BuildCacheKey(HfsConfig cfg)
    {
        var parts = new List<string>(4) { cfg.Cert ?? "", cfg.PrivateKey ?? "" };
        foreach (var path in new[] { cfg.Cert, cfg.PrivateKey })
        {
            if (string.IsNullOrEmpty(path) || path.Contains('\n'))
                continue;
            try
            {
                var info = new FileInfo(path);
                parts.Add(info.Exists ? info.LastWriteTimeUtc.Ticks + ":" + info.Length : "missing");
            }
            catch
            {
                parts.Add("stat-error");
            }
        }
        return string.Join('|', parts);
    }
}
