using System.Text.RegularExpressions;
using HfsSharp.Config;
using Microsoft.AspNetCore.StaticFiles;

namespace HfsSharp.Foundation;

/// <summary>MIME type lookup with the `mime` configuration overrides and active-content classification.</summary>
public static class MimeTypes
{
    public const string MimeAuto = "auto";

    private static readonly FileExtensionContentTypeProvider Provider = new();
    private static readonly Regex ActiveContentRegex = new(
        @"^(?:text/html|(?:application|text)/xml|[^/\s]+/[^/\s]*\+xml)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string Lookup(string filePath)
    {
        if (string.IsNullOrEmpty(filePath))
            return "";
        return Provider.TryGetContentType(filePath, out var contentType) ? contentType : "";
    }

    public static string Resolve(string filePath, string? explicitMime = null, MimeConfig? config = null)
    {
        var fileName = Path.GetFileName(filePath);
        if (explicitMime is null && config is not null)
            explicitMime = config.Lookup(fileName);
        if (explicitMime is null || string.Equals(explicitMime, MimeAuto, StringComparison.Ordinal))
            return Lookup(filePath);
        return explicitMime;
    }

    public static bool IsActiveContentMime(string? mime)
    {
        if (string.IsNullOrEmpty(mime))
            return false;
        var type = mime.Split(';', 2)[0].Trim();
        return ActiveContentRegex.IsMatch(type);
    }
}

/// <summary>Compiled form of the `mime` configuration map (file mask -> MIME type).</summary>
public sealed class MimeConfig
{
    private readonly List<(GlobMatcher Matcher, string Value)> _entries;

    public MimeConfig(IEnumerable<KeyValuePair<string, string>>? entries = null)
    {
        _entries = [];
        if (entries is null)
            return;
        foreach (var (mask, value) in entries)
        {
            if (string.IsNullOrEmpty(mask))
                continue;
            _entries.Add((GlobMatcher.Compile(mask), value));
        }
    }

    public static MimeConfig FromConfig(HfsConfig config) => new(config.Mime);

    public string? Lookup(string fileName)
    {
        foreach (var (matcher, value) in _entries)
            if (matcher.IsMatch(fileName))
                return value;
        return null;
    }
}
