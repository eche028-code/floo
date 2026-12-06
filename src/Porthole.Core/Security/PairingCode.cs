using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace Porthole.Core.Security;

/// <summary>
/// The code a host shows once so that a new viewer can pair with it. It has two parts:
///
///   1. The first 10 bytes of the host's key hash. The viewer checks the host's TLS
///      certificate against this before saying anything, so nobody sitting between
///      the two PCs can pose as the host.
///   2. A 5-byte one-time secret. The viewer sends it only over that verified
///      connection, and the host accepts the viewer's key if it matches.
///
/// Because the secret never travels over an unverified connection it cannot be
/// captured and guessed offline; the host limits online guesses to a handful.
/// Shown as 24 characters in six groups of four.
/// </summary>
public sealed class PairingCode
{
    public const int FingerprintBytes = 10;
    public const int SecretBytes = 5;

    public PairingCode(ReadOnlySpan<byte> hostFingerprint, ReadOnlySpan<byte> secret)
    {
        if (hostFingerprint.Length != FingerprintBytes || secret.Length != SecretBytes)
        {
            throw new ArgumentException("Wrong pairing code part length.");
        }

        HostFingerprint = hostFingerprint.ToArray();
        Secret = secret.ToArray();
    }

    public byte[] HostFingerprint { get; }

    public byte[] Secret { get; }

    /// <summary>Makes a fresh code for the host whose key hash is given.</summary>
    public static PairingCode Create(ReadOnlySpan<byte> hostKeyHash) =>
        new(hostKeyHash[..FingerprintBytes], RandomNumberGenerator.GetBytes(SecretBytes));

    public bool MatchesHost(ReadOnlySpan<byte> hostKeyHash) =>
        hostKeyHash.Length >= FingerprintBytes &&
        CryptographicOperations.FixedTimeEquals(hostKeyHash[..FingerprintBytes], HostFingerprint);

    public static bool TryParse(string? text, [NotNullWhen(true)] out PairingCode? code)
    {
        code = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        Span<byte> raw = stackalloc byte[FingerprintBytes + SecretBytes];
        if (!Base32.TryDecode(text, raw))
        {
            return false;
        }

        code = new PairingCode(raw[..FingerprintBytes], raw[FingerprintBytes..]);
        return true;
    }

    public override string ToString()
    {
        Span<byte> raw = stackalloc byte[FingerprintBytes + SecretBytes];
        HostFingerprint.CopyTo(raw);
        Secret.CopyTo(raw[FingerprintBytes..]);

        var flat = Base32.Encode(raw);
        var grouped = new StringBuilder(flat.Length + flat.Length / 4);
        for (var i = 0; i < flat.Length; i++)
        {
            if (i > 0 && i % 4 == 0)
            {
                grouped.Append('-');
            }

            grouped.Append(flat[i]);
        }

        return grouped.ToString();
    }
}
