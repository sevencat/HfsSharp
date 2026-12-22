using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using HfsSharp.Foundation;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>One external port-scanner service, matching central.json selfCheckServices entries.</summary>
public sealed record SelfCheckServiceDescriptor(
    string Url,
    string RegexpSuccess,
    string RegexpFailure,
    string? Type = null,
    string? Method = null,
    IReadOnlyDictionary<string, string>? Headers = null,
    string? Body = null);

/// <summary>
/// Ported from HFS src/selfCheck.ts: exposes /~/self-check while a check is active and
/// verifies public reachability through external HTTP probe services.
/// </summary>
public sealed class SelfCheckService : ISelfCheckService
{
    public const string CheckPath = HfsUris.SpecialUri + "self-check";
    private const int ProbeTimeoutMs = 9_000;
    private const int MaxProbeBytes = 10 * 1024 * 1024;

    private readonly IReadOnlyList<SelfCheckServiceDescriptor> _services;
    private readonly Func<int?, HttpClient> _clientFactory;
    private readonly TimeSpan _timeout;
    private int _activeSelfChecks;

    public SelfCheckService(
        IReadOnlyList<SelfCheckServiceDescriptor>? services = null,
        Func<HttpClient>? clientFactory = null,
        TimeSpan? timeout = null,
        Func<int?, HttpClient>? outboundClientFactory = null)
    {
        _services = (services ?? HfsCentralConfig.SelfCheckServices)
            .Where(x => !string.IsNullOrEmpty(x.Url) && string.IsNullOrEmpty(x.Type))
            .ToList();
        _timeout = timeout ?? TimeSpan.FromMilliseconds(ProbeTimeoutMs);
        if (clientFactory is not null)
            _clientFactory = _ => clientFactory();
        else if (outboundClientFactory is not null)
            _clientFactory = outboundClientFactory;
        else
        {
            HttpClient? ipv4 = null, ipv6 = null, any = null;
            _clientFactory = family =>
            {
                if (family == 4)
                    return ipv4 ??= CreateClient(AddressFamily.InterNetwork);
                if (family == 6)
                    return ipv6 ??= CreateClient(AddressFamily.InterNetworkV6);
                return any ??= new HttpClient();
            };
        }
    }

    /// <summary>Number of self-checks currently in flight.</summary>
    public int ActiveSelfChecks => Volatile.Read(ref _activeSelfChecks);

    /// <summary>
    /// HFS selfCheckMiddleware: while any check is active, /~/self-check answers "HFS"
    /// and skips filters (including force_https) so external probes can reach it.
    /// </summary>
    public bool TryHandle(HttpContext context, HfsRequestState state)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(state);
        if (ActiveSelfChecks <= 0)
            return false;
        var path = context.Request.Path.Value ?? "";
        if (!path.StartsWith(CheckPath, StringComparison.Ordinal))
            return false;

