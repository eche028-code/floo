using Porthole.Core.Wire;
using Porthole.Media;
using Porthole.Media.Capture;
using Porthole.Media.Codec;

namespace Porthole.Tests;

/// <summary>
/// Pixel conversion, pointer pictures and the H.264 codec, all on made-up images.
/// Nothing here looks at the real screen.
/// </summary>
public unsafe class MediaTests
{
    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(255, 255, 255)]
    [InlineData(128, 128, 128)]
    [InlineData(255, 0, 0)]
    [InlineData(0, 255, 0)]
    [InlineData(0, 0, 255)]
    [InlineData(30, 144, 255)]
    [InlineData(240, 200, 20)]
    public void Pixels_AFlatColourSurvivesTheTripToVideoFormatAndBack(byte red, byte green, byte blue)
    {
        const int size = 16;
        var source = new byte[size * size * 4];
        for (var i = 0; i < source.Length; i += 4)
        {
            source[i] = blue;
            source[i + 1] = green;
            source[i + 2] = red;
            source[i + 3] = 255;
        }

        var result = RoundTrip(source, size, size);

        for (var i = 0; i < result.Length; i += 4)
        {
            Assert.InRange(result[i] - blue, -3, 3);
            Assert.InRange(result[i + 1] - green, -3, 3);
            Assert.InRange(result[i + 2] - red, -3, 3);
            Assert.Equal(255, result[i + 3]);
        }
    }

    [Fact]
    public void Pixels_HandleRowsLongerThanThePicture()
    {
        // Captured images often have padding at the end of each row. It must be skipped, not read as pixels.
        const int width = 8, height = 4, pitch = width * 4 + 20;
        var padded = new byte[pitch * height];
        Array.Fill(padded, (byte)77);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = y * pitch + x * 4;
                padded[i] = 200;
                padded[i + 1] = 200;
                padded[i + 2] = 200;
            }
        }

        var planes = new byte[width * height * 3 / 2];
        fixed (byte* source = padded)
        fixed (byte* y = planes)
        {
            Pixels.BgraToNv12(source, pitch, width, height, y, width, y + width * height, width);
        }

        // Every brightness value is the same, so no padding byte leaked in.
        Assert.All(planes.Take(width * height), value => Assert.Equal(planes[0], value));
    }

    [Theory]
    [InlineData(15, 16)]
    [InlineData(16, 15)]
    [InlineData(0, 16)]
    public void Pixels_RejectSizesTheVideoFormatCannotHold(int width, int height)
    {
        var buffer = new byte[64 * 64 * 4];
        Assert.Throws<ArgumentException>(() =>
        {
            fixed (byte* p = buffer)
            {
                Pixels.BgraToNv12(p, 64 * 4, width, height, p, 64, p, 64);
            }
        });
    }

    [Fact]
    public void Codec_CompressesAndRestoresAMadeUpPicture()
    {
        // 360 rows is not a multiple of 16, like 1080: the decoder pads it and must crop it back.
        const int width = 640, height = 360, frames = 6;
        var source = TestPattern(width, height);
        var restored = new byte[width * height * 4];
        var encoded = new EncodedFrame();
        int pictures = 0, decodedWidth = 0, decodedHeight = 0;

        using var encoder = new H264Encoder(width, height, 30, 4_000_000);
        using var decoder = new H264Decoder();
        Assert.Empty(encoder.RejectedSettings);

        for (var i = 0; i < frames; i++)
        {
            bool produced;
            fixed (byte* pixels = source)
            {
                produced = encoder.Encode(pixels, width * 4, forceKeyframe: i == 0, encoded);
            }

            Assert.True(produced, $"frame {i} produced no output");
            Assert.Equal(i == 0, encoded.IsKeyframe);

            // One picture out for each one in: no hidden queue adding delay.
            pictures += decoder.Decode(encoded.Data, (y, yStride, uv, uvStride, w, h) =>
            {
                decodedWidth = w;
                decodedHeight = h;
                fixed (byte* target = restored)
                {
                    Pixels.Nv12ToBgra(y, yStride, uv, uvStride, w, h, target, width * 4);
                }
            });
            Assert.Equal(i + 1, pictures);
        }

        Assert.Equal((width, height), (decodedWidth, decodedHeight));

        double psnr;
        fixed (byte* a = source)
        fixed (byte* b = restored)
        {
            psnr = Pixels.Psnr(a, width * 4, b, width * 4, width, height);
        }

        Assert.True(psnr > 32, $"restored picture is too different from the original ({psnr:F1} dB)");
    }

    [Fact]
    public void Codec_AForcedKeyframeArrivesWhenAskedFor()
    {
        const int width = 320, height = 240;
        var source = TestPattern(width, height);
        var encoded = new EncodedFrame();
        using var encoder = new H264Encoder(width, height, 30, 2_000_000);

        var keyframes = new List<bool>();
        for (var i = 0; i < 6; i++)
        {
            fixed (byte* pixels = source)
            {
                Assert.True(encoder.Encode(pixels, width * 4, forceKeyframe: i is 0 or 4, encoded));
            }

            keyframes.Add(encoded.IsKeyframe);
        }

        Assert.Equal([true, false, false, false, true, false], keyframes);
    }

    [Fact]
    public void Cursor_ColourShapeIsCopied_SkippingRowPadding()
    {
        byte[] data =
        [
            1, 2, 3, 255, 4, 5, 6, 128, 99, 99, 99, 99,
            7, 8, 9, 0, 10, 11, 12, 255, 99, 99, 99, 99,
        ];

        var cursor = CursorImage.FromWindows(type: 2, width: 2, height: 2, pitch: 12, hotX: 1, hotY: 0, data);

        Assert.NotNull(cursor);
        Assert.Equal((2, 2, 1, 0), (cursor.Width, cursor.Height, cursor.HotX, cursor.HotY));
        Assert.Equal(new byte[] { 1, 2, 3, 255, 4, 5, 6, 128, 7, 8, 9, 0, 10, 11, 12, 255 }, cursor.Bgra);
    }

    [Fact]
    public void Cursor_MonochromeShape_BecomesBlackWhiteClearAndOutlined()
    {
        // Eight pixels in one row. First mask row, then second mask row, each padded to 4 bytes.
        // Pixel:      0      1      2      3         4..7
        // Masks:     0,0    0,1    1,0    1,1        1,0
        // Meaning:   black  white  clear  inverted   clear
        byte[] data = [0b0011_1111, 0, 0, 0, 0b0101_0000, 0, 0, 0];

        var cursor = CursorImage.FromWindows(type: 1, width: 8, height: 2, pitch: 4, hotX: 0, hotY: 0, data);

        Assert.NotNull(cursor);
        Assert.Equal(1, cursor.Height);
        Assert.Equal(new byte[] { 0, 0, 0, 255 }, Pixel(cursor, 0));       // black
        Assert.Equal(new byte[] { 255, 255, 255, 255 }, Pixel(cursor, 1)); // white
        Assert.Equal(new byte[] { 0, 0, 0, 255 }, Pixel(cursor, 2));       // clear, but edges an inverted pixel: outlined
        Assert.Equal(new byte[] { 255, 255, 255, 255 }, Pixel(cursor, 3)); // inverted: shown as white
        Assert.Equal(new byte[] { 0, 0, 0, 255 }, Pixel(cursor, 4));       // outline on the other side
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, Pixel(cursor, 5));         // clear
    }

    [Fact]
    public void Cursor_MaskedColourShape_KeepsColoursAndOutlinesInversion()
    {
        byte[] data =
        [
            10, 20, 30, 0,        // mask 0: this colour, solid
            0, 0, 0, 0xFF,        // mask set, black: leave the screen as it is
            255, 255, 255, 0xFF,  // mask set, white: invert the screen
        ];

        var cursor = CursorImage.FromWindows(type: 4, width: 3, height: 1, pitch: 12, hotX: 0, hotY: 0, data);

        Assert.NotNull(cursor);
        Assert.Equal(new byte[] { 10, 20, 30, 255 }, Pixel(cursor, 0));
        Assert.Equal(new byte[] { 0, 0, 0, 255 }, Pixel(cursor, 1));       // outlined, next to the inverted pixel
        Assert.Equal(new byte[] { 255, 255, 255, 255 }, Pixel(cursor, 2));
    }

    [Theory]
    [InlineData(2u, 0, 4)]
    [InlineData(2u, 4, 1000)]
    [InlineData(9u, 4, 4)]
    public void Cursor_UnusableShapesAreIgnored(uint type, int width, int height)
    {
        Assert.Null(CursorImage.FromWindows(type, width, height, pitch: Math.Max(width, 1) * 4, 0, 0, new byte[64]));
    }

    [Fact]
    public void Cursor_ShortBufferIsIgnored()
    {
        Assert.Null(CursorImage.FromWindows(type: 2, width: 4, height: 4, pitch: 16, 0, 0, new byte[10]));
    }

    [Fact]
    public void CursorMessage_RoundTrips_AndRejectsMismatchedSizes()
    {
        var shape = new CursorShape(2, 1, 1, 0, [1, 2, 3, 4, 5, 6, 7, 8]);
        byte[] wire = [.. shape.EncodeHead(), .. shape.Bgra];

        var decoded = CursorShape.Decode(wire);

        Assert.Equal((2, 1, 1, 0), (decoded.Width, decoded.Height, decoded.HotX, decoded.HotY));
        Assert.Equal(shape.Bgra, decoded.Bgra);
        Assert.Throws<ProtocolException>(() => CursorShape.Decode(wire.AsSpan(0, wire.Length - 1)));

        byte[] hotSpotOutside = [.. new CursorShape(2, 1, 5, 0, []).EncodeHead(), .. shape.Bgra];
        Assert.Throws<ProtocolException>(() => CursorShape.Decode(hotSpotOutside));
    }

    private static byte[] Pixel(CursorImage cursor, int x) => cursor.Bgra.AsSpan(x * 4, 4).ToArray();

    private static byte[] RoundTrip(byte[] bgra, int width, int height)
    {
        var planes = new byte[width * height * 3 / 2];
        var result = new byte[bgra.Length];
        fixed (byte* source = bgra)
        fixed (byte* y = planes)
        fixed (byte* target = result)
        {
            var uv = y + width * height;
            Pixels.BgraToNv12(source, width * 4, width, height, y, width, uv, width);
            Pixels.Nv12ToBgra(y, width, uv, width, width, height, target, width * 4);
        }

        return result;
    }

    /// <summary>Smooth colour gradients with a few broad bars: the kind of picture video compression handles well.</summary>
    private static byte[] TestPattern(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                var bar = x * 4 / width;
                pixels[i] = (byte)(40 + 180 * y / height);
                pixels[i + 1] = (byte)(40 + 180 * x / width);
                pixels[i + 2] = (byte)(60 + bar * 50);
                pixels[i + 3] = 255;
            }
        }

        return pixels;
    }
}
