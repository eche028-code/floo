namespace Floo.Core.Security;

/// <summary>The PC at the other end of a connection: one to connect to, or one that has connected.</summary>
public sealed record PeerRecord
{
    public required string Name { get; init; }

    /// <summary>
    /// Hex SHA-256 of the key the PC proved it holds during the TLS handshake. On a PC to connect
    /// to it may be empty: then any key is accepted, because Tailscale already guarantees which
    /// device an address belongs to.
    /// </summary>
    public string KeyHash { get; init; } = string.Empty;

    /// <summary>Where to reach it, or where it connected from.</summary>
    public string? Address { get; init; }

    public int? Port { get; init; }
}
