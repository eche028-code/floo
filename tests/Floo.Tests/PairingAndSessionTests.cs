using System.Collections.Concurrent;
using System.Net;
using Floo.Core.Net;
using Floo.Core.Security;
using Floo.Core.Update;

namespace Floo.Tests;

/// <summary>
/// Real TLS connections over loopback between a host and one or more viewers,
/// each with its own key and its own paired-device list.
/// </summary>
public class PairingAndSessionTests
{
    [Fact]
    public async Task PairOnce_ThenConnectAndPingWithoutACode()
    {
        await using var host = TestHost.Start("Desktop");
        using var viewer = new TestViewer("Laptop");

        var window = host.Listener.OpenPairing(TimeSpan.FromMinutes(1));
        var paired = await viewer.PairAsync(host, window.Code);

        Assert.Equal("Desktop", paired.Name);
        Assert.Equal("Laptop", (await window.Completion)?.Name);
        Assert.False(window.IsOpen);

        await using var session = await viewer.ConnectAsync("Desktop");
        Assert.Equal("Desktop", session.HostName);
        Assert.InRange((await session.PingAsync()).TotalSeconds, 0, 5);
        Assert.InRange((await session.PingAsync()).TotalSeconds, 0, 5);
    }

    [Fact]
    public async Task UnpairedViewer_IsRefused()
    {
        await using var host = TestHost.Start("Desktop");
        using var stranger = new TestViewer("Stranger");

        // The stranger knows where the host is and even its real key, but was never paired.
        var record = host.AsSeenByAViewer();
        var error = await Assert.ThrowsAsync<ConnectException>(
            () => ViewerClient.ConnectAsync(stranger.Identity, record, stranger.Name));

        Assert.Equal(ConnectFailure.NotPaired, error.Reason);
    }

    [Fact]
    public async Task WrongCode_IsRejected_AndPairingClosesAfterTooManyGuesses()
    {
        await using var host = TestHost.Start("Desktop");
        using var viewer = new TestViewer("Laptop");
        var window = host.Listener.OpenPairing(TimeSpan.FromMinutes(1), maxAttempts: 3);

        // Right host fingerprint, wrong secret: what a guesser on the network could send.
        var real = ParseCode(window.Code);
        var guess = new PairingCode(real.HostFingerprint, new byte[PairingCode.SecretBytes]).ToString();

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var error = await Assert.ThrowsAsync<ConnectException>(() => viewer.PairAsync(host, guess));
            Assert.Equal(ConnectFailure.WrongCode, error.Reason);
        }

        Assert.False(window.IsOpen);
        Assert.Null(await window.Completion);

