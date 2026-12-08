using System.Diagnostics;
using System.Runtime.InteropServices;
using WinFormsTimer = System.Windows.Forms.Timer;

namespace Floo.Remote;

/// <summary>
/// The strip at the top of the screen while the viewer is full screen: which PC it is, how
/// the picture is doing, and buttons to get back out. It is open for a few seconds when full
/// screen starts, then shrinks to a small tab that stays, so it is always clear that this is
/// another PC's screen. Pointing at the tab or the top edge of the screen beside it opens it again.
/// Clicking it never takes the keyboard away from the viewer.
/// </summary>
internal sealed partial class ConnectionBar : Form
{
    private const int WsExToolWindow = 0x00000080; // not listed in Alt+Tab
    private const int WsExNoActivate = 0x08000000; // clicks leave the viewer the active window
    private const uint GaRoot = 2;
    private const int WmMouseActivate = 0x0021;
    private const int MaNoActivate = 3;
    private const int TicksToOpen = 2; // pointer on the tab or the top edge this many ticks (of 100 ms) in a row
    private const int TicksToClose = 8; // pointer away from the bar this many ticks in a row
    private static readonly TimeSpan PeekTime = TimeSpan.FromSeconds(3);

    // A click meant for the tab can land just after it opened, on whichever button is now under the pointer.
    private static readonly TimeSpan ClickGuard = TimeSpan.FromMilliseconds(500);

    private static readonly Color Back = Color.FromArgb(32, 32, 32);
    private static readonly Color Edge = Color.FromArgb(70, 70, 70);
    private static readonly Color Fore = Color.FromArgb(243, 243, 243);
    private static readonly Color Dim = Color.FromArgb(170, 170, 170);

    private readonly Form _viewer;
    private readonly string _title;
    private readonly string _tabText;
    private readonly List<BarButton> _buttons = [];
    private readonly ToolTip _tips = new() { ShowAlways = true };
    private readonly WinFormsTimer _timer = new() { Interval = 100 };
    private Font? _titleFont;
    private Font? _statusFont;
    private int _laidOutDpi;
    private Rectangle _textArea;
    private int _tabWidth;
    private bool _open; // the whole bar, not just the tab
    private long _openedAt;
    private string _status = string.Empty;
    private long _peekUntil;
    private int _ticksOver;
    private int _ticksAway;

