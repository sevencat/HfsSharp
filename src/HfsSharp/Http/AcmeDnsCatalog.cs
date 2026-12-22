using System.Text.Json;
using System.Text.Json.Nodes;

namespace HfsSharp.Http;

/// <summary>A field declared by a DNS provider recipe (for the admin configuration form).</summary>
public sealed record DnsFieldInfo(string? Label = null, bool Secret = false);

/// <summary>One DNS provider entry inside an http-json1 recipe.</summary>
public sealed record DnsProviderEntry(
    string Id,
    string Endpoint,
    string? Label = null,
    bool Enabled = true,
    string? HelpUrl = null);

/// <summary>Provider metadata exposed by get_acme settings.</summary>
public sealed record DnsProviderInfo(
    string Id,
    string Label,
    int ConfigVersion,
    IReadOnlyDictionary<string, DnsFieldInfo> Fields,
    bool Available,
    string? HelpUrl);

/// <summary>Shape of a TXT record used for ACME DNS-01.</summary>
public sealed record DnsChallengeRecord(string Name, string Zone, string Relative, string Value);

/// <summary>Loaded http-json1 recipe.</summary>
public sealed record AcmeDnsRecipe(
    string Driver,
    int ConfigVersion,
    IReadOnlyDictionary<string, DnsFieldInfo> Fields,
    IReadOnlyList<DnsProviderEntry> Providers,
    string? Auth,
    string? BasicAuth,
    int? PropagationTimeout,
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyList<JsonObject> Prepare,
    IReadOnlyList<JsonObject> Create,
    IReadOnlyList<JsonObject> Remove,
    string? HelpUrl);

