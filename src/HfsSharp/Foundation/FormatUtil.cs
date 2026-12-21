using System.Globalization;
using System.Text;

namespace HfsSharp.Foundation;

/// <summary>Formatting helpers ported from HFS's cross.ts (formatBytes, formatTimestamp, ...).</summary>
public static class FormatUtil
{
    private static readonly string[] Multipliers = ["", "K", "M", "G", "T"];

    /// <summary>Default k for <see cref="FormatBytes"/>; HFS sets 1000 unless size_1024 is enabled.</summary>
    public static double DefaultK { get; set; } = 1024;

    public static string FormatBytes(double n, string post = "B", double? k = null, int? digits = null, string sep = " ")
    {
        if (double.IsNaN(n) || n < 0)
            return "";
        var divisor = k is null or 0 ? DefaultK : k.Value;
        if (divisor <= 1)
            divisor = 1024;
        var i = 0;
        if (n > 0)
        {
            var ratio = Math.Log2(n) / Math.Log2(divisor);
            if (double.IsFinite(ratio))
                i = (int)Math.Min(Multipliers.Length - 1, Math.Floor(ratio));
            else if (double.IsPositiveInfinity(ratio))
                i = Multipliers.Length - 1;
            if (i < 0)
                i = 0;
        }

        var scaled = n / Math.Pow(divisor, i);
        string numberText;
        if (i > 0 && digits.HasValue)
        {
            numberText = scaled.ToString("F" + Math.Clamp(digits.Value, 0, 15), CultureInfo.InvariantCulture);
        }
        else
        {
            var decimals = digits ?? (scaled >= 100 ? 0 : 1);
            if (double.IsInfinity(scaled))
            {
                numberText = "Infinity";
            }
            else
            {
                var rounded = Math.Round(scaled, decimals, MidpointRounding.AwayFromZero);
                numberText = decimals == 0
                    ? rounded.ToString("0", CultureInfo.InvariantCulture)
                    : rounded.ToString("0." + new string('#', Math.Clamp(decimals, 0, 15)), CultureInfo.InvariantCulture);
            }
        }

        return numberText + sep + (i < Multipliers.Length ? Multipliers[i] : "") + post;
    }

    public static string FormatSpeed(double n, string post = "B/s", double? k = null, int? digits = null, string sep = " ") =>
        FormatBytes(n, post, k, digits, sep);

    public static double RoundSpeed(double n)
    {
        var rounded = Math.Round(n, 1, MidpointRounding.AwayFromZero);
        return rounded != 0 ? rounded : Math.Round(n, 3, MidpointRounding.AwayFromZero);
    }

    public static string FormatDate(DateTime value) =>
        value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string FormatTime(DateTime value, bool includeSeconds = true) =>
        value.ToString(includeSeconds ? "HH:mm:ss" : "HH:mm", CultureInfo.InvariantCulture);

    public static string FormatTimestamp(DateTime value, bool includeSeconds = true) =>
        FormatDate(value) + " " + FormatTime(value, includeSeconds);

    public static string FormatTimestamp(DateTimeOffset value, bool includeSeconds = true) =>
        FormatTimestamp(value.DateTime, includeSeconds);

    public static string FormatPerc(double p) => (p * 100).ToString("F1", CultureInfo.InvariantCulture) + "%";

    /// <summary>Port of cross.escapeHTML: escapes punctuation, digits' neighbours and extended ASCII as numeric entities.</summary>
    public static string EscapeHtml(string text)
    {
        var sb = new StringBuilder(text.Length + 16);
        foreach (var c in text)
        {
            if (c <= 0x002F || (c >= 0x003A && c <= 0x0040) || (c >= 0x005B && c <= 0x0060) || (c >= 0x007B && c <= 0x00FF))
            {
                sb.Append("&#").Append(((int)c).ToString("D4", CultureInfo.InvariantCulture)).Append(';');
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    public static string? Prefix(string? pre, object? value, string? post = null)
    {
        if (value is null || value is false || value is "" || value is 0)
            return "";
        return (pre ?? "") + Convert.ToString(value, CultureInfo.InvariantCulture) + (post ?? "");
    }
}
