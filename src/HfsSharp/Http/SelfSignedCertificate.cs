using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace HfsSharp.Http;

public sealed record SelfSignedCertificateResult(string CertPem, string PrivateKeyPem);

/// <summary>
/// Generates a self-signed RSA-2048 TLS certificate in PEM form, the C# counterpart of
/// HFS's make_self_signed_cert (node-forge). Used by the HTTPS/ACME implementation and
/// the HTTPS spike tests.
/// </summary>
public static class SelfSignedCertificate
{
    public static SelfSignedCertificateResult Create(
        IEnumerable<KeyValuePair<string, string>>? attributes = null,
        int validityDays = 365,
        IEnumerable<string>? dnsNames = null,
        IEnumerable<IPAddress>? ipAddresses = null)
    {
        var subjectParts = new List<string>();
        if (attributes is not null)
        {
            foreach (var (name, value) in attributes)
            {
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(value))
                    subjectParts.Add($"{name}={value}");
            }
        }
        if (subjectParts.Count == 0)
            subjectParts.Add("CN=localhost");

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            string.Join(", ", subjectParts),
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));

        var san = new SubjectAlternativeNameBuilder();
        var dnsList = dnsNames?.ToList() ?? [];
        if (dnsList.Count == 0)
            dnsList.Add("localhost");
        foreach (var dns in dnsList)
            san.AddDnsName(dns);
        var ipList = ipAddresses?.ToList() ?? [];
        if (ipList.Count == 0 && (attributes is null || !attributes.Any()))
        {
            ipList.Add(IPAddress.Loopback);
            ipList.Add(IPAddress.IPv6Loopback);
        }
        foreach (var ip in ipList)
            san.AddIpAddress(ip);
        request.CertificateExtensions.Add(san.Build());

        var notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
        var notAfter = notBefore.AddDays(Math.Max(1, validityDays));
        using var certificate = request.CreateSelfSigned(notBefore, notAfter);
        var certPem = certificate.ExportCertificatePem();
        var keyPem = rsa.ExportPkcs8PrivateKeyPem();
        return new SelfSignedCertificateResult(certPem, keyPem);
    }
}
