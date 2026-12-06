using System.Collections.Concurrent;
using System.Net;
using Floo.Core.Net;
using Floo.Core.Security;

namespace Floo.Tests;

/// <summary>
/// The admin panel's rules: which devices may connect, the settings file, the password and its
/// lockout. The Tailscale network here is the made-up one in <see cref="AddressBookTests.Status"/>.
/// </summary>
public class AccessTests
{
    private static readonly TailnetSnapshot Network = Tailnet.Parse(AddressBookTests.Status);

    private static IPAddress At(string address) => IPAddress.Parse(address);

    // ----- Who may connect -----

    [Theory]
    [InlineData("100.64.0.2", "LAPTOP-2")]   // an online Windows PC
    [InlineData("100.64.0.3", "Front-Desk")] // offline as far as Tailscale last knew, but connecting: fine
    [InlineData("100.64.0.1", "DESK-1")]     // this PC itself
    public void EveryOwnWindowsPc_MayConnect_OutOfTheBox(string address, string name)
    {
        var (device, refusal) = AccessRules.Incoming(new AccessSettings(), Network, At(address));

        Assert.Null(refusal);
        Assert.Equal(name, device?.Name);
    }

    [Theory]
    [InlineData("100.64.0.4", "is not a Windows PC")]         // a phone
    [InlineData("100.64.0.5", "is not a Windows PC")]         // a Linux box
    [InlineData("100.64.0.9", "shared in from another")]      // someone else's PC, shared in
    [InlineData("100.64.0.10", "routes other devices")]       // a subnet router: anything behind it would look like it
    [InlineData("100.64.0.11", "routes other devices")]
    [InlineData("100.64.200.1", "not a device on this PC's Tailscale network")]
    [InlineData("127.0.0.1", "not a device on this PC's Tailscale network")]
    public void EverythingElse_IsRefused_EvenWithEveryoneAllowed(string address, string because)
    {
        var (device, refusal) = AccessRules.Incoming(new AccessSettings(), Network, At(address));

        Assert.Null(device);
        Assert.Contains(because, refusal);
    }

    [Fact]
    public void WithIncomingLimited_OnlyTheTickedPcsGetIn()
    {
        var settings = new AccessSettings { IncomingFromAll = false, IncomingAllowed = [new AllowedPc("nLAPTOP", "LAPTOP-2")] };

        Assert.NotNull(AccessRules.Incoming(settings, Network, At("100.64.0.2")).Device);
        Assert.Contains("not on this PC's list", AccessRules.Incoming(settings, Network, At("100.64.0.7")).Refusal);

        // Ticked by ID, not by name: a device that takes a ticked PC's name is not let in.
        var impostor = new AccessSettings { IncomingFromAll = false, IncomingAllowed = [new AllowedPc("nSOMETHING-ELSE", "RECEPTION")] };
        Assert.Null(AccessRules.Incoming(impostor, Network, At("100.64.0.7")).Device);

        // This PC itself is never shut out of its own screen.
        Assert.NotNull(AccessRules.Incoming(settings, Network, At("100.64.0.1")).Device);
    }

    [Fact]
    public void WithoutTailscale_NobodyGetsIn()
    {
        var stopped = Tailnet.Parse("""{ "BackendState": "Stopped" }""");

        Assert.Null(AccessRules.Incoming(new AccessSettings(), null, At("100.64.0.2")).Device);
        Assert.Null(AccessRules.Incoming(new AccessSettings(), stopped, At("100.64.0.2")).Device);
    }

