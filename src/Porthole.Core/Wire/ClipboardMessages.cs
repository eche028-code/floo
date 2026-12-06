namespace Porthole.Core.Wire;

/// <summary>
/// Message types on <see cref="Channel.Clipboard"/>. Both sides send Begin and Data.
///
/// Clipboard content can be megabytes, and it shares the connection with video and input.
/// So it travels as a Begin followed by small Data pieces, and other traffic slots in between
/// the pieces instead of waiting behind one large block. A transfer is complete when the
/// pieces add up to the length Begin announced. A new Begin abandons an unfinished transfer.
/// </summary>
public enum ClipboardType : byte
{
    /// <summary>Viewer to host: start sharing clipboards for this session.</summary>
    Start = 1,

    Begin = 2,

    Data = 3,
}

public enum ClipboardFormat : byte
{
    /// <summary>UTF-8 text.</summary>
    Text = 1,

    /// <summary>A picture, as the bytes of a PNG file.</summary>
    Png = 2,
}

public static class ClipboardLimits
{
    /// <summary>Largest clipboard content that is shared. Anything bigger stays on the PC it was copied on.</summary>
    public const int MaxBytes = 32 * 1024 * 1024;

    /// <summary>Size of one Data piece.</summary>
    public const int ChunkBytes = 32 * 1024;

    /// <summary>Largest picture accepted, in pixels, whatever its file size. Guards against a tiny file that unpacks to gigabytes.</summary>
    public const long MaxImagePixels = 50_000_000;
}

public readonly record struct ClipboardBegin(ClipboardFormat Format, uint TotalLength)
{
    public byte[] Encode() => new WireWriter().WriteByte((byte)Format).WriteUInt32(TotalLength).ToArray();

    public static ClipboardBegin Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new WireReader(payload);
        var format = reader.ReadByte();
        var total = reader.ReadUInt32();
        reader.End();

        if (format is not ((byte)ClipboardFormat.Text or (byte)ClipboardFormat.Png))
        {
            throw new ProtocolException($"Unknown clipboard format {format}.");
        }

        if (total > ClipboardLimits.MaxBytes)
        {
            throw new ProtocolException($"Clipboard content of {total} bytes is over the {ClipboardLimits.MaxBytes}-byte limit.");
        }

        return new ClipboardBegin((ClipboardFormat)format, total);
    }
}
