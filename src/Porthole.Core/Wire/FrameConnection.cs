using System.Buffers;

namespace Porthole.Core.Wire;

/// <summary>
/// Reads and writes frames on a stream. Any number of tasks may write; one task reads.
/// </summary>
public sealed class FrameConnection(Stream stream)
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly byte[] _readHeader = new byte[FrameHeader.Size];

    /// <summary>Hard ceiling on payload size per channel, whatever the caller asks for.</summary>
    public static int MaxPayload(Channel channel) => channel switch
    {
        Channel.Control => 64 * 1024,
        Channel.Input => 4 * 1024,
        Channel.Video => 16 * 1024 * 1024,
        Channel.Clipboard => 16 * 1024 * 1024,
        _ => 0,
    };

    /// <summary>
    /// Reads the next frame. Throws <see cref="EndOfStreamException"/> when the peer has gone
    /// and <see cref="ProtocolException"/> when the frame is larger than allowed.
    /// </summary>
    public async ValueTask<Frame> ReadAsync(int? maxPayload = null, CancellationToken cancellationToken = default)
    {
        await stream.ReadExactlyAsync(_readHeader, cancellationToken).ConfigureAwait(false);
        var header = FrameHeader.ReadFrom(_readHeader);

        var limit = Math.Min(maxPayload ?? int.MaxValue, MaxPayload(header.Channel));
        if (header.Length > limit)
        {
            throw new ProtocolException(
                $"Frame of {header.Length} bytes on {header.Channel} exceeds the {limit}-byte limit.");
        }

        if (header.Length == 0)
        {
            return new Frame(header.Channel, header.Type, ReadOnlyMemory<byte>.Empty);
        }

        var payload = new byte[header.Length];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return new Frame(header.Channel, header.Type, payload);
    }

    public ValueTask WriteAsync(
        Channel channel,
        byte type,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default) =>
        WriteAsync(channel, type, ReadOnlyMemory<byte>.Empty, payload, cancellationToken);

    /// <summary>
    /// Writes one frame whose payload is <paramref name="head"/> followed by <paramref name="body"/>.
    /// Saves the caller from joining a small fixed prefix to a large block of data.
    /// </summary>
    public async ValueTask WriteAsync(
        Channel channel,
        byte type,
        ReadOnlyMemory<byte> head,
        ReadOnlyMemory<byte> body,
        CancellationToken cancellationToken = default)
    {
        var payloadLength = head.Length + body.Length;
        if (payloadLength > MaxPayload(channel))
        {
            throw new ArgumentException($"Payload too large for {channel}.", nameof(body));
        }

        // Header and payload go out in one write so TLS packs them into the same record.
        var total = FrameHeader.Size + payloadLength;
        var buffer = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            new FrameHeader(channel, type, 0, payloadLength).WriteTo(buffer);
            head.CopyTo(buffer.AsMemory(FrameHeader.Size));
            body.CopyTo(buffer.AsMemory(FrameHeader.Size + head.Length));

            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await stream.WriteAsync(buffer.AsMemory(0, total), cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public ValueTask WriteControlAsync(ControlType type, byte[] payload, CancellationToken cancellationToken = default) =>
        WriteAsync(Channel.Control, (byte)type, payload, cancellationToken);
}
