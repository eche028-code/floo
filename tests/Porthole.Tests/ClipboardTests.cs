using System.Buffers.Binary;
using System.Text;
using Porthole.Core.Clipboard;
using Porthole.Core.Net;
using Porthole.Core.Wire;
using static Porthole.Tests.PairingAndSessionTests;
using static Porthole.Tests.VideoAndInputTests;

namespace Porthole.Tests;

/// <summary>
/// Clipboard sharing, tested with stand-in clipboards. The real Windows clipboard is never
/// read or written here, so nothing the person has copied is seen or lost.
/// </summary>
public class ClipboardTests
{
    [Fact]
    public void Text_KeepsItsCharactersAndGetsAStableFingerprint()
    {
        var first = ClipboardContent.FromText("café 你好 🙂\r\nline two");
        var second = ClipboardContent.FromText("café 你好 🙂\r\nline two");

        Assert.NotNull(first);
        Assert.Equal(ClipboardFormat.Text, first.Format);
        Assert.Equal("café 你好 🙂\r\nline two", first.Text);
        Assert.Equal(first.Fingerprint, second!.Fingerprint);
        Assert.NotEqual(first.Fingerprint, ClipboardContent.FromText("something else")!.Fingerprint);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void EmptyText_IsNotShared(string? text)
    {
        Assert.Null(ClipboardContent.FromText(text));
    }

    [Fact]
    public void Description_NeverContainsTheContent()
    {
        var secret = ClipboardContent.FromText("hunter2-my-password")!;

        Assert.DoesNotContain("hunter2", secret.Describe());
    }

    [Fact]
    public void Picture_SizeIsReadFromThePngHeader()
    {
        var picture = ClipboardContent.FromPng(FakePng(1920, 1080, extraBytes: 500));

        Assert.NotNull(picture);
        Assert.Equal((1920, 1080), (picture.Width, picture.Height));
        Assert.Throws<InvalidOperationException>(() => picture.Text);
    }

    [Fact]
    public void Picture_ThatIsNotAPng_IsRejected()
    {
        var notPng = FakePng(10, 10);
        notPng[1] = (byte)'X';

        Assert.Null(ClipboardContent.FromPng(notPng));
        Assert.Null(ClipboardContent.FromPng([1, 2, 3]));
        Assert.Null(ClipboardContent.FromPng(null));
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(100, 0)]
    [InlineData(60000, 60000)] // would unpack to several gigabytes
    [InlineData(70000, 10)]
    public void Picture_WithAnUnusableSize_IsRejected(int width, int height)
    {
        Assert.Null(ClipboardContent.FromPng(FakePng(width, height)));
    }

    [Fact]
    public void ContentFromTheOtherPc_IsCheckedBeforeUse()
    {
        Assert.Throws<ProtocolException>(() => ClipboardContent.FromWire(ClipboardFormat.Text, [0xC3, 0x28]));
        Assert.Throws<ProtocolException>(() => ClipboardContent.FromWire(ClipboardFormat.Text, []));
        Assert.Throws<ProtocolException>(() => ClipboardContent.FromWire(ClipboardFormat.Png, [1, 2, 3]));
        Assert.Throws<ProtocolException>(() => ClipboardContent.FromWire((ClipboardFormat)9, [1]));
    }

    [Fact]
    public void Begin_RoundTrips_AndRejectsWhatItShould()
    {
        var begin = new ClipboardBegin(ClipboardFormat.Png, 123_456);
        Assert.Equal(begin, ClipboardBegin.Decode(begin.Encode()));

        var unknownFormat = begin.Encode();
        unknownFormat[0] = 7;
        Assert.Throws<ProtocolException>(() => ClipboardBegin.Decode(unknownFormat));

        var tooBig = new ClipboardBegin(ClipboardFormat.Text, ClipboardLimits.MaxBytes + 1).Encode();
        Assert.Throws<ProtocolException>(() => ClipboardBegin.Decode(tooBig));
    }

    [Fact]
    public async Task TextCopiedOnOnePc_AppearsOnTheOther_AndDoesNotEchoBack()
    {
        await using var pair = new LinkedPair();
        pair.Start();

        pair.A.Device.Copy("hello from A");
        await pair.B.Device.Placed.WaitAsync(1, TimeSpan.FromSeconds(5));
        Assert.Equal("hello from A", pair.B.Device.Placed.Items[0].Text);

        // B's clipboard reports the change, as a real one may. B must recognise it as A's content
        // and stay quiet, or the two PCs would pass it back and forth forever.
        pair.B.Device.RaiseChangedForCurrent();
        await pair.SettleAsync();

        Assert.Empty(pair.A.Device.Placed.Items);
        Assert.Equal(1, pair.A.Sent.Count(type => type == ClipboardType.Begin));
        Assert.Empty(pair.B.Sent);
    }

    [Fact]
    public async Task ItWorksInBothDirections()
    {
        await using var pair = new LinkedPair();
        pair.Start();

        pair.A.Device.Copy("from A");
        await pair.B.Device.Placed.WaitAsync(1, TimeSpan.FromSeconds(5));

        pair.B.Device.Copy("from B");
        await pair.A.Device.Placed.WaitAsync(1, TimeSpan.FromSeconds(5));

        Assert.Equal("from B", pair.A.Device.Placed.Items[0].Text);
    }

    [Fact]
    public async Task CopyingTheSameThingAgain_AfterTheOtherPcChanged_IsSentAgain()
    {
        await using var pair = new LinkedPair();
        pair.Start();

        pair.A.Device.Copy("X");
        await pair.B.Device.Placed.WaitAsync(1, TimeSpan.FromSeconds(5));
        pair.B.Device.Copy("Y");
        await pair.A.Device.Placed.WaitAsync(1, TimeSpan.FromSeconds(5));

        // B now holds Y. Copying X on A again must reach B, even though A sent X before.
        pair.A.Device.Copy("X");
        await pair.B.Device.Placed.WaitAsync(2, TimeSpan.FromSeconds(5));

        Assert.Equal(["X", "X"], pair.B.Device.Placed.Items.Select(c => c.Text));
    }

    [Fact]
    public async Task CopyingTheSameThingTwiceInARow_IsSentOnce()
    {
        await using var pair = new LinkedPair();
        pair.Start();

        pair.A.Device.Copy("same");
        await pair.B.Device.Placed.WaitAsync(1, TimeSpan.FromSeconds(5));
        pair.A.Device.Copy("same");
        await pair.SettleAsync();

        Assert.Single(pair.B.Device.Placed.Items);
    }

    [Fact]
    public async Task ALargePicture_TravelsInPieces_AndArrivesIntact()
    {
        await using var pair = new LinkedPair();
        pair.Start();
        var png = FakePng(800, 600, extraBytes: 300_000);

        pair.A.Device.Copy(ClipboardContent.FromPng(png)!);
        await pair.B.Device.Placed.WaitAsync(1, TimeSpan.FromSeconds(5));

        var arrived = pair.B.Device.Placed.Items[0];
        Assert.Equal(ClipboardFormat.Png, arrived.Format);
        Assert.Equal(png, arrived.Data.ToArray());
        Assert.Equal((800, 600), (arrived.Width, arrived.Height));

        var pieces = pair.A.Sent.Count(type => type == ClipboardType.Data);
        Assert.Equal((png.Length + ClipboardLimits.ChunkBytes - 1) / ClipboardLimits.ChunkBytes, pieces);
        Assert.True(pair.A.LargestPiece <= ClipboardLimits.ChunkBytes);
    }

    [Fact]
    public async Task WhenStartingWithSendCurrent_WhatIsAlreadyCopiedIsOffered()
    {
        await using var pair = new LinkedPair();
        pair.A.Device.Current = ClipboardContent.FromText("copied before connecting");
        pair.B.Device.Current = ClipboardContent.FromText("already on the host");

        pair.A.Sync.Start(sendCurrent: true);  // the viewer
        pair.B.Sync.Start(sendCurrent: false); // the host
        await pair.B.Device.Placed.WaitAsync(1, TimeSpan.FromSeconds(5));
        await pair.SettleAsync();

        Assert.Equal("copied before connecting", pair.B.Device.Placed.Items[0].Text);
        Assert.Empty(pair.A.Device.Placed.Items); // the host's old content does not come back
    }

    [Fact]
    public async Task ManyCopiesInQuickSuccession_EndWithTheLastOneOnTheOtherPc()
    {
        await using var pair = new LinkedPair();
        pair.Start();

        for (var i = 1; i <= 20; i++)
        {
            pair.A.Device.Copy($"copy {i}");
        }

        await pair.SettleAsync();
        await pair.B.Device.Placed.WaitAsync(1, TimeSpan.FromSeconds(5));

        Assert.Equal("copy 20", pair.B.Device.Placed.Items[^1].Text);
    }

    [Fact]
    public void DataWithoutAnAnnouncement_IsRefused()
    {
        var sync = new ClipboardSync(new FakeClipboard(), (_, _, _) => ValueTask.CompletedTask, _ => { });

        Assert.Throws<ProtocolException>(() => sync.OnFrame((byte)ClipboardType.Data, new byte[10]));
    }

    [Fact]
    public void MoreDataThanAnnounced_IsRefused()
    {
        var sync = new ClipboardSync(new FakeClipboard(), (_, _, _) => ValueTask.CompletedTask, _ => { });
        sync.OnFrame((byte)ClipboardType.Begin, new ClipboardBegin(ClipboardFormat.Text, 4).Encode());

        Assert.Throws<ProtocolException>(() => sync.OnFrame((byte)ClipboardType.Data, new byte[5]));
    }

    [Fact]
    public void ANewAnnouncement_AbandonsAnUnfinishedTransfer()
    {
        var device = new FakeClipboard();
        var sync = new ClipboardSync(device, (_, _, _) => ValueTask.CompletedTask, _ => { });

        sync.OnFrame((byte)ClipboardType.Begin, new ClipboardBegin(ClipboardFormat.Text, 100).Encode());
        sync.OnFrame((byte)ClipboardType.Data, Encoding.UTF8.GetBytes("partial"));
        sync.OnFrame((byte)ClipboardType.Begin, new ClipboardBegin(ClipboardFormat.Text, 3).Encode());
        sync.OnFrame((byte)ClipboardType.Data, Encoding.UTF8.GetBytes("new"));

        Assert.Equal("new", Assert.Single(device.Placed.Items).Text);
    }

    [Fact]
    public async Task OverARealConnection_ClipboardsStayInStepWhileVideoAndPingsCarryOn()
    {
        var hostDevice = new FakeClipboard();
        await using var host = TestHost.Start("Desktop", context => new ClipboardOnlySession(context, hostDevice));
        using var viewer = new TestViewer("Laptop");
        await viewer.PairAsync(host, host.Listener.OpenPairing(TimeSpan.FromMinutes(1)).Code);

        var viewerDevice = new FakeClipboard();
        var events = new ClipboardEvents();
        await using var session = await viewer.ConnectAsync("Desktop", events);
        await using var sync = new ClipboardSync(
            viewerDevice,
            (type, payload, ct) => session.SendAsync(Channel.Clipboard, (byte)type, payload, ct),
            _ => { });
        events.Sync = sync;

        viewerDevice.Current = ClipboardContent.FromText("copied on the laptop before connecting");
        await session.SendAsync(Channel.Clipboard, (byte)ClipboardType.Start, ReadOnlyMemory<byte>.Empty);
        sync.Start(sendCurrent: true);

        await hostDevice.Placed.WaitAsync(1, TimeSpan.FromSeconds(5));
        Assert.Equal("copied on the laptop before connecting", hostDevice.Placed.Items[0].Text);

        // Host to viewer, with a picture big enough to need many pieces.
        var png = FakePng(640, 480, extraBytes: 200_000);
        hostDevice.Copy(ClipboardContent.FromPng(png)!);
        await viewerDevice.Placed.WaitAsync(1, TimeSpan.FromSeconds(5));
        Assert.Equal(png, viewerDevice.Placed.Items[0].Data.ToArray());

        Assert.InRange((await session.PingAsync()).TotalSeconds, 0, 5);
    }

    /// <summary>A file that starts like a PNG: enough for size checks, with filler after the header.</summary>
    private static byte[] FakePng(int width, int height, int extraBytes = 0)
    {
        var png = new byte[33 + extraBytes];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(png, 0);
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(8), 13);
        "IHDR"u8.CopyTo(png.AsSpan(12));
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(16), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(20), (uint)height);
        for (var i = 33; i < png.Length; i++)
        {
            png[i] = (byte)(i * 31);
        }

