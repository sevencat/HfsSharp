using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using HfsSharp.Config;
using HfsSharp.Foundation;

namespace HfsSharp.Http;

public sealed class AcmeServiceOptions
{
    public Uri DirectoryUri { get; init; } = new("https://acme-v02.api.letsencrypt.org/directory");
    public HttpMessageHandler? Handler { get; init; }
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(500);
    public int MaxPollAttempts { get; init; } = 30;
    public Func<AcmeDnsConfig, IAcmeDnsSolver>? DnsSolverFactory { get; init; }
}

/// <summary>
/// Real ACME certificate service backed by <see cref="AcmeClient"/>. Generates the
/// private key and CSR, publishes http-01 key authorizations and saves the issued
/// certificate once the order completes.
/// </summary>
public sealed class AcmeService : IAcmeService
{
    public const string StatusEvent = AcmeStatusTracker.StatusEvent;

    private readonly AcmeSettingsStore _settings;
    private readonly AcmeStatusTracker _status;
    private readonly ICertificateStore _certificates;
    private readonly AcmeChallengeStore _challenges;
    private readonly AcmeServiceOptions _options;
    private readonly Action<string>? _log;
    private readonly ConcurrentDictionary<string, string> _presentedSecrets = new(StringComparer.Ordinal);

    public AcmeService(
        HfsConfigService config,
        EventBus events,
        ICertificateStore certificates,
        AcmeChallengeStore challenges,
        AcmeServiceOptions? options = null,
        Action<string>? log = null)
    {
        _settings = new AcmeSettingsStore(config ?? throw new ArgumentNullException(nameof(config)));
        _status = new AcmeStatusTracker(events ?? throw new ArgumentNullException(nameof(events)));
        _certificates = certificates ?? throw new ArgumentNullException(nameof(certificates));
        _challenges = challenges ?? throw new ArgumentNullException(nameof(challenges));
        _options = options ?? new AcmeServiceOptions();
        _log = log;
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
        _challenges.SetActive(true);
        _status.Publish(new AcmeStatus(id, "running", "Starting certificate request", domain));
        return new AcmeRequest(id, CompleteAsync(id, domain, email, altNames, cancellationToken));
    }

    public IAsyncEnumerable<AcmeStatus> SubscribeStatusAsync(
        CancellationToken cancellationToken = default) =>
        _status.SubscribeAsync(cancellationToken);

    private async Task<AcmeStatus> CompleteAsync(
        int id,
        string domain,
        string? email,
        IReadOnlyList<string> altNames,
        CancellationToken cancellationToken)
    {
        IAcmeDnsSolver? dnsSolver = null;
        try
        {
            var settings = _settings.Get();
            var names = CertificateNames(domain, altNames);
            var wildcard = names.Any(name => name.StartsWith("*.", StringComparison.Ordinal));
            var ipCertificate = names.Any(IsIpAddress);
            if (settings.Challenge is not ("http-01" or "dns-01"))
                throw new InvalidOperationException("Invalid certificate validation method");
            if (wildcard && settings.Challenge != "dns-01")
                throw new InvalidOperationException("Select a DNS provider for wildcard certificates");
            if (ipCertificate && settings.Challenge == "dns-01")
                throw new InvalidOperationException("DNS validation cannot be used for IP addresses");
            if (settings.Challenge == "dns-01")
            {
                if (settings.Dns.Count == 0 || _options.DnsSolverFactory is null)
                    throw new InvalidOperationException("Select a DNS provider for DNS-01 validation");
                dnsSolver = _options.DnsSolverFactory(settings.Dns[0]);
            }

            PublishProgress(id, domain, "Requesting certificate");
            var (privateKeyPem, csrDer) = AcmeCsr.Create(names);
            using var client = new AcmeClient(new AcmeClientOptions
            {
                DirectoryUri = _options.DirectoryUri,
                Handler = _options.Handler,
                PollInterval = _options.PollInterval,
                MaxPollAttempts = _options.MaxPollAttempts,
            });
            var thumbprint = client.JwkThumbprint();
            var dnsCleanups = new Dictionary<string, Func<CancellationToken, Task>>(StringComparer.Ordinal);
            var certPem = await client.RequestCertificateAsync(
                domain,
                altNames,
                csrDer,
                presentChallenge: async (challenge, ct) =>
                {
                    var keyAuthorization = challenge.Token + "." + thumbprint;
                    if (settings.Challenge == "dns-01")
                    {
                        var txtValue = Dns01Value(keyAuthorization);
                        var target = string.IsNullOrEmpty(challenge.Identifier) ? domain : challenge.Identifier;
                        dnsCleanups[challenge.Token] = await dnsSolver!
                            .PresentAsync(target, txtValue, ct).ConfigureAwait(false);
                        _presentedSecrets[challenge.Token] = txtValue;
                    }
                    else
                    {
                        _challenges.Set(challenge.Token, keyAuthorization);
                        _presentedSecrets[challenge.Token] = keyAuthorization;
                    }
                    PublishProgress(id, domain, "Validating domain");
                },
                email: email,
                cancellationToken: cancellationToken,
                removeChallenge: async (challenge, _) =>
                {
                    _challenges.Remove(challenge.Token);
                    if (dnsCleanups.Remove(challenge.Token, out var cleanup))
                        await cleanup(CancellationToken.None).ConfigureAwait(false);
                },
                challengeType: settings.Challenge).ConfigureAwait(false);

            PublishProgress(id, domain, "Installing certificate");
            await _certificates.SaveIssuedAsync(certPem, privateKeyPem, cancellationToken).ConfigureAwait(false);
            var done = new AcmeStatus(id, "done", "Certificate created", domain);
            _status.Publish(done);
            _log?.Invoke("[acme] Certificate created for " + domain);
            return done;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var cancelled = new AcmeStatus(id, "error", "Certificate request cancelled", domain);
            _status.Publish(cancelled);
            _log?.Invoke("[acme] Certificate request cancelled for " + domain);
            return cancelled;
        }
        catch (Exception error)
        {
            var dnsSecrets = _settings.Get().Dns.SelectMany(x => x.Credentials.Values);
            var message = AcmeRedaction.Sanitize(
                error.Message,
                _challenges.KnownSecrets()
                    .Concat(_presentedSecrets.Keys)
                    .Concat(_presentedSecrets.Values)
                    .Concat(dnsSecrets));
            var failed = new AcmeStatus(id, "error", message, domain);
            _status.Publish(failed);
            _log?.Invoke("[acme] Certificate request failed: " + message);
            return failed;
        }
        finally
        {
            if (dnsSolver is IDisposable disposable)
                disposable.Dispose();
            _challenges.Clear();
            _challenges.SetActive(false);
            _presentedSecrets.Clear();
        }
    }

