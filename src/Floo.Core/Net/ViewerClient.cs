using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using Floo.Core.Security;
using Floo.Core.Wire;

namespace Floo.Core.Net;

public enum ConnectFailure
{
    InvalidCode,
    Unreachable,
    TimedOut,
    HostIdentityMismatch,

    /// <summary>
    /// The two PCs could not set up encryption, before either key was checked. Floo 0.5.0 and
    /// older need TLS 1.3, so they connect only between Windows 11 PCs.
    /// </summary>
    SecureConnectionFailed,

    VersionMismatch,
    NotPaired,
    PairingClosed,
    WrongCode,

    /// <summary>Another viewer is using the host's screen. See <see cref="ConnectException.InUseBy"/>.</summary>
    Busy,

    /// <summary>The host runs a Floo from before 0.5, which cannot be updated from another PC.</summary>
    UpdateNotSupported,
}

/// <summary>A connection attempt failed for a reason worth telling the person about.</summary>
public sealed class ConnectException(ConnectFailure reason, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public ConnectFailure Reason { get; } = reason;

    /// <summary>For <see cref="ConnectFailure.Busy"/>: the name of the PC using the host's screen.</summary>
    public string? InUseBy { get; init; }

    /// <summary>For <see cref="ConnectFailure.VersionMismatch"/>: the protocol version the host speaks.</summary>
    public ushort? HostProtocol { get; init; }

    /// <summary>For <see cref="ConnectFailure.VersionMismatch"/>: true when the host runs the older Floo.</summary>
    public bool HostIsOlder => HostProtocol is { } theirs && theirs < Protocol.Version;
}

