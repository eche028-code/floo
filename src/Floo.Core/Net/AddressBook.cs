using System.Net;
using Floo.Core.Security;

namespace Floo.Core.Net;

public enum Presence
{
    /// <summary>Tailscale could not be asked, or does not know this address.</summary>
    Unknown,
    Online,
    Offline,
}

/// <summary>One line of the address book.</summary>
/// <param name="Name">What to call the PC.</param>
/// <param name="Address">Where to reach it.</param>
/// <param name="Host">The paired-host record, or null for a PC on the network that is not paired yet.</param>
/// <param name="Device">What Tailscale knows about it, or null.</param>
/// <param name="IsThisPc">True when the entry is the PC the address book is running on.</param>
public sealed record AddressBookEntry(string Name, string? Address, PeerRecord? Host, TailnetDevice? Device, bool IsThisPc)
{
    public bool IsPaired => Host is not null;

    public Presence Presence => IsThisPc
        ? Presence.Online
        : Device is null ? Presence.Unknown : Device.Online ? Presence.Online : Presence.Offline;

    /// <summary>A stable key for the entry, for matching it up across refreshes.</summary>
    public string Key => Host is not null ? $"paired:{Host.KeyHash}" : $"device:{Address}";
}

/// <param name="Paired">The PCs this one can connect to, in name order.</param>
/// <param name="Others">Windows PCs on the Tailscale network that are not paired yet; online ones first.</param>
/// <param name="Self">This PC as Tailscale sees it, or null.</param>
/// <param name="TailnetKnown">False when Tailscale could not be asked, so presence is unknown.</param>
public sealed record AddressBookView(
    IReadOnlyList<AddressBookEntry> Paired,
    IReadOnlyList<AddressBookEntry> Others,
    TailnetDevice? Self,
    bool TailnetKnown);

/// <summary>
/// Puts together what the address book shows: the paired PCs from this PC's own list, and
/// whether each is online from Tailscale's device list, plus the Windows PCs on the network
/// that could be paired. Being on the network grants nothing: connecting still needs pairing.
/// </summary>
public static class AddressBook
{
    public static AddressBookView Build(IReadOnlyList<PeerRecord> hosts, TailnetSnapshot? tailnet, string localName)
    {
        var devices = new List<TailnetDevice>();
        if (tailnet is { Running: true })
        {
            if (tailnet.Self is not null)
            {
                devices.Add(tailnet.Self);
            }

            devices.AddRange(tailnet.Peers);
        }

        var matched = new HashSet<TailnetDevice>();
        var paired = new List<AddressBookEntry>();
        foreach (var host in hosts)
        {
            var device = Match(host, devices);
            if (device is not null)
            {
                matched.Add(device);
            }

            var isThisPc = device?.IsSelf == true || string.Equals(host.Name, localName, StringComparison.OrdinalIgnoreCase);
            paired.Add(new AddressBookEntry(host.Name, host.Address, host, device, isThisPc));
        }

        paired.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        var others = devices
            .Where(d => !d.IsSelf && d.IsWindows && !matched.Contains(d))
            .OrderByDescending(d => d.Online)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .Select(d => new AddressBookEntry(d.Name, d.Address.ToString(), null, d, IsThisPc: false))
            .ToList();

        return new AddressBookView(paired, others, tailnet is { Running: true } ? tailnet.Self : null, tailnet is { Running: true });
    }

    /// <summary>The device at the host's address; failing that, the one device with the host's name.</summary>
    private static TailnetDevice? Match(PeerRecord host, List<TailnetDevice> devices)
    {
        if (IPAddress.TryParse(host.Address, out var address))
        {
            var byAddress = devices.FirstOrDefault(d => d.Address.Equals(address));
            if (byAddress is not null)
            {
                return byAddress;
            }
        }

        var byName = devices.Where(d => d.IsCalled(host.Name)).Take(2).ToList();
        return byName.Count == 1 ? byName[0] : null;
    }
}
