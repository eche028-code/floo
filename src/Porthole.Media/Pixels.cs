namespace Porthole.Media;

/// <summary>
/// Conversion between the desktop's BGRA pixels and the NV12 layout H.264 works in
/// (a full-resolution brightness plane, then colour at half resolution in both directions).
/// BT.709, limited range, the convention for HD video. Both ends of a Porthole connection
/// use this same code, so the two directions are exact counterparts.
/// </summary>
public static unsafe class Pixels
{
    private static readonly int Bands = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);

    /// <summary>Width and height must be even.</summary>
    public static void BgraToNv12(
        byte* bgra, int bgraPitch, int width, int height,
        byte* yPlane, int yStride, byte* uvPlane, int uvStride)
    {
        CheckEven(width, height);
        nint src = (nint)bgra, dstY = (nint)yPlane, dstUv = (nint)uvPlane;
        var pairs = height / 2;

        Parallel.For(0, Bands, band =>
        {
            var first = pairs * band / Bands;
            var last = pairs * (band + 1) / Bands;
            for (var pair = first; pair < last; pair++)
            {
                var s0 = (byte*)src + (long)pair * 2 * bgraPitch;
                var s1 = s0 + bgraPitch;
                var y0 = (byte*)dstY + (long)pair * 2 * yStride;
                var y1 = y0 + yStride;
                var uv = (byte*)dstUv + (long)pair * uvStride;

                for (var x = 0; x < width; x += 2)
                {
                    int b00 = s0[0], g00 = s0[1], r00 = s0[2];
                    int b01 = s0[4], g01 = s0[5], r01 = s0[6];
                    int b10 = s1[0], g10 = s1[1], r10 = s1[2];
                    int b11 = s1[4], g11 = s1[5], r11 = s1[6];

                    y0[0] = (byte)(((47 * r00 + 157 * g00 + 16 * b00 + 128) >> 8) + 16);
                    y0[1] = (byte)(((47 * r01 + 157 * g01 + 16 * b01 + 128) >> 8) + 16);
                    y1[0] = (byte)(((47 * r10 + 157 * g10 + 16 * b10 + 128) >> 8) + 16);
                    y1[1] = (byte)(((47 * r11 + 157 * g11 + 16 * b11 + 128) >> 8) + 16);

                    // Colour is the average of the 2x2 block: sum of four, so shift by 10 instead of 8.
                    var r = r00 + r01 + r10 + r11;
                    var g = g00 + g01 + g10 + g11;
                    var b = b00 + b01 + b10 + b11;
                    uv[0] = (byte)(((-26 * r - 86 * g + 112 * b + 512) >> 10) + 128);
                    uv[1] = (byte)(((112 * r - 102 * g - 10 * b + 512) >> 10) + 128);

                    s0 += 8;
                    s1 += 8;
                    y0 += 2;
                    y1 += 2;
                    uv += 2;
                }
            }
        });
    }

    /// <summary>Width and height must be even. The alpha byte is written as 255.</summary>
    public static void Nv12ToBgra(
        byte* yPlane, int yStride, byte* uvPlane, int uvStride, int width, int height,
        byte* bgra, int bgraPitch)
    {
        CheckEven(width, height);
        nint srcY = (nint)yPlane, srcUv = (nint)uvPlane, dst = (nint)bgra;
        var pairs = height / 2;

        Parallel.For(0, Bands, band =>
        {
            var first = pairs * band / Bands;
            var last = pairs * (band + 1) / Bands;
            for (var pair = first; pair < last; pair++)
            {
                var y0 = (byte*)srcY + (long)pair * 2 * yStride;
                var y1 = y0 + yStride;
                var uv = (byte*)srcUv + (long)pair * uvStride;
                var d0 = (byte*)dst + (long)pair * 2 * bgraPitch;
                var d1 = d0 + bgraPitch;

                for (var x = 0; x < width; x += 2)
                {
                    var u = uv[0] - 128;
                    var v = uv[1] - 128;
                    var rAdd = 459 * v + 128;
                    var gAdd = -55 * u - 136 * v + 128;
                    var bAdd = 541 * u + 128;

                    Write(d0, 298 * (y0[0] - 16), rAdd, gAdd, bAdd);
                    Write(d0 + 4, 298 * (y0[1] - 16), rAdd, gAdd, bAdd);
                    Write(d1, 298 * (y1[0] - 16), rAdd, gAdd, bAdd);
                    Write(d1 + 4, 298 * (y1[1] - 16), rAdd, gAdd, bAdd);

                    y0 += 2;
                    y1 += 2;
                    uv += 2;
                    d0 += 8;
                    d1 += 8;
                }
            }
        });
    }

    /// <summary>Peak signal-to-noise ratio between two BGRA images, in dB. Higher is closer; 40+ looks identical.</summary>
    public static double Psnr(byte* a, int aPitch, byte* b, int bPitch, int width, int height)
    {
        double squared = 0;
        for (var y = 0; y < height; y++)
        {
            var pa = a + (long)y * aPitch;
            var pb = b + (long)y * bPitch;
            long row = 0;
            for (var x = 0; x < width * 4; x++)
            {
                if ((x & 3) == 3)
                {
                    continue; // alpha
                }

                var d = pa[x] - pb[x];
                row += d * d;
            }

            squared += row;
        }

        var mse = squared / ((double)width * height * 3);
        return mse == 0 ? double.PositiveInfinity : 10 * Math.Log10(255.0 * 255.0 / mse);
    }

    private static void Write(byte* pixel, int luma, int rAdd, int gAdd, int bAdd)
    {
        pixel[0] = Clamp((luma + bAdd) >> 8);
        pixel[1] = Clamp((luma + gAdd) >> 8);
        pixel[2] = Clamp((luma + rAdd) >> 8);
        pixel[3] = 255;
    }

    private static byte Clamp(int value) => (byte)(value < 0 ? 0 : value > 255 ? 255 : value);

    private static void CheckEven(int width, int height)
    {
        if (width <= 0 || height <= 0 || (width & 1) != 0 || (height & 1) != 0)
        {
            throw new ArgumentException($"Frame size {width}x{height} must be positive and even.");
        }
    }
}
