using System.Collections.Concurrent;
using System.Net;
using Floo.Core.Net;
using Floo.Core.Security;
using Floo.Core.Update;
using Floo.Core.Wire;

namespace Floo.Tests;

/// <summary>
/// Real TLS connections over loopback between a host and one or more viewers, each with its own
/// key. On loopback every viewer comes from the same address, so instead of Tailscale's device
/// list the test host lets viewers in by key, through <see cref="TestHost.LetIn"/>.
/// </summary>
public class SessionTests
{
    [Fact]
    public async Task ViewerLetIn_ConnectsAndPings()
    {
        await using var host = TestHost.Start("Desktop");
        using var viewer = new TestViewer("Laptop");
        host.LetIn(viewer);

        await using var session = await viewer.ConnectAsync("Desktop");

        Assert.Equal("Desktop", session.HostName);
        Assert.InRange((await session.PingAsync()).TotalSeconds, 0, 5);
        Assert.InRange((await session.PingAsync()).TotalSeconds, 0, 5);
        Assert.Contains(host.Log, line => line.Contains("\"Laptop\" connected from"));
    }

    [Fact]
    public async Task ViewerNotLetIn_IsRefused_AndToldWhereThatIsSet()
    {
        await using var host = TestHost.Start("Desktop");
        using var stranger = new TestViewer("Stranger");

        // The stranger knows where the host is and even its real key, but the host does not let it in.
        var error = await Assert.ThrowsAsync<ConnectException>(
            () => ViewerClient.ConnectAsync(stranger.Identity, host.AsSeenByAViewer(pinned: true), stranger.Name));

        Assert.Equal(ConnectFailure.NotAllowed, error.Reason);
        Assert.Contains("admin panel on Desktop", error.Message);
        Assert.Contains(host.Log, line => line.Contains("refused \"Stranger\": not let in by this test"));
    }

    [Fact]
    public async Task AccessTakenAway_AppliesFromTheNextConnection()
    {
        await using var host = TestHost.Start("Desktop");
        using var viewer = new TestViewer("Laptop");
        host.LetIn(viewer);
        await using (await viewer.ConnectAsync("Desktop"))
        {
        }

        host.ShutOut(viewer);

        var error = await Assert.ThrowsAsync<ConnectException>(() => viewer.ConnectAsync("Desktop"));
        Assert.Equal(ConnectFailure.NotAllowed, error.Reason);
    }

    [Fact]
    public async Task AnOlderFlooTryingToPair_IsToldPairingIsClosed()
    {
        await using var host = TestHost.Start("Desktop");
        using var older = new TestViewer("Old laptop");
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(host.EndPoint);
        var link = await SecureTransport.ConnectAsync(tcp.GetStream(), older.Identity, _ => true, CancellationToken.None);
        await using var stream = link.Stream;
        var connection = new FrameConnection(stream);

        await connection.WriteControlAsync(ControlType.Hello, new Hello(Protocol.Version, HelloMode.Pair, "Old laptop", "0.5.0").Encode());
        var answer = await connection.ReadAsync(Protocol.PreAuthMaxPayload);

        Assert.Equal(HelloStatus.PairingClosed, HelloAck.Decode(answer.Payload.Span).Status);
        Assert.Contains(host.Log, line => line.Contains("tried to pair, which Floo no longer does"));
    }

    [Fact]
    public async Task APortCheck_IsAnsweredWithoutALogLine()
    {
        await using var host = TestHost.Start("Desktop");

        Assert.True(await FlooProbe.AnswersAsync(host.EndPoint.Address, host.EndPoint.Port, TimeSpan.FromSeconds(3)));
        await Task.Delay(300);

        Assert.Empty(host.Log);
    }

