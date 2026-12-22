using System.Text;
using System.Text.RegularExpressions;
using HfsSharp.Config;
using HfsSharp.Plugins;
using HfsSharp.Storage;

namespace HfsSharp.Http;

/// <summary>
/// Stores the custom.html sections in BLite using HFS's INI-like text format.
/// </summary>
public sealed class CustomHtmlService
{
    public static readonly IReadOnlyList<string> SectionNames =
    [
        "style", "script", "beforeHeader", "afterHeader", "afterMenuBar",
        "footer", "top", "bottom", "afterEntryName", "beforeLogin", "unauthorized",
        "htmlHead", "userPanelAfterInfo", "afterList", "beforeOptions", "afterOptions",
        "basicHeader", "basicFooter", "401", "403", "404", "429", "500", "503",
    ];

    private static readonly HashSet<string> KnownSections = new(SectionNames, StringComparer.Ordinal);

    private static readonly Regex SectionRegex = new(@"^\[([^\]]+)\] *$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private readonly HfsStore _store;
    private readonly HfsConfigService _config;
    private readonly PluginExtensionRegistry? _plugins;

    public CustomHtmlService(
        HfsStore store,
        HfsConfigService config,
        PluginExtensionRegistry? plugins = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _plugins = plugins;
    }

    public bool Enabled => !_config.Current.DisableCustomHtml;

    public string GetText() => _store.GetString(HfsKeys.CustomHtmlKey) ?? "";

    /// <summary>
    /// HFS semantics: plugin sections are appended even when the user's
    /// custom.html is disabled; only the core section is suppressed.
    /// </summary>
    public string GetSection(string name)
    {
        var core = Enabled && KnownSections.Contains(name)
            ? GetSectionsCore().GetValueOrDefault(name, "")
            : "";
        return AppendPluginSections(core, name);
    }

    public Dictionary<string, string> GetSections()
    {
        var result = Enabled ? GetSectionsCore() : EmptySections();
        foreach (var name in _plugins?.CustomHtmlSectionNames ?? [])
        {
            var extras = _plugins!.GetCustomHtmlSections(name);
            if (extras.Count == 0)
                continue;
            result.TryGetValue(name, out var core);
            result[name] = AppendPluginSections(core ?? "", name);
        }
        return result;
    }

    private Dictionary<string, string> GetSectionsCore()
    {
        var result = EmptySections();
        var text = GetText();
        if (text.Length == 0)
            return result;

        string? name = "top";
        var last = 0;
        foreach (Match match in SectionRegex.Matches(text))
        {
            var content = text[last..match.Index].Trim();
            if (content.Length > 0 && name is not null)
                result[name] = content;

            var section = match.Groups[1].Value;
            name = KnownSections.Contains(section) ? section : null;
            last = match.Index + match.Length;
        }
        var tail = text[last..].Trim();
        if (tail.Length > 0 && name is not null)
            result[name] = tail;
        return result;
    }

    public Dictionary<string, string> GetActiveSections() => GetSections();

    private string AppendPluginSections(string core, string sectionName)
    {
        if (_plugins is null)
            return core;
        var extras = _plugins.GetCustomHtmlSections(sectionName);
        return extras.Count == 0
            ? core
            : core + (core.Length > 0 ? "\n" : "") + string.Join("\n", extras);
    }

    public void SaveSections(IReadOnlyDictionary<string, string> sections)
    {
        var text = new StringBuilder();
        foreach (var (name, value) in sections)
        {
            if (!KnownSections.Contains(name) || string.IsNullOrWhiteSpace(value))
                continue;
            text.Append('[').Append(name).Append("]\n")
                .Append(value.Trim()).Append("\n\n");
        }
        _store.SetString(HfsKeys.CustomHtmlKey, text.ToString());
    }

    private static Dictionary<string, string> EmptySections() =>
        SectionNames.ToDictionary(name => name, _ => "", StringComparer.Ordinal);
}
