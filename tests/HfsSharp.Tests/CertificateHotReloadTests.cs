using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using HfsSharp.Http;
using Xunit;

namespace HfsSharp.Tests;

public sealed class CertificateHotReloadTests
{
    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    [Fact]
    public async Task Issued_Certificate_Goes_Live_On_Running_Https_Listener()
    {
        await using var f = await HttpsFixture.CreateAsync();
        var initial = await InspectAsync(f.HttpsPort);
        Assert.Contains("CN=localhost", initial.Subject, StringComparison.Ordinal);

        var issued = SelfSignedCertificate.Create(
            [new KeyValuePair<string, string>("CN", "acme.test")],
            dnsNames: ["acme.test"]);
        var store = new FileCertificateStore(f.Config, f.Dir);
        var saved = await store.SaveIssuedAsync(issued.CertPem, issued.PrivateKeyPem, CancellationToken.None);
        Assert.True(File.Exists(saved.Paths!.Cert));
        Assert.True(File.Exists(saved.Paths.PrivateKey));
        Assert.Equal(saved.Paths.Cert, f.Config.Current.Cert);
        Assert.Equal(saved.Paths.PrivateKey, f.Config.Current.PrivateKey);

        var expected = X509CertificateLoader.LoadCertificate(File.ReadAllBytes(saved.Paths.Cert)).Thumbprint;
        var reloaded = await InspectAsync(f.HttpsPort);
        Assert.Equal(expected, reloaded.Thumbprint);
        Assert.Contains("CN=acme.test", reloaded.Subject, StringComparison.Ordinal);
        Assert.NotEqual(initial.Thumbprint, reloaded.Thumbprint);

        // Subsequent handshakes keep using the new cached certificate.
        var again = await InspectAsync(f.HttpsPort);
        Assert.Equal(expected, again.Thumbprint);
    }

    [Fact]
    public async Task Invalid_Certificate_Update_Preserves_Last_Good_Certificate()
    {
        await using var f = await HttpsFixture.CreateAsync();
        var initial = await InspectAsync(f.HttpsPort);
        var missing = Path.Combine(f.Dir, "missing.cer");
        f.Config.SetValues(new Dictionary<string, JsonElement?>
        {
            ["cert"] = Json("\"" + missing.Replace("\\", "\\\\") + "\""),
            ["private_key"] = Json("\"" + missing.Replace("\\", "\\\\") + "\""),
        });

        var current = await InspectAsync(f.HttpsPort);
        Assert.Equal(initial.Thumbprint, current.Thumbprint);
    }

    private static async Task<(string Thumbprint, string Subject)> InspectAsync(int httpsPort)
    {
        string? thumbprint = null;
        string? subject = null;
        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
            {
                if (certificate is not null)
                {
                    thumbprint = certificate.Thumbprint;
                    subject = certificate.Subject;
                }
                return true;
            },
        };
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri($"https://127.0.0.1:{httpsPort}"),
            Timeout = TimeSpan.FromSeconds(10),
        };
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.ConnectionClose = true;
        using var response = await client.SendAsync(request);
        return (thumbprint ?? "", subject ?? "");
    }
}
