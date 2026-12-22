using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>
/// Admin APIs for TLS certificates and ACME. Mirrors HFS src/api.cert.ts and the
/// certificate handlers in src/api.net.ts. ACME and certificate storage are injected.
/// </summary>
public sealed class AdminCertApi
{
    private readonly IAcmeService _acme;
    private readonly ICertificateStore _certificates;

    public AdminCertApi(IAcmeService acme, ICertificateStore certificates)
    {
        _acme = acme ?? throw new ArgumentNullException(nameof(acme));
        _certificates = certificates ?? throw new ArgumentNullException(nameof(certificates));
    }

    public void Register(ApiDispatcher api)
    {
        ArgumentNullException.ThrowIfNull(api);
        api.RegisterAdminJson("get_acme", GetAcmeAsync);
        api.RegisterEventStream("get_acme_status",
            (context, _, _) => GetAcmeStatusAsync(context.RequestAborted),
            admin: true);
        api.RegisterAdminJson("set_acme", SetAcmeAsync);
        api.RegisterAdminJson("make_cert", MakeCertAsync);
        api.RegisterAdminJson("get_cert", GetCertAsync);
        api.RegisterAdminJson("make_self_signed_cert", MakeSelfSignedCertAsync);
    }

    private async Task<JsonNode?> GetAcmeAsync(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters)
    {
        var settings = await _acme.GetSettingsAsync(context.RequestAborted).ConfigureAwait(false);
        return ToJson(settings);
    }

    private async Task<JsonNode?> SetAcmeAsync(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters)
    {
        if (!parameters.TryGetPropertyValue("settings", out var node) || node is not JsonObject settings)
            throw new ApiException(HfsUris.HttpBadRequest, "bad params");

        var domain = RequireString(settings, "domain");
        var renew = RequireBool(settings, "renew");
        var challenge = RequireString(settings, "challenge");
        if (challenge is not ("http-01" or "dns-01"))
            throw new ApiException(HfsUris.HttpBadRequest, "Invalid certificate settings");

        if (!settings.TryGetPropertyValue("dns", out var dnsNode) || dnsNode is not JsonArray dnsArray
            || dnsArray.Count > 1)
            throw new ApiException(HfsUris.HttpBadRequest, "Invalid certificate settings");

        var previous = await _acme.GetSettingsAsync(context.RequestAborted).ConfigureAwait(false);
        var dns = new List<AcmeDnsConfig>(dnsArray.Count);
        foreach (var item in dnsArray)
        {
            if (item is not JsonObject entry)
                throw new ApiException(HfsUris.HttpBadRequest, "Invalid DNS configuration");
            var id = RequireString(entry, "id");
            if (id.Length == 0)
                throw new ApiException(HfsUris.HttpBadRequest, "Invalid DNS configuration");
            var provider = RequireString(entry, "provider");
            var version = RequireInt(entry, "config_version");
            if (!entry.TryGetPropertyValue("credentials", out var credentialsNode)
                || credentialsNode is not JsonObject credentialsObject)
                throw new ApiException(HfsUris.HttpBadRequest, "Invalid DNS configuration");
            var credentials = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (name, value) in credentialsObject)
            {
                if (value is not JsonValue textValue || !textValue.TryGetValue<string>(out var text))
                    throw new ApiException(HfsUris.HttpBadRequest, "Invalid DNS configuration");
                credentials[name] = text;
            }
            var info = AcmeDnsCatalog.Providers.FirstOrDefault(p =>
                p.Id == provider && p.ConfigVersion == version);
            var wasConfigured = previous.Dns.Any(c =>
                c.Id == id && c.Provider == provider && c.ConfigVersion == version);
            // Retain credentials for an unavailable provider so switching back to HTTP doesn't lose them.
            if (info is null && !wasConfigured || info is not null && !info.Available && !wasConfigured)
                throw new ApiException(HfsUris.HttpBadRequest, "Invalid DNS configuration; select a supported provider");
            if (info is not null && credentials.Keys.Any(key => !info.Fields.ContainsKey(key)))
                throw new ApiException(HfsUris.HttpBadRequest, "Invalid DNS configuration; select a supported provider");
            dns.Add(new AcmeDnsConfig(id, provider, version, credentials));
        }

