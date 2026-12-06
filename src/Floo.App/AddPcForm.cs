using System.Security.Cryptography;
using Floo.Core;
using Floo.Core.Net;
using Floo.Core.Security;
using Floo.Core.Wire;

namespace Floo.App;

/// <summary>
/// Pairs this PC with another one, so that this one can connect to it. The other PC shows a
/// one-time code; this dialog takes the code and which PC it came from.
/// </summary>
internal sealed class AddPcForm : Form
{
    private readonly TrustStore _hosts;
    private readonly ComboBox _pc = new();
    private readonly TextBox _code = new();
    private readonly Label _status = new();
    private readonly Button _pair = new();
    private readonly Button _cancel = new();
    private CancellationTokenSource? _pairing;

    public AddPcForm(TrustStore hosts, IReadOnlyList<TailnetDevice> devices, TailnetDevice? preset)
    {
        _hosts = hosts;

        Text = "Add a PC";
        Icon = Theme.AppIcon;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = Theme.Window;

        var layout = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            Padding = new Padding(20, 18, 20, 16),
            Dock = DockStyle.Fill,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 330));

        var heading = new Label
        {
            Text = "Connect to another PC",
            Font = Theme.Heading,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 6),
        };
        layout.Controls.Add(heading, 0, 0);
        layout.SetColumnSpan(heading, 2);

        var steps = new Label
        {
            Text = "On the other PC, open Floo and choose \"Let another PC connect to this one\". " +
                   "It shows a code. Pick that PC here and type the code.",
            AutoSize = true,
            MaximumSize = new Size(420, 0),
            ForeColor = Theme.Muted,
            Margin = new Padding(0, 0, 0, 14),
        };
        layout.Controls.Add(steps, 0, 1);
        layout.SetColumnSpan(steps, 2);

        layout.Controls.Add(FieldLabel("&PC:"), 0, 2);
        _pc.DropDownStyle = ComboBoxStyle.DropDown;
        _pc.Dock = DockStyle.Fill;
        _pc.Margin = new Padding(0, 0, 0, 10);
        _pc.AccessibleName = "The other PC's name or address";
        foreach (var device in devices.OrderByDescending(d => d.Online).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            var item = new DeviceItem(device);
            _pc.Items.Add(item);
            if (preset is not null && device.Address.Equals(preset.Address))
            {
                _pc.SelectedItem = item;
            }
        }

        layout.Controls.Add(_pc, 1, 2);

        layout.Controls.Add(FieldLabel("&Code:"), 0, 3);
        _code.Dock = DockStyle.Fill;
        _code.Font = Theme.CodeInput;
        _code.CharacterCasing = CharacterCasing.Upper;
        _code.PlaceholderText = "XXXX-XXXX-XXXX-XXXX-XXXX-XXXX";
        _code.Margin = new Padding(0, 0, 0, 6);
        _code.AccessibleName = "Pairing code";
        layout.Controls.Add(_code, 1, 3);

        _status.AutoSize = true;
        _status.MaximumSize = new Size(420, 0);
        _status.Margin = new Padding(0, 6, 0, 8);
        _status.UseMnemonic = false;
        layout.Controls.Add(_status, 0, 4);
        layout.SetColumnSpan(_status, 2);

        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 6, 0, 0),
        };
        _cancel.Text = "Cancel";
        _pair.Text = "Pair";
        foreach (var button in new[] { _cancel, _pair })
        {
            button.AutoSize = true;
            button.MinimumSize = new Size(88, 30);
            button.Margin = new Padding(8, 0, 0, 0);
            button.UseVisualStyleBackColor = true;
            buttons.Controls.Add(button);
        }

        layout.Controls.Add(buttons, 0, 5);
        layout.SetColumnSpan(buttons, 2);
        Controls.Add(layout);

        AcceptButton = _pair;
        CancelButton = _cancel;
        _pair.Click += async (_, _) => await PairAsync();
        _cancel.Click += (_, _) =>
        {
            if (_pairing is not null)
            {
                _pairing.Cancel();
                return;
            }

            DialogResult = DialogResult.Cancel;
        };
    }

    /// <summary>The name of the PC that was paired, once pairing has worked.</summary>
    public string? PairedName { get; private set; }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (_pc.SelectedItem is not null)
        {
            _code.Focus();
        }
        else
        {
            _pc.Focus();
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _pairing?.Cancel();
        base.OnFormClosing(e);
    }

    private async Task PairAsync()
    {
        if (_pairing is not null)
        {
            return;
        }

        if (!TryReadTarget(out var address, out var port, out var shownAs))
        {
            Say("Pick the other PC, or type its Tailscale address.", Theme.ErrorText);
            _pc.Focus();
            return;
        }

        if (!PairingCode.TryParse(_code.Text, out _))
        {
            Say("That is not a pairing code. It is 24 letters and digits, shown on the other PC.", Theme.ErrorText);
            _code.Focus();
            return;
        }

        using var pairing = new CancellationTokenSource();
        _pairing = pairing;
        SetBusy(true);
        Say($"Pairing with {shownAs}...", Theme.Muted);
        try
        {
            using var identity = await Task.Run(() => DeviceIdentity.LoadOrCreate(AppPaths.DataDirectory("viewer"), "viewer"));
            var host = await ViewerClient.PairAsync(
                identity, _hosts, DeviceNames.Local, address, port, _code.Text, pairing.Token);
            PairedName = host.Name;
            DialogResult = DialogResult.OK;
        }
        catch (OperationCanceledException) when (pairing.IsCancellationRequested)
        {
            Say("Stopped.", Theme.Muted);
        }
        catch (ConnectException e)
        {
            Say(e.Message, Theme.ErrorText);
        }
        catch (Exception e) when (e is IOException or ProtocolException or InvalidDataException or CryptographicException)
        {
            Say($"Pairing failed: {e.Message}", Theme.ErrorText);
        }
        finally
        {
            _pairing = null;
            if (!IsDisposed)
            {
                SetBusy(false);
            }
        }
    }

    private bool TryReadTarget(out string address, out int port, out string shownAs)
    {
        port = Protocol.DefaultPort;
        if (_pc.SelectedItem is DeviceItem item && _pc.Text == item.ToString())
        {
            address = item.Device.Address.ToString();
            shownAs = item.Device.Name;
            return true;
        }

        var text = _pc.Text.Trim();
        address = text;
        shownAs = text;
        var colon = text.LastIndexOf(':');
        if (colon > 0 && text.IndexOf(':') == colon && int.TryParse(text[(colon + 1)..], out var typedPort) && typedPort is > 0 and < 65536)
        {
            address = text[..colon];
            port = typedPort;
        }

        return address.Length > 0;
    }

    private void SetBusy(bool busy)
    {
        _pc.Enabled = !busy;
        _code.Enabled = !busy;
        _pair.Enabled = !busy;
        _cancel.Text = busy ? "Stop" : "Cancel";
        UseWaitCursor = busy;
    }

    private void Say(string text, Color colour)
    {
        if (IsDisposed)
        {
            return;
        }

        _status.Text = text;
        _status.ForeColor = colour;
    }

    private static Label FieldLabel(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        Margin = new Padding(0, 0, 12, 10),
    };

    private sealed class DeviceItem(TailnetDevice device)
    {
        public TailnetDevice Device { get; } = device;

        public override string ToString() =>
            $"{Device.Name}  ({Device.Address}){(Device.Online ? string.Empty : "  - offline")}";
    }
}
