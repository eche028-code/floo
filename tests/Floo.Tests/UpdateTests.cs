using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Floo.Core.Net;
using Floo.Core.Update;
using Floo.Core.Wire;
using static Floo.Tests.PairingAndSessionTests;

namespace Floo.Tests;

/// <summary>
/// Updates: signed release descriptions, the download checks, and one PC asking another to
/// update over a real encrypted loopback connection. Nothing here touches GitHub or installs anything.
/// </summary>
public class UpdateTests
{
    private static readonly ECDsa TestKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly string[] Trusted = [Convert.ToBase64String(TestKey.ExportSubjectPublicKeyInfo())];
    private static readonly byte[] InstallerBytes = Encoding.UTF8.GetBytes("pretend this is FlooInstall.exe, version 0.6.0");

    // ----- Signed releases -----

    [Fact]
    public void SignedRelease_ReadsBack_WithItsKey()
    {
        var release = Release();

        var read = ReleaseSignature.Verify(ReleaseSignature.Sign(release, TestKey), Trusted);

        Assert.Equal(release, read);
    }

    [Fact]
    public void ReleaseWithAnAlteredDescription_IsRefused()
    {
        var envelope = JsonNode.Parse(ReleaseSignature.Sign(Release(), TestKey))!;
        var altered = Release("9.9.9").ToJson();
        envelope["manifest"] = Convert.ToBase64String(altered);

        var error = Assert.Throws<UpdateException>(
            () => ReleaseSignature.Verify(Encoding.UTF8.GetBytes(envelope.ToJsonString()), Trusted));
        Assert.Contains("not signed with Floo's release key", error.Message);
    }

    [Fact]
    public void ReleaseSignedWithAnotherKey_IsRefused()
    {
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        Assert.Throws<UpdateException>(() => ReleaseSignature.Verify(ReleaseSignature.Sign(Release(), stranger), Trusted));
    }

    [Theory]
    [InlineData("..\\FlooInstall.exe")]
    [InlineData("C:\\Windows\\evil.exe")]
    [InlineData("FlooInstall.msi")]
    [InlineData("")]
    public void ReleaseNamingAnOddInstallerFile_IsRefused(string installer)
    {
        var json = Release() with { Installer = installer };

        Assert.Throws<UpdateException>(() => ReleaseManifest.Parse(json.ToJson()));
    }

    [Fact]
    public void FloosOwnReleaseKey_IsAP256PublicKey()
    {
        var key = Assert.Single(ReleaseKeys.Trusted);
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(key), out _);