    [Fact]
    public async Task ViewerWithAPinnedKey_RefusesAnImpostorAtTheHostsAddress()
    {
        await using var realHost = TestHost.Start("Desktop");
        await using var impostor = TestHost.Start("Desktop");
        using var viewer = new TestViewer("Laptop");
        impostor.LetIn(viewer);

        // The viewer expects the real host's key, but the address leads to a different machine.
        var redirected = realHost.AsSeenByAViewer(pinned: true) with { Port = impostor.EndPoint.Port };
        var error = await Assert.ThrowsAsync<ConnectException>(
            () => ViewerClient.ConnectAsync(viewer.Identity, redirected, viewer.Name));

        Assert.Equal(ConnectFailure.HostIdentityMismatch, error.Reason);
        Assert.DoesNotContain(impostor.Log, line => line.Contains("connected from"));
    }

    [Fact]
    public async Task TwoViewers_CanBeConnectedAtTheSameTime()
    {
        await using var host = TestHost.Start("Desktop");
        using var laptop = new TestViewer("Laptop");
        using var tablet = new TestViewer("Tablet");
        host.LetIn(laptop);
        host.LetIn(tablet);

        await using var a = await laptop.ConnectAsync("Desktop");
        await using var b = await tablet.ConnectAsync("Desktop");
        await Task.WhenAll(a.PingAsync(), b.PingAsync());
    }

    [Fact]
    public async Task UnreachableHost_IsReportedPlainly()
    {
        using var viewer = new TestViewer("Laptop");
        var nowhere = new PeerRecord
        {
            Name = "Gone",
            Address = "127.0.0.1",
            Port = FreeLoopbackPort(),
        };

        var error = await Assert.ThrowsAsync<ConnectException>(
            () => ViewerClient.ConnectAsync(viewer.Identity, nowhere, viewer.Name));

        Assert.Equal(ConnectFailure.Unreachable, error.Reason);
    }

