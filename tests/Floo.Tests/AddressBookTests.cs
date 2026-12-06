using System.Net;
using Floo.Core.Net;
using Floo.Core.Security;
using Floo.Core.Wire;

namespace Floo.Tests;

/// <summary>Reading Tailscale's device list and building the address book from it. All devices here are made up.</summary>
public class AddressBookTests
{
    internal const string Status = """
        {
          "Version": "1.80.0",
          "BackendState": "Running",
          "Self": { "ID": "nSELF", "HostName": "DESK-1", "DNSName": "desk-1.example.ts.net.", "OS": "windows",
                    "TailscaleIPs": ["100.64.0.1", "fd7a:115c:a1e0::1"], "Online": true },
          "Peer": {
            "nodekey:a": { "ID": "nLAPTOP", "HostName": "LAPTOP-2", "DNSName": "laptop-2.example.ts.net.", "OS": "windows",
                           "TailscaleIPs": ["100.64.0.2"], "AllowedIPs": ["100.64.0.2/32"], "Online": true },
            "nodekey:b": { "ID": "nFRONT", "HostName": "Front-Desk", "DNSName": "front-desk.example.ts.net.", "OS": "windows",
                           "TailscaleIPs": ["100.64.0.3"], "Online": false },
            "nodekey:c": { "ID": "nPHONE", "HostName": "phone", "DNSName": "phone.example.ts.net.", "OS": "iOS",
                           "TailscaleIPs": ["100.64.0.4"], "Online": true },
            "nodekey:d": { "ID": "nNAS", "HostName": "localhost", "DNSName": "nas.example.ts.net.", "OS": "linux",
                           "TailscaleIPs": ["fd7a:115c:a1e0::5", "100.64.0.5"], "Online": true },
            "nodekey:e": { "ID": "nSPARE", "HostName": "SPARE", "DNSName": "spare.example.ts.net.", "OS": "windows",
                           "TailscaleIPs": ["100.64.0.6"], "Online": false },
            "nodekey:f": { "ID": "nRECEPTION", "HostName": "RECEPTION", "DNSName": "reception.example.ts.net.", "OS": "windows",
                           "TailscaleIPs": ["100.64.0.7", "fd7a:115c:a1e0::7"],
                           "AllowedIPs": ["100.64.0.7/32", "fd7a:115c:a1e0::7/128"], "Online": true },
            "nodekey:g": { "ID": "nNOV4", "HostName": "no-ipv4", "OS": "windows", "TailscaleIPs": ["fd7a:115c:a1e0::8"], "Online": true },
            "nodekey:h": { "ID": "nFRIEND", "HostName": "FRIENDS-PC", "OS": "windows", "TailscaleIPs": ["100.64.0.9"],
                           "ShareeNode": true, "Online": true },
            "nodekey:i": { "ID": "nROUTER", "HostName": "SHOP-ROUTER", "OS": "windows", "TailscaleIPs": ["100.64.0.10"],
                           "AllowedIPs": ["100.64.0.10/32", "192.168.1.0/24"], "PrimaryRoutes": ["192.168.1.0/24"], "Online": true },
            "nodekey:j": { "ID": "nROUTER2", "HostName": "BACK-ROOM", "OS": "windows", "TailscaleIPs": ["100.64.0.11"],
                           "AllowedIPs": ["100.64.0.11/32", "10.0.0.0/8"], "Online": true }
          }
        }
        """;

