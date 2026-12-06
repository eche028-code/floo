namespace Floo.Core.Wire;

/// <summary>
/// Constants shared by both ends of a Floo connection.
///
/// The wire format, top to bottom:
///   TCP over Tailscale -> TLS 1.3, or 1.2 where Windows lacks 1.3 (both sides present a
///   self-signed certificate) -> frames. Who is connecting is the Tailscale device at the
///   other end's address.
///
/// A frame is an 8-byte header followed by the payload:
///   byte 0     channel (see <see cref="Channel"/>)
///   byte 1     message type, meaning depends on the channel
///   bytes 2-3  flags, little-endian, reserved (zero)
///   bytes 4-7  payload length in bytes, little-endian
///
/// Integers inside payloads are little-endian. Strings and byte blobs carry a
/// 16-bit length prefix; strings are UTF-8.
/// </summary>
public static class Protocol
{
    /// <summary>Bumped whenever a frame or message layout changes incompatibly.</summary>
    public const ushort Version = 5;

    public const int DefaultPort = 38417;

    /// <summary>Largest payload accepted from a peer that has not yet been let in.</summary>
    public const int PreAuthMaxPayload = 1024;

    public const int MaxDeviceNameLength = 64;

    /// <summary>Time allowed for TCP connect, TLS handshake and hello, end to end.</summary>
    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
}

/// <summary>Raised when a peer sends something the protocol does not allow.</summary>
public sealed class ProtocolException(string message) : Exception(message);