    [Theory]
    [InlineData(true)]  // answers with a TLS "protocol version" alert, as a host that wants only TLS 1.3 may
    [InlineData(false)] // hangs up without a word
    public async Task HostThatCannotAgreeOnEncryption_IsNotReportedAsAnImpostor(bool sendsAlert)
    {
        using var viewer = new TestViewer("Laptop");
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var refusing = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync();
                var stream = client.GetStream();
                _ = await stream.ReadAsync(new byte[512]); // the viewer's hello
                if (sendsAlert)
                {
                    await stream.WriteAsync(new byte[] { 0x15, 0x03, 0x03, 0x00, 0x02, 0x02, 0x46 });
                }
            });

            var record = new PeerRecord
            {
                Name = "Desktop",
                KeyHash = new string('A', 64),
                Address = "127.0.0.1",
                Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            };
            var error = await Assert.ThrowsAsync<ConnectException>(
                () => ViewerClient.ConnectAsync(viewer.Identity, record, viewer.Name));
            await refusing;

            Assert.Equal(ConnectFailure.SecureConnectionFailed, error.Reason);
            Assert.Contains("encrypted connection", error.Message);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task Connections_UseTls13_OrTls12WithForwardSecrecy()
    {
        using var directory = new TempDirectory();
        using var hostIdentity = DeviceIdentity.LoadOrCreate(Path.Combine(directory.Path, "host"), "host");
        using var viewerIdentity = DeviceIdentity.LoadOrCreate(Path.Combine(directory.Path, "viewer"), "viewer");
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var accepting = Task.Run(async () =>
            {
                var client = await listener.AcceptTcpClientAsync();
                return await SecureTransport.AcceptAsync(client.GetStream(), hostIdentity, CancellationToken.None);
            });

            using var tcp = new System.Net.Sockets.TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            var viewerSide = await SecureTransport.ConnectAsync(
                tcp.GetStream(), viewerIdentity, key => key.AsSpan().SequenceEqual(hostIdentity.KeyHash), CancellationToken.None);
            var hostSide = await accepting;

            await using (viewerSide.Stream)
            await using (hostSide.Stream)
            {
                Assert.Equal(hostIdentity.KeyHash, viewerSide.PeerKeyHash);
                Assert.Equal(viewerIdentity.KeyHash, hostSide.PeerKeyHash);
                Assert.True(SecureTransport.IsStrongEnough(viewerSide.Stream.SslProtocol, viewerSide.Stream.NegotiatedCipherSuite));
                Assert.Equal(viewerSide.Stream.SslProtocol, hostSide.Stream.SslProtocol);
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    private static int FreeLoopbackPort()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    /// <summary>A viewer that the host lets in and that knows where the host is.</summary>
    internal static TestViewer ViewerLetInto(TestHost host, string name)
    {
        var viewer = new TestViewer(name);
        host.LetIn(viewer);
        return viewer;
    }

    /// <summary>Lets in the viewers it has been told about, by the key each proves it holds.</summary>
    internal sealed class TestAccess : IViewerAccess
    {
        private readonly ConcurrentDictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);

        public void Allow(byte[] keyHash, string name) => _names[Convert.ToHexString(keyHash)] = name;

        public void Remove(byte[] keyHash) => _names.TryRemove(Convert.ToHexString(keyHash), out _);

        public Task<ViewerAdmission> AdmitAsync(IPAddress remote, byte[] keyHash, CancellationToken cancellationToken)
        {
            var hex = Convert.ToHexString(keyHash);
            return Task.FromResult(_names.TryGetValue(hex, out var name)
                ? new ViewerAdmission(new PeerRecord { Name = name, KeyHash = hex, Address = remote.ToString() }, null)
                : ViewerAdmission.Refuse("not let in by this test"));
        }
    }

    internal sealed class TestHost : IAsyncDisposable
    {
        private readonly TempDirectory _directory = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly TestAccess _access = new();
        private Task _running = Task.CompletedTask;

        private TestHost(
            string name,
            Func<HostSessionContext, IHostSession>? sessionFactory,
            Func<string, CancellationToken, Task<UpdateAnswer>>? update)
        {
            Name = name;
            Identity = DeviceIdentity.LoadOrCreate(_directory.Path, "host");
            Listener = new HostListener(Identity, _access, name, Log.Enqueue)
            {
                SessionFactory = sessionFactory,
                UpdateRequested = update,
            };
        }

        public string Name { get; }

        public DeviceIdentity Identity { get; }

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

        /// <summary>Lets the viewer in, as the admin panel would, and tells the viewer where this host is.</summary>
        public void LetIn(TestViewer viewer)
        {
            _access.Allow(viewer.Identity.KeyHash, viewer.Name);
            viewer.Know(this);
        }

        public void ShutOut(TestViewer viewer) => _access.Remove(viewer.Identity.KeyHash);

        /// <summary>
        /// The record a viewer holds for this host: as the address book makes it, without a key;
        /// or with <paramref name="pinned"/>, expecting this host's own key.
        /// </summary>
        public PeerRecord AsSeenByAViewer(bool pinned = false) => new()
        {
            Name = Name,
            KeyHash = pinned ? Identity.KeyHashHex : string.Empty,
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
        private readonly ConcurrentDictionary<string, PeerRecord> _hosts = new(StringComparer.OrdinalIgnoreCase);

        public TestViewer(string name)
        {
            Name = name;
            Identity = DeviceIdentity.LoadOrCreate(_directory.Path, "viewer");
        }

        public string Name { get; }

        public DeviceIdentity Identity { get; }

        public void Know(TestHost host) => _hosts[host.Name] = host.AsSeenByAViewer();

        public PeerRecord Host(string name) => _hosts[name];

        public Task<ViewerSession> ConnectAsync(string hostName, IViewerEvents? events = null) =>
            ViewerClient.ConnectAsync(Identity, Host(hostName), Name, events);

        public void Dispose()
        {
            Identity.Dispose();
            _directory.Dispose();
        }
    }
}
