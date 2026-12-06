using System.Diagnostics;
using Floo.Core.Net;
using Floo.Core.Wire;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.Mathematics;
using AlphaMode = Vortice.DCommon.AlphaMode;
using Color = System.Drawing.Color;
using MouseButton = Floo.Core.Wire.MouseButton;
using Size = System.Drawing.Size;
using Rect = Vortice.Mathematics.Rect;
using WinFormsTimer = System.Windows.Forms.Timer;

namespace Floo.Viewer;

/// <summary>
/// The window that shows the remote screen and sends this PC's mouse and keyboard to it.
/// The picture is drawn with Direct2D, scaled to fit the window with its shape preserved.
/// </summary>
internal sealed partial class ViewerForm : Form
{
    private const int WmMouseHWheel = 0x020E;
    private const int WmSysCommand = 0x0112;
    private const int CtrlAltDelCommand = 0x0100; // our entry in the window menu
    private const ushort VkEnd = 0x23;

    private readonly ViewerSession _session;
    private readonly VideoReceiver _receiver;
    private readonly bool _viewOnly;
    private readonly WinFormsTimer _statusTimer = new() { Interval = 1000 };
    private readonly WinFormsTimer _moveTimer = new() { Interval = 8 };
    private readonly HashSet<KeyEvent> _keysDown = [];

    private ID2D1Factory? _factory;
    private ID2D1HwndRenderTarget? _target;
    private ID2D1Bitmap? _bitmap;
    private KeyboardHook? _hook;
    private RemoteCursor? _remoteCursor;
    private int _remoteWidth;
    private int _remoteHeight;
    private Rect _pictureArea;
    private int _renderPending;
    private bool _sizedToRemote;
    private Point? _pendingMove;
    private long _lastMoveSent;
    private bool _endKeptBack;
    private string _status = "waiting for the first picture";

    public ViewerForm(ViewerSession session, VideoReceiver receiver, bool viewOnly)
    {
        _session = session;
        _receiver = receiver;
        _viewOnly = viewOnly;

        Text = $"{session.HostName} - Floo";
        BackColor = Color.Black;
        ClientSize = new Size(1280, 720);
        MinimumSize = new Size(320, 240);
        StartPosition = FormStartPosition.CenterScreen;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque, true);

        _receiver.SizeChanged += (width, height) => Post(() => OnRemoteSize(width, height));
        _receiver.PictureReady += OnPictureReady;
        _receiver.Disconnected += reason => Post(() => OnDisconnected(reason));
        _receiver.CursorChanged += shape => Post(() => OnRemoteCursor(shape));

