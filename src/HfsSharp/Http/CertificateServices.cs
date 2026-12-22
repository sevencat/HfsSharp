using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using HfsSharp.Config;
using HfsSharp.Foundation;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

public sealed record AcmeDnsConfig(
    string Id,
    string Provider,
    int ConfigVersion,
    IReadOnlyDictionary<string, string> Credentials);

public sealed record AcmeSettings(
    string Domain,
    bool Renew,
    string Challenge,
    IReadOnlyList<AcmeDnsConfig> Dns);

public sealed record AcmeStatus(
    int Id,
    string State,
    string Message,
    string? Domain = null,
    string? Warning = null);

public sealed record AcmeRequest(int Id, Task<AcmeStatus> Completion);

/// <summary>
/// ACME configuration and certificate requests. The default implementation persists
/// settings but never contacts an external CA; injected implementations may do so later.
/// </summary>
public interface IAcmeService
{
    AcmeStatus Current { get; }

    Task<AcmeSettings> GetSettingsAsync(CancellationToken cancellationToken = default);

    Task<AcmeSettings> SetSettingsAsync(AcmeSettings settings, CancellationToken cancellationToken = default);

    /// <summary>Starts a request, publishes the running status and returns its completion.</summary>
    AcmeRequest StartRequest(
        string domain,
        string? email,
        IReadOnlyList<string> altNames,
        CancellationToken cancellationToken = default);

    /// <summary>Streams the current status followed by every status change.</summary>
    IAsyncEnumerable<AcmeStatus> SubscribeStatusAsync(CancellationToken cancellationToken = default);
}

/// <summary>Persists ACME settings using the HFS configuration keys.</summary>
internal sealed class AcmeSettingsStore(HfsConfigService config)
{
    public AcmeSettings Get()
    {
        var current = config.Current;
        var dns = new List<AcmeDnsConfig>(current.AcmeDns.Count);
        foreach (var element in current.AcmeDns)
            dns.Add(ParseDns(element));
        return new AcmeSettings(current.AcmeDomain, current.AcmeRenew, current.AcmeChallenge, dns);
    }

    public AcmeSettings Set(AcmeSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var dnsArray = new JsonArray();
        foreach (var item in settings.Dns)
        {
            var credentials = new JsonObject();
            foreach (var (name, value) in item.Credentials)
                credentials[name] = value;
            dnsArray.Add((JsonNode?)new JsonObject
            {
                ["id"] = item.Id,
                ["provider"] = item.Provider,
                ["config_version"] = item.ConfigVersion,
                ["credentials"] = credentials,
            });
        }
        config.SetValues(new Dictionary<string, JsonElement?>
        {
            ["acme_domain"] = ToElement(JsonValue.Create(settings.Domain)),
            ["acme_renew"] = ToElement(JsonValue.Create(settings.Renew)),
            ["acme_challenge"] = ToElement(JsonValue.Create(settings.Challenge)),
            ["acme_dns"] = ToElement(dnsArray),
        });
        return Get();
    }

    private static AcmeDnsConfig ParseDns(JsonElement element)
    {
        var id = element.TryGetProperty("id", out var idElement) ? idElement.GetString() ?? "" : "";
        var provider = element.TryGetProperty("provider", out var providerElement)
            ? providerElement.GetString() ?? ""
            : "";
        var version = element.TryGetProperty("config_version", out var versionElement)
            && versionElement.TryGetInt32(out var parsedVersion)
            ? parsedVersion
            : 0;
        var credentials = new Dictionary<string, string>(StringComparer.Ordinal);
        if (element.TryGetProperty("credentials", out var credentialsElement)
            && credentialsElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in credentialsElement.EnumerateObject())
                credentials[property.Name] = property.Value.GetString() ?? "";
        }
        return new AcmeDnsConfig(id, provider, version, credentials);
    }

    private static JsonElement ToElement(JsonNode? node)
    {
        using var document = JsonDocument.Parse(node?.ToJsonString() ?? "null");
        return document.RootElement.Clone();
    }
}

/// <summary>Publishes ACME status transitions and streams them to SSE subscribers.</summary>
public sealed class AcmeStatusTracker
{
    public const string StatusEvent = "acmeStatus";

    private readonly EventBus _events;
    private AcmeStatus _status = new(0, "idle", "");

    public AcmeStatusTracker(EventBus events) =>
        _events = events ?? throw new ArgumentNullException(nameof(events));

    public AcmeStatus Current => Volatile.Read(ref _status);

    public void Publish(AcmeStatus status)
    {
        Volatile.Write(ref _status, status);
        _events.Emit(StatusEvent, status);
    }

    public async IAsyncEnumerable<AcmeStatus> SubscribeAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateUnbounded<AcmeStatus>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        var off = _events.On<AcmeStatus>(StatusEvent, status => channel.Writer.TryWrite(status));
        try
        {
            yield return Current;
            while (true)
            {
                AcmeStatus status;
                try
                {
                    status = await channel.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                yield return status;
            }
        }
        finally
        {
            off();
            channel.Writer.TryComplete();
        }
    }
}

