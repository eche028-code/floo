using System.Net;
using Floo.Core.Security;

namespace Floo.Core.Net;

/// <summary>A connection let in, as the host knows it from then on; or why it was turned away.</summary>
/// <param name="Viewer">The PC that connected, or null when it may not.</param>
/// <param name="Refusal">Why not, in a sentence fit for the log and for the PC that was turned away.</param>
public sealed record ViewerAdmission(PeerRecord? Viewer, string? Refusal)
{
    public static ViewerAdmission Refuse(string why) => new(null, why);
}

/// <summary>Decides whether a connection that has finished its TLS handshake may go any further.</summary>
public interface IViewerAccess
{
    /// <param name="remote">The address the connection came from.</param>
    /// <param name="keyHash">The key the viewer proved it holds during the handshake.</param>
    Task<ViewerAdmission> AdmitAsync(IPAddress remote, byte[] keyHash, CancellationToken cancellationToken);
}

/// <summary>The admin panel's rules, applied to Tailscale's view of who is at an address.</summary>
public static class AccessRules
{
    /// <summary>
    /// Whether the device at <paramref name="remote"/> may connect to this PC. Tailscale
    /// guarantees that a packet from one of its addresses came from the device that address
    /// belongs to, so the address identifies the PC. Only the person's own Windows PCs count:
    /// a subnet router is refused because traffic it forwards from other machines carries its
    /// address too.
    /// </summary>
    public static (TailnetDevice? Device, string? Refusal) Incoming(AccessSettings settings, TailnetSnapshot? tailnet, IPAddress remote)
    {
        if (tailnet is not { Running: true })
        {
            return (null, "Tailscale's device list could not be read on this PC, so nobody can be let in");
        }

        var device = tailnet.Find(remote);
        if (device is null)
        {
            return (null, $"{remote} is not a device on this PC's Tailscale network");
        }

        if (device.IsSelf)
        {
            // Connecting to itself: nothing it could not already do.
            return (device, null);
        }

        var name = device.Name;
        if (!device.IsWindows)
        {
            return (null, $"\"{name}\" is not a Windows PC");
        }

        if (device.IsShared)
        {
            return (null, $"\"{name}\" is shared in from another Tailscale network");
        }

        if (device.RoutesOthers)
        {
            return (null, $"\"{name}\" routes other devices' traffic, so who is really connecting cannot be told");
        }

        return settings.AllowsIn(device)
            ? (device, null)
            : (null, $"\"{name}\" is not on this PC's list of PCs allowed to connect");
    }

    /// <summary>The PCs this one could connect to, as the admin panel's outgoing setting allows; this PC itself excluded.</summary>
    public static IEnumerable<TailnetDevice> Reachable(AccessSettings settings, TailnetSnapshot? tailnet) =>
        tailnet is { Running: true }
            ? tailnet.Peers.Where(p => p.IsNetworkPc && settings.AllowsOut(p))
            : [];
}

/// <summary>
/// The installed host's gatekeeper: the admin panel's settings, read from the file the service
/// keeps them in, and Tailscale's device list, asked for at most every few seconds.
/// </summary>
public sealed class TailnetViewerAccess(
    Func<AccessSettings> settings,
    Func<CancellationToken, Task<TailnetSnapshot?>> readTailnet,
    Action<string> log) : IViewerAccess
{
    private readonly SemaphoreSlim _reading = new(1, 1);
    private TailnetSnapshot? _snapshot;
    private DateTime _readAt;

    /// <summary>How long a device list is reused before Tailscale is asked again.</summary>
    public TimeSpan ReuseFor { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// When a connection comes from an address the list does not have, Tailscale is asked again,
    /// but no sooner than this after the last time, so a stream of strangers cannot keep it busy.
    /// </summary>
    public TimeSpan AskAgainAfter { get; init; } = TimeSpan.FromSeconds(1);

    public async Task<ViewerAdmission> AdmitAsync(IPAddress remote, byte[] keyHash, CancellationToken cancellationToken)
    {
        AccessSettings rules;
        try
        {
            rules = settings();
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            log($"access settings unreadable: {e.Message}");
            return ViewerAdmission.Refuse("this PC's access settings could not be read");
        }

        var tailnet = await SnapshotAsync(fresh: false, cancellationToken).ConfigureAwait(false);
        if (tailnet?.Find(remote) is null)
        {
            // A PC that joined the network a moment ago is not in a list read before it did.
            tailnet = await SnapshotAsync(fresh: true, cancellationToken).ConfigureAwait(false);
        }

        var (device, refusal) = AccessRules.Incoming(rules, tailnet, remote);
        return device is null
            ? ViewerAdmission.Refuse(refusal!)
            : new ViewerAdmission(
                new PeerRecord { Name = device.Name, KeyHash = Convert.ToHexString(keyHash), Address = remote.ToString() },
                null);
    }

    private async Task<TailnetSnapshot?> SnapshotAsync(bool fresh, CancellationToken cancellationToken)
    {
        await _reading.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var age = DateTime.UtcNow - _readAt;
            if (_snapshot is not null && age < (fresh ? AskAgainAfter : ReuseFor))
            {
                return _snapshot;
            }

            _snapshot = await readTailnet(cancellationToken).ConfigureAwait(false);
            _readAt = DateTime.UtcNow;
            return _snapshot;
        }
        finally
        {
            _reading.Release();
        }
    }
}