/// <summary>The viewer's side of pairing and connecting.</summary>
public static class ViewerClient
{
    /// <summary>
    /// Redeems a pairing code shown by the host at <paramref name="address"/> and remembers that host.
    /// </summary>
    public static async Task<PeerRecord> PairAsync(
        DeviceIdentity identity,
        TrustStore hosts,
        string deviceName,
        string address,
        int port,
        string codeText,
        CancellationToken cancellationToken = default)
    {
        if (!PairingCode.TryParse(codeText, out var code))
        {
            throw new ConnectException(
                ConnectFailure.InvalidCode,
                "That is not a pairing code. It should be 24 letters and digits, as shown by the host.");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Protocol.HandshakeTimeout);
        var ct = deadline.Token;

        try
        {
            var (tcp, link) = await OpenAsync(
                identity,
                address,
                port,
                key => code.MatchesHost(key),
                $"The PC at {address}:{port} is not the host that issued this code. Check the address and the code.",
                ct).ConfigureAwait(false);

            using (tcp)
            await using (link.Stream.ConfigureAwait(false))
            {
                var connection = new FrameConnection(link.Stream);
                var ack = await HelloAsync(connection, HelloMode.Pair, ScreenClaim.None, deviceName, ct).ConfigureAwait(false);

                // Safe to send the secret now: the handshake proved this is the host named in the code.
                await connection.WriteControlAsync(
                    ControlType.PairRequest, new PairRequest(code.Secret).Encode(), ct).ConfigureAwait(false);

                var frame = await connection.ReadAsync(Protocol.PreAuthMaxPayload, ct).ConfigureAwait(false);
                if (frame.Channel != Channel.Control || frame.Type != (byte)ControlType.PairResult)
                {
                    throw new ProtocolException("Expected a pairing result.");
                }

                switch (PairResult.Decode(frame.Payload.Span).Status)
                {
                    case PairStatus.Accepted:
                        break;
                    case PairStatus.WrongCode:
                        throw new ConnectException(ConnectFailure.WrongCode, "The host rejected the code. Check it and try again.");
                    default:
                        throw new ConnectException(ConnectFailure.PairingClosed, PairingClosedMessage);
                }

                return hosts.Add(
                    new PeerRecord
                    {
                        Name = ack.DeviceName,
                        KeyHash = Convert.ToHexString(link.PeerKeyHash),
                        PairedAt = DateTimeOffset.UtcNow,
                        Address = address,
                        Port = port,
                    },
                    replaceSameName: true);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ConnectException(ConnectFailure.TimedOut, $"Timed out talking to {address}:{port}.");
        }
    }

    /// <summary>
    /// Opens a session with a host paired earlier. No code is needed.
    /// Pass <paramref name="events"/> to receive video; without it the session can only ping.
    /// </summary>
    /// <remarks>
    /// A host shares its screen with one viewer at a time. With <paramref name="events"/>, this
    /// fails with <see cref="ConnectFailure.Busy"/> when another viewer has the screen, unless
    /// <paramref name="takeOver"/> is set: then that viewer is disconnected and this one gets it.
    /// </remarks>
    public static async Task<ViewerSession> ConnectAsync(
        DeviceIdentity identity,
        PeerRecord host,
        string deviceName,
        IViewerEvents? events = null,
        bool takeOver = false,
        CancellationToken cancellationToken = default)
    {
        var claim = events is null ? ScreenClaim.None : takeOver ? ScreenClaim.TakeOver : ScreenClaim.Ask;
        var address = host.Address ?? throw new ArgumentException("The host record has no address.", nameof(host));
        var port = host.Port ?? Protocol.DefaultPort;
        var pinned = Convert.FromHexString(host.KeyHash);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Protocol.HandshakeTimeout);
        var ct = deadline.Token;

        try
        {
            var (tcp, link) = await OpenAsync(
                identity,
                address,
                port,
                key => CryptographicOperations.FixedTimeEquals(key, pinned),
                $"The PC at {address}:{port} did not prove it is \"{host.Name}\". Nothing was sent to it. " +
                "If the host was reinstalled, pair with it again.",
                ct).ConfigureAwait(false);

            try
            {
                var connection = new FrameConnection(link.Stream);
                var ack = await HelloAsync(connection, HelloMode.Session, claim, deviceName, ct).ConfigureAwait(false);
                return new ViewerSession(tcp, link.Stream, connection, ack.DeviceName, $"{address}:{port}", events);
            }
            catch
            {
                await link.Stream.DisposeAsync().ConfigureAwait(false);
                tcp.Dispose();
                throw;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ConnectException(ConnectFailure.TimedOut, $"Timed out talking to {address}:{port}.");
        }
    }

    /// <summary>
    /// Asks a paired host to update Floo to the newest release. The host looks the release up
    /// itself and answers straight away; the update then takes a minute or so, during which
    /// the host is unreachable. Works whatever Floo version the host runs, from 0.5 on.
    /// </summary>
    /// <param name="takeOver">Update even if another PC is using the host's screen.</param>
    public static Task<UpdateReply> RequestUpdateAsync(
        DeviceIdentity identity,
        PeerRecord host,
        string deviceName,
        bool takeOver = false,
        CancellationToken cancellationToken = default) =>
        RequestUpdateAsync(identity, host, deviceName, takeOver, Protocol.Version, cancellationToken);

    internal static async Task<UpdateReply> RequestUpdateAsync(
        DeviceIdentity identity,
        PeerRecord host,
        string deviceName,
        bool takeOver,
        ushort protocolVersion,
        CancellationToken cancellationToken)
    {
        var address = host.Address ?? throw new ArgumentException("The host record has no address.", nameof(host));
        var port = host.Port ?? Protocol.DefaultPort;
        var pinned = Convert.FromHexString(host.KeyHash);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Protocol.HandshakeTimeout + TimeSpan.FromSeconds(35));
        var ct = deadline.Token;

        try
        {
            var (tcp, link) = await OpenAsync(
                identity,
                address,
                port,
                key => CryptographicOperations.FixedTimeEquals(key, pinned),
                $"The PC at {address}:{port} did not prove it is \"{host.Name}\". Nothing was sent to it.",
                ct).ConfigureAwait(false);

            using (tcp)
            await using (link.Stream.ConfigureAwait(false))
            {
                var connection = new FrameConnection(link.Stream);
                await connection.WriteControlAsync(
                    ControlType.Hello,
                    new UpdateRequest(protocolVersion, deviceName, AppInfo.Version, takeOver).Encode(),
                    ct).ConfigureAwait(false);

                Frame frame;
                try
                {
                    frame = await connection.ReadAsync(Protocol.PreAuthMaxPayload, ct).ConfigureAwait(false);
                }
                catch (IOException e)
                {
                    // Floo before 0.5 does not know the request and hangs up.
                    throw new ConnectException(ConnectFailure.UpdateNotSupported, OldHostMessage(host.Name), e);
                }

                if (frame.Channel != Channel.Control || frame.Type != (byte)ControlType.HelloAck)
                {
                    throw new ProtocolException("Expected an answer to the update request.");
                }

                var reply = UpdateReply.Decode(frame.Payload.Span);
                return reply.Status == UpdateReplyStatus.NotSupported
                    ? throw new ConnectException(ConnectFailure.UpdateNotSupported, OldHostMessage(host.Name))
                    : reply;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ConnectException(ConnectFailure.TimedOut, $"Timed out talking to {address}:{port}.");
        }
    }

    private static string OldHostMessage(string name) =>
        $"{name} runs a Floo older than 0.5, which cannot be updated from another PC. " +
        "Run the newest FlooInstall.exe on it once; after that it can be updated from here.";

    private const string PairingClosedMessage =
        "The host is not accepting new devices right now. Open pairing on the host and use the fresh code.";

    private static async Task<(TcpClient Tcp, SecureLink Link)> OpenAsync(
        DeviceIdentity identity,
        string address,
        int port,
        Func<byte[], bool> isExpectedHost,
        string identityMismatchMessage,
        CancellationToken ct)
    {
        var tcp = new TcpClient();
        try
        {
            try
            {
                await tcp.ConnectAsync(address, port, ct).ConfigureAwait(false);
            }
            catch (SocketException e)
            {
                throw new ConnectException(
                    ConnectFailure.Unreachable, $"Could not reach {address}:{port} ({e.SocketErrorCode}).", e);
            }

            tcp.NoDelay = true;

            try
            {
                var link = await SecureTransport.ConnectAsync(tcp.GetStream(), identity, isExpectedHost, ct)
                    .ConfigureAwait(false);
                return (tcp, link);
            }
            catch (UnexpectedKeyException e)
            {
                throw new ConnectException(ConnectFailure.HostIdentityMismatch, identityMismatchMessage, e);
            }
            catch (Exception e) when (e is AuthenticationException or IOException)
            {
                throw new ConnectException(
                    ConnectFailure.SecureConnectionFailed,
                    $"Could not set up an encrypted connection with {address}:{port} ({Innermost(e).Message.TrimEnd('.')}). " +
                    "If that PC runs Floo 0.5.0 or older, update Floo on it: those versions connect only between Windows 11 PCs.",
                    e);
            }
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private static Exception Innermost(Exception e)
    {
        while (e.InnerException is { } inner)
        {
            e = inner;
        }

        return e;
    }

    private static async Task<HelloAck> HelloAsync(
        FrameConnection connection,
        HelloMode mode,
        ScreenClaim claim,
        string deviceName,
        CancellationToken ct)
    {
        await connection.WriteControlAsync(
            ControlType.Hello,
            new Hello(Protocol.Version, mode, deviceName, AppInfo.Version, claim).Encode(),
            ct).ConfigureAwait(false);

        var frame = await connection.ReadAsync(Protocol.PreAuthMaxPayload, ct).ConfigureAwait(false);
        if (frame.Channel != Channel.Control || frame.Type != (byte)ControlType.HelloAck)
        {
            throw new ProtocolException("Expected a hello acknowledgement.");
        }

        var ack = HelloAck.Decode(frame.Payload.Span);
        return ack.Status switch
        {
            HelloStatus.Ok => ack,
            HelloStatus.VersionMismatch => throw new ConnectException(
                ConnectFailure.VersionMismatch,
                ack.ProtocolVersion < Protocol.Version
                    ? "That PC runs an older Floo than this one, and the two cannot connect until it is updated."
                    : "That PC runs a newer Floo than this one, and the two cannot connect until this PC is updated.")
            {
                HostProtocol = ack.ProtocolVersion,
            },
            HelloStatus.NotPaired => throw new ConnectException(
                ConnectFailure.NotPaired, "The host no longer recognises this PC. Pair with it again."),
            HelloStatus.Busy => throw new ConnectException(
                ConnectFailure.Busy,
                $"\"{ack.DeviceName}\" is being used from \"{ack.Detail}\" right now. Floo lets one PC at a time use it.")
            {
                InUseBy = ack.Detail,
            },
            _ => throw new ConnectException(ConnectFailure.PairingClosed, PairingClosedMessage),
        };
    }
}
