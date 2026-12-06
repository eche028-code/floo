using Floo.Core.Security;

namespace Floo.Core.Net;

public enum Presence
{
    Online,
    Offline,
}

/// <summary>One PC in the address book.</summary>
/// <param name="Device">What Tailscale knows about it.</param>
/// <param name="HasFloo">
/// Whether Floo answered on it when last checked: true, false, or null while nobody has looked
/// (or it is offline).
/// </param>
/// <param name="Caption">The person's own note for this PC, shown next to its name, or null.</param>
public sealed record AddressBookEntry(TailnetDevice Device, bool? HasFloo, string? Caption = null)
{
    public string Name => Device.Name;

    public string Address => Device.Address.ToString();

    public Presence Presence => Device.Online ? Presence.Online : Presence.Offline;

    /// <summary>A stable key for the entry, for matching it up across refreshes.</summary>
    public string Key => KeyOf(Device);

    /// <summary>Where to connect. No key is pinned: Tailscale vouches for who has the address.</summary>
    public PeerRecord Host => new() { Name = Device.Name, Address = Address };

    public static string KeyOf(TailnetDevice device) => device.Id.Length > 0 ? device.Id : device.Address.ToString();
}

/// <param name="Pcs">The PCs this one may connect to: online ones first, then by name.</param>
/// <param name="Hidden">How many more Windows PCs are on the network that the admin panel keeps this PC from connecting to.</param>
/// <param name="Self">This PC as Tailscale sees it, or null.</param>
/// <param name="TailnetKnown">False when Tailscale could not be asked or is not connected.</param>
public sealed record AddressBookView(
    IReadOnlyList<AddressBookEntry> Pcs,
    int Hidden,
    TailnetDevice? Self,
    bool TailnetKnown);

/// <summary>
/// Puts together what the address book shows: the person's Windows PCs on Tailscale, as the
/// admin panel's outgoing setting allows, with whether each is online and whether Floo answers there.
/// </summary>
public static class AddressBook
{
    /// <param name="hasFloo">What the last check found, by <see cref="AddressBookEntry.Key"/>.</param>
    /// <param name="captions">The person's captions, by <see cref="AddressBookEntry.Key"/>.</param>
    public static AddressBookView Build(
        TailnetSnapshot? tailnet,
        AccessSettings settings,
        IReadOnlyDictionary<string, bool>? hasFloo = null,
        IReadOnlyDictionary<string, string>? captions = null)
    {
        if (tailnet is not { Running: true })
        {
            return new AddressBookView([], 0, null, TailnetKnown: false);
        }

        var pcs = tailnet.Peers.Where(p => p.IsNetworkPc).ToList();
        var allowed = AccessRules.Reachable(settings, tailnet)
            .OrderByDescending(d => d.Online)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .Select(d =>
            {
                var key = AddressBookEntry.KeyOf(d);
                return new AddressBookEntry(
                    d,
                    hasFloo is not null && hasFloo.TryGetValue(key, out var found) ? found : null,
                    captions is not null && captions.TryGetValue(key, out var caption) ? caption : null);
            })
            .ToList();

        return new AddressBookView(allowed, pcs.Count - allowed.Count, tailnet.Self, TailnetKnown: true);
    }
}

/// <summary>Finds out whether Floo answers on a PC, without saying anything to it.</summary>
public static class FlooProbe
{
    /// <summary>
    /// Opens Floo's port and closes it again at once. Floo's host ignores such a connection
    /// without logging it. True when something accepted the connection.
    /// </summary>
    public static async Task<bool> AnswersAsync(System.Net.IPAddress address, int port, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        using var tcp = new System.Net.Sockets.TcpClient(address.AddressFamily);
        try
        {
            await tcp.ConnectAsync(address, port, deadline.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (e is System.Net.Sockets.SocketException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
}
