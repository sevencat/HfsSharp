using System.Globalization;
using HfsSharp.Foundation;

namespace HfsSharp.Http;

/// <summary>
/// Automatic ACME renewal. Mirrors HFS 3.4.3: once HTTPS is ready, check hourly
/// and renew only inside the final third of the certificate lifetime.
/// </summary>
public sealed class AcmeRenewalService : IAsyncDisposable
{
    public const string HttpsReadyEvent = "httpsReady";

    private static readonly TimeSpan DefaultInterval = TimeSpan.FromHours(1);

    private readonly IAcmeService _acme;
    private readonly ICertificateStore _certificates;
    private readonly Action<string>? _log;
    private readonly TimeSpan _interval;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Action _offHttpsReady;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private string? _error;
    private int _started;
    private int _disposed;

    public AcmeRenewalService(
        IAcmeService acme,
        ICertificateStore certificates,
        EventBus events,
        Action<string>? log = null,
        TimeSpan? interval = null,
        Func<DateTimeOffset>? clock = null)
    {
        _acme = acme ?? throw new ArgumentNullException(nameof(acme));
        _certificates = certificates ?? throw new ArgumentNullException(nameof(certificates));
        ArgumentNullException.ThrowIfNull(events);
        _log = log;
        _interval = interval is { } value && value > TimeSpan.Zero ? value : DefaultInterval;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _offHttpsReady = events.On(HttpsReadyEvent, (_, _) =>
        {
            Start();
            return null;
        });
    }

    public bool IsRunning => Volatile.Read(ref _started) != 0;

    public string? Error => Volatile.Read(ref _error);

    /// <summary>Starts the hourly renewal loop. Calling more than once is a no-op.</summary>
    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        if (Interlocked.Exchange(ref _started, 1) != 0)
            return;
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    /// <summary>
    /// Runs one renewal check. Public so tests and operators can force a check
    /// without waiting for the timer.
    /// </summary>
    public async Task CheckAndRenewAsync(CancellationToken cancellationToken = default)
    {
        var settings = await _acme.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        var names = (settings.Domain ?? "").Split(
            ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (!settings.Renew || names.Length == 0)
        {
            ClearError();
            return;
        }

        var certificate = _certificates.GetCurrent();
        if (certificate is null)
        {
            ClearError();
            return;
        }

        var validFrom = ParseDate(certificate.ValidFrom);
        var validTo = ParseDate(certificate.ValidTo);
        var now = _clock();
        var renewBefore = TimeSpan.FromTicks((validTo - validFrom).Ticks / 3);
        if (now > validFrom && now < validTo && validTo - now >= renewBefore)
        {
            ClearError();
            return;
        }

        // An in-flight request is HFS's debounce window: don't start a second order.
        if (_acme.Current.State == "running")
            return;

        var domain = names[0];
        var altNames = names.Skip(1).ToArray();
        var request = _acme.StartRequest(domain, null, altNames, cancellationToken);
        var result = await request.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (result.State == "done")
        {
            ClearError();
            _log?.Invoke("[acme] Certificate renewed for " + domain);
            return;
        }

        var secrets = settings.Dns.SelectMany(item => item.Credentials.Values);
        var message = AcmeRedaction.Sanitize(
            "Error renewing certificate, expiring " +
            validTo.ToString("u", CultureInfo.InvariantCulture) + ": " + result.Message,
            secrets);
        SetError(message);
        _log?.Invoke("[acme] " + message);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _cts.Cancel();
        _offHttpsReady();
        var loop = _loop;
        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception error)
            {
                _log?.Invoke("[acme] renewal loop failed: " + error.Message);
            }
        }
        _cts.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_interval);
        while (true)
        {
            try
            {
                await CheckAndRenewAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                var message = AcmeRedaction.Sanitize(
                    "Error renewing certificate: " + error.Message,
                    Array.Empty<string>());
                SetError(message);
                _log?.Invoke("[acme] " + message);
            }

            try
            {
                await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private static DateTimeOffset ParseDate(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private void SetError(string? message) => Volatile.Write(ref _error, message);

    private void ClearError() => SetError(null);
}
