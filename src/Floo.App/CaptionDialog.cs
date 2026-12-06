using System.ComponentModel;
using Floo.Core.Net;

namespace Floo.App;

/// <summary>
/// Asks for a PC's caption: a short note of the person's own, shown next to its name in the
/// address book. Closes with <see cref="DialogResult.OK"/> and the new caption, which is null
/// when the box was left empty.
/// </summary>
internal sealed class CaptionDialog : Form
{
    private readonly TextBox _box = new();

    public CaptionDialog(string pcName, string? caption)
    {
        Text = "Floo";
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
        ForeColor = Theme.Text;

        var layout = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            Padding = new Padding(24, 20, 24, 16),
            Dock = DockStyle.Fill,
        };

        layout.Controls.Add(new Label
        {
            Text = $"Caption for {pcName}",
            Font = Theme.Heading,
            AutoSize = true,
            UseMnemonic = false,
            Margin = new Padding(0, 0, 0, 6),
        });
        layout.Controls.Add(new Label
        {
            Text = "A note shown next to the name in your list, such as where the PC is or who uses it. " +
                   "It is kept on this PC, for your Windows account only. Leave it empty to remove it.",
            ForeColor = Theme.Muted,
            AutoSize = true,
            MaximumSize = new Size(380, 0),
            Margin = new Padding(0, 0, 0, 10),
        });

        _box.Text = caption ?? string.Empty;
        _box.MaxLength = PcCaptions.MaxLength;
        _box.Width = 380;
        _box.Margin = new Padding(0, 0, 0, 0);
        _box.AccessibleName = $"Caption for {pcName}";
        layout.Controls.Add(_box);

        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 16, 0, 0),
        };
        var save = new Button { Text = "Save", DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
        foreach (var button in new[] { cancel, save })
        {
            button.AutoSize = true;
            button.MinimumSize = new Size(88, 30);
            button.Margin = new Padding(8, 0, 0, 0);
            button.UseVisualStyleBackColor = true;
            buttons.Controls.Add(button);
        }

        layout.Controls.Add(buttons);
        Controls.Add(layout);
        AcceptButton = save;
        CancelButton = cancel;
    }

    /// <summary>The caption as typed, tidied; null when there is none.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string? Caption => PcCaptions.Tidy(_box.Text);

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _box.Focus();
        _box.SelectAll();
    }
}
