using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using HfsSharp.Config;

namespace HfsSharp.Http;

/// <summary>
/// Dynamic DNS updater and event stream for get_dynamic_dns_error, ported from src/ddns.ts.
/// Each line of dynamic_dns_url is a URL template optionally followed by "&gt;REGEX" to
/// decide what response body counts as success. Symbols: $IP, $IPX, $IP4, $IP6.
/// </summary>
public sealed class DynamicDnsService : IDynamicDnsService, IAsyncDisposable
{
    private const int DefaultCheckIntervalHours = 1;

    private readonly HfsConfigService _config;
    private readonly INatService _nat;
    private readonly OutboundProxyService _outbound;
    private readonly Func<HttpClient> _clientFactory;
    private readonly Action<string>? _log;
    private readonly TimeSpan _checkInterval;
    private readonly Channel<DynamicDnsResult> _channel = Channel.CreateUnbounded<DynamicDnsResult>(
        new UnboundedChannelOptions { SingleWriter = true, SingleReader = false });
    private readonly SemaphoreSlim _gate = new(1, 1);

    private IDisposable? _subscription;
    private CancellationTokenSource? _timerCts;
    private Task? _timerTask;
    private DynamicDnsResult? _last;
    private IReadOnlyList<string>? _lastIps;
    private string? _lastConfig;
    private bool _disposed;

    public DynamicDnsService(
        HfsConfigService config,
        INatService nat,
        OutboundProxyService outbound,
        Func<HttpClient>? clientFactory = null,
        Action<string>? log = null,
        TimeSpan? checkInterval = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _nat = nat ?? throw new ArgumentNullException(nameof(nat));
        _outbound = outbound ?? throw new ArgumentNullException(nameof(outbound));
        _clientFactory = clientFactory ?? (() => outbound.CreateClient());
        _log = log;
        _checkInterval = checkInterval ?? TimeSpan.FromHours(DefaultCheckIntervalHours);
    }

    public DynamicDnsResult? LastResult => Volatile.Read(ref _last);

    /// <summary>Starts watching dynamic_dns_url and polling public IPs.</summary>
    public void Start()
    {
        if (_disposed || _subscription is not null)
            return;
        _subscription = _config.Subscribe("dynamic_dns_url", _ => TriggerUpdate());
        _timerCts = new CancellationTokenSource();
        _timerTask = TimerLoopAsync(_timerCts.Token);
        TriggerUpdate();
    }

    private void TriggerUpdate()
    {
        if (_disposed)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                await _gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    _lastIps = null;
                    _lastConfig = null;
                }
                finally { _gate.Release(); }
                await UpdateAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log?.Invoke("Dynamic DNS update failed: " + ex.Message);
            }
        });
    }

    private async Task TimerLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_checkInterval, cancellationToken).ConfigureAwait(false);
                await UpdateAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _log?.Invoke("Dynamic DNS check failed: " + ex.Message); }
        }
    }

    /// <summary>Runs a DDNS update now when the configuration and public IPs changed.</summary>
    public async Task<DynamicDnsResult?> UpdateAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var configText = _config.Current.DynamicDnsUrl;
            if (string.IsNullOrWhiteSpace(configText))
            {
                _last = null;
                _lastIps = null;
                _lastConfig = null;
                return null;
            }
            var publicIps = await _nat.GetPublicIpsAsync(cancellationToken).ConfigureAwait(false);
            if (string.Equals(_lastConfig, configText, StringComparison.Ordinal)
                && _lastIps is not null && _lastIps.SequenceEqual(publicIps, StringComparer.OrdinalIgnoreCase))
                return _last;

            _lastConfig = configText;
            _lastIps = publicIps;
            var symbols = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["IP"] = publicIps.FirstOrDefault() ?? "",
                ["IPX"] = publicIps.FirstOrDefault() ?? "",
                ["IP4"] = publicIps.FirstOrDefault(x => x.Contains('.', StringComparison.Ordinal) && !x.Contains(':', StringComparison.Ordinal)) ?? "",
                ["IP6"] = publicIps.FirstOrDefault(x => x.Contains(':', StringComparison.Ordinal)) ?? "",
            };
            var results = new List<DynamicDnsResult>();
            foreach (var line in configText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var separator = line.IndexOf('>');
                var template = separator < 0 ? line.Trim() : line[..separator].Trim();
                var successRegex = separator < 0 ? null : line[(separator + 1)..].Trim();
                if (template.Length == 0)
                    continue;
                var url = ReplaceSymbols(template, symbols);
                var error = await SendAsync(url, successRegex, cancellationToken).ConfigureAwait(false);
                results.Add(new DynamicDnsResult(
                    DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    error,
                    OutboundProxyService.SanitizeUrl(url)));
            }
            var selected = results.FirstOrDefault(x => x.Error.Length > 0) ?? results.FirstOrDefault();
            if (selected is not null)
            {
                _last = selected;
                await _channel.Writer.WriteAsync(selected, cancellationToken).ConfigureAwait(false);
                _log?.Invoke("Dynamic DNS update " + (selected.Error.Length > 0 ? selected.Error : "ok"));
            }
            return selected;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async IAsyncEnumerable<DynamicDnsResult> SubscribeAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (LastResult is { } last)
            yield return last;
        await foreach (var item in _channel.Reader.ReadAllAsync(cancellationToken).WithCancellation(cancellationToken)
                           .ConfigureAwait(false))
            yield return item;
    }

    private async Task<string> SendAsync(
        string url, string? successRegex, CancellationToken cancellationToken)
    {
        try
        {
            using var client = _clientFactory();
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", "HFS/" + HfsInfo.Version);
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var body = (await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)).Trim();
            var ok = (int)response.StatusCode < 400;
            if (successRegex is not null)
            {
                try { ok = Regex.IsMatch(body, successRegex, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)); }
                catch (ArgumentException) { return "Invalid success regex"; }
            }
            return ok ? "" : (body.Length > 0 ? body : "HTTP " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            return OutboundProxyService.SanitizeUrl(ex.Message);
        }
    }

    internal static string ReplaceSymbols(string template, IReadOnlyDictionary<string, string> symbols)
    {
        var result = template;
        // Longest first so $IP6/$IP4/$IPX are not partially replaced by $IP.
        foreach (var (key, value) in symbols.OrderByDescending(x => x.Key.Length))
            result = result.Replace("$" + key, value, StringComparison.Ordinal);
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        _subscription?.Dispose();
        _timerCts?.Cancel();
        if (_timerTask is not null)
        {
            try { await _timerTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        _timerCts?.Dispose();
        _channel.Writer.TryComplete();
        _gate.Dispose();
    }
}