        Assert.Equal(256, ecdsa.KeySize);
    }

    [Theory]
    [InlineData("0.5.1", "0.5.0", true)]
    [InlineData("0.10.0", "0.9.9", true)]
    [InlineData("1.0.0", "0.99.99", true)]
    [InlineData("0.5.0", "0.5.0+6e53eaa", false)]
    [InlineData("0.4.9", "0.5.0", false)]
    [InlineData("0.5", "0.4.0", false)]
    [InlineData("nonsense", "0.4.0", false)]
    [InlineData("0.5.0", null, false)]
    public void Versions_CompareAsNumbers(string? candidate, string? current, bool newer) =>
        Assert.Equal(newer, FlooVersion.IsNewer(candidate, current));

    // ----- Downloading -----

    [Fact]
    public async Task Updater_FindsTheNewestRelease_AndDownloadsAMatchingInstaller()
    {
        var release = Release();
        using var http = new HttpClient(new FakeGitHub(ReleaseSignature.Sign(release, TestKey), InstallerBytes));
        var updater = new Updater(http, TestSource, Trusted);
        using var folder = new TempDirectory();
        var path = Path.Combine(folder.Path, "FlooInstall.exe");
        var reported = new List<int>();

        var latest = await updater.GetLatestAsync(CancellationToken.None);
        await updater.DownloadAsync(latest, path, new InlineProgress(reported.Add), CancellationToken.None);

        Assert.Equal("0.6.0", latest.Version);
        Assert.Equal(InstallerBytes, await File.ReadAllBytesAsync(path));
        Assert.Equal(100, reported[^1]);
    }

    [Fact]
    public async Task Updater_DeletesAnInstallerThatDoesNotMatchTheSignedRelease()
    {
        var release = Release();
        var swapped = (byte[])InstallerBytes.Clone();
        swapped[0] ^= 0xFF; // same size, different content
        using var http = new HttpClient(new FakeGitHub(ReleaseSignature.Sign(release, TestKey), swapped));
        var updater = new Updater(http, TestSource, Trusted);
        using var folder = new TempDirectory();
        var path = Path.Combine(folder.Path, "FlooInstall.exe");

        var error = await Assert.ThrowsAsync<UpdateException>(() => updater.DownloadAsync(release, path, null, CancellationToken.None));

        Assert.Contains("does not match the signed release", error.Message);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Updater_RefusesAnInstallerOfTheWrongSize()
    {
        var release = Release();
        using var http = new HttpClient(new FakeGitHub(ReleaseSignature.Sign(release, TestKey), [.. InstallerBytes, 0x00]));
        var updater = new Updater(http, TestSource, Trusted);
        using var folder = new TempDirectory();
        var path = Path.Combine(folder.Path, "FlooInstall.exe");

        await Assert.ThrowsAsync<UpdateException>(() => updater.DownloadAsync(release, path, null, CancellationToken.None));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Updater_SaysSo_WhenNothingIsPublishedYet()
    {
        using var http = new HttpClient(new FakeGitHub(envelope: null, installer: []));
        var updater = new Updater(http, TestSource, Trusted);

        var error = await Assert.ThrowsAsync<UpdateException>(() => updater.GetLatestAsync(CancellationToken.None));
        Assert.Contains("No Floo release has been published", error.Message);
    }

    // ----- The service's answers -----

    [Theory]
    [InlineData("STARTED\t0.5.0\t0.6.0", UpdateState.Started, "0.5.0", "0.6.0")]
    [InlineData("CURRENT\t0.6.0", UpdateState.UpToDate, "0.6.0", "0.6.0")]
    [InlineData("BUSY\t0.6.0", UpdateState.AlreadyUpdating, "", "0.6.0")]
    [InlineData("ERR\tGitHub did not answer in time.", UpdateState.Failed, "", "")]
    [InlineData(null, UpdateState.Failed, "", "")]
    [InlineData("SOMETHING-NEW\tx", UpdateState.Failed, "", "")]
    public void LocalUpdate_ReadsTheServicesFirstAnswer(string? line, UpdateState state, string from, string to)
    {
        var answer = LocalUpdate.Parse(line);

        Assert.Equal(state, answer.State);
        Assert.Equal(from, answer.From);
        Assert.Equal(to, answer.To);
    }

    // ----- On the wire -----

    [Fact]
    public void UpdateRequest_IgnoresFieldsALaterVersionAddsAtTheEnd()
    {
        var bytes = new UpdateRequest(9, "Laptop", "1.2.3", TakeOver: true).Encode().Concat(new byte[] { 1, 2, 3, 4 }).ToArray();

        var request = UpdateRequest.Decode(bytes);

        Assert.True(UpdateRequest.Is(bytes));
        Assert.Equal(new UpdateRequest(9, "Laptop", "1.2.3", true), request);
    }

    [Fact]
    public void UpdateReply_RoundTrips_AndFitsBeforeSignIn()
    {
        var reply = new UpdateReply(Protocol.Version, UpdateReplyStatus.NotUpdated, "Desktop", new string('é', 500));

        var bytes = reply.Encode();
        var read = UpdateReply.Decode(bytes);

        Assert.True(bytes.Length <= Protocol.PreAuthMaxPayload);
        Assert.Equal(UpdateReply.MaxDetailLength, read.Detail.Length);
        Assert.Equal(UpdateReplyStatus.NotUpdated, read.Status);
    }

    // ----- One PC asking another -----

    [Fact]
    public async Task PairedPc_CanAskAHostToUpdate()
    {
        var askedBy = new List<string>();
        await using var host = TestHost.Start("Desktop", update: (viewer, _) =>
        {
            askedBy.Add(viewer);
            return Task.FromResult(new UpdateAnswer(UpdateState.Started, "0.5.0", "0.6.0"));
        });
        using var laptop = await PairedViewerAsync(host, "Laptop");

        var reply = await RequestAsync(laptop);

        Assert.Equal(UpdateReplyStatus.Started, reply.Status);
        Assert.Equal("0.5.0 to 0.6.0", reply.Detail);
        Assert.Equal("Desktop", reply.DeviceName);
        Assert.Equal(["Laptop"], askedBy);
        Assert.Contains(host.Log, line => line.Contains("\"Laptop\" asked this PC to update Floo"));
    }

    [Fact]
    public async Task HostAlreadyUpToDate_SaysWhichVersionItHas()
    {
        await using var host = TestHost.Start("Desktop", update: (_, _) =>
            Task.FromResult(new UpdateAnswer(UpdateState.UpToDate, "0.6.0", "0.6.0")));
        using var laptop = await PairedViewerAsync(host, "Laptop");

        var reply = await RequestAsync(laptop);

        Assert.Equal(UpdateReplyStatus.UpToDate, reply.Status);
        Assert.Equal("0.6.0", reply.Detail);
    }

    [Fact]
    public async Task UpdateRequest_FromAPcTheHostNoLongerKnows_IsRefused()
    {
        var asked = false;
        await using var host = TestHost.Start("Desktop", update: (_, _) =>
        {
            asked = true;
            return Task.FromResult(new UpdateAnswer(UpdateState.Started, "0.5.0", "0.6.0"));
        });
        using var laptop = await PairedViewerAsync(host, "Laptop");
        host.Viewers.Remove("Laptop");

        var reply = await RequestAsync(laptop);

        Assert.Equal(UpdateReplyStatus.NotPaired, reply.Status);
        Assert.False(asked);
    }

    [Fact]
    public async Task UpdateRequest_WaitsForTheScreen_UnlessItTakesOver()
    {
        await using var host = TestHost.Start("Desktop", _ => new IdleSession(), (_, _) =>
            Task.FromResult(new UpdateAnswer(UpdateState.Started, "0.5.0", "0.6.0")));
        using var laptop = await PairedViewerAsync(host, "Laptop");
        using var office = await PairedViewerAsync(host, "Office");
        await using var session = await ViewerClient.ConnectAsync(
            laptop.Identity, laptop.Hosts.FindByName("Desktop")!, laptop.Name, new NoEvents());

        var polite = await RequestAsync(office);
        var insistent = await RequestAsync(office, takeOver: true);
        var fromTheSessionItself = await RequestAsync(laptop);

        Assert.Equal(UpdateReplyStatus.Busy, polite.Status);
        Assert.Equal("Laptop", polite.Detail);
        Assert.Equal(UpdateReplyStatus.Started, insistent.Status);
        Assert.Equal(UpdateReplyStatus.Started, fromTheSessionItself.Status);
    }

    [Fact]
    public async Task UpdateRequest_IsAnswered_WhateverProtocolTheAskerSpeaks()
    {
        await using var host = TestHost.Start("Desktop", update: (_, _) =>
            Task.FromResult(new UpdateAnswer(UpdateState.Started, "0.5.0", "0.6.0")));
        using var laptop = await PairedViewerAsync(host, "Laptop");

        var reply = await ViewerClient.RequestUpdateAsync(
            laptop.Identity, laptop.Hosts.FindByName("Desktop")!, laptop.Name, takeOver: false, protocolVersion: 99, CancellationToken.None);

        Assert.Equal(UpdateReplyStatus.Started, reply.Status);
    }

    [Fact]
    public async Task HostRunByHand_SaysItCannotUpdateItself()
    {
        await using var host = TestHost.Start("Desktop");
        using var laptop = await PairedViewerAsync(host, "Laptop");

        var reply = await RequestAsync(laptop);

        Assert.Equal(UpdateReplyStatus.NotUpdated, reply.Status);
        Assert.Contains("rather than as the installed service", reply.Detail);
    }

    [Fact]
    public async Task UpdateFailingOnTheHost_IsReportedWithItsReason()
    {
        await using var host = TestHost.Start("Desktop", update: (_, _) =>
            Task.FromResult(UpdateAnswer.Fail("Could not reach GitHub (No such host is known).")));
        using var laptop = await PairedViewerAsync(host, "Laptop");

        var reply = await RequestAsync(laptop);

        Assert.Equal(UpdateReplyStatus.NotUpdated, reply.Status);
        Assert.Equal("Could not reach GitHub (No such host is known).", reply.Detail);
    }

    [Fact]
    public async Task EndingTheScreenSession_TellsTheViewerWhy()
    {
        await using var host = TestHost.Start("Desktop", _ => new IdleSession());
        using var laptop = await PairedViewerAsync(host, "Laptop");
        var events = new NoEvents();
        await using var session = await ViewerClient.ConnectAsync(
            laptop.Identity, laptop.Hosts.FindByName("Desktop")!, laptop.Name, events);

        host.Listener.EndScreenSession("Floo on this PC is updating to 0.6.0. Connect again in a minute.");

        Assert.Equal(
            "The host ended the session: Floo on this PC is updating to 0.6.0. Connect again in a minute.",
            await events.Ended.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    // ----- Helpers -----

    private static readonly UpdateSource TestSource = new(new Uri("https://example.invalid/releases/"));

    private static ReleaseManifest Release(string version = "0.6.0") => new(
        version,
        "FlooInstall.exe",
        InstallerBytes.LongLength,
        Convert.ToHexStringLower(SHA256.HashData(InstallerBytes)),
        new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero),
        "Adds the Update button.");

    private static async Task<TestViewer> PairedViewerAsync(TestHost host, string name)
    {
        var viewer = new TestViewer(name);
        await viewer.PairAsync(host, host.Listener.OpenPairing(TimeSpan.FromMinutes(1)).Code);
        return viewer;
    }

    private static Task<UpdateReply> RequestAsync(TestViewer viewer, bool takeOver = false) =>
        ViewerClient.RequestUpdateAsync(viewer.Identity, viewer.Hosts.FindByName("Desktop")!, viewer.Name, takeOver);

    /// <summary>Serves a release description and an installer the way GitHub's release links do.</summary>
    private sealed class FakeGitHub(byte[]? envelope, byte[] installer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var response = path switch
            {
                "/releases/latest/download/floo-update.json" when envelope is not null =>
                    new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(envelope) },
                "/releases/download/v0.6.0/FlooInstall.exe" =>
                    new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(installer) },
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
            return Task.FromResult(response);
        }
    }

    private sealed class InlineProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    private sealed class IdleSession : IHostSession
    {
        public ValueTask OnFrameAsync(Frame frame, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NoEvents : IViewerEvents
    {
        public TaskCompletionSource<string> Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnVideoConfig(VideoConfig config)
        {
        }

        public void OnVideoFrame(VideoFrameHeader header, ReadOnlyMemory<byte> data)
        {
        }

        public void OnCursor(CursorShape cursor)
        {
        }

        public void OnClipboard(byte type, ReadOnlyMemory<byte> payload)
        {
        }

        public void OnDisconnected(string reason) => Ended.TrySetResult(reason);
    }
}
