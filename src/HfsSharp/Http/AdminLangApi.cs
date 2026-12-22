using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HfsSharp.Foundation;
using HfsSharp.Plugins;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>
/// Language packs stored in BLite with HFS code/filename compatibility.
/// Admin language data is cached and invalidated on upload/delete.
/// </summary>
public sealed class LanguageService
{
    private const string UserPrefix = HfsKeys.LangPrefix + "user:";
    private const string AdminPrefix = HfsKeys.LangPrefix + "admin:";
    private const string EmbeddedLanguage = "en";

    private static readonly Regex CodeRegex = new(
        @"^[a-z]{2,3}(-[a-z0-9]{2,8})*$",
        RegexOptions.CultureInvariant);

    private readonly HfsStore _store;
    private readonly PluginTranslationCatalog? _pluginTranslations;
    private readonly ConcurrentDictionary<string, (int Version, JsonObject Data)> _adminCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (int Version, JsonObject Data)> _userCache = new(StringComparer.Ordinal);

    public LanguageService(HfsStore store, PluginTranslationCatalog? pluginTranslations = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _pluginTranslations = pluginTranslations;
    }

    public static string NormalizeCode(string code)
    {
        var normalized = (code ?? "").ToLowerInvariant().Split(';', 2)[0].Trim();
        return CodeRegex.IsMatch(normalized) ? normalized : "";
    }

    public static string File2Code(string name, bool admin)
    {
        var prefix = admin ? "hfs-admin-lang-" : "hfs-lang-";
        var result = name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? name[prefix.Length..] : name;
        if (result.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            result = result[..^5];
        return result.ToLowerInvariant();
    }

    public static string Code2File(string code, bool admin) =>
        (admin ? "hfs-admin-lang-" : "hfs-lang-") + NormalizeCode(code) + ".json";

    public static void ValidateCode(string code)
    {
        if (NormalizeCode(code) != code.ToLowerInvariant())
            throw new ApiException(HfsUris.HttpBadRequest, "bad code/filename");
    }

    public IEnumerable<JsonObject> List()
    {
        foreach (var admin in new[] { false, true })
        {
            var prefix = admin ? AdminPrefix : UserPrefix;
            foreach (var key in _store.ScanKeys(prefix).OrderBy(x => x, StringComparer.Ordinal))
            {
                var code = key[prefix.Length..];
                var data = TryParse(_store.GetString(key));
                if (data is not null)
                    yield return ToEntry(data, code, admin, embedded: false);
            }
            yield return ToEntry(EmbeddedData(), EmbeddedLanguage, admin, embedded: true);
        }
    }

    public void Add(string fileNameOrCode, string content)
    {
        var admin = fileNameOrCode.StartsWith("hfs-admin-lang-", StringComparison.OrdinalIgnoreCase);
        var code = File2Code(fileNameOrCode, admin);
        ValidateCode(code);
        var data = TryParse(content)
            ?? throw new ApiException(HfsUris.HttpNotAcceptable, "bad content for file " + Code2File(code, admin));
        if (data["translate"] is not JsonObject)
            throw new ApiException(HfsUris.HttpNotAcceptable, "bad content for file " + Code2File(code, admin));

        _store.SetString((admin ? AdminPrefix : UserPrefix) + code, content);
        if (admin)
            InvalidateAdminLang(code);
        else
            InvalidateUserLang(code);
    }

    public void Delete(string code, bool admin)
    {
        ValidateCode(code);
        var normalized = NormalizeCode(code);
        var key = (admin ? AdminPrefix : UserPrefix) + normalized;
        if (!_store.Exists(key))
            throw new ApiException(HfsUris.HttpServerError);
        _store.Delete(key);
        if (admin)
            InvalidateAdminLang(normalized);
        else
            InvalidateUserLang(normalized);
    }

    public JsonObject GetAdminLangData(string code) =>
        GetCachedLangData(_adminCache, AdminPrefix, code);

    public JsonObject GetUserLangData(string code) =>
        GetCachedLangData(_userCache, UserPrefix, code);

    private JsonObject GetCachedLangData(
        ConcurrentDictionary<string, (int Version, JsonObject Data)> cache,
        string prefix,
        string code)
    {
        var normalized = NormalizeCode(code);
        if (normalized.Length == 0)
            normalized = EmbeddedLanguage;
        var version = _pluginTranslations?.Version ?? 0;
        if (cache.TryGetValue(normalized, out var cached) && cached.Version == version)
            return (JsonObject)cached.Data.DeepClone();
        var data = TryParse(_store.GetString(prefix + normalized)) ?? EmbeddedData();
        _pluginTranslations?.MergeInto(data, normalized);
        var stored = (JsonObject)data.DeepClone();
        cache[normalized] = (version, stored);
        return (JsonObject)stored.DeepClone();
    }

    public void InvalidateAdminLang(string code) =>
        _adminCache.TryRemove(NormalizeCode(code), out _);

    public void InvalidateUserLang(string code) =>
        _userCache.TryRemove(NormalizeCode(code), out _);

    private static JsonObject? TryParse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        try { return JsonNode.Parse(text) as JsonObject; }
        catch { return null; }
    }

