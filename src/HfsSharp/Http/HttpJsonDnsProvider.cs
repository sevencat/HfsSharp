using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HfsSharp.Http;

/// <summary>Template expansion and dotted-path lookup for http-json1 DNS recipes.</summary>
public static class AcmeDnsTemplate
{
    private static readonly Regex Variable = new(@"\{([\w.]+)\}", RegexOptions.CultureInvariant);
    private static readonly Regex WholeVariable = new(@"^\{([\w.]+)\}$", RegexOptions.CultureInvariant);

    public static JsonNode? Property(JsonNode? root, string path)
    {
        var current = root;
        foreach (var key in path.Length == 0 ? [] : path.Split('.'))
        {
            if (current is JsonObject obj)
            {
                if (!obj.TryGetPropertyValue(key, out current))
                    throw new FormatException("Missing DNS API response field");
            }
            else if (current is JsonArray array
                && int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                && index >= 0 && index < array.Count)
            {
                current = array[index];
            }
            else throw new FormatException("Missing DNS API response field");
        }
        return current;
    }

    public static JsonNode? Expand(JsonNode? value, IReadOnlyDictionary<string, JsonNode?> variables, bool url = false)
    {
        if (value is JsonValue scalar)
        {
            if (scalar.TryGetValue<string>(out var text))
            {
                var whole = WholeVariable.Match(text);
                if (whole.Success && !url)
                    return Lookup(variables, whole.Groups[1].Value)?.DeepClone();
                return JsonValue.Create(Variable.Replace(text, match =>
                {
                    var resolved = Lookup(variables, match.Groups[1].Value);
                    if (resolved is not JsonValue scalarValue)
                        throw new FormatException("Invalid DNS request parameter");
                    var raw = scalarValue.TryGetValue<string>(out var textValue)
                        ? textValue
                        : resolved.ToJsonString().Trim('"');
                    return url ? Uri.EscapeDataString(raw) : raw;
                }));
            }
            return scalar.DeepClone();
        }
        if (value is JsonArray array)
        {
            var result = new JsonArray();
            foreach (var item in array)
                result.Add((JsonNode?)Expand(item, variables));
            return result;
        }
        if (value is JsonObject obj)
        {
            var result = new JsonObject();
            foreach (var (key, child) in obj)
                result[key] = Expand(child, variables);
            return result;
        }
        return null;
    }

    private static JsonNode? Lookup(IReadOnlyDictionary<string, JsonNode?> variables, string path)
    {
        if (variables.TryGetValue(path, out var value))
            return value;
        var dot = path.IndexOf('.');
        if (dot > 0 && variables.TryGetValue(path[..dot], out var root))
            return Property(root, path[(dot + 1)..]);
        throw new FormatException("Invalid DNS request parameter");
    }
}

/// <summary>
/// Executes HFS's http-json1 DNS recipe (headers/auth/prepare/create/remove/expect/capture)
/// using AOT-safe JsonNode and HttpClient APIs. Ported from src/acmeDns.ts.
/// </summary>
public sealed class HttpJsonDnsProvider : IDisposable
{
    private static readonly Regex UrlCredentials = new(
        @"^([a-zA-Z][a-zA-Z0-9+.-]*://)([^/@\s]*@)",
        RegexOptions.CultureInvariant);
    private const int MaxResponseBytes = 1024 * 1024;

