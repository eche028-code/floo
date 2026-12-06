using System.Net;
using Floo.Core.Net;
using Floo.Core.Security;
using Floo.Core.Wire;

namespace Floo.Tests;

/// <summary>Reading Tailscale's device list and building the address book from it. All devices here are made up.</summary>
public class AddressBookTests
{
    private const string Status = """
        {
          "Version": "1.80.0",
          "BackendState": "Running",
          "Self": { "HostName": "DESK-1", "DNSName": "desk-1.example.ts.net.", "OS": "windows",
                    "TailscaleIPs": ["100.64.0.1", "fd7a:115c:a1e0::1"], "Online": true },
          "Peer": {
            "nodekey:a": { "HostName": "LAPTOP-2", "DNSName": "laptop-2.example.ts.net.", "OS": "windows",
                           "TailscaleIPs": ["100.64.0.2"], "Online": true },
            "nodekey:b": { "HostName": "Front-Desk", "DNSName": "front-desk.example.ts.net.", "OS": "windows",
                           "TailscaleIPs": ["100.64.0.3"], "Online": false },
            "nodekey:c": { "HostName": "phone", "DNSName": "phone.example.ts.net.", "OS": "iOS",
                           "TailscaleIPs": ["100.64.0.4"], "Online": true },
            "nodekey:d": { "HostName": "localhost", "DNSName": "nas.example.ts.net.", "OS": "linux",
                           "TailscaleIPs": ["fd7a:115c:a1e0::5", "100.64.0.5"], "Online": true },
            "nodekey:e": { "HostName": "SPARE", "DNSName": "spare.example.ts.net.", "OS": "windows",
                           "TailscaleIPs": ["100.64.0.6"], "Online": false },
            "nodekey:f": { "HostName": "RECEPTION", "DNSName": "reception.example.ts.net.", "OS": "windows",
                           "TailscaleIPs": ["100.64.0.7"], "Online": true },
            "nodekey:g": { "HostName": "no-ipv4", "OS": "windows", "TailscaleIPs": ["fd7a:115c:a1e0::8"], "Online": true }
          }
        }
        """;

    [Fact]
    public void Tailnet_ReadsDevicesFromTailscaleStatus()
    {
        var snapshot = Tailnet.Parse(Status);

        Assert.True(snapshot.Running);
        Assert.Equal("DESK-1", snapshot.Self?.Name);
        Assert.Equal(IPAddress.Parse("100.64.0.1"), snapshot.Self?.Address);
        Assert.True(snapshot.Self?.IsSelf);

        // A device without a Tailscale IPv4 address cannot be reached by Floo and is left out.
        Assert.Equal(6, snapshot.Peers.Count);
        Assert.DoesNotContain(snapshot.Peers, d => d.Name == "no-ipv4");

        var nas = Assert.Single(snapshot.Peers, d => d.Address.Equals(IPAddress.Parse("100.64.0.5")));
        Assert.Equal("nas", nas.Name); // "localhost" is no name; the MagicDNS name is used instead
        Assert.False(nas.IsWindows);

        var frontDesk = Assert.Single(snapshot.Peers, d => d.Name == "Front-Desk");
        Assert.False(frontDesk.Online);
        Assert.Equal("front-desk.example.ts.net", frontDesk.DnsName);
    }

    [Fact]
    public void Tailnet_ReportsAStoppedTailscale()
    {
        var snapshot = Tailnet.Parse("""{ "BackendState": "Stopped", "Self": null, "Peer": null }""");

        Assert.False(snapshot.Running);
        Assert.Null(snapshot.Self);
        Assert.Empty(snapshot.Peers);
    }

    [Fact]
    public void AddressBook_MatchesPairedPcs_AndListsTheOthers()
    {
        var hosts = new[]
        {
            Host("LAPTOP-2", "100.64.0.2"),
            Host("front-desk", "100.99.0.99"), // its address changed; found by name instead
            Host("Office", "192.168.1.20"),   // not a Tailscale address at all
        };

        var view = AddressBook.Build(hosts, Tailnet.Parse(Status), "DESK-1");

        Assert.True(view.TailnetKnown);
        Assert.Equal("DESK-1", view.Self?.Name);
        Assert.Equal(["front-desk", "LAPTOP-2", "Office"], view.Paired.Select(e => e.Name));
        Assert.Equal(Presence.Offline, view.Paired[0].Presence);
        Assert.Equal(Presence.Online, view.Paired[1].Presence);
        Assert.Equal(Presence.Unknown, view.Paired[2].Presence);
        Assert.All(view.Paired, e => Assert.True(e.IsPaired));

        // Unpaired Windows PCs only, online ones first; phones, servers and this PC are left out.
        Assert.Equal(["RECEPTION", "SPARE"], view.Others.Select(e => e.Name));
        Assert.Equal("100.64.0.7", view.Others[0].Address);
        Assert.All(view.Others, e => Assert.False(e.IsPaired));
    }

    [Fact]
    public void AddressBook_RecognisesThisPc()
    {
        var view = AddressBook.Build([Host("DESK-1", "100.64.0.1")], Tailnet.Parse(Status), "DESK-1");

        var self = Assert.Single(view.Paired);
        Assert.True(self.IsThisPc);
        Assert.Equal(Presence.Online, self.Presence);
    }

    [Fact]
    public void AddressBook_WithoutTailscale_StillListsPairedPcs()
    {
        var view = AddressBook.Build([Host("LAPTOP-2", "100.64.0.2")], tailnet: null, "DESK-1");

        Assert.False(view.TailnetKnown);
        Assert.Equal(Presence.Unknown, Assert.Single(view.Paired).Presence);
        Assert.Empty(view.Others);
    }

    [Fact]
    public void AddressBook_DoesNotGuess_WhenTwoDevicesShareAName()
    {
        const string twins = """
            {
              "BackendState": "Running",
              "Peer": {
                "a": { "HostName": "PC", "OS": "windows", "TailscaleIPs": ["100.64.1.1"], "Online": true },
                "b": { "HostName": "PC", "OS": "windows", "TailscaleIPs": ["100.64.1.2"], "Online": false }
              }
            }
            """;

        var view = AddressBook.Build([Host("PC", "100.64.9.9")], Tailnet.Parse(twins), "DESK-1");

        Assert.Equal(Presence.Unknown, Assert.Single(view.Paired).Presence);
        Assert.Equal(2, view.Others.Count);
    }

    [Fact]
    public void Hello_CarriesTheScreenClaim()
    {
        var hello = new Hello(Protocol.Version, HelloMode.Session, "Laptop", "0.4.0", ScreenClaim.TakeOver);

        Assert.Equal(hello, Hello.Decode(hello.Encode()));
    }

    [Fact]
    public void Hello_RejectsAPairingThatClaimsTheScreen()
    {
        var bytes = new Hello(Protocol.Version, HelloMode.Pair, "Laptop", "0.4.0", ScreenClaim.Ask).Encode();

        Assert.Throws<ProtocolException>(() => Hello.Decode(bytes));
    }

    [Fact]
    public void HelloAck_CarriesWhoIsUsingTheScreen()
    {
        var ack = new HelloAck(Protocol.Version, HelloStatus.Busy, "Desktop", "Laptop");

        Assert.Equal(ack, HelloAck.Decode(ack.Encode()));
    }

    private static PeerRecord Host(string name, string address) => new()
    {
        Name = name,
        KeyHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name))),
        Address = address,
        Port = Protocol.DefaultPort,
    };
}
