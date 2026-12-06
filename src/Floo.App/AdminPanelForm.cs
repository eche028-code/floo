using System.ComponentModel;
using Floo.Core;
using Floo.Core.Net;
using Floo.Core.Security;
using Floo.Core.Update;
using Floo.Core.Wire;

namespace Floo.App;

/// <summary>
/// The admin panel, opened with the admin password. It sets, for this PC:
/// 1. whether every PC on the Tailscale network may connect to it, or only those ticked;
/// 2. whether it may connect to every PC on the network, or only to those ticked;
/// 3. checks for a newer Floo;
/// 4. changes the password.
/// Nothing changes until Save, and then only through the Floo service, which checks the password again.
/// </summary>
internal sealed class AdminPanelForm : Form
{
    private readonly string _thisPc;
    private string _password;
    private readonly AccessChoice _incoming;
    private readonly AccessChoice _outgoing;
    private readonly Label _updateText = new();
    private readonly Button _checkButton = new();
    private readonly Button _updateButton = new();
    private readonly Button _save = new();
    private readonly HttpClient _http = Updater.CreateHttpClient();
    private bool _busy;

    /// <param name="thisPc">This PC's name, as the address book shows it.</param>
    /// <param name="settings">The settings as the service has them now.</param>
    /// <param name="password">The admin password, already accepted by the service.</param>
    /// <param name="networkPcs">The Windows PCs on the Tailscale network, other than this one.</param>
    public AdminPanelForm(string thisPc, AccessSettings settings, string password, IReadOnlyList<TailnetDevice> networkPcs)
    {
        _thisPc = thisPc;
        _password = password;
        Text = "Floo admin panel";
        Icon = Theme.AppIcon;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(560, 800);
        MinimumSize = new Size(480, 520);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        BackColor = Theme.Window;
        ForeColor = Theme.Text;

        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            BackColor = Theme.Band,
            Padding = new Padding(20, 16, 20, 14),
        };
        header.Controls.Add(new Label { Text = "Admin panel", Font = Theme.Title, AutoSize = true, Margin = Padding.Empty });
        header.Controls.Add(new Label
        {
            Text = $"Settings for this PC, {_thisPc}.",
            ForeColor = Theme.Muted,
            AutoSize = true,
            Margin = new Padding(0, 4, 0, 0),
            UseMnemonic = false,
        });

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            Padding = new Padding(20, 4, 20, 16),
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        _incoming = new AccessChoice(
            "1. OTHER PCS CONNECTING TO THIS ONE",
            "Let every PC on my Tailscale network connect to this one",
            "Only the PCs ticked below",
            settings.IncomingFromAll,
            settings.IncomingAllowed,
            networkPcs);
        _outgoing = new AccessChoice(
            "2. THIS PC CONNECTING TO OTHERS",
            "Let this PC connect to every PC on my Tailscale network",
            "Only to the PCs ticked below",
            settings.OutgoingToAll,
            settings.OutgoingAllowed,
            networkPcs);
        body.Controls.Add(_incoming);
        body.Controls.Add(_outgoing);
        body.Controls.Add(Note(
            "\"PCs on my Tailscale network\" means your own Windows PCs. Phones, Linux gateways, devices shared with you " +
            "from someone else's network, and devices that route other machines' traffic never count. Each PC keeps its own " +
            "settings: change the other side on that PC."));