/// <summary>
/// Thread-safe store for http-01 tokens and their key authorizations, keyed by the
/// ACME challenge token served under /.well-known/acme-challenge/&lt;token&gt;.
/// </summary>
public sealed class AcmeChallengeStore
{
    public const string BasePath = "/.well-known/acme-challenge/";

    private readonly ConcurrentDictionary<string, string> _tokens = new(StringComparer.Ordinal);
    private volatile bool _active;

    public int Count => _tokens.Count;

    /// <summary>True while a certificate request is in progress (HFS acmeOngoing).</summary>
    public bool IsActive => _active;

    public void SetActive(bool active) => _active = active;

    public void Set(string token, string keyAuthorization)
    {
        ArgumentException.ThrowIfNullOrEmpty(token);
        ArgumentException.ThrowIfNullOrEmpty(keyAuthorization);
        _tokens[token] = keyAuthorization;
    }

    public bool TryGet(string token, out string keyAuthorization) =>
        _tokens.TryGetValue(token, out keyAuthorization!);

    public bool Remove(string token) => _tokens.TryRemove(token, out _);

    public void Clear() => _tokens.Clear();

    /// <summary>
    /// Pipeline hook serving /.well-known/acme-challenge/&lt;token&gt; during an ongoing
    /// request. Runs before force_https so HTTP-01 validation works on port 80.
    /// </summary>
    public bool TryHandle(HttpContext context, HfsRequestState state)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(state);
        if (!_active)
            return false;
        var rawPath = context.Request.Path.Value ?? "/";
        if (!rawPath.StartsWith(BasePath, StringComparison.Ordinal))
            return false;
        var token = rawPath[BasePath.Length..];
        if (token.Length == 0 || token.Contains('/') || token.Contains('\\'))
            return false;
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
            return false;
        if (!_tokens.TryGetValue(token, out var keyAuthorization))
            return false;

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/plain; charset=utf-8";
        if (HttpMethods.IsGet(context.Request.Method))
            context.Response.WriteAsync(keyAuthorization, Encoding.ASCII).GetAwaiter().GetResult();
        state.SkipFilters = true;
        return true;
    }

    /// <summary>Returns active tokens and key authorizations so logs can be redacted.</summary>
    public IReadOnlyList<string> KnownSecrets()
    {
        var secrets = new List<string>(_tokens.Count * 2);
        foreach (var (token, authorization) in _tokens)
        {
            secrets.Add(token);
            secrets.Add(authorization);
        }
        return secrets;
    }
}

/// <summary>
/// No-network ACME service. Settings are persisted in HfsConfig; requests end in an
/// explicit error status so the admin UI gets a stable, HFS-shaped failure.
/// </summary>
public sealed class PlaceholderAcmeService : IAcmeService
{
    public const string StatusEvent = AcmeStatusTracker.StatusEvent;

    private readonly AcmeSettingsStore _settings;
    private readonly AcmeStatusTracker _status;
    private readonly TimeSpan _requestDelay;

    public PlaceholderAcmeService(
        HfsConfigService config,
        EventBus events,
        TimeSpan? requestDelay = null)
    {
        _settings = new AcmeSettingsStore(config ?? throw new ArgumentNullException(nameof(config)));
        _status = new AcmeStatusTracker(events ?? throw new ArgumentNullException(nameof(events)));
        _requestDelay = requestDelay is { } delay && delay >= TimeSpan.Zero
            ? delay
            : TimeSpan.FromMilliseconds(20);
    }

    public AcmeStatus Current => _status.Current;

    public Task<AcmeSettings> GetSettingsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(_settings.Get());

    public Task<AcmeSettings> SetSettingsAsync(
        AcmeSettings settings,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(_settings.Set(settings));

    public AcmeRequest StartRequest(
        string domain,
        string? email,
        IReadOnlyList<string> altNames,
        CancellationToken cancellationToken = default)
    {
        var id = Current.Id + 1;
        _status.Publish(new AcmeStatus(id, "running", "Starting certificate request", domain));
        return new AcmeRequest(id, CompleteAsync(id, domain, altNames, cancellationToken));
    }

    public IAsyncEnumerable<AcmeStatus> SubscribeStatusAsync(
        CancellationToken cancellationToken = default) =>
        _status.SubscribeAsync(cancellationToken);

    private async Task<AcmeStatus> CompleteAsync(
        int id,
        string domain,
        IReadOnlyList<string> altNames,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(_requestDelay, cancellationToken).ConfigureAwait(false);
            var settings = _settings.Get();
            var wildcard = domain.StartsWith("*.", StringComparison.Ordinal)
                || altNames.Any(name => name.StartsWith("*.", StringComparison.Ordinal));
            if (wildcard && settings.Challenge != "dns-01")
                throw new InvalidOperationException("Select a DNS provider for wildcard certificates");
            throw new InvalidOperationException("ACME is not available in this build");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var cancelled = new AcmeStatus(id, "error", "Certificate request cancelled", domain);
            _status.Publish(cancelled);
            return cancelled;
        }
        catch (Exception error)
        {
            var failed = new AcmeStatus(id, "error", error.Message, domain);
            _status.Publish(failed);
            return failed;
        }
    }
}