    [Fact]
    public async Task TheHostsGatekeeper_NamesTheViewerAsTailscaleKnowsIt()
    {
        var access = new TailnetViewerAccess(() => new AccessSettings(), _ => Task.FromResult<TailnetSnapshot?>(Network), _ => { });
        var key = new byte[] { 1, 2, 3 };

        var admitted = await access.AdmitAsync(At("100.64.0.2"), key, CancellationToken.None);
        var refused = await access.AdmitAsync(At("100.64.0.4"), key, CancellationToken.None);

        Assert.Equal("LAPTOP-2", admitted.Viewer?.Name);
        Assert.Equal("010203", admitted.Viewer?.KeyHash);
        Assert.Null(refused.Viewer);
        Assert.Contains("not a Windows PC", refused.Refusal);
    }

    [Fact]
    public async Task TheHostsGatekeeper_AsksTailscaleAgain_ForADeviceItHasNotSeen()
    {
        var reads = 0;
        TailnetSnapshot Read() => ++reads == 1
            ? Network with { Peers = Network.Peers.Where(p => p.Name != "LAPTOP-2").ToList() } // before the laptop joined
            : Network;
        var access = new TailnetViewerAccess(() => new AccessSettings(), _ => Task.FromResult<TailnetSnapshot?>(Read()), _ => { })
        {
            AskAgainAfter = TimeSpan.Zero,
        };

        await access.AdmitAsync(At("100.64.0.7"), [1], CancellationToken.None);
        var laptop = await access.AdmitAsync(At("100.64.0.2"), [1], CancellationToken.None);
        await access.AdmitAsync(At("100.64.0.7"), [1], CancellationToken.None);

        Assert.Equal("LAPTOP-2", laptop.Viewer?.Name);
        Assert.Equal(2, reads); // the known device after it reused the fresh list
    }

    [Fact]
    public async Task TheHostsGatekeeper_RefusesEveryone_WhenTheSettingsAreDamaged()
    {
        var logged = new ConcurrentQueue<string>();
        var access = new TailnetViewerAccess(
            () => throw new InvalidDataException("damaged"),
            _ => Task.FromResult<TailnetSnapshot?>(Network),
            logged.Enqueue);

        var result = await access.AdmitAsync(At("100.64.0.2"), [1], CancellationToken.None);

        Assert.Null(result.Viewer);
        Assert.Contains(logged, line => line.Contains("damaged"));
    }

    // ----- The settings file -----

    [Fact]
    public void Settings_StartOpen_AndSurviveAReopen()
    {
        using var temp = new TempDirectory();
        var store = AccessStore.Open(temp.Path);
        Assert.True(store.Settings.IncomingFromAll);
        Assert.True(store.Settings.OutgoingToAll);
        Assert.False(store.PasswordIsSet);

        store.SaveSettings(new AccessSettings
        {
            IncomingFromAll = false,
            IncomingAllowed = [new AllowedPc("nLAPTOP", "LAPTOP-2"), new AllowedPc("nLAPTOP", "duplicate"), new AllowedPc(" ", "blank")],
            OutgoingToAll = false,
            OutgoingAllowed = [new AllowedPc("nSPARE", "SPARE")],
        });
        var reopened = AccessStore.Open(temp.Path).Settings;

        Assert.False(reopened.IncomingFromAll);
        Assert.Equal([new AllowedPc("nLAPTOP", "LAPTOP-2")], reopened.IncomingAllowed);
        Assert.False(reopened.OutgoingToAll);
        Assert.Equal("SPARE", Assert.Single(reopened.OutgoingAllowed).Name);
    }

    [Fact]
    public void Settings_ChangedByTheService_ReachTheAgentWithoutARestart()
    {
        using var temp = new TempDirectory();
        var agent = AccessStore.Open(temp.Path);
        Assert.True(agent.Settings.IncomingFromAll);

        AccessStore.Open(temp.Path).SaveSettings(new AccessSettings { IncomingFromAll = false });

        Assert.False(agent.Settings.IncomingFromAll);
    }

    [Fact]
    public void Settings_ADamagedFile_IsRefusedRatherThanGuessed()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(Path.Combine(temp.Path, "access.json"), "{ not json");

