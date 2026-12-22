using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace HfsSharp.Http;

public sealed record AcmeDirectory(Uri NewNonce, Uri NewAccount, Uri NewOrder);

public sealed record AcmeAccount(string Kid);

public sealed record AcmeOrder(
    string Url,
    string Status,
    IReadOnlyList<Uri> Authorizations,
    Uri Finalize,
    Uri? Certificate);

public sealed record AcmeAuthorization(
    string Url,
    string Status,
    IReadOnlyList<AcmeChallenge> Challenges);

public sealed record AcmeChallenge(string Url, string Type, string Token, string Status, string Identifier = "");

public sealed class AcmeClientOptions
{
    public required Uri DirectoryUri { get; init; }
    public HttpMessageHandler? Handler { get; init; }
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(500);
    public int MaxPollAttempts { get; init; } = 30;
}

/// <summary>
/// Minimal RFC 8555 client for http-01 certificate issuance. All JWS signing uses
/// an in-memory P-256 key and the transport is injectable for mock tests.
/// </summary>
public sealed class AcmeClient : IDisposable
{
    private readonly Uri _directoryUri;
    private readonly HttpClient _http;
    private readonly ECDsa _key;
    private readonly TimeSpan _pollInterval;
    private readonly int _maxPollAttempts;
    private AcmeDirectory? _directory;
    private string? _nonce;

    public AcmeClient(AcmeClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _directoryUri = options.DirectoryUri ?? throw new ArgumentNullException(nameof(options.DirectoryUri));
        _http = new HttpClient(options.Handler ?? new HttpClientHandler(), options.Handler is null);
        _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        _pollInterval = options.PollInterval < TimeSpan.Zero ? TimeSpan.Zero : options.PollInterval;
        _maxPollAttempts = Math.Max(1, options.MaxPollAttempts);
    }

    public async Task<AcmeDirectory> GetDirectoryAsync(CancellationToken cancellationToken = default)
    {
        if (_directory is not null)
            return _directory;
        using var response = await _http.GetAsync(_directoryUri, cancellationToken).ConfigureAwait(false);
        var json = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        UpdateNonce(response);
        _directory = new AcmeDirectory(
            Resolve(RequiredString(json, "newNonce")),
            Resolve(RequiredString(json, "newAccount")),
            Resolve(RequiredString(json, "newOrder")));
        return _directory;
    }

    public async Task<AcmeAccount> CreateAccountAsync(
        string? email = null,
        CancellationToken cancellationToken = default)
    {
        var directory = await GetDirectoryAsync(cancellationToken).ConfigureAwait(false);
        var payload = new JsonObject { ["termsOfServiceAgreed"] = true };
        if (!string.IsNullOrWhiteSpace(email))
        {
            payload["contact"] = new JsonArray((JsonNode?)JsonValue.Create("mailto:" + email.Trim()));
        }
        using var response = await SendJwsAsync(directory.NewAccount, payload, null, cancellationToken).ConfigureAwait(false);
        var json = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        var kid = response.Headers.Location is { } location
            ? new Uri(directory.NewAccount, location).ToString()
            : OptionalString(json, "kid");
        if (string.IsNullOrEmpty(kid))
            throw new InvalidOperationException("ACME account response did not include a kid");
        return new AcmeAccount(kid);
    }

    public async Task<AcmeOrder> CreateOrderAsync(
        string domain,
        IReadOnlyList<string> altNames,
        string kid,
        CancellationToken cancellationToken = default)
    {
        var directory = await GetDirectoryAsync(cancellationToken).ConfigureAwait(false);
        var identifiers = new JsonArray();
        identifiers.Add((JsonNode?)Identifier(domain));
        foreach (var name in altNames)
        {
            if (!string.Equals(name, domain, StringComparison.OrdinalIgnoreCase))
                identifiers.Add((JsonNode?)Identifier(name));
        }
        var payload = new JsonObject { ["identifiers"] = identifiers };
        using var response = await SendJwsAsync(directory.NewOrder, payload, kid, cancellationToken).ConfigureAwait(false);
        var json = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        return ParseOrder(json, response.Headers.Location?.ToString() ?? directory.NewOrder.ToString());
    }

    public async Task<AcmeAuthorization> GetAuthorizationAsync(
        Uri authorizationUrl,
        string kid,
        CancellationToken cancellationToken = default)
    {
        using var response = await SendJwsAsync(authorizationUrl, null, kid, cancellationToken).ConfigureAwait(false);
        var json = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        return ParseAuthorization(json, authorizationUrl.ToString());
    }

    public async Task<AcmeChallenge> AcceptChallengeAsync(
        AcmeChallenge challenge,
        string kid,
        CancellationToken cancellationToken = default)
    {
        using var response = await SendJwsAsync(new Uri(challenge.Url), null, kid, cancellationToken).ConfigureAwait(false);
        var json = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        return ParseChallenge(json, challenge.Url);
    }

