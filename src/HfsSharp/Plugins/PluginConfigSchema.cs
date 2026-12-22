using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Http;

namespace HfsSharp.Plugins;

public enum PluginConfigFieldType
{
    String,
    Number,
    Boolean,
    Select,
}

public sealed record PluginConfigOption
{
    public PluginConfigOption(string value, string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        Value = value;
        Label = string.IsNullOrEmpty(label) ? value : label;
    }

    public string Value { get; }
    public string Label { get; }
}

/// <summary>
/// Typed descriptor for one plugin configuration field, mirroring HFS plugin.js
/// <c>exports.config</c> entries (type, defaultValue, min/max, xs, unit,
/// helperText, options, frontend).
/// </summary>
public sealed record PluginConfigField
{
    public PluginConfigField(
        string key,
        PluginConfigFieldType type,
        JsonNode? defaultValue = null,
        string? label = null,
        string? helperText = null,
        string? unit = null,
        double? min = null,
        double? max = null,
        int? xs = null,
        bool frontend = false,
        IReadOnlyList<PluginConfigOption>? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (min is not null && max is not null && min > max)
            throw new ArgumentException("min cannot be greater than max.", nameof(min));
        if (type == PluginConfigFieldType.Select && (options is null || options.Count == 0))
            throw new ArgumentException("Select fields require at least one option.", nameof(options));

        Key = key;
        Type = type;
        DefaultValue = defaultValue?.DeepClone();
        Label = label;
        HelperText = helperText;
        Unit = unit;
        Min = min;
        Max = max;
        Xs = xs;
        Frontend = frontend;
        Options = options?.ToArray() ?? [];
        if (Options.Select(static option => option.Value)
            .Distinct(StringComparer.Ordinal).Count() != Options.Count)
            throw new ArgumentException("Select option values must be unique.", nameof(options));
    }

    public string Key { get; }
    public PluginConfigFieldType Type { get; }
    public JsonNode? DefaultValue { get; }
    public string? Label { get; }
    public string? HelperText { get; }
    public string? Unit { get; }
    public double? Min { get; }
    public double? Max { get; }
    public int? Xs { get; }
    public bool Frontend { get; }
    public IReadOnlyList<PluginConfigOption> Options { get; }

    /// <summary>Validates and normalizes a stored or incoming value; null falls back to the default.</summary>
    public JsonNode? Normalize(JsonNode? value)
    {
        if (value is null)
            return DefaultValue?.DeepClone();

        switch (Type)
        {
            case PluginConfigFieldType.String:
                if (value is JsonValue stringValue && stringValue.TryGetValue<string>(out var text))
                    return JsonValue.Create(text);
                break;

            case PluginConfigFieldType.Number:
                double number;
                if (value is JsonValue numericValue && TryGetNumber(numericValue, out var parsed))
                    number = parsed;
                else if (value is JsonValue numericText && numericText.TryGetValue<string>(out var raw)
                    && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedText))
                    number = parsedText;
                else
                    break;
                if (Min is not null && number < Min.Value || Max is not null && number > Max.Value)
                    throw new ArgumentException($"Value of '{Key}' is outside [{Min}, {Max}].");
                return JsonValue.Create(number);

            case PluginConfigFieldType.Boolean:
                if (value is JsonValue boolValue && boolValue.TryGetValue<bool>(out var flag))
                    return JsonValue.Create(flag);
                if (value is JsonValue boolText && boolText.TryGetValue<string>(out var rawBool)
                    && bool.TryParse(rawBool, out var parsedBool))
                    return JsonValue.Create(parsedBool);
                break;

            case PluginConfigFieldType.Select:
                if (value is JsonValue selectValue && selectValue.TryGetValue<string>(out var selected)
                    && Options.Any(option => string.Equals(option.Value, selected, StringComparison.Ordinal)))
                    return JsonValue.Create(selected);
                break;
        }
        throw new ArgumentException($"Invalid value for config field '{Key}' (expected {Type}).");
    }

    private static bool TryGetNumber(JsonValue value, out double number)
    {
        if (value.TryGetValue<double>(out number))
            return true;
        if (value.TryGetValue<decimal>(out var decimalValue))
        {
            number = (double)decimalValue;
            return true;
        }
        if (value.TryGetValue<int>(out var intValue))
        {
            number = intValue;
            return true;
        }
        if (value.TryGetValue<long>(out var longValue))
        {
            number = longValue;
            return true;
        }
        if (value.TryGetValue<JsonElement>(out var element) && element.TryGetDouble(out number))
            return true;
        return false;
    }

    public JsonObject ToJson(
        string pluginId,
        string languageCode,
        PluginTranslationCatalog? translations)
    {
        var json = new JsonObject { ["type"] = Type.ToString().ToLowerInvariant() };
        if (Label is not null)
            json["label"] = PluginTranslationCatalog.ResolveText(pluginId, Label, languageCode, translations);
        if (HelperText is not null)
            json["helperText"] = PluginTranslationCatalog.ResolveText(pluginId, HelperText, languageCode, translations);
        if (Unit is not null)
            json["unit"] = PluginTranslationCatalog.ResolveText(pluginId, Unit, languageCode, translations);
        if (DefaultValue is not null)
            json["defaultValue"] = DefaultValue.DeepClone();
        if (Min is not null)
            json["min"] = Min.Value;
        if (Max is not null)
            json["max"] = Max.Value;
        if (Xs is not null)
            json["xs"] = Xs.Value;
        if (Frontend)
            json["frontend"] = true;
        if (Options.Count > 0)
        {
            var options = new JsonArray();
            foreach (var option in Options)
            {
                options.Add((JsonNode?)new JsonObject
                {
                    ["value"] = option.Value,
                    ["label"] = PluginTranslationCatalog.ResolveText(pluginId, option.Label, languageCode, translations),
                });
            }
            json["options"] = options;
        }
        return json;
    }
}

