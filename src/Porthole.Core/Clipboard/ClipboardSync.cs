using Porthole.Core.Wire;

namespace Porthole.Core.Clipboard;

/// <summary>
/// Keeps this PC's clipboard and the other PC's in step for the length of a session.
/// The same class runs on the host and on the viewer.
///
/// The awkward part of clipboard sharing is the echo: content arrives from the other PC and
/// is placed on this clipboard, Windows reports "the clipboard changed", and a naive
/// implementation sends it straight back, forever. This class remembers the fingerprint of
/// the content both PCs currently hold and never sends that content again.
/// </summary>
public sealed class ClipboardSync : IAsyncDisposable
{
    private readonly IClipboardDevice _device;
    private readonly FrameSender _send;
    private readonly Action<string> _log;
    private readonly SemaphoreSlim _wake = new(0);
    private readonly CancellationTokenSource _stop = new();
    private Task _sending = Task.CompletedTask;
    private ClipboardContent? _pending;
    private volatile string? _shared;
    private int _started;

    // The transfer currently arriving from the other PC. Touched only by the connection's read loop.
    private byte[]? _incoming;
    private ClipboardFormat _incomingFormat;
    private int _received;

    public ClipboardSync(IClipboardDevice device, FrameSender send, Action<string> log)
    {
        _device = device;
        _send = send;
        _log = log;
    }

    /// <summary>Sends one clipboard frame to the other PC. Completes when the frame has been written.</summary>
    public delegate ValueTask FrameSender(ClipboardType type, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken);

    /// <summary>
    /// Begins sharing. With <paramref name="sendCurrent"/>, whatever is on this clipboard now is
    /// offered to the other PC first; only one side should do that, or the two clipboards swap.
    /// </summary>
    public void Start(bool sendCurrent)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        _device.Changed += OnLocalChange;
        _sending = Task.Run(SendLoopAsync);
        if (sendCurrent && _device.Read() is { } current)
        {
            OnLocalChange(current);
        }
    }

    /// <summary>
    /// Handles a clipboard frame from the other PC. Call from the connection's read loop, in
    /// arrival order. Throws <see cref="ProtocolException"/> if the other side breaks the rules.
    /// </summary>
    public void OnFrame(byte type, ReadOnlyMemory<byte> payload)
    {
        switch ((ClipboardType)type)
        {
            case ClipboardType.Start:
                break;

            case ClipboardType.Begin:
                var begin = ClipboardBegin.Decode(payload.Span);
                _incomingFormat = begin.Format;
                _incoming = new byte[begin.TotalLength];
                _received = 0;
                CompleteIfWhole();
                break;

            case ClipboardType.Data:
                if (_incoming is null)
                {
                    throw new ProtocolException("Clipboard data arrived without an announcement first.");
                }

                if (payload.Length > _incoming.Length - _received)
                {
                    throw new ProtocolException("More clipboard data arrived than was announced.");
                }

                payload.Span.CopyTo(_incoming.AsSpan(_received));
                _received += payload.Length;
                CompleteIfWhole();
                break;

            default:
                throw new ProtocolException($"Unexpected clipboard message {type}.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _device.Changed -= OnLocalChange;
        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await _sending.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void CompleteIfWhole()
    {
        if (_incoming is null || _received < _incoming.Length)
        {
            return;
        }

        var data = _incoming;
        _incoming = null;

        var content = ClipboardContent.FromWire(_incomingFormat, data);
        _shared = content.Fingerprint;
        _device.Set(content);
        _log($"clipboard: received {content.Describe()}");
    }

    private void OnLocalChange(ClipboardContent content)
    {
        // Only the newest copy matters. If three things are copied quickly, the first two need not be sent.
        Interlocked.Exchange(ref _pending, content);
        _wake.Release();
    }

    private async Task SendLoopAsync()
    {
        var stop = _stop.Token;
        try
        {
            while (true)
            {
                await _wake.WaitAsync(stop).ConfigureAwait(false);
                var content = Interlocked.Exchange(ref _pending, null);
                if (content is null || content.Fingerprint == _shared)
                {
                    // Nothing new, or it is what the other PC already has (most often: what it just sent us).
                    continue;
                }

                await _send(
                    ClipboardType.Begin,
                    new ClipboardBegin(content.Format, (uint)content.Data.Length).Encode(),
                    stop).ConfigureAwait(false);

                var abandoned = false;
                for (var offset = 0; offset < content.Data.Length; offset += ClipboardLimits.ChunkBytes)
                {
                    if (Volatile.Read(ref _pending) is not null)
                    {
                        // Something newer was copied. Stop here; the next Begin tells the other side to discard this one.
                        abandoned = true;
                        break;
                    }

                    var length = Math.Min(ClipboardLimits.ChunkBytes, content.Data.Length - offset);
                    await _send(ClipboardType.Data, content.Data.Slice(offset, length), stop).ConfigureAwait(false);
                }

                if (!abandoned)
                {
                    _shared = content.Fingerprint;
                    _log($"clipboard: sent {content.Describe()}");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // The connection ended. Its owner reports that.
        }
    }
}
