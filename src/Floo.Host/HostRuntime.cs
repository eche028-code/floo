using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using Floo.Core;
using Floo.Core.Net;
using Floo.Core.Security;
using Floo.Core.Update;
using Floo.Core.Wire;

namespace Floo.Host;

/// <param name="Bind">A fixed address to listen on, or null to use this PC's Tailscale address.</param>
/// <param name="Port">TCP port.</param>
/// <param name="AllowInput">Whether viewers may use the keyboard and mouse.</param>
/// <param name="AllowClipboard">Whether clipboards are shared.</param>
/// <param name="KeepTrying">
/// True when running unattended: wait for Tailscale to come up, and start again if its address
/// changes or the port is busy. False when a person started it and should be told at once.
/// </param>
/// <param name="UnderService">True when started by the installed service, which can press Ctrl+Alt+Del for us.</param>
internal sealed record HostOptions(
    IPAddress? Bind,
    int Port,
    bool AllowInput,
    bool AllowClipboard,
    bool KeepTrying,
    bool UnderService);

/// <summary>The host could not start, for a reason worth showing as is.</summary>
internal sealed class HostStartException(string message) : Exception(message);

/// <summary>
/// The running host: this PC's identity, its list of paired viewers, the network listener,
/// and the local control pipe. Used both when a person runs the host in a console and when
/// the service runs it unattended.
/// </summary>
internal sealed class HostRuntime : IDisposable
{
    private readonly HostOptions _options;
    private readonly Action<string> _log;
    private readonly DeviceIdentity _identity;
    private readonly TrustStore _viewers;
    private readonly SessionPolicy _policy;
    private readonly TaskCompletionSource<IPEndPoint> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stopRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();
    private HostListener? _listener;
    private IPEndPoint? _endpoint;

    public HostRuntime(HostOptions options, Action<string> log, FileLog? fileLog = null)
    {
        _options = options;
        _log = log;
        FileLog = fileLog;

        var directory = AppPaths.DataDirectory("host");
        _identity = DeviceIdentity.LoadOrCreate(directory, "host");
        _viewers = TrustStore.Open(Path.Combine(directory, "viewers.json"));
        _policy = new SessionPolicy(
            options.AllowInput,
            options.AllowClipboard,
            options.UnderService ? ServiceLink.PressCtrlAltDel : null);
    }

    public string Name { get; } = DeviceNames.Local;

    public TrustStore Viewers => _viewers;

    public FileLog? FileLog { get; }

    /// <summary>Completes with the address once the host is first listening, or fails with a <see cref="HostStartException"/>.</summary>
    public Task<IPEndPoint> Started => _started.Task;

    public IPEndPoint? EndPoint
    {
        get
        {
            lock (_gate)
            {
                return _endpoint;
            }
        }
    }

    /// <summary>Opens pairing for one new viewer. Returns null if the host is not listening right now.</summary>
    public PairingWindow? OpenPairing(TimeSpan lifetime)
    {
        lock (_gate)
        {
            return _listener?.OpenPairing(lifetime);
        }
    }

