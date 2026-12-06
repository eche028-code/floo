using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using Porthole.Core.Security;
using Porthole.Core.Wire;

namespace Porthole.Core.Net;

/// <summary>
/// The host's front door. Accepts TCP connections, runs the TLS handshake, and lets a
/// connection through to a session only when the viewer's key is on the paired list.
/// Everything a stranger can reach happens inside a short deadline and with small
/// message limits.
/// </summary>
public sealed class HostListener(
    DeviceIdentity identity,
    TrustStore viewers,
    string deviceName,
    Action<string> log) : IAsyncDisposable
{
    /// <summary>Connections allowed to be mid-handshake at once. Paired sessions are not counted.</summary>
    public const int MaxSigningIn = 8;

    private readonly SemaphoreSlim _signingIn = new(MaxSigningIn, MaxSigningIn);
    private readonly ConcurrentDictionary<long, Task> _connections = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _gate = new();
    private TcpListener? _listener;
    private PairingWindow? _pairing;
    private long _nextConnectionId;

    /// <summary>A session with no traffic for this long is dropped.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Pause before answering a wrong pairing code, to slow guessing.</summary>
    public TimeSpan WrongCodeDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Creates the object that handles video and input for each paired connection.
    /// Without one, the host answers pings and nothing else.
    /// </summary>
    public Func<HostSessionContext, IHostSession>? SessionFactory { get; init; }

    /// <summary>Starts listening and returns the address actually bound.</summary>
    public IPEndPoint Start(IPEndPoint bind)
    {
        var listener = new TcpListener(bind);
        listener.Start(backlog: 16);
        _listener = listener;
        return (IPEndPoint)listener.LocalEndpoint;
    }

    /// <summary>Opens pairing, replacing any window that was already open.</summary>
    public PairingWindow OpenPairing(TimeSpan lifetime, int maxAttempts = 5)
    {
        var window = new PairingWindow(PairingCode.Create(identity.KeyHash), lifetime, maxAttempts);
        PairingWindow? previous;
        lock (_gate)
        {
            previous = _pairing;
            _pairing = window;
        }

        previous?.Close();
        return window;
    }

    /// <summary>Accepts connections until cancelled or disposed.</summary>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        var listener = _listener ?? throw new InvalidOperationException("Call Start before RunAsync.");
        await using var stopOnCancel = cancellationToken.Register(_shutdown.Cancel).ConfigureAwait(false);
        var token = _shutdown.Token;

        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                var id = Interlocked.Increment(ref _nextConnectionId);
                var task = Task.Run(() => HandleAsync(client, token), CancellationToken.None);
                _connections[id] = task;
                _ = task.ContinueWith(_ => _connections.TryRemove(id, out Task? _), TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e) when (token.IsCancellationRequested && e is SocketException or ObjectDisposedException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync().ConfigureAwait(false);
        _listener?.Stop();

        PairingWindow? pairing;
        lock (_gate)
        {
            pairing = _pairing;
            _pairing = null;
        }

        pairing?.Close();

        try
        {
            await Task.WhenAll(_connections.Values).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken token)
    {
        var remote = client.Client.RemoteEndPoint?.ToString() ?? "unknown address";
        try
        {
            using (client)
            {
                client.NoDelay = true;
                var session = await SignInAsync(client, remote, token).ConfigureAwait(false);
                if (session is not { } signedIn)
                {
                    return;
                }

                await using (signedIn.Stream.ConfigureAwait(false))
                {
                    await ServeAsync(signedIn.Connection, signedIn.Viewer, remote, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (!token.IsCancellationRequested)
            {
                log($"{remote}: dropped, took too long");
            }
        }
        catch (Exception e) when (e is IOException or AuthenticationException or ProtocolException or SocketException)
        {
            log($"{remote}: dropped ({e.Message})");
        }
        catch (Exception e)
        {
            log($"{remote}: unexpected error: {e}");
        }
    }

    /// <summary>
    /// Handshake, hello, and either pairing or the paired-device check. Returns null when the
    /// connection has been dealt with and should close.
    /// </summary>
    private async Task<SignedIn?> SignInAsync(TcpClient client, string remote, CancellationToken token)
    {
        if (!await _signingIn.WaitAsync(TimeSpan.Zero, token).ConfigureAwait(false))
        {
            log($"{remote}: refused, too many connections are signing in at once");
            return null;
        }

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(Protocol.HandshakeTimeout);
            var ct = deadline.Token;

            var link = await SecureTransport.AcceptAsync(client.GetStream(), identity, ct).ConfigureAwait(false);
            var keep = false;
            try
            {
                var connection = new FrameConnection(link.Stream);
                var first = await connection.ReadAsync(Protocol.PreAuthMaxPayload, ct).ConfigureAwait(false);
                if (first.Channel != Channel.Control || first.Type != (byte)ControlType.Hello)
                {
                    throw new ProtocolException("The first message was not a hello.");
                }

                var theirVersion = Hello.ReadVersion(first.Payload.Span);
                if (theirVersion != Protocol.Version)
                {
                    await AckAsync(connection, HelloStatus.VersionMismatch, ct).ConfigureAwait(false);
                    log($"{remote}: refused, it speaks protocol {theirVersion} and this host speaks {Protocol.Version}");
                    return null;
                }

                var hello = Hello.Decode(first.Payload.Span);
                if (hello.Mode == HelloMode.Pair)
                {
                    await PairAsync(connection, link.PeerKeyHash, hello, remote, ct).ConfigureAwait(false);
                    return null;
                }

                var viewer = viewers.FindByKey(link.PeerKeyHash);
                if (viewer is null)
                {
                    await AckAsync(connection, HelloStatus.NotPaired, ct).ConfigureAwait(false);
                    log($"{remote}: refused, \"{hello.DeviceName}\" is not a paired device");
                    return null;
                }

                await AckAsync(connection, HelloStatus.Ok, ct).ConfigureAwait(false);
                keep = true;
                return new SignedIn(link.Stream, connection, viewer);
            }
            finally
            {
                if (!keep)
                {
                    await link.Stream.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _signingIn.Release();
        }
    }

    private async Task PairAsync(
        FrameConnection connection,
        byte[] viewerKey,
        Hello hello,
        string remote,
        CancellationToken ct)
    {
        PairingWindow? window;
        lock (_gate)
        {
            window = _pairing;
        }

        if (window is null || !window.IsOpen)
        {
            await AckAsync(connection, HelloStatus.PairingClosed, ct).ConfigureAwait(false);
            log($"{remote}: pairing attempt refused, pairing is not open");
            return;
        }

        await AckAsync(connection, HelloStatus.Ok, ct).ConfigureAwait(false);

        var frame = await connection.ReadAsync(Protocol.PreAuthMaxPayload, ct).ConfigureAwait(false);
        if (frame.Channel != Channel.Control || frame.Type != (byte)ControlType.PairRequest)
        {
            throw new ProtocolException("Expected a pairing request.");
        }

        var request = PairRequest.Decode(frame.Payload.Span);
        switch (window.Redeem(request.Secret))
        {
            case RedeemResult.Accepted:
                PeerRecord? stored = null;
                try
                {
                    stored = viewers.Add(
                        new PeerRecord
                        {
                            Name = hello.DeviceName,
                            KeyHash = Convert.ToHexString(viewerKey),
                            PairedAt = DateTimeOffset.UtcNow,
                        },
                        replaceSameName: false);
                    log($"{remote}: paired with \"{stored.Name}\"");
                }
                finally
                {
                    window.Complete(stored);
                }

                await connection.WriteControlAsync(
                    ControlType.PairResult, new PairResult(PairStatus.Accepted).Encode(), ct).ConfigureAwait(false);
                break;

            case RedeemResult.WrongCode:
                log($"{remote}: wrong pairing code, {window.FailedAttempts} failed so far");
                await Task.Delay(WrongCodeDelay, ct).ConfigureAwait(false);
                await connection.WriteControlAsync(
                    ControlType.PairResult, new PairResult(PairStatus.WrongCode).Encode(), ct).ConfigureAwait(false);
                break;

            default:
                await connection.WriteControlAsync(
                    ControlType.PairResult, new PairResult(PairStatus.PairingClosed).Encode(), ct).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>
    /// The paired session. Pings and goodbyes are handled here; video and input frames go to
    /// the session object the host application supplied.
    /// </summary>
    private async Task ServeAsync(FrameConnection connection, PeerRecord viewer, string remote, CancellationToken token)
    {
        log($"\"{viewer.Name}\" connected from {remote}");

        using var sessionStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        string? closeReason = null;
        var context = new HostSessionContext(connection, viewer, log, reason =>
        {
            Interlocked.CompareExchange(ref closeReason, reason, null);
            try
            {
                sessionStop.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The session already ended on its own.
            }
        });

        var session = SessionFactory?.Invoke(context);
        try
        {
            while (true)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(sessionStop.Token);
                idle.CancelAfter(IdleTimeout);

                var frame = await connection.ReadAsync(cancellationToken: idle.Token).ConfigureAwait(false);
                if (frame.Channel != Channel.Control)
                {
                    if (session is null)
                    {
                        throw new ProtocolException($"This host does not offer the {frame.Channel} channel.");
                    }

                    await session.OnFrameAsync(frame, sessionStop.Token).ConfigureAwait(false);
                    continue;
                }

                switch ((ControlType)frame.Type)
                {
                    case ControlType.Ping:
                        var ping = PingMessage.Decode(frame.Payload.Span);
                        await connection.WriteControlAsync(ControlType.Pong, ping.Encode(), sessionStop.Token)
                            .ConfigureAwait(false);
                        break;

                    case ControlType.Bye:
                        return;

                    default:
                        throw new ProtocolException($"Unexpected control message {frame.Type}.");
                }
            }
        }
        catch (EndOfStreamException)
        {
            // The viewer went away without saying goodbye. Normal on a network drop.
        }
        catch (OperationCanceledException) when (closeReason is not null)
        {
            try
            {
                using var brief = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await connection.WriteControlAsync(ControlType.Bye, new Bye(closeReason).Encode(), brief.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // Could not say goodbye; the connection closes either way.
            }
        }
        finally
        {
            if (session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }

            log(closeReason is null
                ? $"\"{viewer.Name}\" disconnected"
                : $"\"{viewer.Name}\" disconnected: {closeReason}");
        }
    }

    private ValueTask AckAsync(FrameConnection connection, HelloStatus status, CancellationToken ct) =>
        connection.WriteControlAsync(
            ControlType.HelloAck,
            new HelloAck(Protocol.Version, status, deviceName).Encode(),
            ct);

    private readonly record struct SignedIn(SslStream Stream, FrameConnection Connection, PeerRecord Viewer);
}