    private readonly AcmeDnsRecipe _recipe;
    private readonly string _endpoint;
    private readonly Uri _endpointUri;
    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    public HttpJsonDnsProvider(
        AcmeDnsRecipe recipe,
        string endpoint,
        HttpClient? httpClient = null)
    {
        _recipe = recipe ?? throw new ArgumentNullException(nameof(recipe));
        _endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != "https")
            throw new ArgumentException("Unsupported DNS API endpoint", nameof(endpoint));
        _endpointUri = uri;
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsClient = false;
        }
        else
        {
            _http = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(10),
            })
            {
                Timeout = TimeSpan.FromSeconds(20),
            };
            _ownsClient = true;
        }
    }

    public int? PropagationTimeout => _recipe.PropagationTimeout;

    public void Dispose()
    {
        if (_ownsClient)
            _http.Dispose();
    }

    /// <summary>Creates the TXT record and returns a cleanup delegate deleting it.</summary>
    public async Task<Func<CancellationToken, Task>> PresentAsync(
        DnsChallengeRecord record,
        IReadOnlyDictionary<string, string> credentials,
        CancellationToken cancellationToken = default)
    {
        var credentialsNode = new JsonObject();
        foreach (var (key, value) in credentials)
            credentialsNode[key] = value;
        var vars = new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
        {
            ["credentials"] = credentialsNode,
            ["name"] = JsonValue.Create(record.Name),
            ["zone"] = JsonValue.Create(record.Zone),
            ["relative"] = JsonValue.Create(record.Relative),
            ["value"] = JsonValue.Create(record.Value),
        };
        var offsetMs = 0L;
        if (_recipe.Auth == "ovh")
        {
            var timeStep = new JsonObject
            {
                ["method"] = "GET",
                ["path"] = "/auth/time",
                ["capture"] = new JsonObject { ["serverTime"] = "" },
            };
            await RunAsync([timeStep], vars, credentials, 0, authenticate: false, cancellationToken)
                .ConfigureAwait(false);
            if (vars["serverTime"] is not JsonValue timeValue || !timeValue.TryGetValue<long>(out var serverTime))
                throw new InvalidOperationException("Invalid DNS API server time");
            offsetMs = serverTime * 1000 - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        await RunAsync(_recipe.Prepare, vars, credentials, offsetMs, true, cancellationToken).ConfigureAwait(false);
        try
        {
            await RunAsync(_recipe.Create, vars, credentials, offsetMs, true, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (vars.ContainsKey("recordId"))
            {
                try { await RunAsync(_recipe.Remove, vars, credentials, offsetMs, true, CancellationToken.None).ConfigureAwait(false); }
                catch { throw new InvalidOperationException("DNS creation and cleanup failed; check the challenge TXT record"); }
            }
            throw;
        }
        return ct => RunAsync(_recipe.Remove, vars, credentials, offsetMs, true, ct);
    }

    private async Task RunAsync(
        IReadOnlyList<JsonObject> steps,
        Dictionary<string, JsonNode?> vars,
        IReadOnlyDictionary<string, string> credentials,
        long ovhOffsetMs,
        bool authenticate,
        CancellationToken cancellationToken)
    {
        foreach (var step in steps)
        {
            var method = step["method"]!.GetValue<string>();
            var path = step["path"]!.GetValue<string>();
            var expandedPath = AcmeDnsTemplate.Expand(step["path"], vars, url: true)!.GetValue<string>();
            var uri = new Uri(_endpoint.TrimEnd('/') + expandedPath);
            if (uri.Scheme != "https"
                || !string.Equals(uri.GetLeftPart(UriPartial.Authority), _endpointUri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)
                || !string.IsNullOrEmpty(uri.UserInfo))
                throw new InvalidOperationException("Invalid DNS API URL");

            var body = step["body"] is null ? null : AcmeDnsTemplate.Expand(step["body"], vars)?.ToJsonString();
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["content-type"] = "application/json",
            };
            foreach (var (key, value) in _recipe.Headers)
            {
                var expanded = AcmeDnsTemplate.Expand(value, vars) as JsonValue;
                if (expanded is not null)
                    headers[key] = expanded.ToJsonString().Trim('"');
            }

            if (authenticate && _recipe.Auth is not null)
            {
                if (_recipe.Auth == "ovh")
                {
                    var timestamp = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + ovhOffsetMs) / 1000;
                    var signature = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(string.Join('+',
                        credentials.GetValueOrDefault("applicationKey", ""),
                        credentials.GetValueOrDefault("consumerKey", ""),
                        method,
                        uri.AbsoluteUri,
                        body ?? "",
                        timestamp.ToString(CultureInfo.InvariantCulture))))).ToLowerInvariant();
                    headers["X-Ovh-Application"] = credentials.GetValueOrDefault("applicationKey", "");
                    headers["X-Ovh-Consumer"] = credentials.GetValueOrDefault("consumerKey", "");
                    headers["X-Ovh-Timestamp"] = timestamp.ToString(CultureInfo.InvariantCulture);
                    headers["X-Ovh-Signature"] = "$1$" + signature;
                }
                else if (_recipe.BasicAuth is not null)
                {
                    var basic = AcmeDnsTemplate.Expand(_recipe.BasicAuth, vars) as JsonValue;
                    var basicText = basic?.ToJsonString().Trim('"') ?? "";
                    headers["Authorization"] = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(basicText));
                }
            }

            using var request = new HttpRequestMessage(new HttpMethod(method), uri);
            foreach (var (key, value) in headers)
                request.Headers.TryAddWithoutValidation(key, value);
            if (body is not null)
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");

            string text;
            int status;
            try
            {
                using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                status = (int)response.StatusCode;
                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var memory = new MemoryStream();
                var buffer = new byte[8192];
                int read;
                while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    memory.Write(buffer, 0, read);
                    if (memory.Length > MaxResponseBytes)
                        throw new InvalidOperationException("DNS API response exceeds 1 MB");
                }
                text = Encoding.UTF8.GetString(memory.ToArray());
            }
            catch (HttpRequestException ex)
            {
                throw new InvalidOperationException(Redact("DNS API connection failed (" + ex.Message + ")", credentials), ex);
            }

            if (status < 200 || status >= 300)
            {
                var detail = "";
                if (_recipe.Auth == "ovh" && !string.IsNullOrWhiteSpace(text))
                {
                    try
                    {
                        var error = JsonNode.Parse(text) as JsonObject;
                        var code = error?["errorCode"]?.ToString() ?? "";
                        var msg = error?["message"]?.ToString() ?? "";
                        detail = string.Join(": ", new[] { code, msg }.Where(x => x.Length > 0));
                        detail = Redact(detail, credentials);
                        if (detail.Length > 500)
                            detail = detail[..500];
                    }
                    catch { /* non-JSON errors still report the HTTP status */ }
                }
                var message = $"DNS API returned HTTP {status.ToString(CultureInfo.InvariantCulture)} ({method} {uri.Host} {path})"
                    + (detail.Length > 0 ? ": " + detail : "");
                throw new InvalidOperationException(Redact(message, credentials));
            }

            JsonNode? data;
            try { data = text.Length == 0 ? null : JsonNode.Parse(text); }
            catch (System.Text.Json.JsonException)
            {
                throw new InvalidOperationException(Redact("DNS API returned invalid JSON", credentials));
            }

            if (step["select"] is JsonObject select)
            {
                if (data is not JsonArray list)
                    throw new InvalidOperationException("Invalid DNS list response");
                var field = select["field"]!.GetValue<string>();
                var equals = AcmeDnsTemplate.Expand(select["equals"], vars);
                var matches = list.Where(item =>
                    JsonNode.DeepEquals(AcmeDnsTemplate.Property(item, field), equals)).ToList();
                if (matches.Count != 1)
                    throw new InvalidOperationException("DNS zone missing or ambiguous");
                data = matches[0];
            }

            if (step["expect"] is JsonArray expect)
            {
                var actual = AcmeDnsTemplate.Property(data, expect[0]!.GetValue<string>());
                if (!JsonNode.DeepEquals(actual, expect[1]))
                    throw new InvalidOperationException("DNS API rejected the request");
            }

            if (step["capture"] is JsonObject capture)
            {
                foreach (var (key, pathNode) in capture)
                    vars[key] = AcmeDnsTemplate.Property(data, pathNode!.GetValue<string>())?.DeepClone();
            }
        }
    }

    private static string Redact(string message, IReadOnlyDictionary<string, string> credentials)
    {
        var result = UrlCredentials.Replace(message, "$1[redacted]@");
        foreach (var secret in credentials.Values.Where(x => x.Length >= 2).OrderByDescending(x => x.Length))
            result = result.Replace(secret, "[redacted]", StringComparison.Ordinal);
        return result;
    }
}
