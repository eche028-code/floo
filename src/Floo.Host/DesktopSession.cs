using System.Diagnostics;
using System.Runtime.InteropServices;
using Floo.Core.Clipboard;
using Floo.Core.Net;
using Floo.Core.Wire;
using Floo.Desktop;
using Floo.Media.Capture;
using Floo.Media.Codec;
using SharpGen.Runtime;

namespace Floo.Host;

/// <summary>What a session may do, decided by how the host was started.</summary>
/// <param name="AllowInput">Whether the viewer may use the keyboard and mouse.</param>
/// <param name="AllowClipboard">Whether clipboards are shared.</param>
/// <param name="SecureAttention">Presses Ctrl+Alt+Del. Only the installed service can; null otherwise.</param>
internal sealed record SessionPolicy(
    bool AllowInput,
    bool AllowClipboard,
    Func<(bool Ok, string Detail)>? SecureAttention);

/// <summary>
/// One viewer's use of this PC's desktop: streams the screen to it and applies its input.
/// Only one viewer has the desktop at a time. The listener sees to that: it turns a second
/// viewer away unless that viewer asks to take over. The hand-over below is a second line
/// of defence for the moment two sessions overlap during a take-over.
/// </summary>
internal sealed partial class DesktopSession(HostSessionContext context, SessionPolicy policy) : IHostSession
{
    /// <summary>
    /// How many pictures may be on their way to the viewer, or waiting there, before the host
    /// pauses capturing. This is what keeps delay from building up on a slow link: the host
    /// skips screen updates instead of queueing them.
    /// </summary>
    private const int MaxFramesInFlight = 3;

    private static DesktopSession? _active;

    private readonly InputInjector _injector = new();
    private readonly AutoResetEvent _ackArrived = new(false);
    private readonly Lock _gate = new();
    private Thread? _thread;
    private CancellationTokenSource? _streamStop;
    private long _lastAcked;
    private volatile bool _keyframeRequested;
    private WindowsClipboard? _clipboard;
    private ClipboardSync? _clipboardSync;

    public ValueTask OnFrameAsync(Frame frame, CancellationToken cancellationToken)
    {
        switch (frame.Channel)
        {
            case Channel.Video:
                HandleVideo(frame);
                break;

            case Channel.Input:
                if (policy.AllowInput)
                {
                    HandleInput(frame);
                }

                break;

            case Channel.Clipboard:
                if (policy.AllowClipboard)
                {
                    HandleClipboard(frame);
                }

                break;

            default:
                throw new ProtocolException($"This host does not offer the {frame.Channel} channel yet.");
        }

        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        StopStreaming();
        _injector.Dispose();

        if (_clipboardSync is not null)
        {
            await _clipboardSync.DisposeAsync().ConfigureAwait(false);
        }

        _clipboard?.Dispose();
        Interlocked.CompareExchange(ref _active, null, this);
        _ackArrived.Dispose();
    }

    private void HandleClipboard(Frame frame)
    {
        if ((ClipboardType)frame.Type != ClipboardType.Start)
        {
            _clipboardSync?.OnFrame(frame.Type, frame.Payload);
            return;
        }

        if (_clipboardSync is not null)
        {
            return;
        }

        // The viewer asked to share clipboards. From here on, what is copied on this PC goes
        // to it and what it copies comes here. The viewer offers its current content first.
        try
        {
            _clipboard = new WindowsClipboard();
        }
        catch (InvalidOperationException e)
        {
            context.Log($"clipboard sharing is off for \"{context.Viewer.Name}\": {e.Message}");
            return;
        }

        _clipboardSync = new ClipboardSync(
            _clipboard,
            (type, payload, ct) => context.Connection.WriteAsync(Channel.Clipboard, (byte)type, payload, ct),
            context.Log);
        _clipboardSync.Start(sendCurrent: false);
        context.Log($"clipboard is shared with \"{context.Viewer.Name}\"");
    }

    private void HandleVideo(Frame frame)
    {
        switch ((VideoType)frame.Type)
        {
            case VideoType.Start:
                StartStreaming(VideoStart.Decode(frame.Payload.Span));
                break;

            case VideoType.Ack:
                Interlocked.Exchange(ref _lastAcked, VideoAck.Decode(frame.Payload.Span).FrameId);
                _ackArrived.Set();
                break;

            case VideoType.KeyframeRequest:
                _keyframeRequested = true;
                break;

            case VideoType.Stop:
                StopStreaming();
                break;

            default:
                throw new ProtocolException($"Unexpected video message {frame.Type}.");
        }
    }

