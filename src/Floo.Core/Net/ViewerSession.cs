using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using Floo.Core.Wire;
using Outbox = System.Threading.Channels.Channel;

namespace Floo.Core.Net;

/// <summary>
/// An open, authenticated connection from a viewer to a host. One background loop reads
/// everything the host sends; another writes everything the viewer sends, in order, so
/// callers on a UI thread never wait on the network.
/// </summary>
public sealed class ViewerSession : IAsyncDisposable
{
    private static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(5);

    private readonly TcpClient _tcp;
    private readonly SslStream _stream;
    private readonly FrameConnection _connection;
    private readonly IViewerEvents? _events;
    private readonly ConcurrentDictionary<ulong, PendingPing> _pings = new();
    private readonly System.Threading.Channels.Channel<Outgoing> _outbox =
        Outbox.CreateUnbounded<Outgoing>(new System.Threading.Channels.UnboundedChannelOptions { SingleReader = true });

    private readonly CancellationTokenSource _stop = new();
    private readonly Task _receiving;
    private readonly Task _sending;
    private long _sequence;
    private long _lastRoundTripTicks = -1;
    private string? _closeReason;
    private int _disposed;

    internal ViewerSession(
        TcpClient tcp,
        SslStream stream,
        FrameConnection connection,
        string hostName,
        string remote,
        IViewerEvents? events)
    {
        _tcp = tcp;
        _stream = stream;
        _connection = connection;
        _events = events;
        HostName = hostName;
        Remote = remote;
        _sending = Task.Run(SendLoopAsync);
        _receiving = Task.Run(ReceiveLoopAsync);
    }

    public string HostName { get; }

    public string Remote { get; }

    /// <summary>Completes when the connection has ended, for whatever reason. Never faults.</summary>
    public Task Completion => _receiving;

