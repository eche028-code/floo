namespace Floo.App;

/// <summary>Colours and type for Floo's windows, close to Windows 11's own.</summary>
internal static class Theme
{
    public static readonly Color Window = Color.White;
    public static readonly Color Band = Color.FromArgb(243, 245, 248);
    public static readonly Color Text = Color.FromArgb(27, 27, 27);
    public static readonly Color Muted = Color.FromArgb(97, 97, 97);
    public static readonly Color Line = Color.FromArgb(229, 229, 229);
    public static readonly Color Online = Color.FromArgb(16, 137, 62);
    public static readonly Color Offline = Color.FromArgb(170, 170, 170);
    public static readonly Color Accent = Color.FromArgb(0, 95, 184);
    public static readonly Color InfoBack = Color.FromArgb(230, 240, 252);
    public static readonly Color WarnBack = Color.FromArgb(255, 244, 206);
    public static readonly Color WarnText = Color.FromArgb(122, 81, 0);
    public static readonly Color ErrorBack = Color.FromArgb(253, 231, 233);
    public static readonly Color ErrorText = Color.FromArgb(164, 38, 44);
    public static readonly Color GoodText = Color.FromArgb(16, 110, 50);

    public static readonly Font Title = new("Segoe UI Semibold", 16f);
    public static readonly Font Heading = new("Segoe UI Semibold", 11f);
    public static readonly Font Name = new("Segoe UI Semibold", 10.5f);
    public static readonly Font Caption = new("Segoe UI", 10.5f);
    public static readonly Font Section = new("Segoe UI Semibold", 8.25f);
    public static readonly Font Code = new("Consolas", 18f, FontStyle.Bold);
    public static readonly Font CodeInput = new("Consolas", 11f);

    /// <summary>The icon built into Floo.exe.</summary>
    public static Icon? AppIcon { get; } = LoadIcon();

    private static Icon? LoadIcon()
    {
        using var stream = typeof(Theme).Assembly.GetManifestResourceStream("floo.ico");
        return stream is null ? null : new Icon(stream);
    }
}

/// <summary>A small filled circle: green online, grey offline, blue while connected.</summary>
internal sealed class StatusDot : Control
{
    public StatusDot()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        TabStop = false;
    }

    private Color _fill = Theme.Offline;
    private bool _hollow;

    public void Set(Color fill, bool hollow)
    {
        if (_fill == fill && _hollow == hollow)
        {
            return;
        }

        _fill = fill;
        _hollow = hollow;
        Invalidate();
    }

    protected override Size DefaultSize => new(12, 12);

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var size = Math.Min(Width, Height) - 2;
        var box = new RectangleF((Width - size) / 2f, (Height - size) / 2f, size, size);
        if (_hollow)
        {
            using var pen = new Pen(_fill, Math.Max(1.5f, size / 6f));
            box.Inflate(-pen.Width / 2, -pen.Width / 2);
            e.Graphics.DrawEllipse(pen, box);
        }
        else
        {
            using var brush = new SolidBrush(_fill);
            e.Graphics.FillEllipse(brush, box);
        }
    }
}