    public ConnectionBar(Form viewer, string title)
    {
        _viewer = viewer;
        _title = title;
        _tabText = $"{title} - full screen";
        Owner = viewer; // stays above the viewer, and is minimised and closed with it
        Text = title;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Back;
        ForeColor = Fore;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        _timer.Tick += (_, _) => Watch();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WsExToolWindow | WsExNoActivate;
            return cp;
        }
    }

    /// <summary>Adds a button, left to right in the order added.</summary>
    public void AddButton(string text, string tip, Action click, bool warning = false)
    {
        var button = new BarButton(text, warning) { AccessibleName = text, Visible = _open };
        button.Click += (_, _) =>
        {
            if (Stopwatch.GetElapsedTime(_openedAt) >= ClickGuard)
            {
                click();
            }
        };
        _tips.SetToolTip(button, tip);
        _buttons.Add(button);
        Controls.Add(button);
        _laidOutDpi = 0;
    }

    /// <summary>The second line under the PC's name: frame rate, ping and so on.</summary>
    public void SetStatus(string status)
    {
        if (_status != status)
        {
            _status = status;
            Invalidate(_textArea);
        }
    }

    /// <summary>Shows the bar for a few seconds so it can be found, then the tab, until <see cref="Stop"/>.</summary>
    public void Start()
    {
        _peekUntil = Stopwatch.GetTimestamp() + (long)(PeekTime.TotalSeconds * Stopwatch.Frequency);
        _ticksOver = 0;
        _ticksAway = 0;
        _timer.Start(); // the first tick shows it, once the viewer is on screen and full size
    }

    public void Stop()
    {
        _timer.Stop();
        Hide();
        SetOpen(false);
    }

    protected override void WndProc(ref Message m)
    {
        if (!NoActivate(ref m))
        {
            base.WndProc(ref m);
        }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        if (!_open && e.Button == MouseButtons.Left)
        {
            SetOpen(true);
            PutInPlace();
        }

        base.OnMouseClick(e);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        // The bar sizes itself for the viewer's monitor; Windows' own rescaling would fight that.
        e.Cancel = true;
        base.OnDpiChanged(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Back);
        using (var pen = new Pen(Edge))
        {
            g.DrawLine(pen, 0, 0, 0, Height - 1);
            g.DrawLine(pen, 0, Height - 1, Width - 1, Height - 1);
            g.DrawLine(pen, Width - 1, 0, Width - 1, Height - 1);
        }

        if (_titleFont is null || _statusFont is null)
        {
            return;
        }

        const TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.EndEllipsis |
                                      TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        if (!_open)
        {
            TextRenderer.DrawText(g, _tabText, _statusFont, new Rectangle(Px(6), 0, Width - Px(12), Height - 1), Fore,
                (flags & ~TextFormatFlags.Left) | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }

        var half = _textArea.Height / 2;
        TextRenderer.DrawText(g, _title, _titleFont,
            new Rectangle(_textArea.X, _textArea.Y, _textArea.Width, half), Fore, flags | TextFormatFlags.Bottom);
        TextRenderer.DrawText(g, _status, _statusFont,
            new Rectangle(_textArea.X, _textArea.Y + half, _textArea.Width, _textArea.Height - half), Dim, flags | TextFormatFlags.Top);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _tips.Dispose();
            _titleFont?.Dispose();
            _statusFont?.Dispose();
        }

        base.Dispose(disposing);
    }

    private void Watch()
    {
        if (!_viewer.Visible || _viewer.WindowState == FormWindowState.Minimized || !_viewer.IsHandleCreated)
        {
            Hide();
            SetOpen(false);
            return;
        }

        var pointer = Cursor.Position;
        var peeking = Stopwatch.GetTimestamp() < _peekUntil;
        if (_open)
        {
            var margin = Px(12);
            var near = Rectangle.Inflate(Bounds, margin, margin).Contains(pointer);
            _ticksAway = near || peeking ? 0 : _ticksAway + 1;
            if (_ticksAway >= TicksToClose)
            {
                SetOpen(false);
            }
        }
        else
        {
            // Not while a button is held: that is something being dragged on the remote screen.
            _ticksOver = MouseButtons == MouseButtons.None && IsOverTab(pointer) ? _ticksOver + 1 : 0;
            if (peeking || _ticksOver >= TicksToOpen)
            {
                SetOpen(true);
            }
        }

        PutInPlace();
    }

    /// <summary>True if the pointer is on the tab, or on the top edge of the screen where the open bar would be.</summary>
    private bool IsOverTab(Point pointer)
    {
        var screen = Screen.FromHandle(_viewer.Handle).Bounds;
        var bar = Place(screen, open: true);
        var onEdge = pointer.Y >= screen.Top && pointer.Y <= screen.Top + 1 && pointer.X >= bar.Left && pointer.X < bar.Right;
        if (!onEdge && !Place(screen, open: false).Contains(pointer))
        {
            return false;
        }

        // Another window may be in front of both.
        var window = RootWindowAt(pointer);
        return window == _viewer.Handle || (IsHandleCreated && window == Handle);
    }

    private void SetOpen(bool open)
    {
        _ticksOver = 0;
        _ticksAway = 0;
        if (_open == open)
        {
            return;
        }

        _open = open;
        if (open)
        {
            _openedAt = Stopwatch.GetTimestamp();
        }

        foreach (var button in _buttons)
        {
            button.Visible = open;
        }

        Invalidate();
    }

    /// <summary>Shows the bar or the tab where it belongs, also after the screen's size or scale has changed.</summary>
    private void PutInPlace()
    {
        var place = Place(Screen.FromHandle(_viewer.Handle).Bounds, _open);
        if (Bounds != place)
        {
            Bounds = place;
            Invalidate();
        }

        if (!Visible)
        {
            Show();
            Bounds = place; // in case moving to a monitor with another scale resized it
        }
    }

    /// <summary>Lays the bar out for the viewer's monitor and returns where it, or the tab, goes: top centre.</summary>
    private Rectangle Place(Rectangle screen, bool open)
    {
        if (_laidOutDpi != _viewer.DeviceDpi)
        {
            LayOut(_viewer.DeviceDpi);
        }

        var barWidth = _buttons.Count > 0 ? _buttons[^1].Right + Px(4) : _textArea.Right + Px(12);
        var width = open ? barWidth : _tabWidth;
        return new Rectangle(screen.Left + (screen.Width - width) / 2, screen.Top, width, Px(open ? 40 : 18));
    }

    private void LayOut(int dpi)
    {
        _laidOutDpi = dpi;

        // Sized in pixels for the monitor the viewer is on, so the bar is the same physical size on any screen.
        _titleFont?.Dispose();
        _statusFont?.Dispose();
        _titleFont = new Font("Segoe UI Semibold", Px(12), GraphicsUnit.Pixel);
        _statusFont = new Font("Segoe UI", Px(11), GraphicsUnit.Pixel);

        var height = Px(40);
        var textWidth = Math.Max(
            TextRenderer.MeasureText(_title, _titleFont).Width,
            TextRenderer.MeasureText("60 fps, 99.9 Mbit/s, ping 999 ms, view only", _statusFont).Width);
        textWidth = Math.Min(textWidth, Px(320));
        _textArea = new Rectangle(Px(14), Px(3), textWidth, height - Px(6));
        _tabWidth = Math.Min(TextRenderer.MeasureText(_tabText, _statusFont).Width + Px(16), Px(260));

        var x = _textArea.Right + Px(12);
        foreach (var button in _buttons)
        {
            button.Font = _statusFont;
            var width = TextRenderer.MeasureText(button.Text, _statusFont).Width + Px(24);
            button.Bounds = new Rectangle(x, Px(4), width, height - Px(8));
            x += width + Px(2);
        }

        Invalidate();
    }

    /// <summary>
    /// Answers Windows' question, on a click, whether to make the bar the active window: no.
    /// WinForms would otherwise say yes, whatever the window's styles ask for.
    /// </summary>
    private static bool NoActivate(ref Message m)
    {
        if (m.Msg != WmMouseActivate)
        {
            return false;
        }

        m.Result = MaNoActivate;
        return true;
    }

    private int Px(int pixels) => (int)Math.Round(pixels * Math.Max(_laidOutDpi, 96) / 96.0);

    private static nint RootWindowAt(Point point) => GetAncestor(WindowFromPoint(new NativePoint(point.X, point.Y)), GaRoot);

    [LibraryImport("user32.dll")]
    private static partial nint WindowFromPoint(NativePoint point);

    [LibraryImport("user32.dll")]
    private static partial nint GetAncestor(nint window, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint(int x, int y)
    {
        public int X = x;
        public int Y = y;
    }

    /// <summary>
    /// A flat button that cannot take the keyboard focus. Taking the focus would make the bar
    /// the active window, and the viewer would let go of the keyboard.
    /// </summary>
    private sealed class BarButton : Control
    {
        private static readonly Color HoverBack = Color.FromArgb(61, 61, 61);
        private static readonly Color PressedBack = Color.FromArgb(82, 82, 82);
        private static readonly Color WarningHover = Color.FromArgb(196, 43, 28);
        private static readonly Color WarningPressed = Color.FromArgb(160, 36, 24);

        private readonly bool _warning;
        private bool _hover;
        private bool _pressed;

        public BarButton(string text, bool warning)
        {
            _warning = warning;
            Text = text;
            AccessibleRole = AccessibleRole.PushButton;
            SetStyle(ControlStyles.Selectable | ControlStyles.StandardDoubleClick, false);
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        }

        protected override void WndProc(ref Message m)
        {
            if (!NoActivate(ref m))
            {
                base.WndProc(ref m);
            }
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            _hover = true;
            Invalidate();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hover = false;
            _pressed = false;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                _pressed = true;
                Invalidate();
            }

            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            _pressed = false;
            Invalidate();
            base.OnMouseUp(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var back = (_pressed, _hover, _warning) switch
            {
                (true, _, true) => WarningPressed,
                (true, _, false) => PressedBack,
                (false, true, true) => WarningHover,
                (false, true, false) => HoverBack,
                _ => Back,
            };

            e.Graphics.Clear(back);
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, Fore,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }
    }
}