public sealed record CertificateInfo(
    IReadOnlyDictionary<string, string> Subject,
    IReadOnlyDictionary<string, string> Issuer,
    string ValidFrom,
    string ValidTo,
    IReadOnlyList<string> AltNames);

public sealed record CertificatePaths(string Cert, string PrivateKey);

public sealed record CertificateSaveResult(
    string CertPem,
    string PrivateKeyPem,
    CertificatePaths? Paths);

/// <summary>
/// Reads and stores the server certificate. File-backed implementation is the default;
/// tests can inject an in-memory substitute.
/// </summary>
public interface ICertificateStore
{
    CertificateInfo? GetCurrent();

    Task<CertificateSaveResult> SaveSelfSignedAsync(
        string certPem,
        string privateKeyPem,
        string? fileName,
        CancellationToken cancellationToken = default);

    Task<CertificateSaveResult> SaveIssuedAsync(
        string certPem,
        string privateKeyPem,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// File-backed certificate store using the HFS cert/private_key configuration keys.
/// </summary>
public sealed class FileCertificateStore : ICertificateStore
{
    private readonly HfsConfigService _config;
    private readonly string? _directory;

    public FileCertificateStore(HfsConfigService config, string? directory = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _directory = directory;
    }

    public CertificateInfo? GetCurrent()
    {
        var path = _config.Current.Cert;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;
        try
        {
            using var certificate = X509CertificateLoader.LoadCertificate(File.ReadAllBytes(path));
            var altNames = new List<string>();
            foreach (var extension in certificate.Extensions)
            {
                if (extension is not X509SubjectAlternativeNameExtension san)
                    continue;
                altNames.AddRange(san.EnumerateDnsNames());
                foreach (var ip in san.EnumerateIPAddresses())
                    altNames.Add(ip.ToString());
            }
            return new CertificateInfo(
                ParseName(certificate.SubjectName),
                ParseName(certificate.IssuerName),
                certificate.NotBefore.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                certificate.NotAfter.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                altNames);
        }
        catch
        {
            return null;
        }
    }

    public async Task<CertificateSaveResult> SaveSelfSignedAsync(
        string certPem,
        string privateKeyPem,
        string? fileName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(fileName))
            return new CertificateSaveResult(certPem, privateKeyPem, null);

        var certPath = fileName + ".cer";
        var keyPath = fileName + ".key";
        await File.WriteAllTextAsync(keyPath, privateKeyPem, Encoding.ASCII, cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(certPath, certPem, Encoding.ASCII, cancellationToken).ConfigureAwait(false);
        _config.SetValues(new Dictionary<string, JsonElement?>
        {
            ["cert"] = StringElement(certPath),
            ["private_key"] = StringElement(keyPath),
        });
        return new CertificateSaveResult(certPem, privateKeyPem, new CertificatePaths(certPath, keyPath));
    }

    /// <summary>Stores an issued certificate as acme.cer/acme.key and activates it.</summary>
    public async Task<CertificateSaveResult> SaveIssuedAsync(
        string certPem,
        string privateKeyPem,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(certPem);
        ArgumentException.ThrowIfNullOrEmpty(privateKeyPem);
        var certPath = _directory is null ? "acme.cer" : Path.Combine(_directory, "acme.cer");
        var keyPath = _directory is null ? "acme.key" : Path.Combine(_directory, "acme.key");
        await File.WriteAllTextAsync(keyPath, privateKeyPem, Encoding.ASCII, cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(certPath, certPem, Encoding.ASCII, cancellationToken).ConfigureAwait(false);
        _config.SetValues(new Dictionary<string, JsonElement?>
        {
            ["cert"] = StringElement(certPath),
            ["private_key"] = StringElement(keyPath),
        });
        return new CertificateSaveResult(certPem, privateKeyPem, new CertificatePaths(certPath, keyPath));
    }

    private static JsonElement StringElement(string value)
    {
        using var document = JsonDocument.Parse(JsonValue.Create(value)!.ToJsonString());
        return document.RootElement.Clone();
    }

    private static Dictionary<string, string> ParseName(X500DistinguishedName name)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var text = name.Decode(X500DistinguishedNameFlags.UseUTF8Encoding);
        foreach (var part in text.Split(','))
        {
            var index = part.IndexOf('=', StringComparison.Ordinal);
            if (index <= 0)
                continue;
            result[part[..index].Trim()] = part[(index + 1)..].Trim();
        }
        return result;
    }
}