    /// <summary>Listens for viewers until <paramref name="stop"/> is cancelled or a stop is requested over the control pipe.</summary>
    public async Task RunAsync(CancellationToken stop)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop);
        _ = _stopRequested.Task.ContinueWith(_ => linked.Cancel(), TaskScheduler.Default);
        var token = linked.Token;
        var control = Task.Run(() => ServeControlAsync(token), CancellationToken.None);
        var waitingLogged = false;

        try
        {
            while (!token.IsCancellationRequested)
            {
                var address = _options.Bind ?? TailscaleAddress.FindLocal();
                if (address is null)
                {
                    if (!_options.KeepTrying)
                    {
                        throw new HostStartException("No Tailscale address found on this PC. Start Tailscale, or pass --bind <ip>.");
                    }

                    if (!waitingLogged)
                    {
                        _log("waiting for Tailscale to come up");
                        waitingLogged = true;
                    }

                    await Task.Delay(2000, token).ConfigureAwait(false);
                    continue;
                }

                waitingLogged = false;
                var listener = new HostListener(_identity, _viewers, Name, _log)
                {
                    SessionFactory = context => new DesktopSession(context, _policy),

                    // Only the installed service can update Floo; a host run by hand says so instead.
                    UpdateRequested = _options.UnderService
                        ? (viewer, ct) => LocalUpdate.RequestAsync($"\"{viewer}\", over Floo", progress: null, ct)
                        : null,
                };

                try
                {
                    IPEndPoint endpoint;
                    try
                    {
                        endpoint = listener.Start(new IPEndPoint(address, _options.Port));
                    }
                    catch (SocketException e)
                    {
                        var reason = e.SocketErrorCode == SocketError.AddressAlreadyInUse
                            ? $"Port {_options.Port} on {address} is already in use. Is another floo-host running?"
                            : $"Could not listen on {address}:{_options.Port} ({e.SocketErrorCode}).";
                        if (!_options.KeepTrying)
                        {
                            throw new HostStartException(reason);
                        }

                        _log($"{reason} Trying again in 5 seconds.");
                        await Task.Delay(5000, token).ConfigureAwait(false);
                        continue;
                    }

                    lock (_gate)
                    {
                        _listener = listener;
                        _endpoint = endpoint;
                    }

                    _log($"listening on {endpoint} as \"{Name}\", {_viewers.Peers.Count} paired viewer(s)");
                    _started.TrySetResult(endpoint);

                    using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var running = listener.RunAsync(session.Token);

                    // Tailscale can restart or hand out a new address. When ours goes away, start over on the new one.
                    while (_options.Bind is null && !running.IsCompleted)
                    {
                        await Task.WhenAny(running, Task.Delay(5000, token)).ConfigureAwait(false);
                        if (token.IsCancellationRequested)
                        {
                            break;
                        }

                        if (!Equals(TailscaleAddress.FindLocal(), address))
                        {
                            _log($"the Tailscale address {address} is gone; restarting the listener");
                            await session.CancelAsync().ConfigureAwait(false);
                            break;
                        }
                    }

                    await running.ConfigureAwait(false);
                }
                finally
                {
                    lock (_gate)
                    {
                        _listener = null;
                        _endpoint = null;
                    }

                    await listener.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (HostStartException e)
        {
            _started.TrySetException(e);
            throw;
        }
        finally
        {
            _started.TrySetCanceled();
            await linked.CancelAsync().ConfigureAwait(false);
            await control.ConfigureAwait(false);
        }
    }

    public void Dispose() => _identity.Dispose();

    private async Task ServeControlAsync(CancellationToken stop)
    {
        var first = true;
        while (!stop.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = ControlPipe.CreateServer(ControlPipe.Agent, systemOnly: false, first);
                first = false;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Another host on this PC owns the pipe. Viewers can still connect; local commands cannot reach us.
                _log($"local commands are unavailable: {e.Message}");
                return;
            }

            try
            {
                await server.WaitForConnectionAsync(stop).ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or IOException)
            {
                await server.DisposeAsync().ConfigureAwait(false);
                if (stop.IsCancellationRequested)
                {
                    return;
                }

                continue;
            }

            _ = Task.Run(() => HandleControlAsync(server, stop), CancellationToken.None);
        }
    }

    private async Task HandleControlAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        await using (pipe.ConfigureAwait(false))
        {
            try
            {
                using var reader = ControlPipe.Reader(pipe);
                await using var writer = ControlPipe.Writer(pipe);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));

                var line = await reader.ReadLineAsync(deadline.Token).ConfigureAwait(false);
                if (line is null)
                {
                    return;
                }

                var parts = line.Split('\t');
                switch (parts[0])
                {
                    case "STATUS":
                        var endpoint = EndPoint;
                        await writer.WriteLineAsync(string.Join('\t',
                            "OK",
                            endpoint?.ToString() ?? "waiting for Tailscale",
                            _viewers.Peers.Count,
                            _options.UnderService ? "service" : "app",
                            InputDesktop.CurrentName() ?? "unknown",
                            _options.AllowInput ? "control" : "view-only",
                            _options.AllowClipboard ? "clipboard" : "no-clipboard")).ConfigureAwait(false);
                        break;

                    case "LIST":
                        var peers = _viewers.Peers;
                        await writer.WriteLineAsync($"OK\t{peers.Count}").ConfigureAwait(false);
                        foreach (var peer in peers)
                        {
                            await writer.WriteLineAsync(
                                $"{peer.Name}\t{peer.PairedAt:O}\t{peer.KeyHash[..16]}").ConfigureAwait(false);
                        }

                        break;

                    case "REVOKE" when parts.Length == 2:
                        if (_viewers.Remove(parts[1]))
                        {
                            _log($"viewer \"{parts[1]}\" revoked by a local command");
                            await writer.WriteLineAsync("OK").ConfigureAwait(false);
                        }
                        else
                        {
                            await writer.WriteLineAsync("ERR\tno paired viewer has that name").ConfigureAwait(false);
                        }

                        break;

                    case "PAIR":
                        await PairAsync(writer, pipe, stop).ConfigureAwait(false);
                        break;

                    case "LOGS":
                        var count = parts.Length == 2 && int.TryParse(parts[1], out var n) ? Math.Clamp(n, 1, 1000) : 50;
                        var lines = FileLog?.Tail(count) ?? [];
                        await writer.WriteLineAsync($"OK\t{lines.Count}").ConfigureAwait(false);
                        foreach (var entry in lines)
                        {
                            await writer.WriteLineAsync(entry.Replace('\t', ' ')).ConfigureAwait(false);
                        }

                        break;

                    case "STOP":
                        _log("stopping at the request of a local command");
                        if (parts.Length >= 2)
                        {
                            lock (_gate)
                            {
                                _listener?.EndScreenSession(parts[1]);
                            }
                        }

                        await writer.WriteLineAsync("OK").ConfigureAwait(false);
                        _stopRequested.TrySetResult();
                        break;

                    default:
                        await writer.WriteLineAsync("ERR\tunknown command").ConfigureAwait(false);
                        break;
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // The command-line tool went away mid-conversation. Nothing to do.
            }
        }
    }

    private async Task PairAsync(StreamWriter writer, NamedPipeServerStream pipe, CancellationToken stop)
    {
        const int minutes = 5;
        var window = OpenPairing(TimeSpan.FromMinutes(minutes));
        var endpoint = EndPoint;
        if (window is null || endpoint is null)
        {
            await writer.WriteLineAsync("ERR\tthe host is not listening yet (is Tailscale up?)").ConfigureAwait(false);
            return;
        }

        _log("pairing opened by a local command");
        await writer.WriteLineAsync($"OK\t{endpoint.Address}\t{endpoint.Port}\t{window.Code}\t{minutes}").ConfigureAwait(false);

        // Stay connected so the command can report the outcome. If the person closes it early, close pairing too.
        var gone = WaitForClientToLeaveAsync(pipe, stop);
        var finished = await Task.WhenAny(window.Completion, gone).ConfigureAwait(false);
        if (finished == gone)
        {
            window.Close();
            return;
        }

        var viewer = await window.Completion.ConfigureAwait(false);
        _log(viewer is null ? "pairing closed without a new device" : $"pairing closed; \"{viewer.Name}\" can now connect");
        await writer.WriteLineAsync($"DONE\t{viewer?.Name}").ConfigureAwait(false);
    }

    private static async Task WaitForClientToLeaveAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        try
        {
            // The client sends nothing more, so a completed read means it closed its end.
            var scratch = new byte[1];
            while (await pipe.ReadAsync(scratch, stop).ConfigureAwait(false) > 0)
            {
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }
}