    [Fact]
    public void Tailnet_ReadsDevicesFromTailscaleStatus()
    {
        var snapshot = Tailnet.Parse(Status);

        Assert.True(snapshot.Running);
        Assert.Equal("DESK-1", snapshot.Self?.Name);
        Assert.Equal("nSELF", snapshot.Self?.Id);
        Assert.Equal(IPAddress.Parse("100.64.0.1"), snapshot.Self?.Address);
        Assert.True(snapshot.Self?.IsSelf);

        // A device without a Tailscale IPv4 address cannot be reached by Floo and is left out.
        Assert.Equal(9, snapshot.Peers.Count);
        Assert.DoesNotContain(snapshot.Peers, d => d.Name == "no-ipv4");

        var nas = Assert.Single(snapshot.Peers, d => d.Address.Equals(IPAddress.Parse("100.64.0.5")));
        Assert.Equal("Nas", nas.Name); // "localhost" is no name; the Tailscale machine name is used instead
        Assert.Null(nas.ComputerName);
        Assert.False(nas.IsWindows);

        var frontDesk = Assert.Single(snapshot.Peers, d => d.Name == "Front-Desk");
        Assert.False(frontDesk.Online);
        Assert.Equal("front-desk.example.ts.net", frontDesk.DnsName);
        Assert.Equal("nFRONT", frontDesk.Id);
    }

    [Theory]
    [InlineData("DESKTOP-ABC1234", "front-office", "Front Office")]       // renamed in Tailscale's admin console
    [InlineData("DESKTOP-ABC1234", "back-room-pc-2", "Back Room Pc 2")]
    [InlineData("MSI", "msi", "MSI")]                                     // never renamed: Windows' own name, as Windows has it
    [InlineData("Main_Server", "main-server", "Main_Server")]             // Tailscale's automatic web-safe form of it
    [InlineData("Phone of Sam", "phone-of-sam", "Phone of Sam")]
    [InlineData(null, "nas", "Nas")]                                        // no computer name reported
    [InlineData("DESKTOP-ABC1234", null, "DESKTOP-ABC1234")]                // no MagicDNS name
    [InlineData(null, null, null)]
    public void Tailnet_CallsAPcByItsTailscaleName(string? computerName, string? machineName, string? expected)
    {
        Assert.Equal(expected, Tailnet.FriendlyName(computerName, machineName));
    }

    [Fact]
    public void Tailnet_ARenamedPc_CanStillBeFoundByAnyOfItsNames()
    {
        var renamed = Assert.Single(Tailnet.Parse("""
            {
              "BackendState": "Running",
              "Peer": { "a": { "ID": "nA", "HostName": "DESKTOP-ABC1234", "DNSName": "front-office.example.ts.net.",
                               "OS": "windows", "TailscaleIPs": ["100.64.3.1"], "Online": true } }
            }
            """).Peers);

        Assert.Equal("Front Office", renamed.Name);
        Assert.Equal("DESKTOP-ABC1234", renamed.ComputerName);
        Assert.True(renamed.IsCalled("Front Office"));
        Assert.True(renamed.IsCalled("front-office"));
        Assert.True(renamed.IsCalled("desktop-abc1234"));
        Assert.False(renamed.IsCalled("Front"));
    }

    [Fact]
    public void Tailnet_TellsOwnWindowsPcsFromEverythingElse()
    {
        var snapshot = Tailnet.Parse(Status);
        TailnetDevice Named(string name) => Assert.Single(snapshot.Peers, d => d.Name == name);

        Assert.True(Named("LAPTOP-2").IsNetworkPc);
        Assert.True(Named("RECEPTION").IsNetworkPc); // its own addresses, IPv6 included, are not routes
        Assert.False(Named("phone").IsNetworkPc);
        Assert.False(Named("Nas").IsNetworkPc);

        Assert.True(Named("FRIENDS-PC").IsShared);
        Assert.False(Named("FRIENDS-PC").IsNetworkPc);

        // Subnet routers: told by their primary routes, or by allowed addresses wider than their own.
        Assert.True(Named("SHOP-ROUTER").RoutesOthers);
        Assert.True(Named("BACK-ROOM").RoutesOthers);
        Assert.False(Named("BACK-ROOM").IsNetworkPc);
        Assert.False(Named("LAPTOP-2").RoutesOthers);
    }

