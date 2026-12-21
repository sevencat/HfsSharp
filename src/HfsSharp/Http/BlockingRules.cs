using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Storage;

namespace HfsSharp.Http;

/// <summary>HFS blocking rule persisted in the <c>block</c> configuration key.</summary>
public sealed record BlockRule(
    string Ip,
    string? Comment = null,
    DateTimeOffset? Expire = null,
    bool Disabled = false);

/// <summary>
/// Compiles and enforces `block` rules. Rules use the same net-mask syntax as HFS
/// and expired rules are pruned from the persisted configuration.
/// </summary>
public sealed class BlockingRules
{
    private sealed record CompiledRule(BlockRule Rule, Func<string, bool> Match);

    private readonly HfsConfigService _config;
    private readonly IDisposable _subscription;
    private readonly object _sync = new();
    private List<CompiledRule> _rules = [];
    private bool _updating;

    public BlockingRules(HfsConfigService config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _subscription = config.Subscribe("block", _ => Refresh());
        Refresh();
    }

    public IReadOnlyList<BlockRule> Rules
    {
        get
        {
            lock (_sync)
                return _rules.Select(x => x.Rule).ToList();
        }
    }

    public bool IsBlocked(string ip)
    {
        if (string.IsNullOrEmpty(ip))
            return false;
        CompiledRule[] snapshot;
        lock (_sync)
            snapshot = [.. _rules];
        foreach (var rule in snapshot)
        {
            try
            {
                if (rule.Match(ip))
                    return true;
            }
            catch
            {
                // Invalid masks are rejected at compile time; keep serving requests.
            }
        }
        return false;
    }

    public void Refresh()
    {
        if (_updating)
            return;
        lock (_sync)
        {
            if (_updating)
                return;
            _updating = true;
            try
            {
                var now = DateTimeOffset.UtcNow;
                var parsed = ParseCurrent();
                var active = parsed.Where(x => x.Expire is null || x.Expire > now).ToList();
                SetCompiled(active);
                if (active.Count != parsed.Count)
                    Persist(active);
            }
            finally
            {
                _updating = false;
            }
        }
    }

    public void Add(BlockRule rule, BlockRule? merge = null)
    {
        if (string.IsNullOrWhiteSpace(rule.Ip))
            return;
        lock (_sync)
        {
            var rules = ParseCurrent();
            if (!string.IsNullOrEmpty(merge?.Comment))
            {
                var index = rules.FindIndex(x => !x.Disabled
                    && string.Equals(x.Comment, merge.Comment, StringComparison.OrdinalIgnoreCase));
                if (index >= 0)
                {
                    var existing = rules[index];
                    var ips = existing.Ip.Split('|', StringSplitOptions.RemoveEmptyEntries).ToList();
                    if (!ips.Contains(rule.Ip, StringComparer.OrdinalIgnoreCase))
                        ips.Add(rule.Ip);
                    rules[index] = existing with { Ip = string.Join('|', ips), Expire = rule.Expire };
                    Apply(rules);
                    return;
                }
            }
            if (rules.Any(x => !x.Disabled
                && string.Equals(x.Ip, rule.Ip, StringComparison.OrdinalIgnoreCase)))
                return;
            rules.Add(rule);
            Apply(rules);
        }
    }

    public void Replace(IEnumerable<BlockRule> rules) => Apply(rules.ToList());

    private List<BlockRule> ParseCurrent()
    {
        var result = new List<BlockRule>();
        foreach (var element in _config.Current.Block)
        {
            if (element.ValueKind != JsonValueKind.Object
                || !element.TryGetProperty("ip", out var ipElement)
                || ipElement.ValueKind != JsonValueKind.String)
                continue;

            string? comment = null;
            if (element.TryGetProperty("comment", out var c) && c.ValueKind == JsonValueKind.String)
                comment = c.GetString();
            DateTimeOffset? expire = null;
            if (element.TryGetProperty("expire", out var e) && e.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(e.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var parsed))
                expire = parsed;
            var disabled = element.TryGetProperty("disabled", out var d) && d.ValueKind == JsonValueKind.True;
            result.Add(new BlockRule(ipElement.GetString()!, comment, expire, disabled));
        }
        return result;
    }

    private void Apply(List<BlockRule> rules)
    {
        _updating = true;
        try
        {
            SetCompiled(rules);
            Persist(rules);
        }
        finally
        {
            _updating = false;
        }
    }

    private void SetCompiled(IEnumerable<BlockRule> rules)
    {
        var compiled = new List<CompiledRule>();
        foreach (var rule in rules)
        {
            if (rule.Disabled)
                continue;
            try
            {
                compiled.Add(new CompiledRule(rule, NetMatcher.Cached(rule.Ip)));
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine("Invalid block rule: " + ex.Message);
            }
        }
        lock (_sync)
            _rules = compiled;
    }

    private void Persist(IEnumerable<BlockRule> rules)
    {
        var array = JsonSerializer.SerializeToNode(rules.ToList(), HfsJsonContext.Default.ListBlockRule);
        if (array is null)
        {
            _config.SetValue("block", JsonDocument.Parse("[]").RootElement.Clone());
            return;
        }
        using var doc = JsonDocument.Parse(array.ToJsonString());
        _config.SetValue("block", doc.RootElement.Clone());
    }
}