        Assert.Throws<InvalidDataException>(() => AccessStore.Open(temp.Path).Settings);
    }

    [Fact]
    public void Settings_KeepOnlyAHashOfThePassword()
    {
        using var temp = new TempDirectory();
        var store = AccessStore.Open(temp.Path);

        store.SetPassword("correct horse");
        var onDisk = File.ReadAllText(Path.Combine(temp.Path, "access.json"));

        Assert.True(store.PasswordIsSet);
        Assert.True(AccessStore.Open(temp.Path).CheckPassword("correct horse"));
        Assert.False(store.CheckPassword("Correct horse"));
        Assert.DoesNotContain("correct horse", onDisk);
    }

    // ----- The password -----

    [Theory]
    [InlineData("", false)]
    [InlineData("12345", false)]
    [InlineData("123456", true)]
    [InlineData("a perfectly good passphrase", true)]
    [InlineData("tab\there", false)]
    public void Password_RulesForChoosingOne(string password, bool acceptable)
    {
        Assert.Equal(acceptable, AdminPassword.Problem(password) is null);
    }

    [Fact]
    public void Password_HashesAreSalted()
    {
        var first = AdminPassword.Create("same password");
        var second = AdminPassword.Create("same password");

        Assert.NotEqual(first.Hash, second.Hash);
        Assert.True(AdminPassword.Verify("same password", first));
        Assert.True(AdminPassword.Verify("same password", second));
        Assert.False(AdminPassword.Verify("same password", null));
        Assert.False(AdminPassword.Verify("same password", first with { Hash = "not base64!" }));
    }

    // ----- The service's desk -----

    private static AccessDesk Desk(AccessStore store, ConcurrentQueue<string>? log = null) =>
        new(store, (log ?? new ConcurrentQueue<string>()).Enqueue) { WrongPasswordDelay = TimeSpan.Zero };

    private static Task<AccessReply> Ask(AccessDesk desk, AccessRequest request, bool administrator = false) =>
        desk.AnswerAsync(request, () => administrator, CancellationToken.None);

    [Fact]
    public async Task Desk_TheFirstPasswordNeedsNoOldOne_LaterOnesDo()
    {
        using var temp = new TempDirectory();
        var desk = Desk(AccessStore.Open(temp.Path));

        var first = await Ask(desk, new AccessRequest { Op = AccessRequest.SetPassword, NewPassword = "first-pass" });
        var hijack = await Ask(desk, new AccessRequest { Op = AccessRequest.SetPassword, NewPassword = "someone-else" });
        var change = await Ask(desk, new AccessRequest { Op = AccessRequest.SetPassword, Password = "first-pass", NewPassword = "second-pass" });

        Assert.True(first.Ok);
        Assert.True(first.PasswordSet);
        Assert.False(hijack.Ok);
        Assert.True(change.Ok);
        Assert.True((await Ask(desk, new AccessRequest { Op = AccessRequest.Unlock, Password = "second-pass" })).Ok);
        Assert.False((await Ask(desk, new AccessRequest { Op = AccessRequest.Unlock, Password = "first-pass" })).Ok);
    }

    [Fact]
    public async Task Desk_RefusesATooShortPassword()
    {
        using var temp = new TempDirectory();
        var reply = await Ask(Desk(AccessStore.Open(temp.Path)), new AccessRequest { Op = AccessRequest.SetPassword, NewPassword = "123" });

        Assert.False(reply.Ok);
        Assert.Contains("at least", reply.Error);
    }

    [Fact]
    public async Task Desk_SavesSettings_OnlyWithThePassword()
    {
        using var temp = new TempDirectory();
        var store = AccessStore.Open(temp.Path);
        var desk = Desk(store);
        var closed = new AccessSettings { IncomingFromAll = false };

        var beforeAnyPassword = await Ask(desk, new AccessRequest { Op = AccessRequest.Save, Settings = closed });
        store.SetPassword("the-password");
        var wrong = await Ask(desk, new AccessRequest { Op = AccessRequest.Save, Password = "guess", Settings = closed });
        Assert.True(store.Settings.IncomingFromAll);

        var right = await Ask(desk, new AccessRequest { Op = AccessRequest.Save, Password = "the-password", Settings = closed });

        Assert.False(beforeAnyPassword.Ok);
        Assert.False(wrong.Ok);
        Assert.True(right.Ok);
        Assert.False(store.Settings.IncomingFromAll);
        Assert.False(right.Settings?.IncomingFromAll);
    }

    [Fact]
    public async Task Desk_AnyoneMayRead_TheSettingsButNotThePassword()
    {
        using var temp = new TempDirectory();
        var store = AccessStore.Open(temp.Path);
        store.SetPassword("the-password");

        var reply = await Ask(Desk(store), new AccessRequest { Op = AccessRequest.Get });
        var line = LocalAccess.Encode(reply);

        var stored = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(temp.Path, "access.json")))
            .RootElement.GetProperty("password");

        Assert.True(reply.Ok);
        Assert.True(reply.PasswordSet);
        Assert.NotNull(reply.Settings);
        Assert.DoesNotContain(stored.GetProperty("hash").GetString()!, line);
        Assert.DoesNotContain(stored.GetProperty("salt").GetString()!, line);
    }

    [Fact]
    public async Task Desk_LocksOut_AfterRepeatedWrongPasswords()
    {
        using var temp = new TempDirectory();
        var store = AccessStore.Open(temp.Path);
        store.SetPassword("the-password");
        var log = new ConcurrentQueue<string>();
        var desk = new AccessDesk(store, log.Enqueue) { WrongPasswordDelay = TimeSpan.Zero, WrongBeforeLockout = 3 };

        for (var i = 0; i < 3; i++)
        {
            Assert.False((await Ask(desk, new AccessRequest { Op = AccessRequest.Unlock, Password = $"guess {i}" })).Ok);
        }

        // Locked: even the right password is refused for now.
        var locked = await Ask(desk, new AccessRequest { Op = AccessRequest.Unlock, Password = "the-password" });

        Assert.False(locked.Ok);
        Assert.Contains("Too many wrong passwords", locked.Error);
        Assert.Contains(log, line => line.Contains("locked"));
    }

    [Fact]
    public async Task Desk_ResetsAForgottenPassword_OnlyForAnAdministrator()
    {
        using var temp = new TempDirectory();
        var store = AccessStore.Open(temp.Path);
        store.SetPassword("forgotten");
        store.SaveSettings(new AccessSettings { OutgoingToAll = false });
        var desk = Desk(store);

        var ordinaryUser = await Ask(desk, new AccessRequest { Op = AccessRequest.ResetPassword }, administrator: false);
        Assert.False(ordinaryUser.Ok);
        Assert.True(store.PasswordIsSet);

        var administrator = await Ask(desk, new AccessRequest { Op = AccessRequest.ResetPassword }, administrator: true);
        Assert.True(administrator.Ok);
        Assert.False(store.PasswordIsSet);
        Assert.False(store.Settings.OutgoingToAll); // the settings themselves are kept
    }

    [Fact]
    public void LocalAccess_RequestsRoundTripAsOneLine()
    {
        var request = new AccessRequest
        {
            Op = AccessRequest.Save,
            Password = "line\nbreak \"quoted\"",
            Settings = new AccessSettings { IncomingFromAll = false, IncomingAllowed = [new AllowedPc("nA", "PC A")] },
        };

        var line = LocalAccess.Encode(request);
        var back = LocalAccess.DecodeRequest(line);

        Assert.DoesNotContain('\n', line);
        Assert.Equal(request.Password, back?.Password);
        Assert.Equal("PC A", Assert.Single(back!.Settings!.IncomingAllowed).Name);
        Assert.Null(LocalAccess.DecodeRequest("not json"));
    }
}
