using System.Collections.Concurrent;
using System.Diagnostics;
using Porthole.Core.Net;
using Porthole.Core.Wire;
using Porthole.Media;
using Porthole.Media.Codec;
using SharpGen.Runtime;

namespace Porthole.Viewer;

/// <summary>Running totals for the video stream. Read with <see cref="Take"/>, which also resets them.</summary>
internal sealed class VideoStats
{
    private readonly Lock _gate = new();
    private Totals _totals;

    public readonly record struct Totals(int Pictures, int Keyframes, long Bytes, double DecodeMs, double HostMs);

    public void Record(bool keyframe, int bytes, double decodeMs, double hostMs)
    {
        lock (_gate)
        {
            _totals = new Totals(
                _totals.Pictures + 1,
                _totals.Keyframes + (keyframe ? 1 : 0),
                _totals.Bytes + bytes,
                _totals.DecodeMs + decodeMs,
                _totals.HostMs + hostMs);
        }
    }

    public Totals Take()
    {
        lock (_gate)
        {
            var taken = _totals;
            _totals = default;
            return taken;
        }
    }
}

/// <summary>
/// Turns the compressed pictures arriving from the host into a BGRA image that is always
/// ready to draw. The network loop only queues; a dedicated thread decodes, so a slow
/// picture never stalls pings or input.
/// </summary>
internal sealed unsafe class VideoReceiver : IViewerEvents, IDisposable
{
    private readonly BlockingCollection<Item> _queue = new(new ConcurrentQueue<Item>());
    private readonly Thread _thread;
    private readonly Lock _pictureGate = new();
    private byte[] _picture = [];
    private int _width;
    private int _height;
    private ViewerSession? _session;

    public VideoReceiver()
    {
        _thread = new Thread(DecodeLoop) { IsBackground = true, Name = "Porthole decode" };
        _thread.Start();
    }

    /// <summary>Raised on the decode thread each time a new picture is ready to draw.</summary>
    public event Action? PictureReady;

    /// <summary>Raised when the host announces the picture size, at the start and after a resolution change.</summary>
    public event Action<int, int>? SizeChanged;

    /// <summary>Raised on the network thread when the host's mouse pointer changes shape.</summary>
    public event Action<CursorShape>? CursorChanged;

    /// <summary>Raised on the network thread for each clipboard frame from the host.</summary>
    public event Action<byte, ReadOnlyMemory<byte>>? ClipboardFrame;

    /// <summary>Raised once when the connection ends, with the reason.</summary>
    public event Action<string>? Disconnected;

    public VideoStats Stats { get; } = new();

    /// <summary>The session to acknowledge pictures on. Set right after connecting.</summary>
    public void Attach(ViewerSession session) => _session = session;

    /// <summary>
    /// Gives <paramref name="use"/> the current picture: pointer to BGRA pixels, width, height
    /// and bytes per row. Returns false when no picture has arrived yet.
    /// </summary>
    public bool WithPicture(Action<IntPtr, int, int, int> use)
    {
        lock (_pictureGate)
        {
            if (_width == 0 || _picture.Length == 0)
            {
                return false;
            }

            fixed (byte* pixels = _picture)
            {
                use((IntPtr)pixels, _width, _height, _width * 4);
            }

            return true;
        }
    }

    public void OnVideoConfig(VideoConfig config) => _queue.Add(new Item(config, default, default));

    public void OnVideoFrame(VideoFrameHeader header, ReadOnlyMemory<byte> data) =>
        _queue.Add(new Item(null, header, data));

    public void OnCursor(CursorShape cursor) => CursorChanged?.Invoke(cursor);

    public void OnClipboard(byte type, ReadOnlyMemory<byte> payload) => ClipboardFrame?.Invoke(type, payload);

    public void OnDisconnected(string reason)
    {
        _queue.CompleteAdding();
        Disconnected?.Invoke(reason);
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        _thread.Join(TimeSpan.FromSeconds(2));
    }

    private void DecodeLoop()
    {
        H264Decoder? decoder = null;
        var waitingForKeyframe = true;
        try
        {
            foreach (var item in _queue.GetConsumingEnumerable())
            {
                if (item.Config is { } config)
                {
                    decoder?.Dispose();
                    decoder = new H264Decoder();
                    lock (_pictureGate)
                    {
                        _width = config.Width;
                        _height = config.Height;
                        _picture = new byte[config.Width * config.Height * 4];
                    }

                    waitingForKeyframe = true;
                    SizeChanged?.Invoke(config.Width, config.Height);
                    continue;
                }

                if (decoder is null)
                {
                    continue;
                }

                var header = item.Header;
                if (waitingForKeyframe && !header.IsKeyframe)
                {
                    // Cannot start in the middle of a sequence. Ask for a fresh start and skip this one.
                    _session?.AcknowledgeFrame(header.FrameId);
                    _session?.RequestKeyframe();
                    continue;
                }

                waitingForKeyframe = false;
                var started = Stopwatch.GetTimestamp();
                var pictures = 0;
                try
                {
                    pictures = decoder.Decode(item.Data.Span, StorePicture);
                }
                catch (Exception e) when (e is SharpGenException or InvalidOperationException)
                {
                    // A damaged picture. Start the decoder over from the next keyframe.
                    decoder.Dispose();
                    decoder = new H264Decoder();
                    waitingForKeyframe = true;
                    _session?.RequestKeyframe();
                }

                var decodeMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                _session?.AcknowledgeFrame(header.FrameId);
                Stats.Record(header.IsKeyframe, item.Data.Length, decodeMs, header.HostMicros / 1000.0);

                if (pictures > 0)
                {
                    PictureReady?.Invoke();
                }
            }
        }
        catch (InvalidOperationException)
        {
            // The queue was completed while we were waiting on it.
        }
        finally
        {
            decoder?.Dispose();
        }
    }

    private void StorePicture(byte* y, int yStride, byte* uv, int uvStride, int width, int height)
    {
        lock (_pictureGate)
        {
            var w = Math.Min(width, _width);
            var h = Math.Min(height, _height);
            if (w <= 0 || h <= 0)
            {
                return;
            }

            fixed (byte* target = _picture)
            {
                Pixels.Nv12ToBgra(y, yStride, uv, uvStride, w, h, target, _width * 4);
            }
        }
    }

    private readonly record struct Item(VideoConfig? Config, VideoFrameHeader Header, ReadOnlyMemory<byte> Data);
}
