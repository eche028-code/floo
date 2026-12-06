namespace Porthole.Media.Capture;

/// <summary>
/// A mouse pointer picture: BGRA pixels with ordinary (not premultiplied) alpha, top row
/// first, plus the hot spot, the pixel that does the pointing.
/// </summary>
public sealed record CursorImage(int Width, int Height, int HotX, int HotY, byte[] Bgra)
{
    public const int MaxSide = 256;

    private const uint TypeMonochrome = 1;
    private const uint TypeColor = 2;
    private const uint TypeMaskedColor = 4;

    /// <summary>
    /// Converts a pointer shape as Windows reports it to plain BGRA. Windows has three formats,
    /// two of which can say "invert whatever is underneath" (the text I-beam does). Inversion
    /// cannot be expressed in a normal picture, so those pixels become white with a black
    /// edge, which stays visible on any background.
    /// Returns null for shapes that are empty, oversized or in an unknown format.
    /// </summary>
    public static CursorImage? FromWindows(uint type, int width, int height, int pitch, int hotX, int hotY, ReadOnlySpan<byte> data)
    {
        if (type == TypeMonochrome)
        {
            height /= 2; // the buffer holds two masks stacked one above the other
        }

        if (width <= 0 || height <= 0 || width > MaxSide || height > MaxSide || pitch <= 0)
        {
            return null;
        }

        var pixels = new byte[width * height * 4];
        var inverted = new bool[width * height];

        switch (type)
        {
            case TypeColor:
                if (data.Length < (height - 1) * pitch + width * 4)
                {
                    return null;
                }

                for (var y = 0; y < height; y++)
                {
                    data.Slice(y * pitch, width * 4).CopyTo(pixels.AsSpan(y * width * 4));
                }

                break;

            case TypeMaskedColor:
                if (data.Length < (height - 1) * pitch + width * 4)
                {
                    return null;
                }

                for (var y = 0; y < height; y++)
                {
                    for (var x = 0; x < width; x++)
                    {
                        var source = data.Slice(y * pitch + x * 4, 4);
                        var target = pixels.AsSpan((y * width + x) * 4, 4);
                        if (source[3] == 0)
                        {
                            // Mask 0: this colour replaces the screen.
                            target[0] = source[0];
                            target[1] = source[1];
                            target[2] = source[2];
                            target[3] = 255;
                        }
                        else if ((source[0] | source[1] | source[2]) != 0)
                        {
                            // Mask set and a colour: combine with the screen, i.e. invert.
                            inverted[y * width + x] = true;
                        }
                    }
                }

                break;

            case TypeMonochrome:
                if (data.Length < (2 * height - 1) * pitch + (width + 7) / 8)
                {
                    return null;
                }

                for (var y = 0; y < height; y++)
                {
                    for (var x = 0; x < width; x++)
                    {
                        var bit = 0x80 >> (x & 7);
                        var and = (data[y * pitch + x / 8] & bit) != 0;
                        var xor = (data[(y + height) * pitch + x / 8] & bit) != 0;
                        var target = pixels.AsSpan((y * width + x) * 4, 4);
                        if (!and)
                        {
                            // Opaque: black or white.
                            target[0] = target[1] = target[2] = xor ? (byte)255 : (byte)0;
                            target[3] = 255;
                        }
                        else if (xor)
                        {
                            inverted[y * width + x] = true;
                        }
                    }
                }

                break;

            default:
                return null;
        }

        DrawInverted(pixels, inverted, width, height);
        return new CursorImage(width, height, Math.Clamp(hotX, 0, width - 1), Math.Clamp(hotY, 0, height - 1), pixels);
    }

    private static void DrawInverted(byte[] pixels, bool[] inverted, int width, int height)
    {
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var index = y * width + x;
                var target = pixels.AsSpan(index * 4, 4);
                if (inverted[index])
                {
                    target[0] = target[1] = target[2] = 255;
                    target[3] = 255;
                }
                else if (target[3] == 0 && TouchesInverted(inverted, x, y, width, height))
                {
                    target[0] = target[1] = target[2] = 0;
                    target[3] = 255;
                }
            }
        }
    }

    private static bool TouchesInverted(bool[] inverted, int x, int y, int width, int height) =>
        (x > 0 && inverted[y * width + x - 1]) ||
        (x < width - 1 && inverted[y * width + x + 1]) ||
        (y > 0 && inverted[(y - 1) * width + x]) ||
        (y < height - 1 && inverted[(y + 1) * width + x]);
}
