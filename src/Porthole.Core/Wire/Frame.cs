using System.Buffers.Binary;

namespace Porthole.Core.Wire;

/// <summary>The logical streams multiplexed over one TLS connection.</summary>
public enum Channel : byte
{
    Control = 0,
    Video = 1,
    Input = 2,
    Clipboard = 3,
}

public readonly record struct FrameHeader(Channel Channel, byte Type, ushort Flags, int Length)
{
    public const int Size = 8;

    public void WriteTo(Span<byte> destination)
    {
        destination[0] = (byte)Channel;
        destination[1] = Type;
        BinaryPrimitives.WriteUInt16LittleEndian(destination[2..], Flags);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[4..], (uint)Length);
    }

    public static FrameHeader ReadFrom(ReadOnlySpan<byte> source)
    {
        var channel = source[0];
        if (channel > (byte)Channel.Clipboard)
        {
            throw new ProtocolException($"Unknown channel {channel}.");
        }

        var length = BinaryPrimitives.ReadUInt32LittleEndian(source[4..]);
        if (length > int.MaxValue)
        {
            throw new ProtocolException("Frame length out of range.");
        }

        return new FrameHeader(
            (Channel)channel,
            source[1],
            BinaryPrimitives.ReadUInt16LittleEndian(source[2..]),
            (int)length);
    }
}

public readonly record struct Frame(Channel Channel, byte Type, ReadOnlyMemory<byte> Payload);
