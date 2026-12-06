using Vortice.MediaFoundation;

namespace Porthole.Media.Codec;

/// <summary>One compressed picture, in H.264 Annex B form. The buffer is reused between frames.</summary>
public sealed class EncodedFrame
{
    public byte[] Buffer { get; private set; } = new byte[256 * 1024];

    public int Length { get; set; }

    /// <summary>True when the picture can be decoded on its own, without any earlier picture.</summary>
    public bool IsKeyframe { get; set; }

    public ReadOnlySpan<byte> Data => Buffer.AsSpan(0, Length);

    internal Span<byte> Reserve(int extra)
    {
        if (Length + extra > Buffer.Length)
        {
            var grown = new byte[Math.Max(Buffer.Length * 2, Length + extra)];
            Buffer.AsSpan(0, Length).CopyTo(grown);
            Buffer = grown;
        }

        return Buffer.AsSpan(Length, extra);
    }
}

/// <summary>
/// H.264 encoder tuned for a live desktop: no B-frames, no look-ahead, one picture out for
/// each picture in. This first version uses Microsoft's software encoder, which exists on
/// every PC; GPU encoders slot in behind the same interface later.
/// Not thread-safe: create and use on one thread.
/// </summary>
public sealed unsafe class H264Encoder : IDisposable
{
    private const int StreamProvidesSamples = 0x100;
    private const int StreamCanProvideSamples = 0x200;
    private const uint RateControlCbr = 0;
    private const uint InterlaceProgressive = 2;
    private const uint ProfileHigh = 100;

    private readonly IMFTransform _transform;
    private readonly CodecSettings _settings;
    private readonly int _width;
    private readonly int _height;
    private readonly long _frameDuration;
    private readonly bool _transformAllocatesOutput;
    private readonly int _outputSize;
    private IMFSample? _outputSample;
    private IMFMediaBuffer? _outputBuffer;
    private long _frameIndex;

