using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace AndroidVidStream.Desktop.Security;

public static class DeviceCertificateStore
{
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";

    public static X509Certificate2 LoadOrCreate(string pfxPath, string subjectName = "CN=AndroidVidStream Desktop")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pfxPath);

        if (File.Exists(pfxPath))
        {
            try
            {
                var existing = new X509Certificate2(
                    pfxPath,
                    password: (string?)null,
                    X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);

                if (existing.HasPrivateKey && existing.NotAfter.ToUniversalTime() > DateTime.UtcNow.AddDays(30))
                {
                    return existing;
                }

                existing.Dispose();
            }
            catch (CryptographicException)
            {
                // Regenerate below if the persisted file is corrupted or unreadable.
            }
        }

        var pfxBytes = GenerateSelfSignedEcdsaPfx(subjectName);
        var directory = Path.GetDirectoryName(pfxPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllBytes(pfxPath, pfxBytes);

        return new X509Certificate2(
            pfxBytes,
            password: (string?)null,
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
    }

    public static X509Certificate2 CreateEphemeral(string subjectName = "CN=AndroidVidStream Desktop")
    {
        var pfxBytes = GenerateSelfSignedEcdsaPfx(subjectName);
        return new X509Certificate2(
            pfxBytes,
            password: (string?)null,
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
    }

    public static string GetSha256FingerprintHex(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        var hash = certificate.GetCertHash(HashAlgorithmName.SHA256);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string GetMdnsFingerprintPrefix(X509Certificate2 certificate) =>
        GetSha256FingerprintHex(certificate)[..16];

    private static byte[] GenerateSelfSignedEcdsaPfx(string subjectName)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(subjectName, ecdsa, HashAlgorithmName.SHA256);

        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(
                certificateAuthority: false,
                hasPathLengthConstraint: false,
                pathLengthConstraint: 0,
                critical: true));

        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature,
                critical: true));

        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid(ServerAuthOid, "Server Authentication") },
                critical: false));

        var sanBuilder = new SubjectAlternativeNameBuilder();
        sanBuilder.AddDnsName("localhost");
        sanBuilder.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(sanBuilder.Build());

        var now = DateTimeOffset.UtcNow;
        using var cert = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(5));
        return cert.Export(X509ContentType.Pfx);
    }
}