    /// <summary>The most recent ping time, or null before the first reply.</summary>
    public TimeSpan? LastRoundTrip
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastRoundTripTicks);
            return ticks < 0 ? null : TimeSpan.FromTicks(ticks);
        }
    }

    /// <summary>Sends one ping and returns how long the reply took.</summary>
    public async Task<TimeSpan> PingAsync(CancellationToken cancellationToken = default)
    {
        var sequence = (ulong)Interlocked.Increment(ref _sequence);
        var pending = new PendingPing(
            Stopwatch.GetTimestamp(),
            new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously));
        _pings[sequence] = pending;
        try
        {
            if (!Post(Channel.Control, (byte)ControlType.Ping, new PingMessage(sequence).Encode()))
            {
                throw new IOException("The connection is closed.");
            }

            var elapsed = await pending.Done.Task.WaitAsync(PingTimeout, cancellationToken).ConfigureAwait(false);
            Interlocked.Exchange(ref _lastRoundTripTicks, elapsed.Ticks);
            return elapsed;
        }
        finally
        {
            _pings.TryRemove(sequence, out _);
        }
    }

    /// <summary>
    /// Pings the host on a timer. Keeps an otherwise silent connection from being dropped as
    /// idle, and notices when the host has stopped answering.
    /// </summary>
    public void StartKeepAlive(TimeSpan interval) => _ = Task.Run(async () =>
    {
        var missed = 0;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, _stop.Token).ConfigureAwait(false);
                await PingAsync(_stop.Token).ConfigureAwait(false);
                missed = 0;
            }
            catch (TimeoutException)
            {
                if (++missed >= 2)
                {
                    Close("The host stopped responding.");
                    return;
                }
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException)
            {
                return;
            }
        }
    });

    public void StartVideo(byte framesPerSecond, uint kilobitsPerSecond) =>
        Post(Channel.Video, (byte)VideoType.Start, new VideoStart(framesPerSecond, kilobitsPerSecond).Encode());

    public void StopVideo() => Post(Channel.Video, (byte)VideoType.Stop, []);

    public void AcknowledgeFrame(uint frameId) =>
        Post(Channel.Video, (byte)VideoType.Ack, new VideoAck(frameId).Encode());

    public void RequestKeyframe() => Post(Channel.Video, (byte)VideoType.KeyframeRequest, []);

    public void Send(MouseMove move) => Post(Channel.Input, (byte)InputType.MouseMove, move.Encode());

    public void Send(MouseButtonEvent button) => Post(Channel.Input, (byte)InputType.MouseButton, button.Encode());

    public void Send(MouseWheel wheel) => Post(Channel.Input, (byte)InputType.MouseWheel, wheel.Encode());

    public void Send(KeyEvent key) => Post(Channel.Input, (byte)InputType.Key, key.Encode());

    /// <summary>Asks the host to press Ctrl+Alt+Del.</summary>
    public void SendSecureAttention() => Post(Channel.Input, (byte)InputType.SecureAttention, []);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Say goodbye, then give the writer a moment to flush what is queued.
        Post(Channel.Control, (byte)ControlType.Bye, new Bye("viewer closed").Encode());
        _outbox.Writer.TryComplete();
        try
        {
            await _sending.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }

        Close("Closed.");
        await _stream.DisposeAsync().ConfigureAwait(false);
        _tcp.Dispose();
        await _receiving.ConfigureAwait(false);
    }

    private void Close(string reason)
    {
        Interlocked.CompareExchange(ref _closeReason, reason, null);
        try
        {
            _stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Queues a frame behind everything already waiting and completes once it has gone out.
    /// For data sent in many pieces: waiting for each piece lets input queued in the meantime
    /// go out between the pieces instead of behind all of them.
    /// </summary>
    public async ValueTask SendAsync(
        Channel channel,
        byte type,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_outbox.Writer.TryWrite(new Outgoing(channel, type, payload, written)))
        {
            throw new IOException("The connection is closed.");
        }

        await written.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private bool Post(Channel channel, byte type, byte[] payload) =>
        _outbox.Writer.TryWrite(new Outgoing(channel, type, payload, null));

    private async Task SendLoopAsync()
    {
        try
        {
            await foreach (var item in _outbox.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                try
                {
                    await _connection.WriteAsync(item.Channel, item.Type, item.Payload, _stop.Token).ConfigureAwait(false);
                    item.Written?.TrySetResult();
                }
                catch (Exception e)
                {
                    item.Written?.TrySetException(new IOException("The connection is closed.", e));
                    throw;
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // The read loop notices the same failure and reports it.
        }
        finally
        {
            // Nobody waiting on a queued frame should wait forever.
            _outbox.Writer.TryComplete();
            while (_outbox.Reader.TryRead(out var unsent))
            {
                unsent.Written?.TrySetException(new IOException("The connection is closed."));
            }
        }
    }

    private async Task ReceiveLoopAsync()
    {
        string reason;
        try
        {
            while (true)
            {
                var frame = await _connection.ReadAsync(cancellationToken: _stop.Token).ConfigureAwait(false);
                switch (frame.Channel)
                {
                    case Channel.Control:
                        if (HandleControl(frame) is { } goodbye)
                        {
                            reason = goodbye;
                            goto ended;
                        }

                        break;

                    case Channel.Video:
                        HandleVideo(frame);
                        break;

                    case Channel.Clipboard:
                        _events?.OnClipboard(frame.Type, frame.Payload);
                        break;

                    default:
                        // A channel this version does not use. Ignore it.
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            reason = _closeReason ?? "Closed.";
        }
        catch (EndOfStreamException)
        {
            reason = _closeReason ?? "The host closed the connection.";
        }
        catch (Exception e)
        {
            reason = _closeReason ?? $"The connection was lost: {e.Message}";
        }

    ended:
        _outbox.Writer.TryComplete();
        foreach (var pending in _pings.Values)
        {
            pending.Done.TrySetException(new IOException(reason));
        }

        try
        {
            _events?.OnDisconnected(reason);
        }
        catch (Exception)
        {
            // A faulty callback must not turn a clean shutdown into a crash.
        }
    }

    /// <summary>Returns the host's stated reason when it says goodbye, otherwise null.</summary>
    private string? HandleControl(Frame frame)
    {
        switch ((ControlType)frame.Type)
        {
            case ControlType.Pong:
                var pong = PingMessage.Decode(frame.Payload.Span);
                if (_pings.TryGetValue(pong.Sequence, out var pending))
                {
                    pending.Done.TrySetResult(Stopwatch.GetElapsedTime(pending.Started));
                }

                return null;

            case ControlType.Bye:
                return $"The host ended the session: {Bye.Decode(frame.Payload.Span).Reason}";

            default:
                return null;
        }
    }

    private void HandleVideo(Frame frame)
    {
        if (_events is null)
        {
            return;
        }

        switch ((VideoType)frame.Type)
        {
            case VideoType.Config:
                _events.OnVideoConfig(VideoConfig.Decode(frame.Payload.Span));
                break;

            case VideoType.Frame:
                var header = VideoFrameHeader.ReadFrom(frame.Payload.Span);
                _events.OnVideoFrame(header, frame.Payload[VideoFrameHeader.Size..]);
                break;

            case VideoType.Cursor:
                _events.OnCursor(CursorShape.Decode(frame.Payload.Span));
                break;
        }
    }

    private readonly record struct Outgoing(
        Channel Channel,
        byte Type,
        ReadOnlyMemory<byte> Payload,
        TaskCompletionSource? Written);

    private sealed record PendingPing(long Started, TaskCompletionSource<TimeSpan> Done);
}