        _statusTimer.Tick += (_, _) => UpdateStatus();
        _moveTimer.Tick += (_, _) => FlushMove();
    }

    /// <summary>How many pictures have been put on screen. Used to confirm the window is really drawing.</summary>
    public int PicturesDrawn { get; private set; }

    /// <summary>Why the session ended, once it has. Null if the person closed the window.</summary>
    public string? EndReason { get; private set; }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        CreateTarget();
        _statusTimer.Start();
        if (!_viewOnly)
        {
            _moveTimer.Start();

            // Ctrl+Alt+Del can never be captured from this keyboard, so offer it in the window's
            // menu (right-click the title bar) as well as on Ctrl+Alt+End.
            var menu = GetSystemMenu(Handle, false);
            AppendMenuW(menu, 0x0800, 0, null);
            AppendMenuW(menu, 0, CtrlAltDelCommand, "Send Ctrl+Alt+Del\tCtrl+Alt+End");
        }
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        _statusTimer.Stop();
        _moveTimer.Stop();
        ReleaseKeyboard();
        Cursor = Cursors.Default;
        _remoteCursor?.Dispose();
        _remoteCursor = null;
        _bitmap?.Dispose();
        _bitmap = null;
        _target?.Dispose();
        _target = null;
        _factory?.Dispose();
        _factory = null;
        base.OnHandleDestroyed(e);
    }

    protected override void OnPaint(PaintEventArgs e) => Draw();

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_target is not null && ClientSize.Width > 0 && ClientSize.Height > 0)
        {
            _target.Resize(new SizeI(ClientSize.Width, ClientSize.Height));
            LayoutPicture();
            Draw();
        }
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (!_viewOnly && _hook is null)
        {
            _hook = new KeyboardHook(OnKey);
        }
    }

    protected override void OnDeactivate(EventArgs e)
    {
        ReleaseKeyboard();
        base.OnDeactivate(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!_viewOnly)
        {
            // Mice report far more often than the screen redraws. Send at most one move per timer tick.
            _pendingMove = e.Location;
            if (Stopwatch.GetElapsedTime(_lastMoveSent).TotalMilliseconds >= 8)
            {
                FlushMove();
            }
        }

        base.OnMouseMove(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        SendButton(e, pressed: true);
        base.OnMouseDown(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        SendButton(e, pressed: false);
        base.OnMouseUp(e);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        SendWheel(e.Location, e.Delta, horizontal: false);
        base.OnMouseWheel(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmSysCommand && (m.WParam.ToInt64() & 0xFFF0) == CtrlAltDelCommand && !_viewOnly)
        {
            _session.SendSecureAttention();
            m.Result = 0;
            return;
        }

        if (m.Msg == WmMouseHWheel && !_viewOnly)
        {
            var delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
            SendWheel(PointToClient(Cursor.Position), delta, horizontal: true);
            m.Result = 0;
            return;
        }

        base.WndProc(ref m);
    }

    private void Post(Action action)
    {
        if (IsHandleCreated && !IsDisposed)
        {
            try
            {
                BeginInvoke(action);
            }
            catch (InvalidOperationException)
            {
                // The window closed between the check and the call.
            }
        }
    }

    private void CreateTarget()
    {
        _factory ??= D2D1.D2D1CreateFactory<ID2D1Factory>(FactoryType.SingleThreaded, DebugLevel.None);

        // 96 DPI makes one Direct2D unit equal one pixel, which keeps the mouse maths simple.
        var properties = new RenderTargetProperties(new PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Ignore))
        {
            DpiX = 96,
            DpiY = 96,
        };
        var window = new HwndRenderTargetProperties
        {
            Hwnd = Handle,
            PixelSize = new SizeI(Math.Max(ClientSize.Width, 1), Math.Max(ClientSize.Height, 1)),
            PresentOptions = PresentOptions.Immediately, // show each picture at once instead of waiting for the monitor
        };

        _bitmap?.Dispose();
        _bitmap = null;
        _target?.Dispose();
        _target = _factory.CreateHwndRenderTarget(properties, window);
    }

    private void OnRemoteSize(int width, int height)
    {
        _remoteWidth = width;
        _remoteHeight = height;
        _bitmap?.Dispose();
        _bitmap = null;

        if (!_sizedToRemote)
        {
            // Open at the remote screen's size when it fits here, otherwise as large as fits.
            _sizedToRemote = true;
            var room = Screen.FromControl(this).WorkingArea;
            var scale = Math.Min(1.0, Math.Min(room.Width * 0.9 / width, room.Height * 0.9 / height));
            ClientSize = new Size((int)(width * scale), (int)(height * scale));
            CenterToScreen();
        }

        LayoutPicture();
    }

    private void LayoutPicture()
    {
        if (_remoteWidth == 0 || ClientSize.Width == 0 || ClientSize.Height == 0)
        {
            _pictureArea = default;
            return;
        }

        var scale = Math.Min((float)ClientSize.Width / _remoteWidth, (float)ClientSize.Height / _remoteHeight);
        var width = _remoteWidth * scale;
        var height = _remoteHeight * scale;
        _pictureArea = new Rect((ClientSize.Width - width) / 2, (ClientSize.Height - height) / 2, width, height);
    }

    private void OnPictureReady()
    {
        // Runs on the decode thread. If the window is still busy with the last picture, skip the
        // extra wake-up: it will pick up the newest picture when it draws.
        if (Interlocked.Exchange(ref _renderPending, 1) == 0)
        {
            Post(RenderLatest);
        }
    }

    private void RenderLatest()
    {
        Interlocked.Exchange(ref _renderPending, 0);
        if (_target is null)
        {
            return;
        }

        _receiver.WithPicture((pixels, width, height, pitch) =>
        {
            if (_bitmap is null || _bitmap.PixelSize.Width != width || _bitmap.PixelSize.Height != height)
            {
                _bitmap?.Dispose();
                _bitmap = _target.CreateBitmap(
                    new SizeI(width, height),
                    new BitmapProperties(new PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Ignore), 96, 96));
            }

            _bitmap.CopyFromMemory(pixels, (uint)pitch);
            PicturesDrawn++;
        });

        Draw();
    }

    private void Draw()
    {
        if (_target is null)
        {
            return;
        }

        _target.BeginDraw();
        _target.Clear(new Color4(0, 0, 0, 1));
        if (_bitmap is not null && _pictureArea.Width > 0)
        {
            // Exact size: copy pixels as they are. Any other size: smooth.
            var exact = Math.Abs(_pictureArea.Width - _remoteWidth) < 0.5f;
            _target.DrawBitmap(
                _bitmap,
                _pictureArea,
                1f,
                exact ? BitmapInterpolationMode.NearestNeighbor : BitmapInterpolationMode.Linear,
                new Rect(0, 0, _remoteWidth, _remoteHeight));
        }

        var result = _target.EndDraw();
        if (result.Code == Vortice.Direct2D1.ResultCode.RecreateTarget.Code)
        {
            // The graphics device was reset (driver update, sleep). Build everything again.
            CreateTarget();
            Post(RenderLatest);
        }
    }

    private void UpdateStatus()
    {
        var taken = _receiver.Stats.Take();
        var ping = _session.LastRoundTrip is { } rt ? $"{rt.TotalMilliseconds:F0} ms" : "...";
        if (taken.Pictures > 0)
        {
            _status = $"{taken.Pictures} fps, {taken.Bytes * 8 / 1_000_000.0:F1} Mbit/s";
        }
        else if (_remoteWidth > 0)
        {
            _status = "still";
        }

        var size = _remoteWidth > 0 ? $"{_remoteWidth}x{_remoteHeight}, " : string.Empty;
        var mode = _viewOnly ? ", view only" : string.Empty;
        Text = $"{_session.HostName} - Floo ({size}{_status}, ping {ping}{mode})";
    }

    private void OnRemoteCursor(CursorShape shape)
    {
        // When only watching, this PC's pointer is not the remote pointer, so leave it alone.
        if (_viewOnly || RemoteCursor.Create(shape) is not { } created)
        {
            return;
        }

        var previous = _remoteCursor;
        _remoteCursor = created;
        Cursor = created.Cursor;
        previous?.Dispose();
    }

    private void OnDisconnected(string reason)
    {
        EndReason = reason;
        ReleaseKeyboard();
        Close();
    }

    private (ushort X, ushort Y) ToRemote(Point client)
    {
        if (_pictureArea.Width <= 0 || _pictureArea.Height <= 0)
        {
            return (0, 0);
        }

        var x = Math.Clamp((client.X - _pictureArea.X) / _pictureArea.Width, 0f, 1f);
        var y = Math.Clamp((client.Y - _pictureArea.Y) / _pictureArea.Height, 0f, 1f);
        return ((ushort)MathF.Round(x * 65535f), (ushort)MathF.Round(y * 65535f));
    }

    private void FlushMove()
    {
        if (_pendingMove is not { } point)
        {
            return;
        }

        _pendingMove = null;
        _lastMoveSent = Stopwatch.GetTimestamp();
        var (x, y) = ToRemote(point);
        _session.Send(new MouseMove(x, y));
    }

    private void SendButton(MouseEventArgs e, bool pressed)
    {
        if (_viewOnly)
        {
            return;
        }

        MouseButton? button = e.Button switch
        {
            MouseButtons.Left => MouseButton.Left,
            MouseButtons.Right => MouseButton.Right,
            MouseButtons.Middle => MouseButton.Middle,
            MouseButtons.XButton1 => MouseButton.X1,
            MouseButtons.XButton2 => MouseButton.X2,
            _ => null,
        };

        if (button is null)
        {
            return;
        }

        _pendingMove = null; // the button event carries the position
        var (x, y) = ToRemote(e.Location);
        _session.Send(new MouseButtonEvent(button.Value, pressed, x, y));
    }

    private void SendWheel(Point client, int delta, bool horizontal)
    {
        if (_viewOnly)
        {
            return;
        }

        var (x, y) = ToRemote(client);
        _session.Send(new MouseWheel((short)Math.Clamp(delta, short.MinValue, short.MaxValue), horizontal, x, y));
    }

    private bool OnKey(KeyEvent key)
    {
        // Ctrl+Alt+End stands in for Ctrl+Alt+Del, as in Windows Remote Desktop. The End key
        // itself is kept back; Ctrl and Alt have already gone through and are released normally.
        if (key.VirtualKey == VkEnd)
        {
            if (!key.Released && CtrlAndAltHeld())
            {
                _endKeptBack = true;
                _session.SendSecureAttention();
                return true;
            }

            if (key.Released && _endKeptBack)
            {
                _endKeptBack = false;
                return true;
            }
        }

        var pressed = key with { Released = false };
        if (key.Released)
        {
            _keysDown.Remove(pressed);
        }
        else
        {
            _keysDown.Add(pressed);
        }

        _session.Send(key);
        return true;
    }

    private bool CtrlAndAltHeld() =>
        _keysDown.Any(key => key.VirtualKey is 0x11 or 0xA2 or 0xA3) &&
        _keysDown.Any(key => key.VirtualKey is 0x12 or 0xA4 or 0xA5);

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    private static partial nint GetSystemMenu(nint window, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] bool revert);

    [System.Runtime.InteropServices.LibraryImport("user32.dll", StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf16)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool AppendMenuW(nint menu, uint flags, nuint id, string? text);

    /// <summary>Stops intercepting keys and lets go of any the remote PC still thinks are held.</summary>
    private void ReleaseKeyboard()
    {
        _hook?.Dispose();
        _hook = null;
        foreach (var key in _keysDown)
        {
            _session.Send(key with { Released = true });
        }

        _keysDown.Clear();
    }
}
