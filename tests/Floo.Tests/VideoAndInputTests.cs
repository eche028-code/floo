using System.Collections.Concurrent;
using Floo.Core.Net;
using Floo.Core.Wire;
using static Floo.Tests.SessionTests;

namespace Floo.Tests;

/// <summary>
/// The video and input channels, exercised over a real encrypted connection with a stand-in
/// for the host's screen. No screen capture or codec is involved here.
/// </summary>
public class VideoAndInputTests
{
    [Fact]
    public void VideoMessages_RoundTrip()
    {
        Assert.Equal(new VideoStart(60, 8000), VideoStart.Decode(new VideoStart(60, 8000).Encode()));
        Assert.Equal(new VideoConfig(1920, 1080, 60), VideoConfig.Decode(new VideoConfig(1920, 1080, 60).Encode()));
        Assert.Equal(new VideoAck(uint.MaxValue), VideoAck.Decode(new VideoAck(uint.MaxValue).Encode()));

        var header = new VideoFrameHeader(123_456, true, 9_876);
        var bytes = new byte[VideoFrameHeader.Size];
        header.WriteTo(bytes);
        Assert.Equal(header, VideoFrameHeader.ReadFrom(bytes));
    }

    [Theory]
    [InlineData(0, 1080)]
    [InlineData(1920, 0)]
    [InlineData(1921, 1080)]
    [InlineData(1920, 1081)]
    public void VideoConfig_RejectsSizesTheCodecCannotUse(ushort width, ushort height)
    {
        var bytes = new VideoConfig(width, height, 60).Encode();

        Assert.Throws<ProtocolException>(() => VideoConfig.Decode(bytes));
    }

    [Fact]
    public void VideoFrameHeader_RejectsAFrameShorterThanTheHeader()
    {
        Assert.Throws<ProtocolException>(() => VideoFrameHeader.ReadFrom(new byte[VideoFrameHeader.Size - 1]));
    }

    [Fact]
    public void InputMessages_RoundTrip()
    {
        Assert.Equal(new MouseMove(0, 65535), MouseMove.Decode(new MouseMove(0, 65535).Encode()));

        var button = new MouseButtonEvent(MouseButton.X2, true, 100, 200);
        Assert.Equal(button, MouseButtonEvent.Decode(button.Encode()));

        var wheel = new MouseWheel(-120, true, 5, 6);
        Assert.Equal(wheel, MouseWheel.Decode(wheel.Encode()));

        var key = new KeyEvent(0x1D, Extended: true, Released: true, VirtualKey: 0xA3);
        Assert.Equal(key, KeyEvent.Decode(key.Encode()));
    }

    [Theory]
    [InlineData(0x36, true, 0xA1, 0x36, false)] // right Shift: flagged extended, but has no E0 prefix
    [InlineData(0x2A, false, 0xA0, 0x2A, false)] // left Shift
    [InlineData(0x45, true, 0x90, 0x45, false)] // Num Lock: flagged extended, but has no E0 prefix
    [InlineData(0x45, false, 0x13, 0, false)] // Pause: shares Num Lock's scan code, so goes by virtual key
    [InlineData(0x1D, true, 0xA3, 0x1D, true)] // right Ctrl
    [InlineData(0x35, true, 0x6F, 0x35, true)] // the number pad's /
    [InlineData(0x35, false, 0xBF, 0x35, false)] // the / and ? key
    public void KeyEvent_FromHook_IsTheKeyTheHostMustType(
        ushort scanCode, bool extended, ushort virtualKey, ushort sentScanCode, bool sentExtended)
    {
        foreach (var released in new[] { false, true })
        {
            Assert.Equal(
                new KeyEvent(sentScanCode, sentExtended, released, virtualKey),
                KeyEvent.FromHook(scanCode, extended, released, virtualKey));
        }
    }