    [Fact]
    public void Tailnet_FindsADeviceByAddress_ThisPcIncluded()
    {
        var snapshot = Tailnet.Parse(Status);

        Assert.True(snapshot.Find(IPAddress.Parse("100.64.0.1"))?.IsSelf);
        Assert.Equal("LAPTOP-2", snapshot.Find(IPAddress.Parse("100.64.0.2"))?.Name);
        Assert.Equal("LAPTOP-2", snapshot.Find(IPAddress.Parse("::ffff:100.64.0.2"))?.Name);
        Assert.Null(snapshot.Find(IPAddress.Parse("100.64.9.9")));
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
    public void AddressBook_ListsEveryOwnWindowsPc_OnlineOnesFirst()
    {
        var view = AddressBook.Build(Tailnet.Parse(Status), new AccessSettings());

        Assert.True(view.TailnetKnown);
        Assert.Equal("DESK-1", view.Self?.Name);
        Assert.Equal(["LAPTOP-2", "RECEPTION", "Front-Desk", "SPARE"], view.Pcs.Select(e => e.Name));
        Assert.Equal(0, view.Hidden);
        Assert.Equal(Presence.Online, view.Pcs[0].Presence);
        Assert.Equal(Presence.Offline, view.Pcs[2].Presence);
        Assert.Equal("100.64.0.7", view.Pcs[1].Address);
        Assert.Equal("nLAPTOP", view.Pcs[0].Key);
        Assert.All(view.Pcs, e => Assert.Null(e.HasFloo));
    }

    [Fact]
    public void AddressBook_ConnectsWithoutAPinnedKey()
    {
        var host = AddressBook.Build(Tailnet.Parse(Status), new AccessSettings()).Pcs[0].Host;

        Assert.Equal("LAPTOP-2", host.Name);
        Assert.Equal("100.64.0.2", host.Address);
        Assert.Equal(string.Empty, host.KeyHash);
    }

    [Fact]
    public void AddressBook_ShowsOnlyTheTickedPcs_WhenOutgoingIsLimited()
    {
        var settings = new AccessSettings
        {
            OutgoingToAll = false,
            OutgoingAllowed = [new AllowedPc("nSPARE", "SPARE"), new AllowedPc("nFRIEND", "FRIENDS-PC")],
        };

        var view = AddressBook.Build(Tailnet.Parse(Status), settings);

        // A shared-in device stays out even when ticked: it is not one of this person's PCs.
        Assert.Equal(["SPARE"], view.Pcs.Select(e => e.Name));
        Assert.Equal(3, view.Hidden);
    }

    [Fact]
    public void AddressBook_CarriesWhatTheFlooCheckFound()
    {
        var found = new Dictionary<string, bool> { ["nLAPTOP"] = true, ["nRECEPTION"] = false };

        var view = AddressBook.Build(Tailnet.Parse(Status), new AccessSettings(), found);

        Assert.True(view.Pcs.Single(e => e.Name == "LAPTOP-2").HasFloo);
        Assert.False(view.Pcs.Single(e => e.Name == "RECEPTION").HasFloo);
        Assert.Null(view.Pcs.Single(e => e.Name == "SPARE").HasFloo);
    }

    [Fact]
    public void AddressBook_WithoutTailscale_IsEmpty()
    {
        var view = AddressBook.Build(tailnet: null, new AccessSettings());

        Assert.False(view.TailnetKnown);
        Assert.Empty(view.Pcs);
    }

    [Fact]
    public async Task FlooProbe_TellsAnOpenPortFromAClosedOne()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var open = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            Assert.True(await FlooProbe.AnswersAsync(IPAddress.Loopback, open, TimeSpan.FromSeconds(3)));
        }
        finally
        {
            listener.Stop();
        }

        Assert.False(await FlooProbe.AnswersAsync(IPAddress.Loopback, open, TimeSpan.FromSeconds(3)));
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
}
