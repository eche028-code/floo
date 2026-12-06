using Floo.Core;
using Floo.Core.Clipboard;
using Floo.Core.Net;
using Floo.Core.Security;
using Floo.Core.Wire;
using Floo.Desktop;

namespace Floo.Remote;

/// <summary>How to connect to another PC.</summary>
public sealed record RemoteOptions
{
    /// <summary>Watch without sending the keyboard, the mouse or the clipboard.</summary>
    public bool ViewOnly { get; init; }

    /// <summary>Share text and pictures copied on either PC while controlling.</summary>
    public bool ShareClipboard { get; init; } = true;

    public int FramesPerSecond { get; init; } = 60;

    public int MegabitsPerSecond { get; init; } = 8;

    /// <summary>Connect even if another PC is using the host's screen; that PC is disconnected.</summary>
    public bool TakeOver { get; init; }
}

/// <summary>
/// An open session with another PC, ready to be shown in a <see cref="ViewerForm"/>: the
/// verified connection, the picture decoder and, when controlling, the shared clipboard.
/// </summary>
public sealed class RemoteConnection : IAsyncDisposable
{
    private readonly DeviceIdentity _identity;
    private readonly RemoteOptions _options;
    private readonly List<string> _notes = [];
    private WindowsClipboard? _clipboard;
    private ClipboardSync? _clipboardSync;
    private int _disposed;

    private RemoteConnection(PeerRecord host, DeviceIdentity identity, VideoReceiver receiver, ViewerSession session, RemoteOptions options)
    {
        Host = host;
        _identity = identity;
        Receiver = receiver;
        Session = session;
        _options = options;
        ViewOnly = options.ViewOnly;
    }

    public PeerRecord Host { get; }

    public ViewerSession Session { get; }

    public VideoReceiver Receiver { get; }

    /// <summary>True when only watching: asked for, or because the host is this same PC.</summary>
    public bool ViewOnly { get; private set; }

    public bool ClipboardShared => _clipboardSync is not null;

    /// <summary>Things worth telling the person, such as why the session is view-only or clipboard sharing is off.</summary>
    public IReadOnlyList<string> Notes => _notes;

    /// <summary>
    /// Connects to another PC's host using this PC's viewer key. Fails with a
    /// <see cref="ConnectException"/> that explains itself, including
    /// <see cref="ConnectFailure.Busy"/> when another PC is using the host's screen.
    /// </summary>
    public static async Task<RemoteConnection> OpenAsync(PeerRecord host, RemoteOptions options, CancellationToken cancellationToken = default)
    {
        var identity = DeviceIdentity.LoadOrCreate(AppPaths.DataDirectory("viewer"), "viewer");
        var receiver = new VideoReceiver();
        ViewerSession session;
        try
        {
            session = await ViewerClient.ConnectAsync(
                identity, host, DeviceNames.Local, receiver, options.TakeOver, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            receiver.Dispose();
            identity.Dispose();
            throw;
        }

        receiver.Attach(session);
        session.StartKeepAlive(TimeSpan.FromSeconds(2));

        var connection = new RemoteConnection(host, identity, receiver, session, options);
        try
        {
            await connection.SetUpAsync().ConfigureAwait(false);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return connection;
    }

    /// <summary>Makes the window for this session. The picture starts flowing when it is first shown.</summary>
    public ViewerForm CreateWindow()
    {
        var form = new ViewerForm(Session, Receiver, ViewOnly);
        form.Shown += (_, _) => Session.StartVideo((byte)_options.FramesPerSecond, (uint)_options.MegabitsPerSecond * 1000);
        return form;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_clipboardSync is not null)
        {
            await _clipboardSync.DisposeAsync().ConfigureAwait(false);
        }

        _clipboard?.Dispose();
        await Session.DisposeAsync().ConfigureAwait(false);
        Receiver.Dispose();
        _identity.Dispose();
    }

    /// <summary>
    /// True when the host is this same PC: its address is one of this PC's own. The host calls
    /// itself by its Tailscale name, which need not match this PC's computer name, so the
    /// names are only a fallback.
    /// </summary>
    private bool IsThisPc()
    {
        if (string.Equals(Session.HostName, DeviceNames.Local, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!System.Net.IPAddress.TryParse(Host.Address, out var address))
        {
            return false;
        }

        if (System.Net.IPAddress.IsLoopback(address))
        {
            return true;
        }

        try
        {
            return System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
                .Any(unicast => unicast.Address.Equals(address));
        }
        catch (System.Net.NetworkInformation.NetworkInformationException)
        {
            return false;
        }
    }

    private async Task SetUpAsync()
    {
        if (!ViewOnly && IsThisPc())
        {
            ViewOnly = true;
            _notes.Add("The host is this same PC, so the session is view-only. Controlling a PC from itself feeds back on itself.");
        }

        // Clipboard sharing goes with control: off when only watching, or when asked.
        if (ViewOnly || !_options.ShareClipboard)
        {
            return;
        }

        try
        {
            _clipboard = new WindowsClipboard();
        }
        catch (InvalidOperationException e)
        {
            _notes.Add($"Clipboard sharing is off: {e.Message}");
            return;
        }

        _clipboardSync = new ClipboardSync(
            _clipboard,
            (type, payload, ct) => Session.SendAsync(Channel.Clipboard, (byte)type, payload, ct),
            _ => { });
        Receiver.ClipboardFrame += _clipboardSync.OnFrame;
        await Session.SendAsync(Channel.Clipboard, (byte)ClipboardType.Start, ReadOnlyMemory<byte>.Empty).ConfigureAwait(false);

        // Offer what is on this clipboard now, so "copy here, connect, paste there" works.
        _clipboardSync.Start(sendCurrent: true);
    }
}