        state.SkipFilters = true;
        context.Response.StatusCode = HfsUris.HttpOk;
        context.Response.ContentType = "text/plain; charset=utf-8";
        context.Response.ContentLength = 3;
        context.Response.Body.Write("HFS"u8);
        return true;
    }

    public async Task<SelfCheckResult?> CheckUrlAsync(string url, CancellationToken cancellationToken = default)
    {
        if (!TryParseTarget(url, out var parsed, out var hostname, out var family, out var port))
            return null;
        var urlForSymbols = url.EndsWith('/') ? url[..^1] : url;
        string ApplySymbols(string? s) => s?
            .Replace("$IP", hostname, StringComparison.Ordinal)
            .Replace("$PORT", port, StringComparison.Ordinal)
            .Replace("$URL", urlForSymbols + CheckPath, StringComparison.Ordinal) ?? "";

        var shuffled = _services.OrderBy(_ => Random.Shared.Next()).ToList();
        Interlocked.Increment(ref _activeSelfChecks);
        try
        {
            for (var start = 0; start < shuffled.Count; start += 2)
            {
                var pair = shuffled.Skip(start).Take(2).ToList();
                var tasks = pair.Select(svc => SafeCheckOneAsync(svc, ApplySymbols, family, url, cancellationToken)).ToArray();
                var results = await Task.WhenAll(tasks).ConfigureAwait(false);
                // Prefer a positive check so a fast false negative doesn't mask a working service.
                var positive = results.FirstOrDefault(x => x is { Success: true });
                if (positive is not null)
                    return positive;
                var first = results.FirstOrDefault(x => x is not null);
                if (first is not null)
                    return first;
            }
        }
        finally
        {
            Interlocked.Decrement(ref _activeSelfChecks);
        }
        return null;
    }

    public async Task<IReadOnlyList<SelfCheckResult>> CheckPublicAsync(
        IReadOnlyList<string> publicIps,
        NatInfo nat,
        string proto,
        CancellationToken cancellationToken = default)
    {
        var finalPort = nat.ExternalPort ?? nat.InternalPort;
        if (finalPort is null || publicIps.Count == 0)
            return [];
        var defaultPort = proto == "https" ? 443 : 80;
        var suffix = finalPort.Value == defaultPort ? "" : ":" + finalPort.Value.ToString(CultureInfo.InvariantCulture);
        var urls = publicIps.Select(ip => $"{proto}://{PathUtil.IpForUrl(PathUtil.NormalizeIp(ip))}{suffix}").ToList();
        var results = await Task.WhenAll(urls.Select(x => CheckUrlAsync(x, cancellationToken))).ConfigureAwait(false);
        return results.Where(x => x is not null).Select(x => x!).ToList();
    }

    private static bool TryParseTarget(
        string url,
        out Uri parsed,
        out string hostname,
        out int? family,
        out string port)
    {
        parsed = null!;
        hostname = "";
        family = null;
        port = "80";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var candidate)
            || candidate.Scheme is not ("http" or "https")
            || string.IsNullOrEmpty(candidate.Host))
            return false;

        parsed = candidate;
        hostname = PathUtil.NormalizeHost(candidate.Host);
        if (IPAddress.TryParse(hostname, out var ip))
            family = ip.AddressFamily == AddressFamily.InterNetworkV6 ? 6 : 4;
        port = candidate.IsDefaultPort
            ? (candidate.Scheme == "https" ? "443" : "80")
            : candidate.Port.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    private async Task<SelfCheckResult?> SafeCheckOneAsync(
        SelfCheckServiceDescriptor descriptor,
        Func<string?, string> applySymbols,
        int? family,
        string targetUrl,
        CancellationToken cancellationToken)
    {
        try
        {
            return await CheckOneAsync(descriptor, applySymbols, family, targetUrl, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    private async Task<SelfCheckResult?> CheckOneAsync(
        SelfCheckServiceDescriptor descriptor,
        Func<string?, string> applySymbols,
        int? family,
        string targetUrl,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(descriptor.Url, UriKind.Absolute, out var serviceUri))
            return null;
        var service = serviceUri.Host;
        var serviceUrl = applySymbols(descriptor.Url);
        var body = applySymbols(descriptor.Body);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_timeout);

        using var request = new HttpRequestMessage(
            string.IsNullOrEmpty(descriptor.Method)
                ? (string.IsNullOrEmpty(body) ? HttpMethod.Get : HttpMethod.Post)
                : new HttpMethod(descriptor.Method),
            serviceUrl);
        if (descriptor.Headers is not null)
            foreach (var (key, value) in descriptor.Headers)
                request.Headers.TryAddWithoutValidation(key, applySymbols(value));
        if (!string.IsNullOrEmpty(body))
            request.Content = new StringContent(body);

        using var response = await _clientFactory(family).SendAsync(request, cts.Token).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        if (text.Length > MaxProbeBytes)
            throw new InvalidOperationException("response too large");

        var success = Regex.IsMatch(text, descriptor.RegexpSuccess, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        var failure = Regex.IsMatch(text, descriptor.RegexpFailure, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        if (success == failure)
            throw new InvalidOperationException("inconsistent: " + service + ": " + text);
        return new SelfCheckResult(success, service, targetUrl);
    }

    private static HttpClient CreateClient(AddressFamily family)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (context, ct) =>
            {
                IPAddress address;
                if (IPAddress.TryParse(context.DnsEndPoint.Host, out var direct))
                    address = direct;
                else
                {
                    var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct).ConfigureAwait(false);
                    address = addresses.FirstOrDefault(x => x.AddressFamily == family)
                        ?? throw new SocketException((int)SocketError.AddressFamilyNotSupported);
                }
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(address, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };
        return new HttpClient(handler, disposeHandler: true);
    }
}