    private static JsonObject EmbeddedData() => new()
    {
        ["name"] = "English",
        ["translate"] = new JsonObject(),
    };

    private static JsonObject ToEntry(JsonObject data, string code, bool admin, bool embedded)
    {
        var result = (JsonObject)data.DeepClone();
        result.Remove("translate");
        result["code"] = code;
        result["admin"] = admin;
        result["embedded"] = embedded;
        return result;
    }
}

/// <summary>Admin APIs for language pack listing, upload and deletion.</summary>
public sealed class AdminLangApi
{
    private readonly LanguageService _languages;

    public AdminLangApi(LanguageService languages) =>
        _languages = languages ?? throw new ArgumentNullException(nameof(languages));

    public void Register(ApiDispatcher api)
    {
        ArgumentNullException.ThrowIfNull(api);
        api.RegisterSse<JsonObject>("get_langs", (_, _, _) =>
        {
            var list = new SendList<JsonObject>(new SendListOptions<JsonObject>
            {
                BufferTime = TimeSpan.FromMilliseconds(10),
                DoAtStart = target =>
                {
                    foreach (var entry in _languages.List())
                        target.Add(entry);
                    target.Ready();
                    target.Close();
                },
            });
            return list;
        }, admin: true);
        api.RegisterAdminJson("add_langs", AddLangsAsync);
        api.RegisterAdminJson("del_lang", DeleteLangAsync);
    }

    private Task<JsonNode?> AddLangsAsync(HttpContext context, HfsRequestState state, JsonObject p)
    {
        ApiParams.AssertTypes(p, "object", "langs");
        if (p["langs"] is not JsonObject langs)
            throw new ApiException(HfsUris.HttpBadRequest, "bad langs");
        var pending = new List<(string Name, string Content)>();
        foreach (var (name, node) in langs)
        {
            if (node is not JsonValue value || !value.TryGetValue<string>(out var content))
                throw new ApiException(HfsUris.HttpNotAcceptable, "bad content for file " + name);
            pending.Add((name, content));
        }
        foreach (var (name, content) in pending)
            _languages.Add(name, content);
        return Task.FromResult<JsonNode?>(new JsonObject());
    }

    private Task<JsonNode?> DeleteLangAsync(HttpContext context, HfsRequestState state, JsonObject p)
    {
        ApiParams.AssertTypes(p, "string", "code");
        ApiParams.AssertTypes(p, "boolean_undefined", "admin");
        _languages.Delete(ApiParams.String(p, "code"), ApiParams.Bool(p, "admin"));
        return Task.FromResult<JsonNode?>(new JsonObject());
    }
}
