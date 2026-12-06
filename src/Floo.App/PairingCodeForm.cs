using Floo.Core.Net;
using Floo.Core.Wire;
using WinFormsTimer = System.Windows.Forms.Timer;

namespace Floo.App;

/// <summary>
/// Lets one other PC pair with this one: shows the one-time code the other PC needs, and
/// waits until it has been used, has expired, or the window is closed (which ends pairing).
/// When Floo runs as the installed service, this needs administrator rights; the address book
/// then opens this window in its own copy of Floo, through the Windows prompt.
/// </summary>
internal sealed class PairingCodeForm : Form
{
    private readonly Label _steps = new();
    private readonly TextBox _code = new();
    private readonly Label _expiry = new();
    private readonly Label _status = new();
    private readonly Button _copy = new();
    private readonly Button _close = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly WinFormsTimer _countdown = new() { Interval = 1000 };
    private PairingOffer? _offer;

    public PairingCodeForm()
    {
        Text = "Let another PC connect - Floo";
        Icon = Theme.AppIcon;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = Theme.Window;

        var layout = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            Padding = new Padding(24, 20, 24, 16),
            Dock = DockStyle.Fill,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 440));

        layout.Controls.Add(new Label
        {
            Text = $"Let another PC connect to {DeviceNames.Local}",
            Font = Theme.Heading,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 8),
            UseMnemonic = false,
        });

        _steps.AutoSize = true;
        _steps.MaximumSize = new Size(440, 0);
        _steps.ForeColor = Theme.Text;
        _steps.Margin = new Padding(0, 0, 0, 12);
        _steps.UseMnemonic = false;
        _steps.Text = "Opening pairing...";
        layout.Controls.Add(_steps);

        _code.ReadOnly = true;
        _code.BorderStyle = BorderStyle.None;
        _code.Font = Theme.Code;
        _code.TextAlign = HorizontalAlignment.Center;
        _code.BackColor = Theme.Band;
        _code.Dock = DockStyle.Fill;
        _code.Margin = new Padding(0, 0, 0, 8);
        _code.AccessibleName = "Pairing code";
        _code.TabStop = false;
        layout.Controls.Add(_code);

        _expiry.AutoSize = true;
        _expiry.ForeColor = Theme.Muted;
        _expiry.Margin = new Padding(0, 0, 0, 6);
        layout.Controls.Add(_expiry);

        _status.AutoSize = true;
        _status.MaximumSize = new Size(440, 0);
        _status.Margin = new Padding(0, 6, 0, 12);
        _status.UseMnemonic = false;
        layout.Controls.Add(_status);

        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
        };
        _close.Text = "Cancel";
        _copy.Text = "Copy code";
        _copy.Enabled = false;
        foreach (var button in new[] { _close, _copy })
        {
            button.AutoSize = true;
            button.MinimumSize = new Size(96, 30);
            button.Margin = new Padding(8, 0, 0, 0);
            button.UseVisualStyleBackColor = true;
            buttons.Controls.Add(button);
        }

        layout.Controls.Add(buttons);
        Controls.Add(layout);

        CancelButton = _close;
        _close.Click += (_, _) => Close();
        _copy.Click += (_, _) =>
        {
            if (_offer is not null)
            {
                Clipboard.SetText(_offer.Code);
                _copy.Text = "Copied";
            }
        };
        _countdown.Tick += (_, _) => ShowTimeLeft();
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _status.Text = "Waiting for the other PC...";
        _status.ForeColor = Theme.Muted;
        try
        {
            var paired = await LocalHost.PairAsync(offer => BeginInvoke(() => ShowOffer(offer)), _stop.Token);
            Finish(paired);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // The window was closed, which closes pairing.
        }
        catch (LocalHostException ex)
        {
            if (!IsDisposed)
            {
                _steps.Text = "Pairing could not be opened.";
                _status.Text = ex.Message;
                _status.ForeColor = Theme.ErrorText;
                _close.Text = "Close";
            }
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _countdown.Stop();
        _stop.Cancel();
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _countdown.Dispose();
            _stop.Dispose();
        }

        base.Dispose(disposing);
    }

    private void ShowOffer(PairingOffer offer)
    {
        if (IsDisposed)
        {
            return;
        }

        _offer = offer;
        var where = offer.Port == Protocol.DefaultPort ? offer.Address : $"{offer.Address}:{offer.Port}";
        _steps.Text = $"On the other PC, open Floo and choose \"Add a PC\". Pick {DeviceNames.Local} ({where}) and type this code:";
        _code.Text = offer.Code;
        _copy.Enabled = true;
        ShowTimeLeft();
        _countdown.Start();
    }

    private void ShowTimeLeft()
    {
        if (_offer is null)
        {
            return;
        }

        var left = _offer.ExpiresAt - DateTimeOffset.Now;
        _expiry.Text = left > TimeSpan.Zero
            ? $"The code works once, and only for the next {(int)left.TotalMinutes}:{left.Seconds:00}."
            : "The code has expired.";
    }

    private void Finish(string? paired)
    {
        if (IsDisposed)
        {
            return;
        }

        _countdown.Stop();
        _copy.Enabled = false;
        _close.Text = "Done";
        if (paired is not null)
        {
            _code.ForeColor = Theme.Muted;
            _expiry.Text = "The code has been used and no longer works.";
            _status.Text = $"Paired with {paired}. It can now connect to this PC. " +
                           $"For this PC to connect to {paired} as well, choose \"Let another PC connect to this one\" " +
                           "on it and \"Add a PC\" here.";
            _status.ForeColor = Theme.GoodText;
        }
        else
        {
            _code.Text = string.Empty;
            _expiry.Text = string.Empty;
            _status.Text = "The code expired without being used. Close this window and open it again for a new code.";
            _status.ForeColor = Theme.WarnText;
        }
    }
}
