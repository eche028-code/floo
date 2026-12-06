using Porthole.Core.Security;
using Porthole.Core.Wire;

namespace Porthole.Core.Net;

/// <summary>
/// What a host does with a paired viewer's connection beyond answering pings: share the
/// screen, apply input. The listener creates one per connection and feeds it every frame
/// that arrives on the video and input channels.
/// </summary>
public interface IHostSession : IAsyncDisposable
{
    /// <summary>Called in arrival order from the connection's read loop. Must not block for long.</summary>
    ValueTask OnFrameAsync(Frame frame, CancellationToken cancellationToken);
}

/// <summary>What a host session is given to work with.</summary>
public sealed class HostSessionContext(
    FrameConnection connection,
    PeerRecord viewer,
    Action<string> log,
    Action<string> close)
{
    public FrameConnection Connection { get; } = connection;

    public PeerRecord Viewer { get; } = viewer;

    public Action<string> Log { get; } = log;

    /// <summary>Ends the connection from the host's side and tells the viewer why.</summary>
    public void Close(string reason) => close(reason);
}

/// <summary>
/// Callbacks from a viewer's connection. They run on the connection's read loop, one at a
/// time and in arrival order, so they should hand work off rather than do it in place.
/// </summary>
public interface IViewerEvents
{
    void OnVideoConfig(VideoConfig config);

    /// <param name="header">The frame's number and flags.</param>
    /// <param name="data">The compressed picture. The memory stays valid after the call returns.</param>
    void OnVideoFrame(VideoFrameHeader header, ReadOnlyMemory<byte> data);

    /// <summary>The host's mouse pointer changed shape.</summary>
    void OnCursor(CursorShape cursor);

    /// <summary>
    /// A frame arrived on the clipboard channel. Hand it to a
    /// <see cref="Clipboard.ClipboardSync"/>; if that throws, the connection is dropped.
    /// </summary>
    void OnClipboard(byte type, ReadOnlyMemory<byte> payload);

    void OnDisconnected(string reason);
}
