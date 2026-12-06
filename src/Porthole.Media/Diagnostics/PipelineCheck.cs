using System.Diagnostics;
using Porthole.Media.Capture;
using Porthole.Media.Codec;

namespace Porthole.Media.Diagnostics;

public sealed record PipelineReport
{
    public required string Adapter { get; init; }
    public required string Output { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required string Encoder { get; init; }
    public required IReadOnlyList<string> RejectedSettings { get; init; }
    public required int FramesIn { get; init; }
    public required int FramesEncoded { get; init; }
    public required int FramesDecoded { get; init; }
    public required int ScreenChanges { get; init; }
    public required int Keyframes { get; init; }
    public required long FirstFrameBytes { get; init; }
    public required double AverageLaterFrameBytes { get; init; }
    public required double AverageEncodeMs { get; init; }
    public required double WorstEncodeMs { get; init; }
    public required double AverageDecodeMs { get; init; }
    public required double WorstDecodeMs { get; init; }
    public required double FirstFramePsnr { get; init; }
    public required double LastFramePsnr { get; init; }
    public required double ToVideoFormatMs { get; init; }
    public required double FromVideoFormatMs { get; init; }
}

/// <summary>
/// Runs the whole video path on one PC with no network: capture the screen, compress,
/// decompress, compare. Tells you whether this machine can host and view, and how fast.
/// Nothing captured is written to disk or leaves the process; only measurements come out.
/// </summary>
public static unsafe class PipelineCheck
{
    public static PipelineReport Run(int frames, int framesPerSecond, int bitsPerSecond)
    {
        using var capture = DesktopCapture.OpenPrimary();
        var width = capture.Width;
        var height = capture.Height;

        using var encoder = new H264Encoder(width, height, framesPerSecond, bitsPerSecond);
        using var decoder = new H264Decoder();

        var encoded = new EncodedFrame();
        var source = new byte[width * height * 4];
        var decoded = new byte[width * height * 4];

        int framesEncoded = 0, framesDecoded = 0, keyframes = 0, changes = 0;
        long firstBytes = 0, laterBytes = 0;
        double encodeTotal = 0, encodeWorst = 0, decodeTotal = 0, decodeWorst = 0;
        double firstPsnr = double.NaN, lastPsnr = double.NaN;
        var index = 0;

        FrameHandler handle = (bgra, pitch, w, h) =>
        {
            // Keep a copy of what went in, to compare with what comes out.
            fixed (byte* keep = source)
            {
                for (var row = 0; row < h; row++)
                {
                    Buffer.MemoryCopy(bgra + (long)row * pitch, keep + (long)row * w * 4, w * 4, w * 4);
                }
            }

            var started = Stopwatch.GetTimestamp();
            var produced = encoder.Encode(bgra, pitch, forceKeyframe: false, encoded);
            var encodeMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            encodeTotal += encodeMs;
            encodeWorst = Math.Max(encodeWorst, encodeMs);
            if (!produced)
            {
                return;
            }

            framesEncoded++;
            keyframes += encoded.IsKeyframe ? 1 : 0;
            if (framesEncoded == 1)
            {
                firstBytes = encoded.Length;
            }
            else
            {
                laterBytes += encoded.Length;
            }

            started = Stopwatch.GetTimestamp();
            var pictures = decoder.Decode(encoded.Data, (y, yStride, uv, uvStride, dw, dh) =>
            {
                fixed (byte* target = decoded)
                {
                    Pixels.Nv12ToBgra(y, yStride, uv, uvStride, Math.Min(dw, w), Math.Min(dh, h), target, w * 4);
                }
            });
            var decodeMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            decodeTotal += decodeMs;
            decodeWorst = Math.Max(decodeWorst, decodeMs);
            framesDecoded += pictures;

            if (pictures > 0)
            {
                fixed (byte* a = source)
                fixed (byte* b = decoded)
                {
                    lastPsnr = Pixels.Psnr(a, w * 4, b, w * 4, w, h);
                    if (double.IsNaN(firstPsnr))
                    {
                        firstPsnr = lastPsnr;
                    }
                }
            }
        };

        var interval = TimeSpan.FromSeconds(1.0 / framesPerSecond);
        for (; index < frames; index++)
        {
            var tick = Stopwatch.GetTimestamp();
            switch (capture.TryAcquire(timeoutMs: 20, handle))
            {
                case CaptureResult.Frame:
                    changes++;
                    break;
                case CaptureResult.NoChange:
                    // A still screen: feed the last image again so the codec is still exercised.
                    if (!capture.TryReadLast(handle))
                    {
                        index--;
                    }

                    break;
                default:
                    throw new InvalidOperationException(
                        "Windows took the screen away during the check (lock screen, UAC prompt or a resolution change).");
            }

            var spare = interval - Stopwatch.GetElapsedTime(tick);
            if (spare > TimeSpan.Zero)
            {
                Thread.Sleep(spare);
            }
        }

        // Time the two pixel-format conversions on their own, to show how much of the
        // per-frame cost is ours and how much is the codec's.
        const int rounds = 20;
        var nv12 = new byte[width * height * 3 / 2];
        double toVideoMs, fromVideoMs;
        fixed (byte* bgra = source)
        fixed (byte* planes = nv12)
        fixed (byte* back = decoded)
        {
            var uv = planes + (long)width * height;
            Pixels.BgraToNv12(bgra, width * 4, width, height, planes, width, uv, width);

            var started = Stopwatch.GetTimestamp();
            for (var i = 0; i < rounds; i++)
            {
                Pixels.BgraToNv12(bgra, width * 4, width, height, planes, width, uv, width);
            }

            toVideoMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds / rounds;

            started = Stopwatch.GetTimestamp();
            for (var i = 0; i < rounds; i++)
            {
                Pixels.Nv12ToBgra(planes, width, uv, width, width, height, back, width * 4);
            }

            fromVideoMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds / rounds;
        }

        return new PipelineReport
        {
            Adapter = capture.AdapterName,
            Output = capture.OutputName,
            Width = width,
            Height = height,
            Encoder = encoder.Name,
            RejectedSettings = encoder.RejectedSettings.ToArray(),
            FramesIn = frames,
            FramesEncoded = framesEncoded,
            FramesDecoded = framesDecoded,
            ScreenChanges = changes,
            Keyframes = keyframes,
            FirstFrameBytes = firstBytes,
            AverageLaterFrameBytes = framesEncoded > 1 ? (double)laterBytes / (framesEncoded - 1) : 0,
            AverageEncodeMs = frames > 0 ? encodeTotal / frames : 0,
            WorstEncodeMs = encodeWorst,
            AverageDecodeMs = framesEncoded > 0 ? decodeTotal / framesEncoded : 0,
            WorstDecodeMs = decodeWorst,
            FirstFramePsnr = firstPsnr,
            LastFramePsnr = lastPsnr,
            ToVideoFormatMs = toVideoMs,
            FromVideoFormatMs = fromVideoMs,
        };
    }
}