    public async Task<AcmeChallenge> WaitForChallengeAsync(
        AcmeChallenge challenge,
        string kid,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; attempt < _maxPollAttempts; attempt++)
        {
            var response = challenge.Status is "valid" or "invalid"
                ? challenge
                : await GetChallengeAsync(challenge, kid, cancellationToken).ConfigureAwait(false);
            if (response.Status == "valid")
                return response;
            if (response.Status == "invalid")
                throw new InvalidOperationException("ACME challenge was rejected");
            await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
        }
        throw new TimeoutException("ACME challenge did not complete in time");
    }

    public async Task<AcmeOrder> FinalizeOrderAsync(
        Uri finalizeUrl,
        byte[] csrDer,
        string kid,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(csrDer);
        var payload = new JsonObject { ["csr"] = Base64Url(csrDer) };
        using var response = await SendJwsAsync(finalizeUrl, payload, kid, cancellationToken).ConfigureAwait(false);
        var json = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        return ParseOrder(json, finalizeUrl.ToString());
    }

    public async Task<AcmeOrder> WaitForOrderAsync(
        AcmeOrder order,
        string kid,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; attempt < _maxPollAttempts; attempt++)
        {
            if (order.Certificate is not null)
                return order;
            if (order.Status == "invalid")
                throw new InvalidOperationException("ACME order was rejected");
            var current = await GetOrderAsync(new Uri(order.Url), kid, cancellationToken).ConfigureAwait(false);
            if (current.Certificate is not null || current.Status is "valid" or "invalid")
                return current;
            await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
        }
        throw new TimeoutException("ACME order did not complete in time");
    }

    public async Task<string> DownloadCertificateAsync(
        Uri certificateUrl,
        string kid,
        CancellationToken cancellationToken = default)
    {
        using var response = await SendJwsAsync(certificateUrl, null, kid, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"ACME certificate download failed: {(int)response.StatusCode}");
        return text;
    }

    /// <summary>Runs the complete http-01 flow and returns the PEM certificate chain.</summary>
    public async Task<string> RequestCertificateAsync(
        string domain,
        IReadOnlyList<string> altNames,
        byte[] csrDer,
        Func<AcmeChallenge, CancellationToken, Task> presentChallenge,
        string? email = null,
        CancellationToken cancellationToken = default,
        Func<AcmeChallenge, CancellationToken, Task>? removeChallenge = null,
        string challengeType = "http-01")
    {
        ArgumentNullException.ThrowIfNull(presentChallenge);
        var presented = new List<AcmeChallenge>();
        try
        {
            await GetDirectoryAsync(cancellationToken).ConfigureAwait(false);
            var account = await CreateAccountAsync(email, cancellationToken).ConfigureAwait(false);
            var order = await CreateOrderAsync(domain, altNames, account.Kid, cancellationToken).ConfigureAwait(false);
            foreach (var authorizationUrl in order.Authorizations)
            {
                var authorization = await GetAuthorizationAsync(authorizationUrl, account.Kid, cancellationToken).ConfigureAwait(false);
                var challenge = authorization.Challenges.FirstOrDefault(c => c.Type == challengeType)
                    ?? throw new InvalidOperationException("ACME authorization has no " + challengeType + " challenge");
                await presentChallenge(challenge, cancellationToken).ConfigureAwait(false);
                presented.Add(challenge);
                var accepted = await AcceptChallengeAsync(challenge, account.Kid, cancellationToken).ConfigureAwait(false);
                await WaitForChallengeAsync(accepted, account.Kid, cancellationToken).ConfigureAwait(false);
            }
            var finalized = await FinalizeOrderAsync(order.Finalize, csrDer, account.Kid, cancellationToken).ConfigureAwait(false);
            var ready = await WaitForOrderAsync(finalized, account.Kid, cancellationToken).ConfigureAwait(false);
            if (ready.Certificate is null)
                throw new InvalidOperationException("ACME order did not produce a certificate URL");
            return await DownloadCertificateAsync(ready.Certificate, account.Kid, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (removeChallenge is not null)
            {
                foreach (var challenge in presented)
                {
                    try { await removeChallenge(challenge, CancellationToken.None).ConfigureAwait(false); }
                    catch { /* cleanup errors must not mask the issuance result */ }
                }
            }
        }
    }

    private async Task<AcmeChallenge> GetChallengeAsync(
        AcmeChallenge challenge,
        string kid,
        CancellationToken cancellationToken)
    {
        using var response = await SendJwsAsync(new Uri(challenge.Url), null, kid, cancellationToken).ConfigureAwait(false);
        var json = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        return ParseChallenge(json, challenge.Url);
    }

    private async Task<AcmeOrder> GetOrderAsync(
        Uri orderUrl,
        string kid,
        CancellationToken cancellationToken)
    {
        using var response = await SendJwsAsync(orderUrl, null, kid, cancellationToken).ConfigureAwait(false);
        var json = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        return ParseOrder(json, orderUrl.ToString());
    }

    private async Task<HttpResponseMessage> SendJwsAsync(
        Uri url,
        JsonNode? payload,
        string? kid,
        CancellationToken cancellationToken)
    {
        if (_nonce is null)
            await EnsureNonceAsync(cancellationToken).ConfigureAwait(false);
        var body = CreateJws(url, payload, kid, _nonce!);
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/jose+json"),
        };
        var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        UpdateNonce(response);
        return response;
    }

    private async Task EnsureNonceAsync(CancellationToken cancellationToken)
    {
        var directory = await GetDirectoryAsync(cancellationToken).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Head, directory.NewNonce);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        UpdateNonce(response);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"ACME nonce request failed: {(int)response.StatusCode}");
    }

    private string CreateJws(Uri url, JsonNode? payload, string? kid, string nonce)
    {
        var header = new JsonObject
        {
            ["alg"] = "ES256",
            ["nonce"] = nonce,
            ["url"] = url.ToString(),
        };
        if (string.IsNullOrEmpty(kid))
            header["jwk"] = PublicJwk();
        else
            header["kid"] = kid;

        var protectedPart = Base64Url(Encoding.UTF8.GetBytes(header.ToJsonString()));
        var payloadPart = payload is null ? string.Empty : Base64Url(Encoding.UTF8.GetBytes(payload.ToJsonString()));
        var signingInput = Encoding.ASCII.GetBytes(protectedPart + "." + payloadPart);
        var signature = _key.SignData(signingInput, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        var jws = new JsonObject
        {
            ["protected"] = protectedPart,
            ["payload"] = payloadPart,
            ["signature"] = Base64Url(signature),
        };
        return jws.ToJsonString();
    }

    /// <summary>RFC 7638 JWK thumbprint used for http-01 key authorization.</summary>
    public string JwkThumbprint()
    {
        var parameters = _key.ExportParameters(false);
        var canonical = new JsonObject
        {
            ["crv"] = "P-256",
            ["kty"] = "EC",
            ["x"] = Base64Url(parameters.Q.X!),
            ["y"] = Base64Url(parameters.Q.Y!),
        };
        return Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToJsonString())));
    }

    private JsonObject PublicJwk()
    {
        var parameters = _key.ExportParameters(false);
        return new JsonObject
        {
            ["kty"] = "EC",
            ["crv"] = "P-256",
            ["x"] = Base64Url(parameters.Q.X!),
            ["y"] = Base64Url(parameters.Q.Y!),
        };
    }

    private void UpdateNonce(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("Replay-Nonce", out var values))
            _nonce = values.FirstOrDefault();
    }

    private Uri Resolve(string value) => new(_directoryUri, value);

    private static JsonObject Identifier(string value) => new()
    {
        ["type"] = "dns",
        ["value"] = value,
    };

    private static AcmeOrder ParseOrder(JsonObject json, string url)
    {
        var authorizations = new List<Uri>();
        if (json["authorizations"] is JsonArray array)
        {
            foreach (var node in array)
            {
                if (node is JsonValue value && value.TryGetValue<string>(out var text))
                    authorizations.Add(new Uri(text, UriKind.RelativeOrAbsolute));
            }
        }
        return new AcmeOrder(
            url,
            RequiredString(json, "status"),
            authorizations,
            new Uri(RequiredString(json, "finalize"), UriKind.RelativeOrAbsolute),
            OptionalString(json, "certificate") is { } certificate
                ? new Uri(certificate, UriKind.RelativeOrAbsolute)
                : null);
    }

    private static AcmeAuthorization ParseAuthorization(JsonObject json, string url)
    {
        var identifier = json["identifier"] is JsonObject id ? OptionalString(id, "value") ?? "" : "";
        var challenges = new List<AcmeChallenge>();
        if (json["challenges"] is JsonArray array)
        {
            foreach (var node in array)
            {
                if (node is JsonObject challenge)
                    challenges.Add(ParseChallenge(challenge, RequiredString(challenge, "url"), identifier));
            }
        }
        return new AcmeAuthorization(url, RequiredString(json, "status"), challenges);
    }

    private static AcmeChallenge ParseChallenge(JsonObject json, string url, string identifier = "") => new(
        url,
        RequiredString(json, "type"),
        OptionalString(json, "token") ?? "",
        RequiredString(json, "status"),
        identifier);

    private static async Task<JsonObject> ReadJsonAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"ACME request failed: {(int)response.StatusCode}");
        return JsonNode.Parse(text)?.AsObject() ?? new JsonObject();
    }

    private static string RequiredString(JsonObject json, string name) =>
        OptionalString(json, name) ?? throw new InvalidOperationException($"ACME response missing {name}");

    private static string? OptionalString(JsonObject json, string name) =>
        json[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public void Dispose()
    {
        _http.Dispose();
        _key.Dispose();
    }
}
