using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Floo.Core.Security;

namespace Floo.Core.Net;

/// <summary>An established TLS connection and the key hash the other side proved it holds.</summary>
public sealed record SecureLink(SslStream Stream, byte[] PeerKeyHash);

/// <summary>
/// The host showed a key during the handshake, and it was not the one the viewer expected.
/// Any other handshake failure is a plain <see cref="AuthenticationException"/>.
/// </summary>
public sealed class UnexpectedKeyException(string message, Exception? inner = null)
    : AuthenticationException(message, inner);

/// <summary>
/// TLS with a certificate on both sides. Certificate chains, names and dates are ignored
/// on purpose: the only question asked is "which public key is this?". Who may connect is
/// decided from the Tailscale address the connection comes from, which Tailscale vouches for;
/// TLS keeps what is said private.
/// </summary>
/// <remarks>
/// TLS 1.3 where both PCs have it, TLS 1.2 otherwise: Windows 10 has no TLS 1.3. Every TLS 1.3
/// connection has forward secrecy and authenticated encryption. TLS 1.2 is accepted only with
/// the same two, and Windows offers no way to rule out the rest beforehand, so the connection
/// is checked once it is up and closed if it falls short.
/// </remarks>
public static class SecureTransport
{
    internal const SslProtocols Protocols = SslProtocols.Tls13 | SslProtocols.Tls12;

    /// <summary>
    /// Host side. Any viewer that presents a certificate gets through the handshake; whether
    /// it may go further is decided by the caller.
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
                    EnabledSslProtocols = Protocols,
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

            RequireStrongEnough(ssl);
            return new SecureLink(ssl, peerKey);
        }
        catch
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Viewer side. The handshake fails with <see cref="UnexpectedKeyException"/> unless
    /// <paramref name="isExpectedHost"/> accepts the host's key hash, and with
    /// <see cref="AuthenticationException"/> if the two sides cannot agree on encryption.
    /// </summary>
    public static async Task<SecureLink> ConnectAsync(
        Stream transport,
        DeviceIdentity identity,
        Func<byte[], bool> isExpectedHost,
        CancellationToken cancellationToken)
    {
        byte[]? peerKey = null;
        var wrongKey = false;
        var ssl = new SslStream(transport, leaveInnerStreamOpen: false);
        try
        {
            await ssl.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = "floo.invalid",
                    ClientCertificateContext = identity.TlsContext,
                    EnabledSslProtocols = Protocols,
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
                            wrongKey = true;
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

            RequireStrongEnough(ssl);
            return new SecureLink(ssl, peerKey);
        }
        catch (AuthenticationException e) when (wrongKey)
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw new UnexpectedKeyException("The host's key is not the one expected.", e);
        }
        catch
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// True for TLS 1.3, and for TLS 1.2 with ECDHE key exchange (forward secrecy) and AES-GCM
    /// (authenticated encryption).
    /// </summary>
    internal static bool IsStrongEnough(SslProtocols protocol, TlsCipherSuite suite) => protocol switch
    {
        SslProtocols.Tls13 => true,
        SslProtocols.Tls12 => suite is
            TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256 or
            TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384 or
            TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256 or
            TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384,
        _ => false,
    };

    private static void RequireStrongEnough(SslStream ssl)
    {
        if (!IsStrongEnough(ssl.SslProtocol, ssl.NegotiatedCipherSuite))
        {
            throw new AuthenticationException(
                $"The connection's encryption ({ssl.SslProtocol}, {ssl.NegotiatedCipherSuite}) is weaker than Floo accepts.");
        }
    }
}
