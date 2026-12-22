using System.Runtime.CompilerServices;
using HfsSharp.Foundation;
using HfsSharp.Http;
using Xunit;

namespace HfsSharp.Tests;

public sealed class AcmeRenewalTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static CertificateInfo Certificate(DateTimeOffset from, DateTimeOffset to) => new(
        new Dictionary<string, string> { ["CN"] = "example.com" },
        new Dictionary<string, string> { ["CN"] = "Test CA" },
        from.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        to.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        ["example.com", "www.example.com"]);

    private static AcmeSettings Settings(bool renew, params AcmeDnsConfig[] dns) =>
        new("example.com,www.example.com", renew, "dns-01", dns);

    [Fact]
    public async Task CheckAndRenewAsync_Skips_When_Renew_Disabled()
    {
        var acme = new FakeAcmeService(Settings(false));
        var certificates = new FakeCertificateStore(
            Certificate(Now.AddDays(-80), Now.AddDays(-10)));
        await using var service = new AcmeRenewalService(acme, certificates, new EventBus(), clock: () => Now);

        await service.CheckAndRenewAsync();

        Assert.Empty(acme.Requests);
        Assert.Null(service.Error);
    }

    [Fact]
    public async Task CheckAndRenewAsync_Skips_When_No_Certificate()
    {
        var acme = new FakeAcmeService(Settings(true));
        await using var service = new AcmeRenewalService(
            acme, new FakeCertificateStore(null), new EventBus(), clock: () => Now);

        await service.CheckAndRenewAsync();

        Assert.Empty(acme.Requests);
        Assert.Null(service.Error);
    }

    [Fact]
    public async Task CheckAndRenewAsync_Skips_When_Certificate_Is_Still_Good()
    {
        var acme = new FakeAcmeService(Settings(true));
        var certificates = new FakeCertificateStore(
            Certificate(Now.AddDays(-80), Now.AddDays(50)));
        await using var service = new AcmeRenewalService(acme, certificates, new EventBus(), clock: () => Now);

        await service.CheckAndRenewAsync();

        Assert.Empty(acme.Requests);
        Assert.Null(service.Error);
    }

    [Fact]
    public async Task CheckAndRenewAsync_Renews_In_Final_Third_And_Clears_Error()
    {
        var acme = new FakeAcmeService(Settings(
            true,
            new AcmeDnsConfig("cfg", "Cloudflare", 1,
                new Dictionary<string, string> { ["token"] = "dns-secret-123456" })));
        var certificates = new FakeCertificateStore(
            Certificate(Now.AddDays(-80), Now.AddDays(10)));
        acme.OnRequest = (id, domain, altNames) => new AcmeRequest(
            id, Task.FromResult(new AcmeStatus(id, "done", "Certificate created", domain)));
        await using var service = new AcmeRenewalService(acme, certificates, new EventBus(), clock: () => Now);

        await service.CheckAndRenewAsync();

        var request = Assert.Single(acme.Requests);
        Assert.Equal("example.com", request.Domain);
        Assert.Null(request.Email);
        Assert.Equal(["www.example.com"], request.AltNames);
        Assert.Null(service.Error);
    }

    [Fact]
    public async Task CheckAndRenewAsync_Records_Redacted_Error_On_Failure()
    {
        const string secret = "dns-secret-123456";
        var acme = new FakeAcmeService(Settings(
            true,
            new AcmeDnsConfig("cfg", "Cloudflare", 1,
                new Dictionary<string, string> { ["token"] = secret })));
        var certificates = new FakeCertificateStore(
            Certificate(Now.AddDays(-80), Now.AddDays(10)));
        acme.OnRequest = (id, domain, _) => new AcmeRequest(
            id,
            Task.FromResult(new AcmeStatus(
                id,
                "error",
                "failed with " + secret + " nonce=nonce-abcdef123 " +
                "-----BEGIN PRIVATE KEY-----\nSECRET KEY\n-----END PRIVATE KEY-----",
                domain)));
        await using var service = new AcmeRenewalService(acme, certificates, new EventBus(), clock: () => Now);

        await service.CheckAndRenewAsync();

        var error = service.Error;
        Assert.NotNull(error);
        Assert.StartsWith("Error renewing certificate, expiring ", error!, StringComparison.Ordinal);
        Assert.Contains("[redacted]", error!, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, error!, StringComparison.Ordinal);
        Assert.DoesNotContain("nonce-abcdef123", error!, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET KEY", error!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HttpsReady_Event_Starts_Renewal_Loop()
    {
        var acme = new FakeAcmeService(Settings(false));
        var events = new EventBus();
        await using var service = new AcmeRenewalService(
            acme,
            new FakeCertificateStore(Certificate(Now.AddDays(-80), Now.AddDays(10))),
            events,
            clock: () => Now);

        Assert.False(service.IsRunning);
        events.Emit(HfsHost.HttpsReadyEvent);
        Assert.True(service.IsRunning);

        events.Emit(HfsHost.HttpsReadyEvent);
        Assert.True(service.IsRunning);
    }

    private sealed record Request(string Domain, string? Email, IReadOnlyList<string> AltNames);

    private sealed class FakeAcmeService(AcmeSettings settings) : IAcmeService
    {
        public List<Request> Requests { get; } = [];

        public Func<int, string, IReadOnlyList<string>, AcmeRequest>? OnRequest { get; set; }

        public AcmeStatus Current { get; private set; } = new(0, "idle", "");

        public Task<AcmeSettings> GetSettingsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(settings);

        public Task<AcmeSettings> SetSettingsAsync(
            AcmeSettings value,
            CancellationToken cancellationToken = default) => Task.FromResult(value);

        public AcmeRequest StartRequest(
            string domain,
            string? email,
            IReadOnlyList<string> altNames,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(new Request(domain, email, altNames));
            var id = Requests.Count;
            return OnRequest is not null
                ? OnRequest(id, domain, altNames)
                : new AcmeRequest(id, Task.FromResult(new AcmeStatus(id, "done", "Certificate created", domain)));
        }

        public IAsyncEnumerable<AcmeStatus> SubscribeStatusAsync(
            CancellationToken cancellationToken = default) => Empty(cancellationToken);

        private static async IAsyncEnumerable<AcmeStatus> Empty(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class FakeCertificateStore : ICertificateStore
    {
        private readonly CertificateInfo? _current;

        public FakeCertificateStore(CertificateInfo? current) => _current = current;

        public CertificateInfo? GetCurrent() => _current;

        public Task<CertificateSaveResult> SaveSelfSignedAsync(
            string certPem,
            string privateKeyPem,
            string? fileName,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<CertificateSaveResult> SaveIssuedAsync(
            string certPem,
            string privateKeyPem,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