        body.Controls.Add(SectionLabel("3. UPDATES"));
        _updateText.Text = $"This PC has Floo {AppInfo.Version}.";
        _updateText.AutoSize = true;
        _updateText.MaximumSize = new Size(480, 0);
        _updateText.Margin = new Padding(0, 0, 0, 6);
        _updateText.UseMnemonic = false;
        body.Controls.Add(_updateText);
        var updateButtons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty };
        Style(_checkButton, "Check for updates");
        _checkButton.Click += async (_, _) => await CheckForUpdatesAsync();
        Style(_updateButton, "Update...");
        _updateButton.Visible = false;
        _updateButton.Click += (_, _) =>
        {
            UpdateRequested = true;
            DialogResult = DialogResult.Cancel;
            Close();
        };
        updateButtons.Controls.Add(_checkButton);
        updateButtons.Controls.Add(_updateButton);
        body.Controls.Add(updateButtons);

        body.Controls.Add(SectionLabel("4. PASSWORD"));
        var change = new Button();
        Style(change, "Change password...");
        change.Click += (_, _) => ChangePassword();
        body.Controls.Add(change);

        var scroller = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Window };
        scroller.Controls.Add(body);

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            BackColor = Theme.Band,
            Padding = new Padding(16, 12, 16, 12),
        };
        var cancel = new Button { DialogResult = DialogResult.Cancel };
        Style(cancel, "Cancel");
        Style(_save, "Save");
        _save.Click += async (_, _) => await SaveAsync();
        footer.Controls.Add(cancel);
        footer.Controls.Add(_save);
        CancelButton = cancel;

        Controls.Add(scroller);
        Controls.Add(header);
        Controls.Add(footer);
    }

    /// <summary>True when the person chose to update Floo from the panel; the address book does it once the panel has closed.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool UpdateRequested { get; private set; }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        e.Cancel = _busy;
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _http.Dispose();
        }

        base.Dispose(disposing);
    }

    private async Task SaveAsync()
    {
        var settings = new AccessSettings
        {
            IncomingFromAll = _incoming.All,
            IncomingAllowed = _incoming.Ticked,
            OutgoingToAll = _outgoing.All,
            OutgoingAllowed = _outgoing.Ticked,
        };

        var warnings = new List<string>();
        if (!settings.IncomingFromAll && settings.IncomingAllowed.Count == 0)
        {
            warnings.Add("No PC will be able to connect to this one.");
        }

        if (!settings.OutgoingToAll && settings.OutgoingAllowed.Count == 0)
        {
            warnings.Add("This PC will not be able to connect to any other PC.");
        }

        if (warnings.Count > 0 && !Confirm("Save anyway?", string.Join("\n", warnings), "Save"))
        {
            return;
        }

        _busy = true;
        UseWaitCursor = true;
        _save.Enabled = false;
        var reply = await LocalAccess.SaveAsync(_password, settings);
        _busy = false;
        UseWaitCursor = false;
        _save.Enabled = true;
        if (IsDisposed)
        {
            return;
        }

        if (!reply.Ok)
        {
            TaskDialog.ShowDialog(this, new TaskDialogPage
            {
                Caption = "Floo",
                Heading = "The settings were not saved",
                Text = reply.Error ?? "The Floo service refused.",
                Icon = TaskDialogIcon.Error,
                Buttons = { TaskDialogButton.OK },
            });
            return;
        }

        DialogResult = DialogResult.OK;
        Close();
    }

    private void ChangePassword()
    {
        using var dialog = new PasswordDialog(PasswordMode.Change);
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _password = dialog.Password;
            TaskDialog.ShowDialog(this, new TaskDialogPage
            {
                Caption = "Floo",
                Heading = "Password changed",
                Text = "Use the new password from now on to open the admin panel on this PC.",
                Buttons = { TaskDialogButton.OK },
            });
        }
    }

    private async Task CheckForUpdatesAsync()
    {
        _checkButton.Enabled = false;
        _updateButton.Visible = false;
        _updateText.ForeColor = Theme.Text;
        _updateText.Text = "Checking GitHub for a newer Floo...";
        try
        {
            var release = await Updater.ForGitHub(_http).GetLatestAsync(CancellationToken.None);
            if (IsDisposed)
            {
                return;
            }

            if (FlooVersion.IsNewer(release.Version, AppInfo.Version))
            {
                _updateText.Text = $"Floo {release.Version} is available. This PC has {AppInfo.Version}. " +
                                   "Update closes this panel and installs it, with the choice to update your other PCs too.";
                _updateButton.Visible = true;
            }
            else
            {
                _updateText.ForeColor = Theme.GoodText;
                _updateText.Text = $"Floo is up to date: this PC has {AppInfo.Version}, the newest release.";
            }
        }
        catch (UpdateException e)
        {
            if (!IsDisposed)
            {
                _updateText.ForeColor = Theme.ErrorText;
                _updateText.Text = $"Could not check for updates. {e.Message}";
            }
        }
        finally
        {
            if (!IsDisposed)
            {
                _checkButton.Enabled = true;
            }
        }
    }

    private bool Confirm(string heading, string text, string yes)
    {
        var yesButton = new TaskDialogButton(yes);
        var page = new TaskDialogPage
        {
            Caption = "Floo",
            Heading = heading,
            Text = text,
            Icon = TaskDialogIcon.Warning,
            Buttons = { yesButton, TaskDialogButton.Cancel },
            DefaultButton = TaskDialogButton.Cancel,
        };
        return TaskDialog.ShowDialog(this, page) == yesButton;
    }

    private static Label SectionLabel(string text) => new()
    {
        Text = text,
        Font = Theme.Section,
        ForeColor = Theme.Muted,
        AutoSize = true,
        Margin = new Padding(0, 18, 0, 6),
    };

    private static Label Note(string text) => new()
    {
        Text = text,
        ForeColor = Theme.Muted,
        AutoSize = true,
        MaximumSize = new Size(500, 0),
        Margin = new Padding(0, 10, 0, 0),
        UseMnemonic = false,
    };

    private static void Style(Button button, string text)
    {
        button.Text = text;
        button.AutoSize = true;
        button.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        button.MinimumSize = new Size(96, 30);
        button.Padding = new Padding(8, 0, 8, 0);
        button.Margin = new Padding(0, 0, 8, 0);
        button.UseVisualStyleBackColor = true;
    }

    /// <summary>One yes/no setting with its list of PCs to tick when the answer is no.</summary>
    private sealed class AccessChoice : TableLayoutPanel
    {
        private readonly RadioButton _all = new();
        private readonly RadioButton _some = new();
        private readonly CheckedListBox _list = new();

        public AccessChoice(
            string title,
            string allText,
            string someText,
            bool all,
            IReadOnlyList<AllowedPc> allowed,
            IReadOnlyList<TailnetDevice> networkPcs)
        {
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            ColumnCount = 1;
            Dock = DockStyle.Fill;
            Margin = Padding.Empty;
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            Controls.Add(SectionLabel(title));

            _all.Text = $"Yes. {allText}";
            _some.Text = $"No. {someText}";
            foreach (var radio in new[] { _all, _some })
            {
                radio.AutoSize = true;
                radio.Margin = new Padding(0, 2, 0, 2);
                radio.UseMnemonic = false;
                radio.CheckedChanged += (_, _) => _list.Enabled = _some.Checked;
                Controls.Add(radio);
            }

            _list.CheckOnClick = true;
            _list.IntegralHeight = false;
            _list.Height = 130;
            _list.Dock = DockStyle.Fill;
            _list.Margin = new Padding(22, 4, 0, 0);
            _list.BorderStyle = BorderStyle.FixedSingle;

            var ticked = allowed.Select(pc => pc.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var device in networkPcs.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
            {
                var choice = new PcChoice(device.Id, device.Name, $"{device.Address}  ·  {(device.Online ? "online" : "offline")}");
                _list.Items.Add(choice, ticked.Remove(device.Id));
            }

            // PCs ticked earlier that Tailscale no longer lists: kept, unless unticked.
            foreach (var gone in allowed.Where(pc => ticked.Contains(pc.Id)))
            {
                _list.Items.Add(new PcChoice(gone.Id, gone.Name, "not on the network now"), true);
            }

            Controls.Add(_list);

            (all ? _all : _some).Checked = true;
            _list.Enabled = !all;
        }

        public bool All => _all.Checked;

        public AllowedPc[] Ticked => _list.CheckedItems.Cast<PcChoice>().Select(c => new AllowedPc(c.Id, c.Name)).ToArray();

        private sealed record PcChoice(string Id, string Name, string Detail)
        {
            public override string ToString() => $"{Name}    ({Detail})";
        }
    }
}
