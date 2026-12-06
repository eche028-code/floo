using System.Buffers.Binary;

namespace Porthole.Core.Wire;

/// <summary>Message types on <see cref="Channel.Video"/>.</summary>
public enum VideoType : byte
{
    /// <summary>Viewer to host: begin sending the screen.</summary>
    Start = 1,

    /// <summary>Host to viewer: the size of the pictures that follow. Sent again if the resolution changes.</summary>
    Config = 2,

    /// <summary>Host to viewer: one compressed picture.</summary>
    Frame = 3,

    /// <summary>Viewer to host: a picture has been decoded and shown. The host uses this to avoid getting ahead.</summary>
    Ack = 4,

    /// <summary>Viewer to host: send a picture that does not depend on earlier ones.</summary>
    KeyframeRequest = 5,

    /// <summary>Viewer to host: stop sending the screen.</summary>
    Stop = 6,

    /// <summary>
    /// Host to viewer: the mouse pointer's picture changed. The pointer is not part of the
    /// screen pictures; the viewer draws it itself so it follows the hand without delay.
    /// </summary>
    Cursor = 7,
}

/// <summary>
/// A mouse pointer picture. <paramref name="Bgra"/> holds Width x Height pixels, four bytes
/// each (blue, green, red, alpha), top row first.
/// </summary>
public sealed record CursorShape(ushort Width, ushort Height, ushort HotX, ushort HotY, byte[] Bgra)
{
    public const int MaxSide = 256;
    public const int HeadSize = 8;

    /// <summary>The fixed part of the message. The pixel bytes follow it.</summary>
    public byte[] EncodeHead() => new WireWriter()
        .WriteUInt16(Width).WriteUInt16(Height).WriteUInt16(HotX).WriteUInt16(HotY).ToArray();

    public static CursorShape Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new WireReader(payload);
        var width = reader.ReadUInt16();
        var height = reader.ReadUInt16();
        var hotX = reader.ReadUInt16();
        var hotY = reader.ReadUInt16();
        var pixels = reader.ReadRest();

        if (width == 0 || height == 0 || width > MaxSide || height > MaxSide ||
            hotX >= width || hotY >= height || pixels.Length != width * height * 4)
        {
            throw new ProtocolException($"Unusable pointer picture ({width}x{height}, {pixels.Length} bytes).");
        }

        return new CursorShape(width, height, hotX, hotY, pixels.ToArray());
    }
}

public sealed record VideoStart(byte FramesPerSecond, uint KilobitsPerSecond)
{
    public byte[] Encode() => new WireWriter().WriteByte(FramesPerSecond).WriteUInt32(KilobitsPerSecond).ToArray();

    public static VideoStart Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new WireReader(payload);
        var fps = reader.ReadByte();
        var kbps = reader.ReadUInt32();
        reader.End();
        return new VideoStart(fps, kbps);
    }
}

public sealed record VideoConfig(ushort Width, ushort Height, byte FramesPerSecond)
{
    public byte[] Encode() => new WireWriter().WriteUInt16(Width).WriteUInt16(Height).WriteByte(FramesPerSecond).ToArray();

    public static VideoConfig Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new WireReader(payload);
        var width = reader.ReadUInt16();
        var height = reader.ReadUInt16();
        var fps = reader.ReadByte();
        reader.End();
        if (width == 0 || height == 0 || (width & 1) != 0 || (height & 1) != 0)
        {
            throw new ProtocolException($"Unusable picture size {width}x{height}.");
        }

        return new VideoConfig(width, height, fps);
    }
}

/// <summary>
/// Fixed 9-byte prefix of a <see cref="VideoType.Frame"/> payload; the H.264 data follows it.
/// </summary>
/// <param name="FrameId">Counts up from 1. Echoed back in the acknowledgement.</param>
/// <param name="IsKeyframe">True when the picture decodes without any earlier picture.</param>
/// <param name="HostMicros">How long the host spent on this picture, capture to send, in microseconds.</param>
public readonly record struct VideoFrameHeader(uint FrameId, bool IsKeyframe, uint HostMicros)
{
    public const int Size = 9;

    public void WriteTo(Span<byte> destination)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(destination, FrameId);
        destination[4] = IsKeyframe ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32LittleEndian(destination[5..], HostMicros);
    }

    public static VideoFrameHeader ReadFrom(ReadOnlySpan<byte> source)
    {
        if (source.Length < Size)
        {
            throw new ProtocolException("Video frame is shorter than its header.");
        }

        return new VideoFrameHeader(
            BinaryPrimitives.ReadUInt32LittleEndian(source),
            (source[4] & 1) != 0,
            BinaryPrimitives.ReadUInt32LittleEndian(source[5..]));
    }
}

public sealed record VideoAck(uint FrameId)
{
    public byte[] Encode() => new WireWriter().WriteUInt32(FrameId).ToArray();

    public static VideoAck Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new WireReader(payload);
        var id = reader.ReadUInt32();
        reader.End();
        return new VideoAck(id);
    }
}