/// <summary>
/// Built-in ACME DNS provider catalog (central.json acmeDns) and recipe validation,
/// ported from src/acmeDns.ts. Uses only JsonDocument/JsonNode for NativeAOT compatibility.
/// </summary>
public static class AcmeDnsCatalog
{
    private const string BuiltInJson = """
        [
          {
            "driver": "http-json1",
            "help_url": "https://dash.cloudflare.com/profile/api-tokens",
            "config_version": 1,
            "providers": {"Cloudflare": {"endpoint": "https://api.cloudflare.com/client/v4"}},
            "fields": {"token": {"label": "API token", "secret": true}},
            "headers": {"Authorization": "Bearer {credentials.token}"},
            "prepare": [{"method": "GET", "path": "/zones?name={zone}", "expect": ["success", true], "capture": {"zoneId": "result.0.id"}}],
            "create": [{"method": "POST", "path": "/zones/{zoneId}/dns_records", "body": {"type": "TXT", "name": "{name}", "content": "{value}", "ttl": 120}, "expect": ["success", true], "capture": {"recordId": "result.id"}}],
            "remove": [{"method": "DELETE", "path": "/zones/{zoneId}/dns_records/{recordId}", "expect": ["success", true]}]
          },
          {
            "driver": "http-json1",
            "help_url": "https://cloud.digitalocean.com/account/api/tokens",
            "config_version": 1,
            "providers": {"DigitalOcean": {"endpoint": "https://api.digitalocean.com/v2"}},
            "fields": {"token": {"label": "API token", "secret": true}},
            "headers": {"Authorization": "Bearer {credentials.token}"},
            "create": [{"method": "POST", "path": "/domains/{zone}/records", "body": {"type": "TXT", "name": "{relative}", "data": "{value}", "ttl": 30}, "capture": {"recordId": "domain_record.id"}}],
            "remove": [{"method": "DELETE", "path": "/domains/{zone}/records/{recordId}"}]
          },
          {
            "driver": "http-json1",
            "help_url": "https://porkbun.com/account/api",
            "config_version": 1,
            "providers": {"Porkbun": {"endpoint": "https://porkbun1.com/api/json/v3"}},
            "fields": {"key": {"label": "API key", "secret": true}, "secret": {"label": "Secret API key", "secret": true}},
            "headers": {},
            "create": [{"method": "POST", "path": "/dns/create/{zone}", "body": {"apikey": "{credentials.key}", "secretapikey": "{credentials.secret}", "type": "TXT", "name": "{relative}", "content": "{value}", "ttl": "300"}, "expect": ["status", "SUCCESS"], "capture": {"recordId": "id"}}],
            "remove": [{"method": "POST", "path": "/dns/delete/{zone}/{recordId}", "body": {"apikey": "{credentials.key}", "secretapikey": "{credentials.secret}"}}]
          },
          {
            "driver": "http-json1",
            "help_url": "https://my.vultr.com/settings/#settingsapi",
            "config_version": 1,
            "providers": {"Vultr": {"endpoint": "https://api.vultr.com/v2"}},
            "fields": {"token": {"label": "API token", "secret": true}},
            "headers": {"Authorization": "Bearer {credentials.token}"},
            "create": [{"method": "POST", "path": "/domains/{zone}/records", "body": {"type": "TXT", "name": "{relative}", "data": "\"{value}\"", "ttl": 300, "priority": 0}, "capture": {"recordId": "record.id"}}],
            "remove": [{"method": "DELETE", "path": "/domains/{zone}/records/{recordId}"}]
          },
          {
            "driver": "http-json1",
            "help_url": "https://cloud.linode.com/account/api/tokens",
            "config_version": 1,
            "providers": {"Linode": {"endpoint": "https://api.linode.com/v4"}},
            "fields": {"token": {"label": "API token", "secret": true}},
            "headers": {"Authorization": "Bearer {credentials.token}"},
            "prepare": [{"method": "GET", "path": "/domains", "expect": ["results", 1], "capture": {"zoneId": "data.0.id"}}],
            "create": [{"method": "POST", "path": "/domains/{zoneId}/records", "body": {"type": "TXT", "name": "{relative}", "target": "{value}", "ttl_sec": 3600}, "capture": {"recordId": "id"}}],
            "remove": [{"method": "DELETE", "path": "/domains/{zoneId}/records/{recordId}"}]
          },
          {
            "driver": "http-json1",
            "help_url": "https://developer.dnsimple.com/v2/",
            "config_version": 1,
            "providers": {"DNSimple": {"endpoint": "https://api.dnsimple.com/v2"}},
            "fields": {"token": {"label": "API token", "secret": true}},
            "headers": {"Authorization": "Bearer {credentials.token}"},
            "prepare": [{"method": "GET", "path": "/whoami", "capture": {"accountId": "data.account.id"}}],
            "create": [{"method": "POST", "path": "/{accountId}/zones/{zone}/records", "body": {"type": "TXT", "name": "{relative}", "content": "{value}", "ttl": 300}, "capture": {"recordId": "data.id"}}],
            "remove": [{"method": "DELETE", "path": "/{accountId}/zones/{zone}/records/{recordId}"}]
          },
          {
            "driver": "http-json1",
            "help_url": "https://support.hosting.ionos.com/articles/api-access-token",
            "config_version": 1,
            "providers": {"IONOS": {"endpoint": "https://api.hosting.ionos.com/dns/v1"}},
            "fields": {"token": {"label": "API key", "secret": true}},
            "headers": {"X-API-Key": "{credentials.token}"},
            "prepare": [{"method": "GET", "path": "/zones", "select": {"field": "name", "equals": "{zone}"}, "capture": {"zoneId": "id"}}],
            "create": [{"method": "POST", "path": "/zones/{zoneId}/records", "body": [{"type": "TXT", "name": "{relative}", "content": "{value}", "ttl": 60, "disabled": false}], "capture": {"recordId": "0.id"}}],
            "remove": [{"method": "DELETE", "path": "/zones/{zoneId}/records/{recordId}"}],
            "propagation_timeout": 900
          },
          {
            "driver": "http-json1",
            "help_url": "https://support.name.com/name-com-api/",
            "config_version": 1,
            "providers": {"Name.com": {"endpoint": "https://api.name.com/core/v1"}},
            "fields": {"username": {"label": "Username"}, "token": {"label": "API token", "secret": true}},
            "headers": {},
            "create": [{"method": "POST", "path": "/domains/{zone}/records", "body": {"type": "TXT", "host": "{relative}", "answer": "{value}", "ttl": 300}, "capture": {"recordId": "domain_record.id"}}],
            "remove": [{"method": "DELETE", "path": "/domains/{zone}/records/{recordId}"}],
            "auth": {"basic": "{credentials.username}:{credentials.token}"}
          },
          {
            "driver": "http-json1",
            "help_url": "https://eu.api.ovh.com/createToken/?POST=/domain/zone/*&DELETE=/domain/zone/*",
            "config_version": 1,
            "providers": {"OVHcloud": {"endpoint": "https://eu.api.ovh.com/1.0"}, "OVHcloud Canada": {"endpoint": "https://ca.api.ovh.com/1.0", "help_url": "https://ca.api.ovh.com/createToken/?POST=/domain/zone/*&DELETE=/domain/zone/*"}},
            "fields": {"applicationKey": {"label": "Application key"}, "applicationSecret": {"label": "Application secret", "secret": true}, "consumerKey": {"label": "Consumer key", "secret": true}},
            "headers": {},
            "auth": "ovh",
            "create": [{"method": "POST", "path": "/domain/zone/{zone}/record", "body": {"fieldType": "TXT", "subDomain": "{relative}", "target": "{value}", "ttl": 60}, "capture": {"recordId": "id"}}, {"method": "POST", "path": "/domain/zone/{zone}/refresh"}],
            "remove": [{"method": "DELETE", "path": "/domain/zone/{zone}/record/{recordId}"}, {"method": "POST", "path": "/domain/zone/{zone}/refresh"}]
          },
          {
            "driver": "http-json1",
            "help_url": "https://www.dynu.com/en-US/Account/APIKeys",
            "config_version": 1,
            "providers": {"Dynu": {"endpoint": "https://api.dynu.com/v2"}},
            "fields": {"key": {"label": "API key", "secret": true}},
            "headers": {"API-Key": "{credentials.key}"},
            "prepare": [{"method": "GET", "path": "/dns/getroot/{name}", "expect": ["statusCode", 200], "capture": {"zoneId": "id", "node": "node"}}],
            "create": [{"method": "POST", "path": "/dns/{zoneId}/record", "body": {"nodeName": "{node}", "recordType": "TXT", "textData": "{value}", "state": true}, "expect": ["statusCode", 200], "capture": {"recordId": "id"}}],
            "remove": [{"method": "POST", "path": "/dns/delete/{zoneId}/{recordId}", "expect": ["statusCode", 200]}]
          }
        ]
        """;