        return png;
    }

    /// <summary>A stand-in clipboard. Records what is placed on it and lets a test "copy" things.</summary>
    private sealed class FakeClipboard : IClipboardDevice
    {
        public event Action<ClipboardContent>? Changed;

        public ClipboardContent? Current { get; set; }

        public Collected<ClipboardContent> Placed { get; } = new();

        public ClipboardContent? Read() => Current;

        public void Set(ClipboardContent content)
        {
            Current = content;
            Placed.Add(content);
        }

        /// <summary>The person copies something on this PC.</summary>
        public void Copy(string text) => Copy(ClipboardContent.FromText(text)!);

        public void Copy(ClipboardContent content)
        {
            Current = content;
            Changed?.Invoke(content);
        }

        /// <summary>A change notification for content that is already there, as another program touching the clipboard causes.</summary>
        public void RaiseChangedForCurrent() => Changed?.Invoke(Current!);

        public void Dispose()
        {
        }
    }

    /// <summary>Two clipboard sharers wired directly to each other, standing in for two PCs.</summary>
    private sealed class LinkedPair : IAsyncDisposable
    {
        public LinkedPair()
        {
            A = new Side();
            B = new Side();
            A.Sync = new ClipboardSync(A.Device, (type, payload, _) => A.Deliver(type, payload, B), _ => { });
            B.Sync = new ClipboardSync(B.Device, (type, payload, _) => B.Deliver(type, payload, A), _ => { });
        }

        public Side A { get; }

        public Side B { get; }

        public void Start()
        {
            A.Sync.Start(sendCurrent: false);
            B.Sync.Start(sendCurrent: false);
        }

        /// <summary>Gives both sides time to send anything they are going to send.</summary>
        public Task SettleAsync() => Task.Delay(250);

        public async ValueTask DisposeAsync()
        {
            await A.Sync.DisposeAsync();
            await B.Sync.DisposeAsync();
        }

        public sealed class Side
        {
            private readonly List<ClipboardType> _sent = [];

            public FakeClipboard Device { get; } = new();

            public ClipboardSync Sync { get; set; } = null!;

            public int LargestPiece { get; private set; }

            public IReadOnlyList<ClipboardType> Sent
            {
                get
                {
                    lock (_sent)
                    {
                        return _sent.ToArray();
                    }
                }
            }

            public ValueTask Deliver(ClipboardType type, ReadOnlyMemory<byte> payload, Side other)
            {
                lock (_sent)
                {
                    _sent.Add(type);
                    if (type == ClipboardType.Data)
                    {
                        LargestPiece = Math.Max(LargestPiece, payload.Length);
                    }
                }

                // One sender at a time per side, so arrival order matches sending order, as on a real connection.
                lock (other)
                {
                    other.Sync.OnFrame((byte)type, payload.ToArray());
                }

                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class ClipboardEvents : IViewerEvents
    {
        public ClipboardSync? Sync { get; set; }

        public void OnVideoConfig(VideoConfig config)
        {
        }

        public void OnVideoFrame(VideoFrameHeader header, ReadOnlyMemory<byte> data)
        {
        }

        public void OnCursor(CursorShape cursor)
        {
        }

        public void OnClipboard(byte type, ReadOnlyMemory<byte> payload) => Sync?.OnFrame(type, payload);

        public void OnDisconnected(string reason)
        {
        }
    }

    /// <summary>A host session that shares a clipboard and nothing else.</summary>
    private sealed class ClipboardOnlySession(HostSessionContext context, FakeClipboard device) : IHostSession
    {
        private ClipboardSync? _sync;

        public ValueTask OnFrameAsync(Frame frame, CancellationToken cancellationToken)
        {
            if (frame.Channel != Channel.Clipboard)
            {
                return ValueTask.CompletedTask;
            }

            if ((ClipboardType)frame.Type == ClipboardType.Start)
            {
                _sync = new ClipboardSync(
                    device,
                    (type, payload, ct) => context.Connection.WriteAsync(Channel.Clipboard, (byte)type, payload, ct),
                    _ => { });
                _sync.Start(sendCurrent: false);
            }
            else
            {
                _sync?.OnFrame(frame.Type, frame.Payload);
            }

            return ValueTask.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            if (_sync is not null)
            {
                await _sync.DisposeAsync();
            }
        }
    }
}
