using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Porthole.Core.Wire;

namespace Porthole.Core.Clipboard;

/// <summary>
/// One thing that can be on the clipboard and shared: a piece of text or a picture.
/// Always valid once constructed: text is real UTF-8 and a picture is a PNG of acceptable size.
/// </summary>
public sealed class ClipboardContent
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private ClipboardContent(ClipboardFormat format, byte[] data, int width, int height)
    {
        Format = format;
        Data = data;
        Width = width;
        Height = height;

        // The format is part of the fingerprint so that text can never be mistaken for a picture with the same bytes.
        Span<byte> hash = stackalloc byte[32];
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData([(byte)format]);
        sha.AppendData(data);
        sha.GetHashAndReset(hash);
        Fingerprint = Convert.ToHexString(hash);
    }

    public ClipboardFormat Format { get; }

    /// <summary>UTF-8 text, or the bytes of a PNG file.</summary>
    public ReadOnlyMemory<byte> Data { get; }

    /// <summary>Picture size in pixels. Zero for text.</summary>
    public int Width { get; }

    public int Height { get; }

    /// <summary>Identifies the content. Two contents with the same fingerprint are the same.</summary>
    public string Fingerprint { get; }

    public string Text => Format == ClipboardFormat.Text
        ? Encoding.UTF8.GetString(Data.Span)
        : throw new InvalidOperationException("This clipboard content is a picture, not text.");

    /// <summary>A short description for logs. Never includes the content itself.</summary>
    public string Describe() => Format == ClipboardFormat.Text
        ? $"text ({Data.Length:N0} bytes)"
        : $"a {Width}x{Height} picture ({Data.Length / 1024.0:N0} KB)";

    /// <summary>Returns null for empty text or text over the size limit.</summary>
    public static ClipboardContent? FromText(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > ClipboardLimits.MaxBytes)
        {
            return null;
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        return bytes.Length > ClipboardLimits.MaxBytes ? null : new ClipboardContent(ClipboardFormat.Text, bytes, 0, 0);
    }

    /// <summary>Returns null if the bytes are not a PNG, or the picture is too large.</summary>
    public static ClipboardContent? FromPng(byte[]? png)
    {
        if (png is null || png.Length > ClipboardLimits.MaxBytes || !TryReadPngSize(png, out var width, out var height))
        {
            return null;
        }

        return new ClipboardContent(ClipboardFormat.Png, png, width, height);
    }

    /// <summary>Checks content that arrived from the other PC. Throws if it is not what it claims to be.</summary>
    public static ClipboardContent FromWire(ClipboardFormat format, byte[] data)
    {
        switch (format)
        {
            case ClipboardFormat.Text:
                try
                {
                    _ = StrictUtf8.GetCharCount(data);
                }
                catch (DecoderFallbackException)
                {
                    throw new ProtocolException("Clipboard text is not valid UTF-8.");
                }

                if (data.Length == 0)
                {
                    throw new ProtocolException("Clipboard text is empty.");
                }

                return new ClipboardContent(ClipboardFormat.Text, data, 0, 0);

            case ClipboardFormat.Png:
                return FromPng(data) ?? throw new ProtocolException("Clipboard picture is not a usable PNG.");

            default:
                throw new ProtocolException($"Unknown clipboard format {format}.");
        }
    }

    /// <summary>
    /// Reads the size from a PNG's header without decoding the picture. Every PNG starts with
    /// an 8-byte signature and then an IHDR block holding width and height.
    /// </summary>
    private static bool TryReadPngSize(ReadOnlySpan<byte> png, out int width, out int height)
    {
        width = height = 0;
        if (png.Length < 33 || !png[..8].SequenceEqual(PngSignature) || !png.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            return false;
        }

        var w = BinaryPrimitives.ReadUInt32BigEndian(png[16..]);
        var h = BinaryPrimitives.ReadUInt32BigEndian(png[20..]);
        if (w == 0 || h == 0 || w > 65535 || h > 65535 || (long)w * h > ClipboardLimits.MaxImagePixels)
        {
            return false;
        }

        width = (int)w;
        height = (int)h;
        return true;
    }
}

/// <summary>
/// The local clipboard, as far as sharing is concerned. The real one talks to Windows;
/// tests use a stand-in so they never touch what the person has copied.
/// </summary>
public interface IClipboardDevice : IDisposable
{
    /// <summary>
    /// Raised when something shareable is copied on this PC. Not raised for content this
    /// object put there itself through <see cref="Set"/>.
    /// </summary>
    event Action<ClipboardContent>? Changed;

    /// <summary>What is on the clipboard now, or null if it is empty or not something that can be shared.</summary>
    ClipboardContent? Read();

    /// <summary>Puts content on this PC's clipboard. Returns without waiting for other programs.</summary>
    void Set(ClipboardContent content);
}
