using System.Buffers.Binary;
using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace Porthole.Media.Codec;

/// <summary>
/// Receives a decoded picture as two planes: brightness, then interleaved colour at half
/// resolution. The pointers are only valid during the call.
/// </summary>
public unsafe delegate void PictureHandler(byte* y, int yStride, byte* uv, int uvStride, int width, int height);

/// <summary>
/// H.264 decoder in low-latency mode: each compressed picture comes straight back out
/// instead of waiting in a reordering queue. Uses Microsoft's decoder, present on every PC.
/// Not thread-safe: create and use on one thread.
/// </summary>
public sealed unsafe class H264Decoder : IDisposable
{
    private const int StreamProvidesSamples = 0x100;
    private const int StreamCanProvideSamples = 0x200;

    private readonly IMFTransform _transform;
    private readonly CodecSettings _settings;
    private bool _transformAllocatesOutput;
    private int _outputSize;
    private IMFSample? _outputSample;
    private IMFMediaBuffer? _outputBuffer;
    private long _frameIndex;

    // Layout of decoded pictures, learned from the decoder once it has seen the stream.
    private int _stride;
    private int _codedHeight;
    private int _displayWidth;
    private int _displayHeight;

    public H264Decoder()
    {
        MediaFoundationRuntime.EnsureReady();
        _transform = MediaFoundationRuntime.CreateTransform(MediaFoundationRuntime.H264DecoderMft);
        _settings = new CodecSettings(_transform);

        // Ask for low latency both ways; decoders differ in which one they honour.
        _settings.Set(CodecProperty.LowLatencyMode, "low latency", true);
        try
        {
            _transform.Attributes.Set(SinkWriterAttributeKeys.LowLatency, 1u);
        }
        catch (SharpGenException)
        {
        }

        using (var input = MediaFactory.MFCreateMediaType())
        {
            input.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            input.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264);
            _transform.SetInputType(0, input, 0);
        }

        ChooseOutputType();
        _transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
        _transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
    }

    /// <summary>
    /// Feeds one compressed picture and calls <paramref name="onPicture"/> for every picture
    /// that comes out. Returns how many came out: normally one.
    /// </summary>
    public int Decode(ReadOnlySpan<byte> accessUnit, PictureHandler onPicture)
    {
        using var buffer = MediaFactory.MFCreateMemoryBuffer(accessUnit.Length);
        buffer.Lock(out var pointer, out _, out _);
        try
        {
            accessUnit.CopyTo(new Span<byte>((void*)pointer, accessUnit.Length));
        }
        finally
        {
            buffer.Unlock();
        }

        buffer.CurrentLength = accessUnit.Length;

        using var sample = MediaFactory.MFCreateSample();
        sample.AddBuffer(buffer);
        sample.SampleTime = _frameIndex * 166_667;
        sample.SampleDuration = 166_667;
        _frameIndex++;

        _transform.ProcessInput(0, sample, 0);

        var pictures = 0;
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
                return pictures;
            }

            if (result.Code == ResultCode.TransformStreamChange.Code)
            {
                // The decoder has read the stream's real size. Pick the output format again.
                ReleaseOutputSample();
                ChooseOutputType();
                continue;
            }

            result.CheckError();

            var produced = _transformAllocatesOutput ? data.Sample : _outputSample!;
            try
            {
                Deliver(produced, onPicture);
                pictures++;
            }
            finally
            {
                if (_transformAllocatesOutput)
                {
                    produced?.Dispose();
                }
            }
        }
    }

    public void Dispose()
    {
        ReleaseOutputSample();
        _settings.Dispose();
        _transform.Dispose();
    }

    private void ChooseOutputType()
    {
        for (var index = 0; ; index++)
        {
            IMFMediaType candidate;
            try
            {
                candidate = _transform.GetOutputAvailableType(0, index);
            }
            catch (SharpGenException e)
            {
                throw new InvalidOperationException("The H.264 decoder does not offer NV12 output.", e);
            }

            using (candidate)
            {
                if (candidate.GetGUID(MediaTypeAttributeKeys.Subtype) != VideoFormatGuids.NV12)
                {
                    continue;
                }

                _transform.SetOutputType(0, candidate, 0);
                ReadLayout(candidate);
                break;
            }
        }

        var stream = _transform.GetOutputStreamInfo(0);
        _transformAllocatesOutput = (stream.Flags & (StreamProvidesSamples | StreamCanProvideSamples)) != 0;
        _outputSize = stream.Size;
    }

    private void ReadLayout(IMFMediaType type)
    {
        var size = type.GetUInt64(MediaTypeAttributeKeys.FrameSize);
        var codedWidth = (int)(size >> 32);
        _codedHeight = (int)(size & 0xFFFFFFFF);

        _stride = type.GetUInt32(MediaTypeAttributeKeys.DefaultStride, out var stride).Success && (int)stride > 0
            ? (int)stride
            : codedWidth;

        // H.264 codes pictures in 16-pixel blocks, so 1080 rows arrive as 1088.
        // The display aperture says which part is the real picture.
        _displayWidth = codedWidth;
        _displayHeight = _codedHeight;
        Span<byte> area = stackalloc byte[16];
        if (type.GetBlob(MediaTypeAttributeKeys.MinimumDisplayAperture, area).Success)
        {
            var width = BinaryPrimitives.ReadInt32LittleEndian(area[8..]);
            var height = BinaryPrimitives.ReadInt32LittleEndian(area[12..]);
            if (width > 0 && height > 0 && width <= codedWidth && height <= _codedHeight)
            {
                _displayWidth = width;
                _displayHeight = height;
            }
        }
    }

    private void EnsureOutputSample()
    {
        if (_outputSample is not null)
        {
            return;
        }

        _outputBuffer = MediaFactory.MFCreateMemoryBuffer(Math.Max(_outputSize, 1));
        _outputSample = MediaFactory.MFCreateSample();
        _outputSample.AddBuffer(_outputBuffer);
    }

    private void ReleaseOutputSample()
    {
        _outputBuffer?.Dispose();
        _outputBuffer = null;
        _outputSample?.Dispose();
        _outputSample = null;
    }

    private void Deliver(IMFSample sample, PictureHandler onPicture)
    {
        using var contiguous = sample.ConvertToContiguousBuffer();
        contiguous.Lock(out var pointer, out _, out var length);
        try
        {
            var needed = (long)_stride * _codedHeight * 3 / 2;
            if (length < needed)
            {
                throw new InvalidOperationException(
                    $"Decoded picture is {length} bytes; expected at least {needed} for {_stride}x{_codedHeight}.");
            }

            var y = (byte*)pointer;
            onPicture(y, _stride, y + (long)_stride * _codedHeight, _stride, _displayWidth & ~1, _displayHeight & ~1);
        }
        finally
        {
            contiguous.Unlock();
        }
    }
}
