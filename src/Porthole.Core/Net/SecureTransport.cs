using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Porthole.Core.Security;

namespace Porthole.Core.Net;

/// <summary>An established TLS connection and the key hash the other side proved it holds.</summary>
public sealed record SecureLink(SslStream Stream, byte[] PeerKeyHash);

/// <summary>
/// TLS 1.3 with a certificate on both sides. Certificate chains, names and dates are ignored
/// on purpose: the only question asked is "which public key is this?", and the answer is
/// compared against what was pinned at pairing.
/// </summary>
public static class SecureTransport
{
    /// <summary>
    /// Host side. Any viewer that presents a certificate gets through the handshake; whether
    /// its key is a paired one is decided by the caller, which needs the hello message first.
    /// </summary>
    public static async Task<SecureLink> AcceptAsync(
        Stream transport,
        DeviceIdentity identity,
        CancellationToken cancellationToken)
    {
        byte[]? peerKey = null;
        var ssl = new SslStream(transport, leaveInnerStreamOpen: false);
        try
        {
            await ssl.AuthenticateAsServerAsync(
                new SslServerAuthenticationOptions
                {
                    ServerCertificateContext = identity.TlsContext,
                    ClientCertificateRequired = true,
                    EnabledSslProtocols = SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    {
                        if (certificate is null)
                        {
                            return false;
                        }

                        peerKey = DeviceIdentity.KeyHashOf(certificate);
                        return true;
                    },
                },
                cancellationToken).ConfigureAwait(false);

            if (peerKey is null)
            {
                throw new AuthenticationException("The viewer did not present a certificate.");
            }

            return new SecureLink(ssl, peerKey);
        }
        catch
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Viewer side. The handshake fails with <see cref="AuthenticationException"/> unless
    /// <paramref name="isExpectedHost"/> accepts the host's key hash.
    /// </summary>
    public static async Task<SecureLink> ConnectAsync(
        Stream transport,
        DeviceIdentity identity,
        Func<byte[], bool> isExpectedHost,
        CancellationToken cancellationToken)
    {
        byte[]? peerKey = null;
        var ssl = new SslStream(transport, leaveInnerStreamOpen: false);
        try
        {
            await ssl.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = "porthole.invalid",
                    ClientCertificateContext = identity.TlsContext,
                    EnabledSslProtocols = SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    {
                        if (certificate is null)
                        {
                            return false;
                        }

                        var key = DeviceIdentity.KeyHashOf(certificate);
                        if (!isExpectedHost(key))
                        {
                            return false;
                        }

                        peerKey = key;
                        return true;
                    },
                },
                cancellationToken).ConfigureAwait(false);

            if (peerKey is null)
            {
                throw new AuthenticationException("The host did not present a certificate.");
            }

            return new SecureLink(ssl, peerKey);
        }
        catch
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