    private void HandleInput(Frame frame)
    {
        var payload = frame.Payload.Span;
        switch ((InputType)frame.Type)
        {
            case InputType.MouseMove:
                _injector.Apply(MouseMove.Decode(payload));
                break;
            case InputType.MouseButton:
                _injector.Apply(MouseButtonEvent.Decode(payload));
                break;
            case InputType.MouseWheel:
                _injector.Apply(MouseWheel.Decode(payload));
                break;
            case InputType.Key:
                _injector.Apply(KeyEvent.Decode(payload));
                break;
            case InputType.SecureAttention:
                PressCtrlAltDel();
                break;
            default:
                throw new ProtocolException($"Unexpected input message {frame.Type}.");
        }
    }

    private void PressCtrlAltDel()
    {
        if (policy.SecureAttention is null)
        {
            context.Log($"\"{context.Viewer.Name}\" asked for Ctrl+Alt+Del, which needs the installed Floo service");
            return;
        }

        // Asking the service involves a short wait, so do it off the connection's read loop.
        _ = Task.Run(() =>
        {
            var (ok, detail) = policy.SecureAttention();
            context.Log(ok
                ? $"Ctrl+Alt+Del pressed for \"{context.Viewer.Name}\""
                : $"Ctrl+Alt+Del for \"{context.Viewer.Name}\" failed: {detail}");
        });
    }

    private void StartStreaming(VideoStart request)
    {
        StopStreaming();

        // Take the desktop. Whoever had it before is told why they lost it.
        var previous = Interlocked.Exchange(ref _active, this);
        if (previous is not null && !ReferenceEquals(previous, this))
        {
            previous.TakenOver(context.Viewer.Name);
        }

        lock (_gate)
        {
            _streamStop = new CancellationTokenSource();
            var stop = _streamStop.Token;
            _thread = new Thread(() => StreamLoop(request, stop)) { IsBackground = true, Name = "Floo screen" };
            _thread.Start();
        }
    }

    private void StopStreaming()
    {
        Thread? thread;
        CancellationTokenSource? stop;
        lock (_gate)
        {
            thread = _thread;
            stop = _streamStop;
            _thread = null;
            _streamStop = null;
        }

        if (stop is null || thread is null)
        {
            return;
        }

        stop.Cancel();
        thread.Join(TimeSpan.FromSeconds(3));
        stop.Dispose();
    }

    private void TakenOver(string by) => context.Close($"\"{by}\" connected and took over the screen.");

