using Floo.Core.Net;
using Floo.Core.Wire;
using static Floo.Tests.PairingAndSessionTests;

namespace Floo.Tests;

/// <summary>
/// One viewer at a time on a host's screen, and one outgoing session at a time on a viewer,
/// over real encrypted loopback connections.
/// </summary>
public class ScreenSharingTests
{
    [Fact]
    public async Task SecondViewer_IsTurnedAway_AndToldWhoHasTheScreen()
    {
        await using var host = TestHost.Start("Desktop", _ => new IdleSession());
        using var laptop = await PairedViewerAsync(host, "Laptop");
        using var office = await PairedViewerAsync(host, "Office");

        var laptopEvents = new Events();
        await using var first = await ConnectAsync(laptop, laptopEvents);
        var error = await Assert.ThrowsAsync<ConnectException>(() => ConnectAsync(office, new Events()));

        Assert.Equal(ConnectFailure.Busy, error.Reason);
        Assert.Equal("Laptop", error.InUseBy);
        Assert.Contains("\"Desktop\" is being used from \"Laptop\"", error.Message);
        Assert.Equal("Laptop", host.Listener.ScreenInUseBy);
        Assert.Contains(host.Log, line => line.Contains("\"Office\" turned away, \"Laptop\" is using the screen"));

        // The first session carries on as if nothing happened.
        Assert.InRange((await first.PingAsync()).TotalSeconds, 0, 5);
        Assert.False(laptopEvents.Ended.Task.IsCompleted);
    }

    [Fact]
    public async Task TakingOver_DisconnectsTheFirstViewer_AndTellsItWhy()
    {
        await using var host = TestHost.Start("Desktop", _ => new IdleSession());
        using var laptop = await PairedViewerAsync(host, "Laptop");
        using var office = await PairedViewerAsync(host, "Office");

        var laptopEvents = new Events();
        await using var first = await ConnectAsync(laptop, laptopEvents);
        await using var second = await ConnectAsync(office, new Events(), takeOver: true);

        Assert.Equal(
            "The host ended the session: \"Office\" took over the screen.",
            await laptopEvents.Ended.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("Office", host.Listener.ScreenInUseBy);
        Assert.InRange((await second.PingAsync()).TotalSeconds, 0, 5);
    }

    [Fact]
    public async Task TheScreenIsFreeAgain_OnceItsViewerLeaves()
    {
        await using var host = TestHost.Start("Desktop", _ => new IdleSession());
        using var laptop = await PairedViewerAsync(host, "Laptop");
        using var office = await PairedViewerAsync(host, "Office");

        var first = await ConnectAsync(laptop, new Events());
        await first.DisposeAsync();
        await WaitUntilAsync(() => host.Listener.ScreenInUseBy is null);

        await using var second = await ConnectAsync(office, new Events());
        Assert.Equal("Office", host.Listener.ScreenInUseBy);
    }

    [Fact]
    public async Task SameViewer_ConnectingAgain_ReplacesItsOwnEarlierConnection()
    {
        // After a network drop the host may not yet know the old connection is dead.
        // The viewer coming back must not be turned away by its own ghost.
        await using var host = TestHost.Start("Desktop", _ => new IdleSession());
        using var laptop = await PairedViewerAsync(host, "Laptop");

        var oldEvents = new Events();
        await using var old = await ConnectAsync(laptop, oldEvents);
        await using var fresh = await ConnectAsync(laptop, new Events());

        Assert.Equal(
            "The host ended the session: This PC connected again.",
            await oldEvents.Ended.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.InRange((await fresh.PingAsync()).TotalSeconds, 0, 5);
    }

    [Fact]
    public async Task Ping_IsNotTurnedAway_WhileTheScreenIsInUse()
    {
        await using var host = TestHost.Start("Desktop", _ => new IdleSession());
        using var laptop = await PairedViewerAsync(host, "Laptop");
        using var office = await PairedViewerAsync(host, "Office");

        await using var screen = await ConnectAsync(laptop, new Events());
        await using var ping = await ConnectAsync(office, events: null);

        Assert.InRange((await ping.PingAsync()).TotalSeconds, 0, 5);
        Assert.Equal("Laptop", host.Listener.ScreenInUseBy);
    }

    [Fact]
    public async Task APingOnlyConnection_CannotSendToTheScreen()
    {
        var sessionsMade = 0;
        await using var host = TestHost.Start("Desktop", _ =>
        {
            Interlocked.Increment(ref sessionsMade);
            return new IdleSession();
        });
        using var laptop = await PairedViewerAsync(host, "Laptop");

        // Connecting without asking for the screen, then trying to use it anyway.
        await using var sneaky = await ConnectAsync(laptop, events: null);
        sneaky.StartVideo(30, 1000);

        await sneaky.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, sessionsMade);
        await WaitUntilAsync(() => host.Log.Any(line => line.Contains("needs a connection that asked for the screen")));
    }

    [Fact]
    public async Task OutgoingSessionLock_AllowsOneHolderAtATime_AcrossThreads()
    {
        var name = $@"Local\Floo.Tests.{Guid.NewGuid():N}";

        var first = OutgoingSessionLock.TryTake(name);
        Assert.NotNull(first);
        Assert.Null(OutgoingSessionLock.TryTake(name));

        // Released from a different thread than the one that took it, as async code does.
        await Task.Run(first.Dispose);

        using var second = OutgoingSessionLock.TryTake(name);
        Assert.NotNull(second);
        first.Dispose(); // a second release is harmless
        Assert.Null(OutgoingSessionLock.TryTake(name));
    }

    private static async Task<TestViewer> PairedViewerAsync(TestHost host, string name)
    {
        var viewer = new TestViewer(name);
        var window = host.Listener.OpenPairing(TimeSpan.FromMinutes(1));
        await viewer.PairAsync(host, window.Code);
        return viewer;
    }

    private static Task<ViewerSession> ConnectAsync(TestViewer viewer, IViewerEvents? events, bool takeOver = false) =>
        ViewerClient.ConnectAsync(viewer.Identity, viewer.Hosts.FindByName("Desktop")!, viewer.Name, events, takeOver);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(50);
        }

        Assert.True(condition());
    }

    private sealed class IdleSession : IHostSession
    {
        public ValueTask OnFrameAsync(Frame frame, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Events : IViewerEvents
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
