using Porthole.Core.Wire;

namespace Porthole.Tests;

public class WireTests
{
    [Fact]
    public void FrameHeader_RoundTrips()
    {
        var header = new FrameHeader(Channel.Clipboard, 7, 0x1234, 1_000_000);
        var bytes = new byte[FrameHeader.Size];
        header.WriteTo(bytes);

        Assert.Equal(header, FrameHeader.ReadFrom(bytes));
    }

    [Fact]
    public void FrameHeader_RejectsUnknownChannel()
    {
        var bytes = new byte[FrameHeader.Size];
        bytes[0] = 9;

        Assert.Throws<ProtocolException>(() => FrameHeader.ReadFrom(bytes));
    }

    [Fact]
    public async Task FrameConnection_ReadsFramesThatArriveOneByteAtATime()
    {
        var buffer = new MemoryStream();
        var writer = new FrameConnection(buffer);
        await writer.WriteAsync(Channel.Control, 5, new byte[] { 1, 2, 3 });
        await writer.WriteAsync(Channel.Input, 9, ReadOnlyMemory<byte>.Empty);

        var reader = new FrameConnection(new TrickleStream(buffer.ToArray()));
        var first = await reader.ReadAsync();
        var second = await reader.ReadAsync();

        Assert.Equal(Channel.Control, first.Channel);
        Assert.Equal(5, first.Type);
        Assert.Equal(new byte[] { 1, 2, 3 }, first.Payload.ToArray());
        Assert.Equal(Channel.Input, second.Channel);
        Assert.True(second.Payload.IsEmpty);
        await Assert.ThrowsAsync<EndOfStreamException>(async () => await reader.ReadAsync());
    }

    [Fact]
    public async Task FrameConnection_RejectsPayloadOverTheCallersLimit()
    {
        var buffer = new MemoryStream();
        await new FrameConnection(buffer).WriteAsync(Channel.Control, 1, new byte[2000]);

        var reader = new FrameConnection(new MemoryStream(buffer.ToArray()));

        await Assert.ThrowsAsync<ProtocolException>(
            async () => await reader.ReadAsync(Protocol.PreAuthMaxPayload));
    }

    [Fact]
    public async Task FrameConnection_RejectsPayloadOverTheChannelLimit()
    {
        // A header claiming a 1 GB control message must be refused before any allocation.
        var header = new byte[FrameHeader.Size];
        new FrameHeader(Channel.Control, 1, 0, 1 << 30).WriteTo(header);

        var reader = new FrameConnection(new MemoryStream(header));

        await Assert.ThrowsAsync<ProtocolException>(async () => await reader.ReadAsync());
    }

    [Fact]
    public void Hello_RoundTrips()
    {
        var hello = new Hello(Protocol.Version, HelloMode.Pair, "Laptop", "0.1.0");

        Assert.Equal(hello, Hello.Decode(hello.Encode()));
        Assert.Equal(Protocol.Version, Hello.ReadVersion(hello.Encode()));
    }

    [Fact]
    public void Hello_RejectsTrailingBytes()
    {
        var bytes = new Hello(Protocol.Version, HelloMode.Session, "Laptop", "0.1.0").Encode();

        Assert.Throws<ProtocolException>(() => Hello.Decode([.. bytes, 0]));
    }

    [Fact]
    public void Hello_RejectsTruncatedMessage()
    {
        var bytes = new Hello(Protocol.Version, HelloMode.Session, "Laptop", "0.1.0").Encode();

        Assert.Throws<ProtocolException>(() => Hello.Decode(bytes.AsSpan(0, bytes.Length - 2)));
    }

    [Fact]
    public void Hello_RejectsUnknownMode()
    {
        var bytes = new Hello(Protocol.Version, HelloMode.Session, "Laptop", "0.1.0").Encode();
        bytes[2] = 99;

        Assert.Throws<ProtocolException>(() => Hello.Decode(bytes));
    }

    [Fact]
    public void HelloAck_FromAnotherVersion_IsReportedWithoutParsingTheRest()
    {
        var bytes = new WireWriter().WriteUInt16(999).WriteString("layout we do not know").ToArray();

        var ack = HelloAck.Decode(bytes);

        Assert.Equal(HelloStatus.VersionMismatch, ack.Status);
        Assert.Equal(999, ack.ProtocolVersion);
    }

    [Fact]
    public void ControlMessages_RoundTrip()
    {
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, PairRequest.Decode(new PairRequest([1, 2, 3, 4, 5]).Encode()).Secret);
        Assert.Equal(PairStatus.WrongCode, PairResult.Decode(new PairResult(PairStatus.WrongCode).Encode()).Status);
        Assert.Equal(ulong.MaxValue - 1, PingMessage.Decode(new PingMessage(ulong.MaxValue - 1).Encode()).Sequence);
        Assert.Equal("bye", Bye.Decode(new Bye("bye").Encode()).Reason);
    }

    [Fact]
    public void WireReader_RejectsInvalidUtf8()
    {
        var bytes = new WireWriter().WriteBytes([0xC3, 0x28]).ToArray();

        Assert.Throws<ProtocolException>(() => new WireReader(bytes).ReadString(16));
    }

    [Theory]
    [InlineData("  Desk\u0007top\u001b[31m  ", "Desktop[31m")]
    [InlineData("", "unnamed")]
    [InlineData(null, "unnamed")]
    public void DeviceNames_AreCleaned(string? raw, string expected)
    {
        Assert.Equal(expected, DeviceNames.Clean(raw));
    }

    [Fact]
    public void DeviceNames_AreCappedInLength()
    {
        Assert.Equal(Protocol.MaxDeviceNameLength, DeviceNames.Clean(new string('x', 500)).Length);
    }

    /// <summary>Hands out one byte per read, the way a slow network might.</summary>
    private sealed class TrickleStream(byte[] data) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => data.Length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0 || _position >= data.Length)
            {
                return 0;
            }

            buffer[offset] = data[_position++];
            return 1;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