    private static readonly Lazy<IReadOnlyList<AcmeDnsRecipe>> LazyRecipes = new(LoadRecipes);
    private static readonly Lazy<IReadOnlyList<DnsProviderInfo>> LazyProviders = new(LoadProviders);

    public static IReadOnlyList<AcmeDnsRecipe> Recipes => LazyRecipes.Value;
    public static IReadOnlyList<DnsProviderInfo> Providers => LazyProviders.Value;

    public static AcmeDnsRecipe? FindRecipe(string provider, int configVersion) =>
        Providers.FirstOrDefault(p => p.Id == provider && p.ConfigVersion == configVersion) is { } info
            ? Recipes.FirstOrDefault(r => r.ConfigVersion == info.ConfigVersion
                && r.Providers.Any(p => p.Id == provider))
            : null;

    /// <summary>Ports validateRecipe from src/acmeDns.ts. Throws on an invalid recipe.</summary>
    public static AcmeDnsRecipe ParseRecipe(JsonNode? raw)
    {
        if (raw is not JsonObject obj)
            throw new FormatException("Invalid DNS provider catalog");
        var driver = String(obj, "driver") ?? "";
        if (driver != "http-json1")
            throw new FormatException("Unsupported DNS recipe driver");
        var version = Int(obj, "config_version");
        if (version < 1)
            throw new FormatException("Invalid DNS recipe");
        var fields = ParseFields(obj["fields"] as JsonObject ?? throw new FormatException("Invalid DNS recipe"));
        var headers = ParseHeaders(obj["headers"] as JsonObject ?? throw new FormatException("Invalid DNS recipe"));
        var providers = ParseProviders(obj["providers"] as JsonObject ?? throw new FormatException("Invalid DNS provider catalog"));
        var create = ParseSteps(obj["create"] as JsonArray ?? throw new FormatException("Invalid DNS recipe"));
        var remove = ParseSteps(obj["remove"] as JsonArray ?? throw new FormatException("Invalid DNS recipe"));
        if (create.Count == 0 || remove.Count == 0)
            throw new FormatException("Invalid DNS recipe");
        var prepare = obj["prepare"] is JsonArray prepareArray ? ParseSteps(prepareArray) : [];

        string? auth = null, basicAuth = null;
        if (obj["auth"] is JsonValue authValue)
        {
            if (!authValue.TryGetValue<string>(out var authText) || authText != "ovh")
                throw new FormatException("Invalid DNS authentication");
            auth = authText;
        }
        else if (obj["auth"] is JsonObject authObject
            && authObject.TryGetPropertyValue("basic", out var nestedBasic)
            && nestedBasic is JsonValue nestedValue
            && nestedValue.TryGetValue<string>(out var nestedText))
        {
            auth = "basic";
            basicAuth = nestedText;
        }
        else if (obj["auth"] is not null)
            throw new FormatException("Invalid DNS authentication");

        int? propagation = null;
        if (obj["propagation_timeout"] is JsonValue propValue && propValue.TryGetValue<int>(out var prop))
        {
            if (prop <= 0)
                throw new FormatException("Invalid DNS propagation timeout");
            propagation = prop;
        }
        else if (obj["propagation_timeout"] is not null)
            throw new FormatException("Invalid DNS propagation timeout");

        return new AcmeDnsRecipe(
            driver, version, fields, providers, auth, basicAuth, propagation, headers,
            prepare, create, remove, String(obj, "help_url"));
    }