        // Even the correct code is useless once the window has closed.
        var late = await Assert.ThrowsAsync<ConnectException>(() => viewer.PairAsync(host, window.Code));
        Assert.Equal(ConnectFailure.PairingClosed, late.Reason);
        Assert.Empty(host.Viewers.Peers);
    }

    [Fact]
    public async Task CodeFromAnotherHost_FailsBeforeTheSecretIsSent()
    {
        await using var realHost = TestHost.Start("Desktop");
        await using var impostor = TestHost.Start("Desktop");
        using var viewer = new TestViewer("Laptop");

        var realWindow = realHost.Listener.OpenPairing(TimeSpan.FromMinutes(1));
        var impostorWindow = impostor.Listener.OpenPairing(TimeSpan.FromMinutes(1));

        // The viewer holds the real host's code but has been steered to the impostor's address.
        var error = await Assert.ThrowsAsync<ConnectException>(() => viewer.PairAsync(impostor, realWindow.Code));

        Assert.Equal(ConnectFailure.HostIdentityMismatch, error.Reason);
        Assert.Equal(0, impostorWindow.FailedAttempts); // the impostor never saw a secret to test
        Assert.True(realWindow.IsOpen);
        Assert.Empty(viewer.Hosts.Peers);
    }

    [Fact]
    public async Task PairedViewer_RefusesAnImpostorAtTheHostsAddress()
    {
        await using var realHost = TestHost.Start("Desktop");
        await using var impostor = TestHost.Start("Desktop");
        using var viewer = new TestViewer("Laptop");
        await viewer.PairAsync(realHost, realHost.Listener.OpenPairing(TimeSpan.FromMinutes(1)).Code);

        // Same pinned key, but the address now leads to a different machine.
        var redirected = viewer.Hosts.FindByName("Desktop")! with { Port = impostor.EndPoint.Port };
        var error = await Assert.ThrowsAsync<ConnectException>(
            () => ViewerClient.ConnectAsync(viewer.Identity, redirected, viewer.Name));

        Assert.Equal(ConnectFailure.HostIdentityMismatch, error.Reason);
    }

    [Fact]
    public async Task PairingCode_WorksOnlyOnce()
    {
        await using var host = TestHost.Start("Desktop");
        using var first = new TestViewer("Laptop");
        using var second = new TestViewer("Tablet");
        var window = host.Listener.OpenPairing(TimeSpan.FromMinutes(1));

        await first.PairAsync(host, window.Code);
        var error = await Assert.ThrowsAsync<ConnectException>(() => second.PairAsync(host, window.Code));

        Assert.Equal(ConnectFailure.PairingClosed, error.Reason);
        Assert.Equal("Laptop", Assert.Single(host.Viewers.Peers).Name);
    }

    [Fact]
    public async Task PairingCode_Expires()
    {
        await using var host = TestHost.Start("Desktop");
        using var viewer = new TestViewer("Laptop");
        var window = host.Listener.OpenPairing(TimeSpan.FromMilliseconds(50));

        Assert.Null(await window.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
        var error = await Assert.ThrowsAsync<ConnectException>(() => viewer.PairAsync(host, window.Code));

        Assert.Equal(ConnectFailure.PairingClosed, error.Reason);
    }

    [Fact]
    public async Task WithoutAnOpenWindow_NobodyCanPair()
    {
        await using var host = TestHost.Start("Desktop");
        using var viewer = new TestViewer("Laptop");
        var madeUp = PairingCode.Create(host.Identity.KeyHash).ToString();

        var error = await Assert.ThrowsAsync<ConnectException>(() => viewer.PairAsync(host, madeUp));

        Assert.Equal(ConnectFailure.PairingClosed, error.Reason);
    }

    [Fact]
    public async Task RevokedViewer_IsRefusedOnItsNextConnection()
    {
        await using var host = TestHost.Start("Desktop");
        using var viewer = new TestViewer("Laptop");
        await viewer.PairAsync(host, host.Listener.OpenPairing(TimeSpan.FromMinutes(1)).Code);
        await using (await viewer.ConnectAsync("Desktop"))
        {
        }

        // Revoke through a second store instance, as the separate "revoke" command does.
        Assert.True(TrustStore.Open(host.ViewersPath).Remove("Laptop"));

        var error = await Assert.ThrowsAsync<ConnectException>(() => viewer.ConnectAsync("Desktop"));
        Assert.Equal(ConnectFailure.NotPaired, error.Reason);
    }

    [Fact]
    public async Task TwoViewers_CanBePairedAndConnectedAtTheSameTime()
    {
        await using var host = TestHost.Start("Desktop");
        using var laptop = new TestViewer("Laptop");
        using var tablet = new TestViewer("Tablet");
        await laptop.PairAsync(host, host.Listener.OpenPairing(TimeSpan.FromMinutes(1)).Code);
        await tablet.PairAsync(host, host.Listener.OpenPairing(TimeSpan.FromMinutes(1)).Code);

        await using var a = await laptop.ConnectAsync("Desktop");
        await using var b = await tablet.ConnectAsync("Desktop");
        await Task.WhenAll(a.PingAsync(), b.PingAsync());

        Assert.Equal(2, host.Viewers.Peers.Count);
    }

    [Fact]
    public async Task UnreachableHost_IsReportedPlainly()
    {
        using var viewer = new TestViewer("Laptop");
        var nowhere = new PeerRecord
        {
            Name = "Gone",
            KeyHash = new string('A', 64),
            Address = "127.0.0.1",
            Port = FreeLoopbackPort(),
        };

        var error = await Assert.ThrowsAsync<ConnectException>(
            () => ViewerClient.ConnectAsync(viewer.Identity, nowhere, viewer.Name));

        Assert.Equal(ConnectFailure.Unreachable, error.Reason);
    }

    private static PairingCode ParseCode(string text)
    {
        Assert.True(PairingCode.TryParse(text, out var code));
        return code;
    }

    private static int FreeLoopbackPort()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    internal sealed class TestHost : IAsyncDisposable
    {
        private readonly TempDirectory _directory = new();
        private readonly CancellationTokenSource _stop = new();
        private Task _running = Task.CompletedTask;

        private TestHost(
            string name,
            Func<HostSessionContext, IHostSession>? sessionFactory,
            Func<string, CancellationToken, Task<UpdateAnswer>>? update)
        {
            Name = name;
            Identity = DeviceIdentity.LoadOrCreate(_directory.Path, "host");
            ViewersPath = Path.Combine(_directory.Path, "viewers.json");
            Viewers = TrustStore.Open(ViewersPath);
            Listener = new HostListener(Identity, Viewers, name, Log.Enqueue)
            {
                WrongCodeDelay = TimeSpan.Zero,
                SessionFactory = sessionFactory,
                UpdateRequested = update,
            };
        }

        public string Name { get; }

        public DeviceIdentity Identity { get; }

        public string ViewersPath { get; }

        public TrustStore Viewers { get; }

        public HostListener Listener { get; }

        public IPEndPoint EndPoint { get; private set; } = new(IPAddress.Loopback, 0);

        public ConcurrentQueue<string> Log { get; } = new();

        public static TestHost Start(
            string name,
            Func<HostSessionContext, IHostSession>? sessionFactory = null,
            Func<string, CancellationToken, Task<UpdateAnswer>>? update = null)
        {
            var host = new TestHost(name, sessionFactory, update);
            host.EndPoint = host.Listener.Start(new IPEndPoint(IPAddress.Loopback, 0));
            host._running = host.Listener.RunAsync(host._stop.Token);
            return host;
        }

        /// <summary>The record a correctly paired viewer would hold for this host.</summary>
        public PeerRecord AsSeenByAViewer() => new()
        {
            Name = Name,
            KeyHash = Identity.KeyHashHex,
            Address = EndPoint.Address.ToString(),
            Port = EndPoint.Port,
        };

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await Listener.DisposeAsync();
            await _running;
            Identity.Dispose();
            _directory.Dispose();
        }
    }

    internal sealed class TestViewer : IDisposable
    {
        private readonly TempDirectory _directory = new();

        public TestViewer(string name)
        {
            Name = name;
            Identity = DeviceIdentity.LoadOrCreate(_directory.Path, "viewer");
            Hosts = TrustStore.Open(Path.Combine(_directory.Path, "hosts.json"));
        }

        public string Name { get; }

        public DeviceIdentity Identity { get; }

        public TrustStore Hosts { get; }

        public Task<PeerRecord> PairAsync(TestHost host, string code) =>
            ViewerClient.PairAsync(Identity, Hosts, Name, host.EndPoint.Address.ToString(), host.EndPoint.Port, code);

        public Task<ViewerSession> ConnectAsync(string hostName, IViewerEvents? events = null) =>
            ViewerClient.ConnectAsync(Identity, Hosts.FindByName(hostName)!, Name, events);

        public void Dispose()
        {
            Identity.Dispose();
            _directory.Dispose();
        }
    }
}
