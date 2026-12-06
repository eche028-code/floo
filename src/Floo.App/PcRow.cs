using Floo.Core.Net;

namespace Floo.App;

internal enum RowState
{
    /// <summary>Nothing happening; its main button is ready.</summary>
    Idle,

    /// <summary>Floo is connecting to this PC.</summary>
    Connecting,

    /// <summary>This PC's screen is open in a window.</summary>
    Connected,

    /// <summary>Floo is busy connecting somewhere else, so this row waits.</summary>
    Waiting,
}

/// <summary>
/// One PC in the address book: a dot for online or offline, its name, where it is, whether
/// Floo answers there, and a button for the main thing to do with it.
/// </summary>
internal sealed class PcRow : TableLayoutPanel
{
    private readonly StatusDot _dot = new();
    private readonly Label _name = new();
    private readonly Label _caption = new();
    private readonly Label _detail = new();
    private readonly Button _primary = new();
    private readonly Button _more = new();
    private readonly Action<PcRow> _onPrimary;
    private readonly Func<int, int> _px;
    private int _listWidth;

    public PcRow(AddressBookEntry entry, Func<int, int> px, Action<PcRow> onPrimary, Action<PcRow, Control> onMore)
    {
        Entry = entry;
        _onPrimary = onPrimary;
        _px = px;

        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Dock = DockStyle.Fill;
        Margin = Padding.Empty;
        Padding = new Padding(px(20), px(10), px(16), px(11));
        BackColor = Theme.Window;
        ColumnCount = 4;
        RowCount = 1;
        ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _dot.Size = new Size(px(12), px(12));
        _dot.Margin = new Padding(0, px(5), px(12), 0);
        _dot.Anchor = AnchorStyles.Top | AnchorStyles.Left;

        _name.AutoSize = true;
        _name.Font = Theme.Name;
        _name.ForeColor = Theme.Text;
        _name.Margin = Padding.Empty;
        _name.UseMnemonic = false;

        // The person's own caption, on the name's line; cut short with "..." when space runs out.
        _caption.AutoSize = false;
        _caption.AutoEllipsis = true;
        _caption.Font = Theme.Caption;
        _caption.ForeColor = Theme.Accent;
        _caption.Margin = new Padding(px(8), 0, 0, 0);
        _caption.UseMnemonic = false;
        _caption.Visible = false;

        _detail.AutoSize = true;
        _detail.ForeColor = Theme.Muted;
        _detail.Margin = new Padding(0, px(2), 0, 0);
        _detail.UseMnemonic = false;

        var nameLine = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = Padding.Empty,
            BackColor = Theme.Window,
        };
        nameLine.Controls.Add(_name);
        nameLine.Controls.Add(_caption);

        var text = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            BackColor = Theme.Window,
        };
        text.Controls.Add(nameLine);
        text.Controls.Add(_detail);

        _primary.AutoSize = true;
        _primary.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _primary.MinimumSize = new Size(px(104), px(30));
        _primary.Padding = new Padding(px(8), 0, px(8), 0);
        _primary.Anchor = AnchorStyles.Right;
        _primary.Margin = new Padding(px(8), 0, 0, 0);
        _primary.UseVisualStyleBackColor = true;
        _primary.Click += (_, _) => _onPrimary(this);

        _more.Text = "...";
        _more.Size = new Size(px(34), px(30));
        _more.Anchor = AnchorStyles.Right;
        _more.Margin = new Padding(px(6), 0, 0, 0);
        _more.UseVisualStyleBackColor = true;
        _more.AccessibleName = $"More for {entry.Name}";
        _more.Click += (_, _) => onMore(this, _more);

        Controls.Add(_dot, 0, 0);
        Controls.Add(text, 1, 0);
        Controls.Add(_primary, 2, 0);
        Controls.Add(_more, 3, 0);

        foreach (var control in new Control[] { this, text, nameLine, _name, _caption, _detail, _dot })
        {
            control.DoubleClick += (_, _) =>
            {
                if (_primary.Enabled)
                {
                    _onPrimary(this);
                }
            };
        }

        Show(entry, RowState.Idle);
    }

    public AddressBookEntry Entry { get; private set; }

    public RowState State { get; private set; }

    /// <summary>Shows the entry's latest details and what can be done with it right now.</summary>
    public void Show(AddressBookEntry entry, RowState state)
    {
        Entry = entry;
        State = state;
        _name.Text = entry.Name;
        if (_caption.Text != (entry.Caption ?? string.Empty))
        {
            _caption.Text = entry.Caption ?? string.Empty;
            _caption.Visible = entry.Caption is not null;
            _more.AccessibleName = entry.Caption is null ? $"More for {entry.Name}" : $"More for {entry.Name}, {entry.Caption}";
        }

        FitCaption();

        var where = entry.Address;
        var presence = entry.Presence == Presence.Online ? "Online" : "Offline";
        var floo = entry.HasFloo == false ? "  ·  Floo not found there" : string.Empty;

        switch (state)
        {
            case RowState.Connected:
                _detail.Text = $"{where}  ·  Connected";
                _primary.Text = "Disconnect";
                _primary.Enabled = true;
                _dot.Set(Theme.Accent, hollow: false);
                break;

            case RowState.Connecting:
                _detail.Text = $"{where}  ·  Connecting...";
                _primary.Text = "Cancel";
                _primary.Enabled = true;
                _dot.Set(Theme.Accent, hollow: true);
                break;

            default:
                _detail.Text = $"{where}  ·  {presence}{floo}";
                _primary.Text = "Connect";
                _primary.Enabled = state == RowState.Idle;

                // Solid green: online with Floo answering. Hollow: online, Floo not (yet) seen there.
                _dot.Set(
                    entry.Presence == Presence.Online ? Theme.Online : Theme.Offline,
                    hollow: entry.Presence == Presence.Online && entry.HasFloo != true);
                break;
        }

        _more.Enabled = state is RowState.Idle or RowState.Connected;
    }

    /// <summary>
    /// Keeps the caption within the width the list gives the row, so a long caption is cut
    /// short (its full text in a tooltip) rather than pushing the buttons out of sight.
    /// </summary>
    public void FitWidth(int listWidth)
    {
        _listWidth = listWidth;
        FitCaption();
    }

    private void FitCaption()
    {
        if (_listWidth <= 0 || !_caption.Visible)
        {
            return;
        }

        var used = Padding.Horizontal
                   + _dot.Width + _dot.Margin.Horizontal
                   + _name.PreferredWidth + _name.Margin.Horizontal
                   + _caption.Margin.Horizontal
                   + Math.Max(_primary.PreferredSize.Width, _primary.MinimumSize.Width) + _primary.Margin.Horizontal
                   + _more.Width + _more.Margin.Horizontal
                   + _px(8);
        var room = Math.Max(_px(40), _listWidth - used);
        var whole = TextRenderer.MeasureText(_caption.Text, _caption.Font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        var size = new Size(Math.Min(whole.Width + _px(2), room), whole.Height);
        if (_caption.Size != size)
        {
            _caption.Size = size;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(Theme.Line);
        e.Graphics.DrawLine(pen, Padding.Left, Height - 1, Width, Height - 1);
    }

    protected override void OnResize(EventArgs eventargs)
    {
        base.OnResize(eventargs);
        Invalidate();
    }
}
