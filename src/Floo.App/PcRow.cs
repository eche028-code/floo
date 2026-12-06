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
/// One PC in the address book: a dot for online or offline, its name, where it is, and a
/// button for the main thing to do with it (connect, or pair if it is not paired yet).
/// </summary>
internal sealed class PcRow : TableLayoutPanel
{
    private readonly StatusDot _dot = new();
    private readonly Label _name = new();
    private readonly Label _detail = new();
    private readonly Button _primary = new();
    private readonly Button _more = new();
    private readonly Action<PcRow> _onPrimary;

    public PcRow(AddressBookEntry entry, Func<int, int> px, Action<PcRow> onPrimary, Action<PcRow, Control>? onMore)
    {
        Entry = entry;
        _onPrimary = onPrimary;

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

        _detail.AutoSize = true;
        _detail.ForeColor = Theme.Muted;
        _detail.Margin = new Padding(0, px(2), 0, 0);
        _detail.UseMnemonic = false;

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
        text.Controls.Add(_name);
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
        _more.Visible = onMore is not null;
        if (onMore is not null)
        {
            _more.Click += (_, _) => onMore(this, _more);
        }

        Controls.Add(_dot, 0, 0);
        Controls.Add(text, 1, 0);
        Controls.Add(_primary, 2, 0);
        Controls.Add(_more, 3, 0);

        foreach (var control in new Control[] { this, text, _name, _detail, _dot })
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
        _name.Text = entry.IsThisPc ? $"{entry.Name}  (this PC)" : entry.Name;

        var where = entry.Address ?? "no address";
        var presence = entry.Presence switch
        {
            Presence.Online => "Online",
            Presence.Offline => "Offline",
            _ => "Online status unknown",
        };

        if (!entry.IsPaired)
        {
            _detail.Text = $"{where}  ·  {presence}  ·  not paired yet";
            _primary.Text = "Pair...";
            _primary.Enabled = state != RowState.Waiting;
            _dot.Set(entry.Presence == Presence.Online ? Theme.Online : Theme.Offline, hollow: true);
            return;
        }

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
                _detail.Text = $"{where}  ·  {presence}";
                _primary.Text = entry.IsThisPc ? "Watch" : "Connect";
                _primary.Enabled = state == RowState.Idle;
                _dot.Set(
                    entry.Presence switch
                    {
                        Presence.Online => Theme.Online,
                        _ => Theme.Offline,
                    },
                    hollow: entry.Presence == Presence.Unknown);
                break;
        }

        _more.Enabled = state is RowState.Idle or RowState.Connected;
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
