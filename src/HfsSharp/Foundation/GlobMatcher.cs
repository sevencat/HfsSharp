using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace HfsSharp.Foundation;

/// <summary>
/// Lightweight picomatch-compatible matcher for HFS masks (used by `mime`, net masks,
/// allowed_referer, etc.). Supports `*`, `?`, `**`, `[...]`, root `|` alternatives
/// and a leading `!` negation; matching is case-insensitive.
/// </summary>
public sealed class GlobMatcher
{
    private static readonly ConcurrentDictionary<string, GlobMatcher> Cache = new(StringComparer.Ordinal);

    private readonly Regex? _regex;
    private readonly bool _negate;
    private readonly bool _always;
    private readonly bool _never;

    private GlobMatcher(Regex? regex, bool negate, bool always, bool never)
    {
        _regex = regex;
        _negate = negate;
        _always = always;
        _never = never;
    }

    public static GlobMatcher Empty(bool emptyMaskReturns) =>
        emptyMaskReturns ? new GlobMatcher(null, false, true, false) : new GlobMatcher(null, false, false, true);

    public static GlobMatcher Compile(string mask)
    {
        if (mask.Length > 0 && mask[0] == '!')
            return CompileCore(mask[1..], negate: true);
        return CompileCore(mask, negate: false);
    }

    public static GlobMatcher Cached(string mask, bool emptyMaskReturns = false)
    {
        if (string.IsNullOrEmpty(mask))
            return Empty(emptyMaskReturns);
        return Cache.GetOrAdd(mask + (emptyMaskReturns ? "\u0001" : ""), _ => Compile(mask));
    }

    private static GlobMatcher CompileCore(string pattern, bool negate)
    {
        var regexSource = Translate(pattern);
        // Reject patterns known to cause catastrophic backtracking (CVE-2026-33671 guard).
        if (regexSource.Contains("))[+*]", StringComparison.Ordinal))
            return new GlobMatcher(null, false, false, true);

        try
        {
            var regex = new Regex("^(?:" + regexSource + ")$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
            return new GlobMatcher(regex, negate, false, false);
        }
        catch (ArgumentException)
        {
            return new GlobMatcher(null, false, false, true);
        }
    }

    private static string Translate(string pattern)
    {
        var sb = new StringBuilder(pattern.Length * 2);
        var i = 0;
        var n = pattern.Length;
        while (i < n)
        {
            var c = pattern[i];
            switch (c)
            {
                case '*':
                    if (i + 1 < n && pattern[i + 1] == '*')
                        i++;
                    sb.Append(".*");
                    i++;
                    break;
                case '?':
                    sb.Append('.');
                    i++;
                    break;
                case '|':
                    sb.Append('|');
                    i++;
                    break;
                case '[':
                {
                    var close = pattern.IndexOf(']', i + 1);
                    if (close < 0)
                    {
                        sb.Append("\\[");
                        i++;
                        break;
                    }
                    sb.Append('[');
                    var j = i + 1;
                    if (j < close && pattern[j] is '!' or '^')
                    {
                        sb.Append('^');
                        j++;
                    }
                    for (; j < close; j++)
                    {
                        var bc = pattern[j];
                        if (bc == '\\')
                            sb.Append("\\\\");
                        else
                            sb.Append(bc);
                    }
                    sb.Append(']');
                    i = close + 1;
                    break;
                }
                case '+':
                case '.':
                case '(':
                case ')':
                case '{':
                case '}':
                case '^':
                case '$':
                case '\\':
                case ']':
                    sb.Append('\\').Append(c);
                    i++;
                    break;
                default:
                    sb.Append(c);
                    i++;
                    break;
            }
        }
        return sb.ToString();
    }

    public bool IsMatch(string input)
    {
        if (_always)
            return true;
        if (_never || _regex is null)
            return false;
        bool matched;
        try
        {
            matched = _regex.IsMatch(input);
        }
        catch (RegexMatchTimeoutException)
        {
            matched = false;
        }
        return _negate ? !matched : matched;
    }
}
