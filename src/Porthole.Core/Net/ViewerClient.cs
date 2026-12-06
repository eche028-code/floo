using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using Porthole.Core.Security;
using Porthole.Core.Wire;

namespace Porthole.Core.Net;

public enum ConnectFailure
{
    InvalidCode,
    Unreachable,
    TimedOut,
    HostIdentityMismatch,
    VersionMismatch,
    NotPaired,
    PairingClosed,
    WrongCode,
}

/// <summary>A connection attempt failed for a reason worth telling the person about.</summary>
public sealed class ConnectException(ConnectFailure reason, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public ConnectFailure Reason { get; } = reason;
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
                var ack = await HelloAsync(connection, HelloMode.Pair, deviceName, ct).ConfigureAwait(false);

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

    /// <summary>Opens a session with a host paired earlier. No code is needed.</summary>
    public static async Task<ViewerSession> ConnectAsync(
        DeviceIdentity identity,
        PeerRecord host,
        string deviceName,
        CancellationToken cancellationToken = default)
    {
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
                var ack = await HelloAsync(connection, HelloMode.Session, deviceName, ct).ConfigureAwait(false);
                return new ViewerSession(tcp, link.Stream, connection, ack.DeviceName, $"{address}:{port}");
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
            catch (AuthenticationException e)
            {
                throw new ConnectException(ConnectFailure.HostIdentityMismatch, identityMismatchMessage, e);
            }
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private static async Task<HelloAck> HelloAsync(
        FrameConnection connection,
        HelloMode mode,
        string deviceName,
        CancellationToken ct)
    {
        await connection.WriteControlAsync(
            ControlType.Hello,
            new Hello(Protocol.Version, mode, deviceName, AppInfo.Version).Encode(),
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
                $"The host speaks protocol {ack.ProtocolVersion} and this viewer speaks {Protocol.Version}. Update the older one."),
            HelloStatus.NotPaired => throw new ConnectException(
                ConnectFailure.NotPaired, "The host no longer recognises this PC. Pair with it again."),
            _ => throw new ConnectException(ConnectFailure.PairingClosed, PairingClosedMessage),
        };
    }
}

/// <summary>An open, authenticated connection from a viewer to a host.</summary>
public sealed class ViewerSession : IAsyncDisposable
{
    private static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(5);

    private readonly TcpClient _tcp;
    private readonly SslStream _stream;
    private readonly FrameConnection _connection;
    private ulong _sequence;

    internal ViewerSession(TcpClient tcp, SslStream stream, FrameConnection connection, string hostName, string remote)
    {
        _tcp = tcp;
        _stream = stream;
        _connection = connection;
        HostName = hostName;
        Remote = remote;
    }

    public string HostName { get; }

    public string Remote { get; }

    /// <summary>Sends one ping and returns how long the reply took.</summary>
    public async Task<TimeSpan> PingAsync(CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(PingTimeout);

        var sequence = ++_sequence;
        var started = Stopwatch.GetTimestamp();
        await _connection.WriteControlAsync(
            ControlType.Ping, new PingMessage(sequence).Encode(), deadline.Token).ConfigureAwait(false);

        while (true)
        {
            var frame = await _connection.ReadAsync(cancellationToken: deadline.Token).ConfigureAwait(false);
            if (frame.Channel == Channel.Control &&
                frame.Type == (byte)ControlType.Pong &&
                PingMessage.Decode(frame.Payload.Span).Sequence == sequence)
            {
                return Stopwatch.GetElapsedTime(started);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            using var brief = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await _connection.WriteControlAsync(
                ControlType.Bye, new Bye("viewer closed").Encode(), brief.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // The connection is already gone; there is nobody to say goodbye to.
        }

        await _stream.DisposeAsync().ConfigureAwait(false);
        _tcp.Dispose();
    }
}
