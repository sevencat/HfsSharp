using System.Text.Json;
using HfsSharp.Config;
using HfsSharp.Http;

namespace HfsSharp.Plugins;

/// <summary>Rendered uploader label for a file-details payload.</summary>
public sealed record UploaderDisplay(string Text, bool IconOnly, string Tooltip);

/// <summary>
/// Formats uploader information from UploadMeta with an UploadOwner fallback,
/// following the display modes of ref/plugins/list-uploader.
/// </summary>
public sealed class ListUploaderService
{
    private readonly Func<HfsConfig> _config;

    public ListUploaderService(Func<HfsConfig> config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    public string Display
    {
        get
        {
            var cfg = _config();
            if (!cfg.PluginsConfig.TryGetValue(ListUploaderPlugin.Id, out var element)
                || element.ValueKind != JsonValueKind.Object
                || !element.TryGetProperty("display", out var value)
                || value.ValueKind != JsonValueKind.String)
                return "ip+user";
            return value.GetString() switch
            {
                "ip" => "ip",
                "user" => "user",
                "ip+user" => "ip+user",
                "tooltip" => "tooltip",
                _ => "ip+user",
            };
        }
    }

    public UploaderDisplay? Build(UploadMeta? upload, UploadOwner? owner, bool isAdmin)
    {
        var username = upload?.Username ?? owner?.Username;
        var ip = isAdmin ? upload?.Ip ?? owner?.Ip : null;
        if (string.IsNullOrEmpty(username) && string.IsNullOrEmpty(ip))
            return null;

        var combined = !string.IsNullOrEmpty(ip) && !string.IsNullOrEmpty(username)
            ? ip + " (" + username + ")"
            : ip ?? username ?? "";
        if (combined.Length == 0)
            return null;

        return Display switch
        {
            "ip" => string.IsNullOrEmpty(ip) ? null : new UploaderDisplay(ip!, false, "Uploader"),
            "user" => string.IsNullOrEmpty(username) ? null : new UploaderDisplay(username!, false, "Uploader"),
            "tooltip" => new UploaderDisplay(combined, true, "Uploader " + combined),
            _ => new UploaderDisplay(combined, false, "Uploader"),
        };
    }
}