        var updated = await _acme.SetSettingsAsync(
            new AcmeSettings(domain, renew, challenge, dns),
            context.RequestAborted).ConfigureAwait(false);
        return ToJson(updated);
    }

    private async Task<JsonNode?> MakeCertAsync(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters)
    {
        ApiParams.AssertTypes(parameters, "string", "domain");
        ApiParams.AssertTypes(parameters, "string_undefined", "email");
        ApiParams.AssertTypes(parameters, "array_undefined", "altNames");
        ApiParams.AssertTypes(parameters, "boolean_undefined", "background");
        var domain = ApiParams.RequireString(parameters, "domain");
        if (string.IsNullOrEmpty(domain))
            throw new ApiException(HfsUris.HttpBadRequest, "bad params");
        var altNames = ApiParams.StringArray(parameters, "altNames");
        if (_acme.Current.State == "running")
            throw new ApiException(HfsUris.HttpConflict, "Certificate request already running");

        var request = _acme.StartRequest(
            domain,
            NullIfEmpty(ApiParams.String(parameters, "email")),
            altNames,
            context.RequestAborted);
        if (ApiParams.Bool(parameters, "background"))
            return new JsonObject { ["id"] = request.Id };

        var status = await request.Completion.ConfigureAwait(false);
        if (status.State == "error")
            throw new ApiException(HfsUris.HttpServerError, status.Message);
        return new JsonObject();
    }

    private Task<JsonNode?> GetCertAsync(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters)
    {
        var current = _certificates.GetCurrent();
        if (current is null)
            return Task.FromResult<JsonNode?>(new JsonObject { ["none"] = true });

        var altNames = new JsonArray();
        foreach (var name in current.AltNames)
            altNames.Add((JsonNode?)JsonValue.Create(name));
        return Task.FromResult<JsonNode?>(new JsonObject
        {
            ["subject"] = ToJson(current.Subject),
            ["issuer"] = ToJson(current.Issuer),
            ["validFrom"] = current.ValidFrom,
            ["validTo"] = current.ValidTo,
            ["altNames"] = altNames,
        });
    }

    private async Task<JsonNode?> MakeSelfSignedCertAsync(
        HttpContext context,
        HfsRequestState state,
        JsonObject parameters)
    {
        ApiParams.AssertTypes(parameters, "object_undefined", "attributes");
        ApiParams.AssertTypes(parameters, "string_undefined", "fileName");

        var attributes = new List<KeyValuePair<string, string>>();
        if (parameters.TryGetPropertyValue("attributes", out var attributesNode)
            && attributesNode is JsonObject attributeObject)
        {
            foreach (var (name, value) in attributeObject)
            {
                if (value is not JsonValue textValue || !textValue.TryGetValue<string>(out var text))
                    throw new ApiException(HfsUris.HttpBadRequest, "bad attributes");
                attributes.Add(new KeyValuePair<string, string>(name, text));
            }
        }

        var fileName = NullIfEmpty(ApiParams.String(parameters, "fileName"));
        var generated = SelfSignedCertificate.Create(attributes);
        var saved = await _certificates.SaveSelfSignedAsync(
            generated.CertPem,
            generated.PrivateKeyPem,
            fileName,
            context.RequestAborted).ConfigureAwait(false);
        if (saved.Paths is null)
        {
            return new JsonObject
            {
                ["cert"] = saved.CertPem,
                ["private_key"] = saved.PrivateKeyPem,
            };
        }
        return new JsonObject
        {
            ["cert"] = saved.Paths.Cert,
            ["private_key"] = saved.Paths.PrivateKey,
        };
    }

    private async IAsyncEnumerable<JsonObject> GetAcmeStatusAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var status in _acme.SubscribeStatusAsync(cancellationToken)
                           .WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return ToJson(status);
        }
    }

    private static JsonObject ToJson(AcmeSettings settings)
    {
        var dns = new JsonArray();
        foreach (var item in settings.Dns)
        {
            var credentials = new JsonObject();
            foreach (var (name, value) in item.Credentials)
                credentials[name] = value;
            dns.Add((JsonNode?)new JsonObject
            {
                ["id"] = item.Id,
                ["provider"] = item.Provider,
                ["config_version"] = item.ConfigVersion,
                ["credentials"] = credentials,
            });
        }
        var providers = new JsonArray();
        foreach (var info in AcmeDnsCatalog.Providers)
        {
            var fields = new JsonObject();
            foreach (var (name, field) in info.Fields)
            {
                var entry = new JsonObject();
                if (field.Label is not null)
                    entry["label"] = field.Label;
                if (field.Secret)
                    entry["secret"] = true;
                fields[name] = entry;
            }
            var provider = new JsonObject
            {
                ["id"] = info.Id,
                ["label"] = info.Label,
                ["config_version"] = info.ConfigVersion,
                ["fields"] = fields,
                ["available"] = info.Available,
            };
            if (info.HelpUrl is not null)
                provider["help_url"] = info.HelpUrl;
            providers.Add((JsonNode?)provider);
        }
        return new JsonObject
        {
            ["domain"] = settings.Domain,
            ["renew"] = settings.Renew,
            ["challenge"] = settings.Challenge,
            ["dns"] = dns,
            ["providers"] = providers,
        };
    }

    private static JsonObject ToJson(AcmeStatus status)
    {
        var result = new JsonObject
        {
            ["id"] = status.Id,
            ["state"] = status.State,
            ["message"] = status.Message,
        };
        if (status.Domain is not null)
            result["domain"] = status.Domain;
        if (status.Warning is not null)
            result["warning"] = status.Warning;
        return result;
    }

    private static JsonObject ToJson(IReadOnlyDictionary<string, string> values)
    {
        var result = new JsonObject();
        foreach (var (name, value) in values)
            result[name] = value;
        return result;
    }

    private static string RequireString(JsonObject target, string name)
    {
        if (!target.TryGetPropertyValue(name, out var node)
            || node is not JsonValue value
            || !value.TryGetValue<string>(out var text))
            throw new ApiException(HfsUris.HttpBadRequest, "Invalid certificate settings");
        return text;
    }

    private static bool RequireBool(JsonObject target, string name)
    {
        if (!target.TryGetPropertyValue(name, out var node)
            || node is not JsonValue value
            || !value.TryGetValue<bool>(out var result))
            throw new ApiException(HfsUris.HttpBadRequest, "Invalid certificate settings");
        return result;
    }

    private static int RequireInt(JsonObject target, string name)
    {
        if (!target.TryGetPropertyValue(name, out var node)
            || node is not JsonValue value
            || !value.TryGetValue<int>(out var result))
            throw new ApiException(HfsUris.HttpBadRequest, "Invalid DNS configuration");
        return result;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
