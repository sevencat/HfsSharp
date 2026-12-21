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

/// <summary>
/// No-network ACME service. Settings are persisted in HfsConfig; requests end in an
/// explicit error status so the admin UI gets a stable, HFS-shaped failure.
/// </summary>
public sealed class PlaceholderAcmeService : IAcmeService
{
    public const string StatusEvent = "acmeStatus";

    private readonly HfsConfigService _config;
    private readonly EventBus _events;
    private readonly TimeSpan _requestDelay;
    private AcmeStatus _status = new(0, "idle", "");

    public PlaceholderAcmeService(
        HfsConfigService config,
        EventBus events,
        TimeSpan? requestDelay = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _requestDelay = requestDelay is { } delay && delay >= TimeSpan.Zero
            ? delay
            : TimeSpan.FromMilliseconds(20);
    }

    public AcmeStatus Current => Volatile.Read(ref _status);

    public Task<AcmeSettings> GetSettingsAsync(CancellationToken cancellationToken = default)
    {
        var config = _config.Current;
        var dns = new List<AcmeDnsConfig>(config.AcmeDns.Count);
        foreach (var element in config.AcmeDns)
            dns.Add(ParseDns(element));
        return Task.FromResult(new AcmeSettings(
            config.AcmeDomain,
            config.AcmeRenew,
            config.AcmeChallenge,
            dns));
    }

    public Task<AcmeSettings> SetSettingsAsync(
        AcmeSettings settings,
        CancellationToken cancellationToken = default)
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
        _config.SetValues(new Dictionary<string, JsonElement?>
        {
            ["acme_domain"] = ToElement(JsonValue.Create(settings.Domain)),
            ["acme_renew"] = ToElement(JsonValue.Create(settings.Renew)),
            ["acme_challenge"] = ToElement(JsonValue.Create(settings.Challenge)),
            ["acme_dns"] = ToElement(dnsArray),
        });
        return GetSettingsAsync(cancellationToken);
    }

    public AcmeRequest StartRequest(
        string domain,
        string? email,
        IReadOnlyList<string> altNames,
        CancellationToken cancellationToken = default)
    {
        var id = Current.Id + 1;
        Publish(new AcmeStatus(id, "running", "Starting certificate request", domain));
        return new AcmeRequest(id, CompleteAsync(id, domain, altNames, cancellationToken));
    }

    public async IAsyncEnumerable<AcmeStatus> SubscribeStatusAsync(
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

    private async Task<AcmeStatus> CompleteAsync(
        int id,
        string domain,
        IReadOnlyList<string> altNames,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(_requestDelay, cancellationToken).ConfigureAwait(false);
            var settings = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
            var wildcard = domain.StartsWith("*.", StringComparison.Ordinal)
                || altNames.Any(name => name.StartsWith("*.", StringComparison.Ordinal));
            if (wildcard && settings.Challenge != "dns-01")
                throw new InvalidOperationException("Select a DNS provider for wildcard certificates");
            throw new InvalidOperationException("ACME is not available in this build");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var cancelled = new AcmeStatus(id, "error", "Certificate request cancelled", domain);
            Publish(cancelled);
            return cancelled;
        }
        catch (Exception error)
        {
            var failed = new AcmeStatus(id, "error", error.Message, domain);
            Publish(failed);
            return failed;
        }
    }

    private void Publish(AcmeStatus status)
    {
        Volatile.Write(ref _status, status);
        _events.Emit(StatusEvent, status);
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
}

/// <summary>
/// File-backed certificate store using the HFS cert/private_key configuration keys.
/// </summary>
public sealed class FileCertificateStore : ICertificateStore
{
    private readonly HfsConfigService _config;

    public FileCertificateStore(HfsConfigService config) =>
        _config = config ?? throw new ArgumentNullException(nameof(config));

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
