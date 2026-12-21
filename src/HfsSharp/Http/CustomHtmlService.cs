using System.Text;
using System.Text.RegularExpressions;
using HfsSharp.Config;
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

    public CustomHtmlService(HfsStore store, HfsConfigService config)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    public bool Enabled => !_config.Current.DisableCustomHtml;

    public string GetText() => _store.GetString(HfsKeys.CustomHtmlKey) ?? "";

    public string GetSection(string name) =>
        Enabled && KnownSections.Contains(name) ? GetSections().GetValueOrDefault(name, "") : "";

    public Dictionary<string, string> GetSections()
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

    public Dictionary<string, string> GetActiveSections() => Enabled ? GetSections() : EmptySections();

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