    private void PublishProgress(int id, string domain, string message)
    {
        _status.Publish(new AcmeStatus(id, "running", message, domain));
        _log?.Invoke("[acme] " + message);
    }

    private static List<string> CertificateNames(string domain, IReadOnlyList<string> altNames)
    {
        var names = new List<string>();
        foreach (var name in altNames.Prepend(domain))
        {
            if (string.IsNullOrWhiteSpace(name))
                continue;
            var trimmed = name.Trim();
            if (!names.Any(existing => string.Equals(existing, trimmed, StringComparison.OrdinalIgnoreCase)))
                names.Add(trimmed);
        }
        return names;
    }

    private static bool IsIpAddress(string value) =>
        IPAddress.TryParse(value, out _) || value.Contains(':', StringComparison.Ordinal);

    /// <summary>RFC 8555 dns-01 TXT value: base64url(SHA256(keyAuthorization)).</summary>
    private static string Dns01Value(string keyAuthorization) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(keyAuthorization)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>Creates an RSA-2048 private key and PKCS#10 CSR for ACME finalize.</summary>
public static class AcmeCsr
{
    public static (string PrivateKeyPem, byte[] CsrDer) Create(IReadOnlyList<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (names.Count == 0)
            throw new ArgumentException("At least one certificate name is required", nameof(names));

        using var rsa = RSA.Create(2048);
        var subject = IPAddress.TryParse(names[0], out _) ? "" : "CN=" + names[0];
        var request = new CertificateRequest(
            subject,
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        foreach (var name in names)
        {
            if (IPAddress.TryParse(name, out var ip))
                san.AddIpAddress(ip);
            else
                san.AddDnsName(name);
        }
        request.CertificateExtensions.Add(san.Build());
        return (rsa.ExportPkcs8PrivateKeyPem(), request.CreateSigningRequest());
    }
}

/// <summary>Strips ACME secrets from status messages and logs.</summary>
public static class AcmeRedaction
{
    private static readonly Regex PrivateKeyBlock = new(
        @"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----",
        RegexOptions.CultureInvariant);
    private static readonly Regex NonceValue = new(
        "(?i)(\"nonce\"\\s*:\\s*\"|\"Replay-Nonce\"\\s*:\\s*\"|nonce=)[A-Za-z0-9_\\-]{6,}",
        RegexOptions.CultureInvariant);

    public static string Sanitize(string message, AcmeChallengeStore? challenges = null) =>
        Sanitize(message, challenges?.KnownSecrets() ?? []);

    public static string Sanitize(string message, IEnumerable<string> secrets)
    {
        if (string.IsNullOrEmpty(message))
            return message;
        var result = message;
        foreach (var secret in secrets.OrderByDescending(value => value.Length))
        {
            if (secret.Length >= 6)
                result = result.Replace(secret, "[redacted]", StringComparison.Ordinal);
        }
        result = PrivateKeyBlock.Replace(result, "[redacted]");
        result = NonceValue.Replace(result, "$1[redacted]");
        return result;
    }
}
