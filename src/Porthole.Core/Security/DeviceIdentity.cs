using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Porthole.Core.Wire;

namespace Porthole.Core.Security;

/// <summary>
/// This PC's long-lived key pair, wrapped in a self-signed certificate so TLS can carry it.
/// Peers never look at the certificate's names or dates. They pin <see cref="KeyHash"/>,
/// the SHA-256 of the public key, and the TLS handshake proves the other side holds
/// the matching private key.
///
/// The private key is stored encrypted with Windows DPAPI for the current user.
/// </summary>
public sealed class DeviceIdentity : IDisposable
{
    private const string FileName = "identity.bin";
    private static readonly byte[] Entropy = "Porthole device identity v1"u8.ToArray();

    private DeviceIdentity(X509Certificate2 certificate)
    {
        Certificate = certificate;
        KeyHash = KeyHashOf(certificate);
        TlsContext = SslStreamCertificateContext.Create(certificate, additionalCertificates: null, offline: true);
    }

    public X509Certificate2 Certificate { get; }

    /// <summary>SHA-256 of the certificate's SubjectPublicKeyInfo. This is the device's identity.</summary>
    public byte[] KeyHash { get; }

    public string KeyHashHex => Convert.ToHexString(KeyHash);

    public SslStreamCertificateContext TlsContext { get; }

    public static DeviceIdentity LoadOrCreate(string directory, string role)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, FileName);

        if (!File.Exists(path))
        {
            var created = CreatePfx(role);
            var temp = $"{path}.{Environment.ProcessId}.tmp";
            try
            {
                File.WriteAllBytes(temp, ProtectedData.Protect(created, Entropy, DataProtectionScope.CurrentUser));
                File.Move(temp, path, overwrite: false);
            }
            catch (IOException) when (File.Exists(path))
            {
                // Another process created the identity first. Use theirs.
                File.Delete(temp);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(created);
            }
        }

        var pfx = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser);
        try
        {
            // Loaded into a Windows key container rather than kept in memory only:
            // Schannel cannot use purely in-memory keys for TLS.
            return new DeviceIdentity(X509CertificateLoader.LoadPkcs12(pfx, password: null));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
        }
    }

    public static byte[] KeyHashOf(X509Certificate certificate)
    {
        if (certificate is X509Certificate2 modern)
        {
            return SHA256.HashData(modern.PublicKey.ExportSubjectPublicKeyInfo());
        }

        using var loaded = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        return SHA256.HashData(loaded.PublicKey.ExportSubjectPublicKeyInfo());
    }

    public void Dispose() => Certificate.Dispose();

    private static byte[] CreatePfx(string role)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var subject = new X500DistinguishedNameBuilder();
        subject.AddCommonName($"Porthole {role} {DeviceNames.Local}");

        var request = new CertificateRequest(subject.Build(), key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection
            {
                new Oid("1.3.6.1.5.5.7.3.1"), // TLS server
                new Oid("1.3.6.1.5.5.7.3.2"), // TLS client
            },
            false));

        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(50));
        return certificate.Export(X509ContentType.Pfx);
    }
}