/// <summary>Dialog layout metadata corresponding to HFS <c>exports.configDialog</c>.</summary>
public sealed record PluginConfigDialog
{
    public PluginConfigDialog(string? maxWidth = null, string? sxMaxWidth = null, string? title = null)
    {
        MaxWidth = maxWidth;
        SxMaxWidth = sxMaxWidth;
        Title = title;
    }

    public string? MaxWidth { get; }
    public string? SxMaxWidth { get; }
    public string? Title { get; }

    public JsonObject ToJson(
        string pluginId,
        string languageCode,
        PluginTranslationCatalog? translations)
    {
        var json = new JsonObject();
        if (MaxWidth is not null)
            json["maxWidth"] = MaxWidth;
        if (SxMaxWidth is not null)
            json["sx"] = new JsonObject { ["maxWidth"] = SxMaxWidth };
        if (Title is not null)
            json["title"] = PluginTranslationCatalog.ResolveText(pluginId, Title, languageCode, translations);
        return json;
    }
}

/// <summary>Ordered plugin configuration schema with defaults and validation.</summary>
public sealed record PluginConfigSchema
{
    public PluginConfigSchema(IReadOnlyList<PluginConfigField> fields, PluginConfigDialog? dialog = null)
    {
        ArgumentNullException.ThrowIfNull(fields);
        Fields = fields.ToArray();
        if (Fields.Select(static field => field.Key).Distinct(StringComparer.Ordinal).Count() != Fields.Count)
            throw new ArgumentException("Duplicate config field keys.", nameof(fields));
        Dialog = dialog ?? new PluginConfigDialog();
    }

    public IReadOnlyList<PluginConfigField> Fields { get; }
    public PluginConfigDialog Dialog { get; }

    public JsonObject GetDefaults()
    {
        var result = new JsonObject();
        foreach (var field in Fields)
            result[field.Key] = field.DefaultValue?.DeepClone();
        return result;
    }

    /// <summary>
    /// Returns a normalized config object with defaults applied. Unknown keys are
    /// ignored so old or foreign settings never break startup.
    /// </summary>
    public JsonObject ApplyDefaults(JsonObject? values)
    {
        var result = GetDefaults();
        if (values is null)
            return result;
        foreach (var field in Fields)
        {
            values.TryGetPropertyValue(field.Key, out var raw);
            result[field.Key] = field.Normalize(raw);
        }
        return result;
    }

    public JsonObject ToJson(
        string pluginId,
        string languageCode,
        PluginTranslationCatalog? translations)
    {
        var json = new JsonObject();
        foreach (var field in Fields)
            json[field.Key] = field.ToJson(pluginId, languageCode, translations);
        return json;
    }
}

/// <summary>Admin-visible metadata and configuration schema for a compiled-in plugin.</summary>
public interface IPluginDescriptor
{
    PluginDescriptor Descriptor { get; }
}

public sealed record PluginDescriptor
{
    public PluginDescriptor(
        PluginMetadata metadata,
        string? description = null,
        PluginConfigSchema? config = null)
    {
        Metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        Description = description ?? metadata.Description;
        Config = config;
    }

    public PluginMetadata Metadata { get; }
    public string? Description { get; }
    public PluginConfigSchema? Config { get; }

    /// <summary>
    /// Produces the HFS-compatible JSON shape for the admin page with labels and
    /// helper text resolved for the requested language.
    /// </summary>
    public JsonObject ToJson(string languageCode = "en", PluginTranslationCatalog? translations = null)
    {
        var json = new JsonObject
        {
            ["id"] = Metadata.Id,
            ["name"] = PluginTranslationCatalog.ResolveText(Metadata.Id, Metadata.Name, languageCode, translations),
            ["version"] = Metadata.Version,
            ["description"] = PluginTranslationCatalog.ResolveText(
                Metadata.Id, Description ?? "", languageCode, translations),
        };
        if (Config is not null)
        {
            json["config"] = Config.ToJson(Metadata.Id, languageCode, translations);
            json["configDialog"] = Config.Dialog.ToJson(Metadata.Id, languageCode, translations);
        }
        return json;
    }
}