    public H264Encoder(int width, int height, int framesPerSecond, int bitsPerSecond)
    {
        MediaFoundationRuntime.EnsureReady();
        _width = width;
        _height = height;
        _frameDuration = 10_000_000L / framesPerSecond;

        _transform = MediaFoundationRuntime.CreateTransform(MediaFoundationRuntime.H264EncoderMft);
        _settings = new CodecSettings(_transform);

        // These have to be in place before the output format is chosen.
        _settings.Set(CodecProperty.RateControlMode, "rate control", RateControlCbr);
        _settings.Set(CodecProperty.MeanBitRate, "bitrate", (uint)bitsPerSecond);
        _settings.Set(CodecProperty.LowLatencyMode, "low latency", true);
        _settings.Set(CodecProperty.BPictureCount, "no B-frames", 0u);
        _settings.Set(CodecProperty.GopSize, "keyframe interval", (uint)(framesPerSecond * 10));
        _settings.Set(CodecProperty.QualityVsSpeed, "speed", 20u);

        using (var output = MediaFactory.MFCreateMediaType())
        {
            output.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            output.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264);
            output.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)bitsPerSecond);
            output.Set(MediaTypeAttributeKeys.FrameSize, MediaFoundationRuntime.Pack(width, height));
            output.Set(MediaTypeAttributeKeys.FrameRate, MediaFoundationRuntime.Pack(framesPerSecond, 1));
            output.Set(MediaTypeAttributeKeys.PixelAspectRatio, MediaFoundationRuntime.Pack(1, 1));
            output.Set(MediaTypeAttributeKeys.InterlaceMode, InterlaceProgressive);
            output.Set(MediaTypeAttributeKeys.Mpeg2Profile, ProfileHigh);
            _transform.SetOutputType(0, output, 0);
        }

        using (var input = MediaFactory.MFCreateMediaType())
        {
            input.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            input.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.NV12);
            input.Set(MediaTypeAttributeKeys.FrameSize, MediaFoundationRuntime.Pack(width, height));
            input.Set(MediaTypeAttributeKeys.FrameRate, MediaFoundationRuntime.Pack(framesPerSecond, 1));
            input.Set(MediaTypeAttributeKeys.PixelAspectRatio, MediaFoundationRuntime.Pack(1, 1));
            input.Set(MediaTypeAttributeKeys.InterlaceMode, InterlaceProgressive);
            _transform.SetInputType(0, input, 0);
        }

        var stream = _transform.GetOutputStreamInfo(0);
        _transformAllocatesOutput = (stream.Flags & (StreamProvidesSamples | StreamCanProvideSamples)) != 0;
        _outputSize = Math.Max(stream.Size, width * height);

        _transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
        _transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
    }

    public string Name => "Microsoft H.264 (software)";

    /// <summary>Settings the encoder refused. Empty when everything was accepted.</summary>
    public IReadOnlyList<string> RejectedSettings => _settings.Rejected;

    /// <summary>
    /// Compresses one BGRA image. Returns false if the encoder produced nothing for it,
    /// which should not happen in low-latency mode but is not an error.
    /// </summary>
    public bool Encode(byte* bgra, int pitch, bool forceKeyframe, EncodedFrame output)
    {
        var inputSize = _width * _height * 3 / 2;
        using var buffer = MediaFactory.MFCreateMemoryBuffer(inputSize);
        buffer.Lock(out var data, out _, out _);
        try
        {
            var y = (byte*)data;
            Pixels.BgraToNv12(bgra, pitch, _width, _height, y, _width, y + (long)_width * _height, _width);
        }
        finally
        {
            buffer.Unlock();
        }

        buffer.CurrentLength = inputSize;

        using var sample = MediaFactory.MFCreateSample();
        sample.AddBuffer(buffer);
        sample.SampleTime = _frameIndex * _frameDuration;
        sample.SampleDuration = _frameDuration;
        _frameIndex++;

        if (forceKeyframe)
        {
            _settings.Set(CodecProperty.ForceKeyFrame, "force keyframe", 1u);
        }

        _transform.ProcessInput(0, sample, 0);
        return Drain(output);
    }

    public void Dispose()
    {
        _outputBuffer?.Dispose();
        _outputSample?.Dispose();
        _settings.Dispose();
        _transform.Dispose();
    }

    private bool Drain(EncodedFrame output)
    {
        output.Length = 0;
        output.IsKeyframe = false;
        var produced = false;

        while (true)
        {
            var data = new OutputDataBuffer { StreamID = 0 };
            if (!_transformAllocatesOutput)
            {
                EnsureOutputSample();
                _outputBuffer!.CurrentLength = 0;
                data.Sample = _outputSample!;
            }

            var result = _transform.ProcessOutput(ProcessOutputFlags.None, 1, ref data, out _);
            data.Events?.Dispose();

            if (result.Code == ResultCode.TransformNeedMoreInput.Code)
            {
                return produced;
            }

            result.CheckError();

            // When we supplied the sample, read it through our own reference. The copy the call
            // hands back wraps the same object without owning it.
            var sample = _transformAllocatesOutput ? data.Sample : _outputSample!;
            try
            {
                Append(sample, output);
                produced = true;
            }
            finally
            {
                if (_transformAllocatesOutput)
                {
                    sample?.Dispose();
                }
            }
        }
    }

    private void EnsureOutputSample()
    {
        if (_outputSample is not null)
        {
            return;
        }

        _outputBuffer = MediaFactory.MFCreateMemoryBuffer(_outputSize);
        _outputSample = MediaFactory.MFCreateSample();
        _outputSample.AddBuffer(_outputBuffer);
    }

    private static void Append(IMFSample sample, EncodedFrame output)
    {
        if (sample.GetUInt32(SampleAttributeKeys.CleanPoint, out var clean).Success && clean != 0)
        {
            output.IsKeyframe = true;
        }

        using var contiguous = sample.ConvertToContiguousBuffer();
        contiguous.Lock(out var pointer, out _, out var length);
        try
        {
            new ReadOnlySpan<byte>((void*)pointer, length).CopyTo(output.Reserve(length));
            output.Length += length;
        }
        finally
        {
            contiguous.Unlock();
        }
    }
}