    private static IReadOnlyList<AcmeDnsRecipe> LoadRecipes()
    {
        using var doc = JsonDocument.Parse(BuiltInJson);
        var result = new List<AcmeDnsRecipe>();
        foreach (var element in doc.RootElement.EnumerateArray())
        {
            try { result.Add(ParseRecipe(JsonNode.Parse(element.GetRawText()))); }
            catch (FormatException) { /* a broken recipe must not prevent other providers from working */ }
        }
        return result;
    }

    private static IReadOnlyList<DnsProviderInfo> LoadProviders()
    {
        var result = new List<DnsProviderInfo>();
        foreach (var recipe in Recipes)
        {
            foreach (var entry in recipe.Providers)
            {
                if (!Uri.TryCreate(entry.Endpoint, UriKind.Absolute, out var uri) || uri.Scheme != "https")
                    continue;
                if (result.Any(p => p.Id == entry.Id))
                    continue;
                result.Add(new DnsProviderInfo(
                    entry.Id,
                    entry.Label ?? entry.Id,
                    recipe.ConfigVersion,
                    recipe.Fields,
                    entry.Enabled,
                    entry.HelpUrl ?? recipe.HelpUrl));
            }
        }
        return result.OrderBy(p => p.Label, StringComparer.Ordinal).ToList();
    }

    private static IReadOnlyDictionary<string, DnsFieldInfo> ParseFields(JsonObject obj)
    {
        var fields = new Dictionary<string, DnsFieldInfo>(StringComparer.Ordinal);
        foreach (var (name, node) in obj)
        {
            if (node is not JsonObject field)
                throw new FormatException("Invalid DNS field");
            var label = field["label"] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
            var secret = field["secret"] is JsonValue s && s.TryGetValue<bool>(out var isSecret) && isSecret;
            fields[name] = new DnsFieldInfo(label, secret);
        }
        return fields;
    }

    private static IReadOnlyDictionary<string, string> ParseHeaders(JsonObject obj)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, node) in obj)
        {
            if (node is not JsonValue v || !v.TryGetValue<string>(out var text))
                throw new FormatException("Invalid DNS recipe");
            headers[name] = text;
        }
        return headers;
    }

    private static IReadOnlyList<DnsProviderEntry> ParseProviders(JsonObject obj)
    {
        var entries = new List<DnsProviderEntry>();
        foreach (var (name, node) in obj)
        {
            if (node is not JsonObject entry)
                throw new FormatException("Invalid DNS provider catalog");
            var endpoint = String(entry, "endpoint") ?? "";
            var label = String(entry, "label");
            var helpUrl = String(entry, "help_url");
            var enabled = entry["enabled"] is not JsonValue v || !v.TryGetValue<bool>(out var flag) || flag;
            entries.Add(new DnsProviderEntry(name, endpoint, label, enabled, helpUrl));
        }
        return entries;
    }

    private static IReadOnlyList<JsonObject> ParseSteps(JsonArray array)
    {
        var steps = new List<JsonObject>(array.Count);
        foreach (var node in array)
        {
            if (node is not JsonObject step)
                throw new FormatException("Invalid DNS request");
            var method = String(step, "method");
            var path = String(step, "path");
            if (method is not ("GET" or "POST" or "DELETE")
                || string.IsNullOrEmpty(path) || !path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal))
                throw new FormatException("Invalid DNS request");
            if (step["expect"] is JsonArray expect && expect.Count != 2)
                throw new FormatException("Invalid DNS request");
            if (step["select"] is JsonObject select
                && (String(select, "field") is null || String(select, "equals") is null))
                throw new FormatException("Invalid DNS request");
            if (step["capture"] is JsonObject capture
                && capture.Any(kv => kv.Value is not JsonValue v || !v.TryGetValue<string>(out _)))
                throw new FormatException("Invalid DNS request");
            steps.Add(step);
        }
        return steps;
    }

    private static string? String(JsonObject obj, string name) =>
        obj.TryGetPropertyValue(name, out var node) && node is JsonValue v && v.TryGetValue<string>(out var text)
            ? text : null;

    private static int Int(JsonObject obj, string name) =>
        obj.TryGetPropertyValue(name, out var node) && node is JsonValue v && v.TryGetValue<int>(out var number)
            ? number : 0;
}