    private unsafe void StreamLoop(VideoStart request, CancellationToken stop)
    {
        var fps = Math.Clamp((int)request.FramesPerSecond, 5, 60);
        var bitrate = (int)Math.Clamp(request.KilobitsPerSecond, 500, 50_000) * 1000;
        var interval = TimeSpan.FromSeconds(1.0 / fps);

        DesktopCapture? capture = null;
        H264Encoder? encoder = null;
        var encoded = new EncodedFrame();
        var header = new byte[VideoFrameHeader.Size];
        var encoderWidth = 0;
        var encoderHeight = 0;
        uint frameId = 0;
        var needKeyframe = true;
        string? desktopName = null;

        long frames = 0, bytes = 0;
        double hostMsTotal = 0;
        var began = Stopwatch.GetTimestamp();

        // Ask Windows for 1 ms timer accuracy while streaming, so pacing sleeps are not rounded up to 15 ms.
        _ = TimeBeginPeriod(1);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (capture is null)
                {
                    // Windows shows the login screen, lock screen and UAC prompts on a separate
                    // desktop. Move this thread to whichever desktop has the screen before
                    // capturing; that is what lets the viewer see and use those screens.
                    var desktop = InputDesktop.Attach(out _);
                    if (desktop is not null && desktop != desktopName)
                    {
                        if (desktopName is not null)
                        {
                            context.Log($"screen moved from the {desktopName} desktop to the {desktop} desktop");
                        }

                        desktopName = desktop;
                    }

                    try
                    {
                        capture = DesktopCapture.OpenPrimary();
                    }
                    catch (Exception e) when (e is SharpGenException or InvalidOperationException)
                    {
                        // A protected screen this process may not capture, or a display change. Try again shortly.
                        if (stop.WaitHandle.WaitOne(250))
                        {
                            break;
                        }

                        continue;
                    }
                }

                if (encoder is null)
                {
                    encoderWidth = capture.Width;
                    encoderHeight = capture.Height;
                    encoder = new H264Encoder(encoderWidth, encoderHeight, fps, bitrate);
                    Write(
                        VideoType.Config,
                        new VideoConfig((ushort)encoderWidth, (ushort)encoderHeight, (byte)fps).Encode(),
                        ReadOnlyMemory<byte>.Empty,
                        stop);
                    needKeyframe = true;
                }

                // Do not run ahead of a viewer that is still working through earlier pictures.
                if (frameId - (uint)Interlocked.Read(ref _lastAcked) >= MaxFramesInFlight)
                {
                    _ackArrived.WaitOne(20);
                    continue;
                }

                var wantKeyframe = needKeyframe || _keyframeRequested;
                var produced = false;
                var sizeChanged = false;
                long acquired = 0;
                var activeEncoder = encoder;
                FrameHandler onFrame = (bgra, pitch, width, height) =>
                {
                    acquired = Stopwatch.GetTimestamp();
                    if (width != encoderWidth || height != encoderHeight)
                    {
                        sizeChanged = true;
                        return;
                    }

                    produced = activeEncoder.Encode(bgra, pitch, wantKeyframe, encoded);
                };

                // Wait at most one frame time for the screen to change, so a request for a
                // full picture or a stop is noticed promptly even on a still screen.
                var result = capture.TryAcquire(wantKeyframe ? 0u : (uint)Math.Ceiling(interval.TotalMilliseconds), onFrame);
                if (result == CaptureResult.NoChange && wantKeyframe)
                {
                    // The viewer needs a full picture but nothing on screen has changed.
                    capture.TryReadLast(onFrame);
                }

                if (capture.TakeCursorChange() is { } cursor)
                {
                    var shape = new CursorShape(
                        (ushort)cursor.Width, (ushort)cursor.Height, (ushort)cursor.HotX, (ushort)cursor.HotY, cursor.Bgra);
                    Write(VideoType.Cursor, shape.EncodeHead(), shape.Bgra, stop);
                }

                if (result == CaptureResult.Lost)
                {
                    encoder.Dispose();
                    encoder = null;
                    capture.Dispose();
                    capture = null;
                    continue;
                }

                if (sizeChanged)
                {
                    encoder.Dispose();
                    encoder = null;
                    continue;
                }

                if (!produced)
                {
                    if (wantKeyframe && result == CaptureResult.NoChange)
                    {
                        // Nothing captured yet at all. Wait a moment for the first image.
                        stop.WaitHandle.WaitOne(5);
                    }

                    continue;
                }

                frameId++;
                if (wantKeyframe)
                {
                    needKeyframe = false;
                    _keyframeRequested = false;
                }

                var hostTime = Stopwatch.GetElapsedTime(acquired);
                new VideoFrameHeader(frameId, encoded.IsKeyframe, (uint)hostTime.TotalMicroseconds).WriteTo(header);
                Write(VideoType.Frame, header, encoded.Buffer.AsMemory(0, encoded.Length), stop);

                frames++;
                bytes += encoded.Length;
                hostMsTotal += hostTime.TotalMilliseconds;

                var spare = interval - Stopwatch.GetElapsedTime(acquired) - TimeSpan.FromMilliseconds(1);
                if (spare > TimeSpan.Zero)
                {
                    stop.WaitHandle.WaitOne(spare);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // The connection went away; the read loop reports it.
        }
        catch (Exception e)
        {
            context.Log($"screen sharing to \"{context.Viewer.Name}\" failed: {e.Message}");
            context.Close("The host could not share its screen.");
        }
        finally
        {
            _ = TimeEndPeriod(1);
            encoder?.Dispose();
            capture?.Dispose();

            var seconds = Stopwatch.GetElapsedTime(began).TotalSeconds;
            if (frames > 0)
            {
                context.Log(
                    $"screen shared with \"{context.Viewer.Name}\" for {seconds:F0} s: {frames} pictures, " +
                    $"{bytes * 8 / 1000.0 / Math.Max(seconds, 0.001):F0} kbit/s, {hostMsTotal / frames:F1} ms each on this PC");
            }
        }
    }

    private void Write(VideoType type, ReadOnlyMemory<byte> head, ReadOnlyMemory<byte> body, CancellationToken stop) =>
        context.Connection.WriteAsync(Channel.Video, (byte)type, head, body, stop).AsTask().GetAwaiter().GetResult();

    [LibraryImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static partial uint TimeBeginPeriod(uint milliseconds);

    [LibraryImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static partial uint TimeEndPeriod(uint milliseconds);
}
