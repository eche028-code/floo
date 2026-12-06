using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using Floo.Core.Security;
using Floo.Core.Update;
using Floo.Core.Wire;

namespace Floo.Core.Net;

/// <summary>
/// The host's front door. Accepts TCP connections, runs the TLS handshake, and lets a
/// connection through to a session only when the viewer's key is on the paired list.
/// Everything a stranger can reach happens inside a short deadline and with small
/// message limits.
///
/// The screen goes to one viewer at a time. A second viewer that asks for it is turned away
/// with the first one's name, unless it asks to take over; then the first is disconnected.
/// A viewer that connects again while its own earlier connection still holds the screen
/// (after a network drop, say) takes over from itself without asking.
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
    private Occupant? _screen;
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

    /// <summary>
    /// Starts an update of Floo on this PC when a paired viewer asks for one, given that viewer's
    /// name. Without one, such requests are answered with a refusal: only the installed service
    /// can update Floo.
    /// </summary>
    public Func<string, CancellationToken, Task<UpdateAnswer>>? UpdateRequested { get; init; }

    /// <summary>How long an update request may take to answer, looking up the newest release included.</summary>
    public TimeSpan UpdateAnswerTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Starts listening and returns the address actually bound.</summary>
    public IPEndPoint Start(IPEndPoint bind)
    {
        var listener = new TcpListener(bind);
        listener.Start(backlog: 16);
        _listener = listener;
        return (IPEndPoint)listener.LocalEndpoint;
    }

    /// <summary>The name of the viewer that has the screen, or null when nobody does.</summary>
    public string? ScreenInUseBy
    {
        get
        {
            lock (_gate)
            {
                return _screen?.Viewer.Name;
            }
        }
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

    /// <summary>Ends the session that has the screen, if any, telling its viewer <paramref name="reason"/>.</summary>
    public void EndScreenSession(string reason)
    {
        Occupant? holder;
        lock (_gate)
        {
            holder = _screen;
        }

        holder?.Close(reason);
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

                try
                {
                    await using (signedIn.Stream.ConfigureAwait(false))
                    {
                        await ServeAsync(signedIn.Connection, signedIn.Occupant, remote, token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    ReleaseScreen(signedIn.Occupant);
                    signedIn.Occupant.Stop.Dispose();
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
            Occupant? occupant = null;
            try
            {
                var connection = new FrameConnection(link.Stream);
                var first = await connection.ReadAsync(Protocol.PreAuthMaxPayload, ct).ConfigureAwait(false);
                if (first.Channel != Channel.Control || first.Type != (byte)ControlType.Hello)
                {
                    throw new ProtocolException("The first message was not a hello.");
                }

                // Answered before the version check: any Floo may ask any other to catch up.
                if (UpdateRequest.Is(first.Payload.Span))
                {
                    var request = UpdateRequest.Decode(first.Payload.Span);
                    await AnswerUpdateRequestAsync(connection, link.PeerKeyHash, request, remote, token).ConfigureAwait(false);
                    return null;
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

                occupant = new Occupant(viewer, wantsScreen: hello.Claim != ScreenClaim.None);
                if (occupant.WantsScreen)
                {
                    var (granted, previous) = ClaimScreen(occupant, hello.Claim == ScreenClaim.TakeOver);
                    if (!granted)
                    {
                        await AckAsync(connection, HelloStatus.Busy, ct, previous!.Viewer.Name).ConfigureAwait(false);
                        log($"{remote}: \"{viewer.Name}\" turned away, \"{previous.Viewer.Name}\" is using the screen");
                        return null;
                    }

                    if (previous is not null)
                    {
                        var itself = SameViewer(previous.Viewer, viewer);
                        previous.Close(itself ? "This PC connected again." : $"\"{viewer.Name}\" took over the screen.");
                        log(itself
                            ? $"\"{viewer.Name}\" connected again; its earlier connection is closed"
                            : $"\"{viewer.Name}\" took over the screen from \"{previous.Viewer.Name}\"");
                    }
                }

                await AckAsync(connection, HelloStatus.Ok, ct).ConfigureAwait(false);
                keep = true;
                return new SignedIn(link.Stream, connection, occupant);
            }
            finally
            {
                if (!keep)
                {
                    if (occupant is not null)
                    {
                        ReleaseScreen(occupant);
                        occupant.Stop.Dispose();
                    }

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
    private async Task ServeAsync(FrameConnection connection, Occupant occupant, string remote, CancellationToken token)
    {
        var viewer = occupant.Viewer;
        log($"\"{viewer.Name}\" connected from {remote}");

        using var sessionStop = CancellationTokenSource.CreateLinkedTokenSource(token, occupant.Stop.Token);
        var context = new HostSessionContext(connection, viewer, log, occupant.Close);

        // Pings and the like get no session: the screen, keyboard and clipboard are for the one viewer that holds it.
        var session = occupant.WantsScreen ? SessionFactory?.Invoke(context) : null;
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
                        throw new ProtocolException(occupant.WantsScreen
                            ? $"This host does not offer the {frame.Channel} channel."
                            : $"The {frame.Channel} channel needs a connection that asked for the screen.");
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
        catch (OperationCanceledException) when (occupant.Reason is { } closeReason)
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

            log(occupant.Reason is not { } reason
                ? $"\"{viewer.Name}\" disconnected"
                : $"\"{viewer.Name}\" disconnected: {reason}");
        }
    }

    /// <summary>
    /// Gives the screen to <paramref name="claimant"/> if it is free, if the claimant is taking
    /// over, or if the holder is the same viewer. Returns whoever had it before.
    /// </summary>
    private (bool Granted, Occupant? Previous) ClaimScreen(Occupant claimant, bool takeOver)
    {
        lock (_gate)
        {
            var current = _screen;
            if (current is not null && !takeOver && !SameViewer(current.Viewer, claimant.Viewer))
            {
                return (false, current);
            }

            _screen = claimant;
            return (true, current);
        }
    }

    private void ReleaseScreen(Occupant occupant)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_screen, occupant))
            {
                _screen = null;
            }
        }
    }

    private static bool SameViewer(PeerRecord a, PeerRecord b) =>
        string.Equals(a.KeyHash, b.KeyHash, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A paired PC wants this one to update Floo. It is refused while a different PC is using
    /// the screen, unless it asks to take over, because updating restarts Floo and ends that
    /// session. The newest release itself is looked up by the service, from GitHub: the asker
    /// cannot choose what gets installed.
    /// </summary>
    private async Task AnswerUpdateRequestAsync(
        FrameConnection connection, byte[] peerKeyHash, UpdateRequest request, string remote, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(UpdateAnswerTimeout);
        var ct = deadline.Token;

        var viewer = viewers.FindByKey(peerKeyHash);
        if (viewer is null)
        {
            await ReplyAsync(UpdateReplyStatus.NotPaired, string.Empty).ConfigureAwait(false);
            log($"{remote}: update request refused, \"{request.DeviceName}\" is not a paired device");
            return;
        }

        Occupant? holder;
        lock (_gate)
        {
            holder = _screen;
        }

        if (holder is not null && !SameViewer(holder.Viewer, viewer) && !request.TakeOver)
        {
            await ReplyAsync(UpdateReplyStatus.Busy, holder.Viewer.Name).ConfigureAwait(false);
            log($"{remote}: \"{viewer.Name}\" asked for an update, not started because \"{holder.Viewer.Name}\" is using the screen");
            return;
        }

        if (UpdateRequested is not { } update)
        {
            await ReplyAsync(
                UpdateReplyStatus.NotUpdated,
                "Floo runs there as an app rather than as the installed service, so it cannot update itself.").ConfigureAwait(false);
            return;
        }

        log($"{remote}: \"{viewer.Name}\" asked this PC to update Floo");
        UpdateAnswer answer;
        try
        {
            answer = await update(viewer.Name, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            answer = UpdateAnswer.Fail("Floo's update service there did not answer in time.");
        }

        var (status, detail) = answer.State switch
        {
            UpdateState.Started or UpdateState.Installing => (UpdateReplyStatus.Started, $"{answer.From} to {answer.To}"),
            UpdateState.AlreadyUpdating => (UpdateReplyStatus.Started, $"already updating to {answer.To}"),
            UpdateState.UpToDate => (UpdateReplyStatus.UpToDate, answer.From),
            _ => (UpdateReplyStatus.NotUpdated, answer.Detail),
        };
        log($"{remote}: update for \"{viewer.Name}\": {answer.State}{(detail.Length > 0 ? $" ({detail})" : string.Empty)}");
        await ReplyAsync(status, detail).ConfigureAwait(false);

        ValueTask ReplyAsync(UpdateReplyStatus replyStatus, string replyDetail) =>
            connection.WriteControlAsync(
                ControlType.HelloAck,
                new UpdateReply(Protocol.Version, replyStatus, deviceName, replyDetail).Encode(),
                ct);
    }

    private ValueTask AckAsync(FrameConnection connection, HelloStatus status, CancellationToken ct, string detail = "") =>
        connection.WriteControlAsync(
            ControlType.HelloAck,
            new HelloAck(Protocol.Version, status, deviceName, detail).Encode(),
            ct);

    private readonly record struct SignedIn(SslStream Stream, FrameConnection Connection, Occupant Occupant);

    /// <summary>A signed-in connection, as seen by the rest of the host: who it is, and how to end it from elsewhere.</summary>
    private sealed class Occupant(PeerRecord viewer, bool wantsScreen)
    {
        private string? _reason;

        public PeerRecord Viewer { get; } = viewer;

        /// <summary>True for a session that asked for the screen; false for pings.</summary>
        public bool WantsScreen { get; } = wantsScreen;

        public CancellationTokenSource Stop { get; } = new();

        /// <summary>Why the host ended the connection, or null if it did not.</summary>
        public string? Reason => Volatile.Read(ref _reason);

        /// <summary>Ends the connection from the host's side. The viewer is told <paramref name="reason"/>.</summary>
        public void Close(string reason)
        {
            Interlocked.CompareExchange(ref _reason, reason, null);
            try
            {
                Stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The connection already ended on its own.
            }
        }
    }
}