/// <summary>
/// Per-plugin translation resources. Keys are stable identifiers or English source
/// strings (HFS style). Language lookup falls back from region to base language to
/// embedded English; admin bootstrap merges messages under <c>plugin.&lt;id&gt;.&lt;key&gt;</c>.
/// </summary>
public sealed class PluginTranslationCatalog
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Dictionary<string, Dictionary<string, string>>> _plugins =
        new(StringComparer.OrdinalIgnoreCase);
    private int _version;

    public int Version
    {
        get { lock (_sync) return _version; }
    }

    public void Register(
        string pluginId,
        string languageCode,
        IReadOnlyDictionary<string, string> messages)
    {
        ValidatePluginId(pluginId);
        var code = LanguageService.NormalizeCode(languageCode);
        if (code.Length == 0)
            throw new ArgumentException("Invalid language code.", nameof(languageCode));
        ArgumentNullException.ThrowIfNull(messages);

        lock (_sync)
        {
            if (!_plugins.TryGetValue(pluginId, out var byLanguage))
            {
                byLanguage = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
                _plugins[pluginId] = byLanguage;
            }
            byLanguage[code] = new Dictionary<string, string>(messages, StringComparer.Ordinal);
            _version++;
        }
    }

    public void Remove(string pluginId)
    {
        ValidatePluginId(pluginId);
        lock (_sync)
        {
            if (_plugins.Remove(pluginId))
                _version++;
        }
    }

    public string? TryTranslate(
        string pluginId,
        string languageCode,
        string key,
        IReadOnlyDictionary<string, string>? parameters = null)
    {
        if (string.IsNullOrEmpty(key))
            return null;
        Dictionary<string, Dictionary<string, string>>? byLanguage;
        lock (_sync)
            _plugins.TryGetValue(pluginId, out byLanguage);
        if (byLanguage is null)
            return null;

        foreach (var code in LanguageChain(languageCode))
        {
            if (byLanguage.TryGetValue(code, out var messages)
                && messages.TryGetValue(key, out var template))
                return Format(template, parameters);
        }
        return null;
    }

    public string Translate(
        string pluginId,
        string languageCode,
        string key,
        string? fallback = null,
        IReadOnlyDictionary<string, string>? parameters = null) =>
        TryTranslate(pluginId, languageCode, key, parameters) ?? fallback ?? key;

    /// <summary>Merges all plugin messages into a language pack's <c>translate</c> object.</summary>
    public void MergeInto(JsonObject languageData, string languageCode)
    {
        ArgumentNullException.ThrowIfNull(languageData);
        Dictionary<string, Dictionary<string, Dictionary<string, string>>> snapshot;
        lock (_sync)
            snapshot = _plugins.ToDictionary(
                static entry => entry.Key,
                static entry => entry.Value.ToDictionary(
                    static lang => lang.Key,
                    static lang => new Dictionary<string, string>(lang.Value, StringComparer.Ordinal)),
                StringComparer.OrdinalIgnoreCase);

        if (snapshot.Count == 0)
            return;
        if (languageData["translate"] is not JsonObject translate)
        {
            translate = new JsonObject();
            languageData["translate"] = translate;
        }
        foreach (var (pluginId, byLanguage) in snapshot)
        {
            var chain = LanguageChain(languageCode);
            for (var i = chain.Count - 1; i >= 0; i--)
            {
                if (!byLanguage.TryGetValue(chain[i], out var messages))
                    continue;
                foreach (var (key, value) in messages)
                    translate["plugin." + pluginId + "." + key] = value;
            }
        }
    }

    public static string ResolveText(
        string pluginId,
        string? keyOrText,
        string languageCode,
        PluginTranslationCatalog? translations) =>
        keyOrText is not null && translations is not null
            ? translations.Translate(pluginId, languageCode, keyOrText)
            : keyOrText ?? "";

    public static string Format(string template, IReadOnlyDictionary<string, string>? parameters)
    {
        if (parameters is null || parameters.Count == 0 || !template.Contains('{', StringComparison.Ordinal))
            return template;
        var result = template;
        foreach (var (key, value) in parameters)
            result = result.Replace("{" + key + "}", value, StringComparison.Ordinal);
        return result;
    }

    private static List<string> LanguageChain(string languageCode)
    {
        var normalized = LanguageService.NormalizeCode(languageCode);
        var chain = new List<string>(3);
        void Add(string code)
        {
            if (code.Length > 0 && !chain.Contains(code, StringComparer.Ordinal))
                chain.Add(code);
        }
        Add(normalized);
        var dash = normalized.IndexOf('-');
        if (dash > 0)
            Add(normalized[..dash]);
        const string embedded = "en";
        Add(embedded);
        return chain;
    }

    private static void ValidatePluginId(string pluginId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        if (!string.Equals(pluginId, pluginId.Trim(), StringComparison.Ordinal))
            throw new ArgumentException("Plugin id cannot have surrounding whitespace.", nameof(pluginId));
    }
}