    [Fact]
    public void InputMessages_RejectValuesOutsideTheProtocol()
    {
        var badButton = new MouseButtonEvent(MouseButton.Left, true, 1, 2).Encode();
        badButton[0] = 9;
        Assert.Throws<ProtocolException>(() => MouseButtonEvent.Decode(badButton));

        var badFlag = new KeyEvent(0x1E, false, false, 0x41).Encode();
        badFlag[2] = 7; // "extended" must be 0 or 1
        Assert.Throws<ProtocolException>(() => KeyEvent.Decode(badFlag));

        Assert.Throws<ProtocolException>(() => MouseMove.Decode([1, 2, 3]));
    }

    [Fact]
    public async Task FrameConnection_WritesAHeadAndBodyAsOnePayload()
    {
        var buffer = new MemoryStream();
        await new FrameConnection(buffer).WriteAsync(Channel.Video, 3, new byte[] { 1, 2 }, new byte[] { 3, 4, 5 });

        var frame = await new FrameConnection(new MemoryStream(buffer.ToArray())).ReadAsync();

        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, frame.Payload.ToArray());
    }

    [Fact]
    public async Task Video_FlowsFromHostToViewer_AndAcksFlowBack()
    {
        var screen = new FakeScreen(pictures: 5);
        await using var host = TestHost.Start("Desktop", screen.Create);
        using var viewer = new TestViewer("Laptop");
        host.LetIn(viewer);

        var events = new RecordingEvents();
        await using var session = await viewer.ConnectAsync("Desktop", events);
        events.Session = session;
        session.StartVideo(60, 8000);

        await events.Pictures.WaitAsync(5, TimeSpan.FromSeconds(5));
        await screen.Acks.WaitAsync(5, TimeSpan.FromSeconds(5));

        Assert.Equal(new VideoConfig(640, 480, 60), events.Config);
        Assert.Equal([1u, 2u, 3u, 4u, 5u], events.Pictures.Items.Select(p => p.Header.FrameId));
        Assert.True(events.Pictures.Items[0].Header.IsKeyframe);
        Assert.False(events.Pictures.Items[1].Header.IsKeyframe);
        Assert.Equal(FakeScreen.PictureBytes(3), events.Pictures.Items[2].Data);
        Assert.Equal([1u, 2u, 3u, 4u, 5u], screen.Acks.Items);

        // Pings still work while video is flowing on the same connection.
        Assert.InRange((await session.PingAsync()).TotalSeconds, 0, 5);
    }

    [Fact]
    public async Task Input_ArrivesAtTheHostInTheOrderItWasSent()
    {
        var screen = new FakeScreen(pictures: 0);
        await using var host = TestHost.Start("Desktop", screen.Create);
        using var viewer = new TestViewer("Laptop");
        host.LetIn(viewer);
        await using var session = await viewer.ConnectAsync("Desktop", new RecordingEvents());

        session.Send(new MouseMove(10, 20));
        session.Send(new MouseButtonEvent(MouseButton.Left, true, 10, 20));
        session.Send(new KeyEvent(0x1E, false, false, 0x41));
        session.Send(new KeyEvent(0x1E, false, true, 0x41));
        session.Send(new MouseButtonEvent(MouseButton.Left, false, 10, 20));
        session.Send(new MouseWheel(120, false, 10, 20));

        await screen.Input.WaitAsync(6, TimeSpan.FromSeconds(5));

        Assert.Equal(
            [InputType.MouseMove, InputType.MouseButton, InputType.Key, InputType.Key, InputType.MouseButton, InputType.MouseWheel],
            screen.Input.Items);
    }

    [Fact]
    public async Task HostCanEndASession_AndTheViewerLearnsWhy()
    {
        var screen = new FakeScreen(pictures: 0);
        await using var host = TestHost.Start("Desktop", screen.Create);
        using var viewer = new TestViewer("Laptop");
        host.LetIn(viewer);

        var events = new RecordingEvents();
        await using var session = await viewer.ConnectAsync("Desktop", events);
        session.StartVideo(60, 8000);
        await screen.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        screen.LastContext!.Close("someone else took over");
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains("someone else took over", await events.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(await screen.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAnyAsync<IOException>(() => session.PingAsync());
    }

    [Fact]
    public async Task HostWithoutAScreenSession_RefusesVideo()
    {
        await using var host = TestHost.Start("Desktop");
        using var viewer = new TestViewer("Laptop");
        host.LetIn(viewer);

        var events = new RecordingEvents();
        await using var session = await viewer.ConnectAsync("Desktop", events);
        session.StartVideo(60, 8000);

        // The host drops a viewer that asks for something it does not offer.
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        await events.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>A list that tests can wait on until it holds enough items.</summary>
    internal sealed class Collected<T>
    {
        private readonly List<T> _items = [];
        private readonly SemaphoreSlim _added = new(0);

        public IReadOnlyList<T> Items
        {
            get
            {
                lock (_items)
                {
                    return _items.ToArray();
                }
            }
        }

        public void Add(T item)
        {
            lock (_items)
            {
                _items.Add(item);
            }

            _added.Release();
        }

        public async Task WaitAsync(int count, TimeSpan timeout)
        {
            using var deadline = new CancellationTokenSource(timeout);
            while (Items.Count < count)
            {
                await _added.WaitAsync(deadline.Token);
            }
        }
    }

    private sealed class RecordingEvents : IViewerEvents
    {
        public ViewerSession? Session { get; set; }

        public VideoConfig? Config { get; private set; }

        public Collected<(VideoFrameHeader Header, byte[] Data)> Pictures { get; } = new();

        public TaskCompletionSource<string> Disconnected { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnVideoConfig(VideoConfig config) => Config = config;

        public void OnVideoFrame(VideoFrameHeader header, ReadOnlyMemory<byte> data)
        {
            Pictures.Add((header, data.ToArray()));
            Session?.AcknowledgeFrame(header.FrameId);
        }

        public Collected<CursorShape> Cursors { get; } = new();

        public void OnCursor(CursorShape cursor) => Cursors.Add(cursor);

        public void OnClipboard(byte type, ReadOnlyMemory<byte> payload)
        {
        }

        public void OnDisconnected(string reason) => Disconnected.TrySetResult(reason);
    }

    /// <summary>Plays the part of the host's screen: sends a fixed number of made-up pictures when asked.</summary>
    private sealed class FakeScreen(int pictures)
    {
        public int PictureCount { get; } = pictures;

        public Collected<uint> Acks { get; } = new();

        public Collected<InputType> Input { get; } = new();

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HostSessionContext? LastContext { get; private set; }

        public static byte[] PictureBytes(uint frameId) => [.. Enumerable.Repeat((byte)frameId, 100 + (int)frameId)];

        public IHostSession Create(HostSessionContext context)
        {
            LastContext = context;
            return new Session(this, context);
        }

        private sealed class Session(FakeScreen owner, HostSessionContext context) : IHostSession
        {
            public async ValueTask OnFrameAsync(Frame frame, CancellationToken cancellationToken)
            {
                if (frame.Channel == Channel.Input)
                {
                    owner.Input.Add((InputType)frame.Type);
                    return;
                }

                switch ((VideoType)frame.Type)
                {
                    case VideoType.Start:
                        owner.Started.TrySetResult();
                        await context.Connection.WriteAsync(
                            Channel.Video, (byte)VideoType.Config, new VideoConfig(640, 480, 60).Encode(), cancellationToken);

                        var header = new byte[VideoFrameHeader.Size];
                        for (uint id = 1; id <= owner.PictureCount; id++)
                        {
                            new VideoFrameHeader(id, id == 1, 1000).WriteTo(header);
                            await context.Connection.WriteAsync(
                                Channel.Video, (byte)VideoType.Frame, header, PictureBytes(id), cancellationToken);
                        }

                        break;

                    case VideoType.Ack:
                        owner.Acks.Add(VideoAck.Decode(frame.Payload.Span).FrameId);
                        break;
                }
            }

            public ValueTask DisposeAsync()
            {
                owner.Disposed.TrySetResult(true);
                return ValueTask.CompletedTask;
            }
        }
    }
}
