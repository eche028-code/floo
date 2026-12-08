using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using Floo.Core.Net;
using Floo.Core.Security;
using Floo.Core.Wire;
using Floo.Remote;
using WinFormsTimer = System.Windows.Forms.Timer;

namespace Floo.App;

/// <summary>
/// The window that opens when you start Floo: your Windows PCs on Tailscale that this one may
/// connect to, whether each is online and runs Floo, and the way into the admin panel.
///
/// Floo connects to one PC at a time. While a session is open its row says so, and choosing
/// another PC offers to switch. The rule holds across signed-in users too: two users' Floo
/// windows on the same PC cannot both have a session open.
/// </summary>
internal sealed partial class AddressBookForm : Form
{
    private const int RefreshSeconds = 15;
    private static readonly TimeSpan ProbeEvery = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    private readonly Func<CancellationToken, Task<TailnetSnapshot?>> _readTailnet;
    private readonly Dictionary<string, bool> _hasFloo = [];
    private readonly Dictionary<string, DateTime> _probedAt = [];
    private readonly Label _thisPc = new();
    private readonly TableLayoutPanel _banner = new();
    private readonly Label _bannerText = new();
    private readonly FlowLayoutPanel _bannerActions = new();
    private readonly Panel _list = new();
    private readonly TableLayoutPanel _stack = new();
    private readonly List<Label> _wrapping = [];
    private readonly List<PcRow> _rows = [];
    private readonly WinFormsTimer _refreshTimer = new() { Interval = RefreshSeconds * 1000 };
    private readonly ToolTip _tips = new();
    private readonly PcCaptions _captions = PcCaptions.Open(Floo.Core.AppPaths.DataDirectory("viewer"));

    private AddressBookView? _view;
    private TailnetSnapshot? _tailnet;
    private AccessView? _access;
    private string _layoutKey = string.Empty;
    private bool _refreshing;
    private bool _probing;
    private DateTime _lastRefresh;

    // The one session this PC may have open, and the one attempt that may be under way.
    private OutgoingSessionLock? _sessionLock;
    private CancellationTokenSource? _connecting;
    private string? _connectingKey;
    private RemoteConnection? _connection;
    private ViewerForm? _window;
    private string? _connectedKey;
    private TaskCompletionSource? _windowClosed;

    public AddressBookForm(Func<CancellationToken, Task<TailnetSnapshot?>> readTailnet)
    {
        _readTailnet = readTailnet;

        Text = "Floo";
        Icon = Theme.AppIcon;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(580, 620);
        MinimumSize = new Size(460, 440);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Theme.Window;
        ForeColor = Theme.Text;

        // Top band: what this is, and which PC you are sitting at.
        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            BackColor = Theme.Band,
            Padding = new Padding(20, 16, 20, 14),
        };
        header.Controls.Add(new Label
        {
            Text = "Your PCs",
            Font = Theme.Title,
            AutoSize = true,
            Margin = Padding.Empty,
        });
        _thisPc.AutoSize = true;
        _thisPc.ForeColor = Theme.Muted;
        _thisPc.Margin = new Padding(0, 4, 0, 0);
        _thisPc.UseMnemonic = false;
        _thisPc.Text = $"This PC: {DeviceNames.Local}";
        _wrapping.Add(_thisPc);
        header.Controls.Add(_thisPc);
        header.Controls.Add(BuildVersionLine());

        // A strip for what just happened: connected, disconnected and why, a failure.
        _banner.Dock = DockStyle.Top;
        _banner.AutoSize = true;
        _banner.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _banner.ColumnCount = 1;
        _banner.Padding = new Padding(20, 10, 20, 8);
        _banner.Visible = false;
        _bannerText.AutoSize = true;
        _bannerText.Margin = Padding.Empty;
        _bannerText.UseMnemonic = false;
        _wrapping.Add(_bannerText);
        _bannerActions.AutoSize = true;
        _bannerActions.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _bannerActions.Margin = new Padding(0, 4, 0, 0);
        _bannerActions.WrapContents = true;
        _banner.Controls.Add(_bannerText);
        _banner.Controls.Add(_bannerActions);

        // The list itself scrolls; the rows stack inside it.
        _list.Dock = DockStyle.Fill;
        _list.AutoScroll = true;
        _list.BackColor = Theme.Window;
        _stack.Dock = DockStyle.Top;
        _stack.AutoSize = true;
        _stack.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _stack.ColumnCount = 1;
        _stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _stack.BackColor = Theme.Window;
        _stack.Padding = new Padding(0, 0, 0, 12);
        _list.Controls.Add(_stack);

        // Bottom band: the admin panel.
        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Theme.Band,
            Padding = new Padding(16, 12, 16, 12),
            WrapContents = true,
        };
        var admin = FooterButton(
            "Admin panel...",
            "Choose which PCs may connect to this one and which this PC may connect to, check for updates, change the password");
        admin.Click += async (_, _) => await OpenAdminPanelAsync();
        footer.Controls.Add(admin);

        BuildUpdateStrip();
        BuildTrayIcon();

        // Docked in reverse order of adding: footer, header, updates, banner, then the list fills the rest.
        Controls.Add(_list);
        Controls.Add(_banner);
        Controls.Add(_updateStrip);
        Controls.Add(header);
        Controls.Add(footer);

        _refreshTimer.Tick += async (_, _) => await RefreshAsync();
        _updateTimer.Tick += async (_, _) => await CheckForUpdatesAsync(asked: false);
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _tray.Visible = true;
        _refreshTimer.Start();
        await RefreshAsync();
        ShowUpdatedNote();
        _updateTimer.Start();
        await CheckForUpdatesAsync(asked: false);
    }

    protected override async void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (_lastRefresh != default && DateTime.UtcNow - _lastRefresh > TimeSpan.FromSeconds(3))
        {
            await RefreshAsync();
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        WrapLabels();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        Render();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // The X, Alt+F4 and the taskbar's Close. Windows shutting down, and another program
        // asking Floo to close, come with other reasons and do close it.
        if (e.CloseReason == CloseReason.UserClosing && !_exiting)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        // When Windows shuts down, waiting for the session to end first would hold that up.
        if (_connection is not null && !_exiting && e.CloseReason != CloseReason.WindowsShutDown)
        {
            e.Cancel = true;
            ExitNow();
            return;
        }

        _connecting?.Cancel();
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _refreshTimer.Stop();
        _tray.Visible = false;
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _refreshTimer.Dispose();
            _updateTimer.Dispose();
            _http.Dispose();
            _tips.Dispose();
            DisposeTrayIcon();
            _sessionLock?.Dispose();
        }

        base.Dispose(disposing);
    }

    // ----- The list -----

    private async Task RefreshAsync()
    {
        if (_refreshing || IsDisposed)
        {
            return;
        }

        _refreshing = true;
        try
        {
            var access = LocalAccess.GetAsync();
            var tailnet = await _readTailnet(CancellationToken.None);
            _access = await access;
            if (IsDisposed)
            {
                return;
            }

            _tailnet = tailnet;
            Rebuild();
            _lastRefresh = DateTime.UtcNow;
            _ = ProbeAsync();
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>Puts the list together again from what is known now, and shows it.</summary>
    private void Rebuild()
    {
        // Without the service (Floo not installed here), nothing limits where this PC connects.
        _view = AddressBook.Build(_tailnet, _access?.Settings ?? new AccessSettings(), _hasFloo, _captions.All);
        Render();
    }

    /// <summary>
    /// Finds out which of the online PCs Floo answers on, each at most once a minute, and
    /// shows it. The check only opens Floo's port and closes it again.
    /// </summary>
    private async Task ProbeAsync()
    {
        if (_probing || _view is not { } view)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var due = view.Pcs
            .Where(e => e.Presence == Presence.Online && (!_probedAt.TryGetValue(e.Key, out var at) || now - at > ProbeEvery))
            .ToList();
        if (due.Count == 0)
        {
            return;
        }

        _probing = true;
        try
        {
            var results = await Task.WhenAll(due.Select(async e =>
                (e.Key, Answers: await FlooProbe.AnswersAsync(e.Device.Address, Protocol.DefaultPort, ProbeTimeout))));
            foreach (var (key, answers) in results)
            {
                _hasFloo[key] = answers;
                _probedAt[key] = DateTime.UtcNow;
            }

            if (!IsDisposed)
            {
                Rebuild();
            }
        }
        finally
        {
            _probing = false;
        }
    }

    private void Render()
    {
        if (_view is not { } view || IsDisposed)
        {
            return;
        }

        _thisPc.Text = _tailnet switch
        {
            null => $"This PC: {ThisPcName}  ·  Tailscale was not found, so Floo cannot tell which PCs are online.",
            { Running: false } => $"This PC: {ThisPcName}  ·  Tailscale is not connected. Start it to reach your other PCs.",
            _ => $"This PC: {ThisPcName}  ·  {view.Self?.Address.ToString() ?? "not found on Tailscale"}",
        };
        _thisPc.ForeColor = _tailnet is { Running: true } ? Theme.Muted : Theme.WarnText;

        var key = string.Join('|', view.Pcs.Select(e => e.Key)) + $"#{view.Hidden}#{view.TailnetKnown}@{DeviceDpi}";
        if (key != _layoutKey)
        {
            Lay(view);
            _layoutKey = key;
        }
        else
        {
            var latest = view.Pcs.ToDictionary(e => e.Key);
            foreach (var row in _rows)
            {
                if (latest.TryGetValue(row.Entry.Key, out var entry))
                {
                    row.Show(entry, row.State);
                }
            }
        }

        UpdateRowStates();
        WrapLabels();
    }

    private void Lay(AddressBookView view)
    {
        _stack.SuspendLayout();
        var old = _stack.Controls.Cast<Control>().ToList();
        _stack.Controls.Clear();
        _stack.RowStyles.Clear();
        _stack.RowCount = 0;
        foreach (var control in old)
        {
            if (control is Label label)
            {
                _wrapping.Remove(label);
            }

            control.Dispose();
        }

        _rows.Clear();

        AddToStack(SectionLabel("YOUR PCS ON TAILSCALE"));
        if (!view.TailnetKnown)
        {
            AddToStack(Note("Floo finds your other PCs through Tailscale. Start Tailscale on this PC to see them."));
        }
        else if (view.Pcs.Count == 0)
        {
            AddToStack(Note(view.Hidden > 0
                ? "This PC's admin panel does not let it connect to any of your PCs."
                : "No other Windows PCs are on your Tailscale network yet."));
        }

        foreach (var entry in view.Pcs)
        {
            AddRow(new PcRow(entry, Px, OnPrimary, ShowMenu));
        }

        if (view.Hidden > 0 && view.Pcs.Count > 0)
        {
            AddToStack(Note(view.Hidden == 1
                ? "1 more of your PCs is not listed: this PC's admin panel does not let it connect to it."
                : $"{view.Hidden} more of your PCs are not listed: this PC's admin panel does not let it connect to them."));
        }

        _stack.ResumeLayout(true);
    }

    private void AddRow(PcRow row)
    {
        _rows.Add(row);
        AddToStack(row);
    }

    private void AddToStack(Control control)
    {
        _stack.RowCount++;
        _stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _stack.Controls.Add(control, 0, _stack.RowCount - 1);
    }

    private Label SectionLabel(string text) => new()
    {
        Text = text,
        Font = Theme.Section,
        ForeColor = Theme.Muted,
        AutoSize = true,
        Margin = new Padding(Px(20), Px(16), 0, Px(4)),
    };

    private Label Note(string text)
    {
        var label = new Label
        {
            Text = text,
            ForeColor = Theme.Muted,
            AutoSize = true,
            Margin = new Padding(Px(20), Px(2), Px(20), Px(8)),
            UseMnemonic = false,
        };
        _wrapping.Add(label);
        return label;
    }

    /// <summary>Labels only wrap within a width they are given.</summary>
    private void WrapLabels()
    {
        var width = Math.Max(Px(200), _list.ClientSize.Width - Px(44));
        foreach (var label in _wrapping)
        {
            if (!label.IsDisposed)
            {
                label.MaximumSize = new Size(width, 0);
            }
        }

        foreach (var row in _rows)
        {
            row.FitWidth(_list.ClientSize.Width);
        }
    }

    private void UpdateRowStates()
    {
        if (IsDisposed)
        {
            return;
        }

        foreach (var row in _rows)
        {
            var key = row.Entry.Key;
            var state = key == _connectedKey ? RowState.Connected
                : key == _connectingKey ? RowState.Connecting
                : _connectingKey is not null ? RowState.Waiting
                : RowState.Idle;
            row.Show(row.Entry, state);
        }
    }

    private void OnPrimary(PcRow row)
    {
        switch (row.State)
        {
            case RowState.Connected:
                _ = DisconnectAsync();
                break;
            case RowState.Connecting:
                _connecting?.Cancel();
                break;
            case RowState.Idle:
                _ = ConnectAsync(row.Entry, viewOnly: false);
                break;
        }
    }

    private void ShowMenu(PcRow row, Control anchor)
    {
        var entry = row.Entry;
        var menu = new ContextMenuStrip();
        if (row.State == RowState.Connected)
        {
            menu.Items.Add("Show its window", null, (_, _) => BringWindowForward());
            menu.Items.Add("Disconnect", null, (_, _) => _ = DisconnectAsync());
        }
        else
        {
            menu.Items.Add("Connect", null, (_, _) => _ = ConnectAsync(entry, viewOnly: false));
            menu.Items.Add("Watch only (no keyboard or mouse)", null, (_, _) => _ = ConnectAsync(entry, viewOnly: true));
        }

        var update = menu.Items.Add($"Update Floo on {entry.Name}", null, (_, _) => _ = UpdateOtherPcAsync(entry));
        update.Enabled = row.State != RowState.Connecting;

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(entry.Caption is null ? "Add caption..." : "Edit caption...", null, (_, _) => EditCaption(entry));
        if (entry.Caption is not null)
        {
            menu.Items.Add("Remove caption", null, (_, _) => SaveCaption(entry, null));
        }

        menu.Closed += (_, _) => BeginInvoke(menu.Dispose);
        menu.Show(anchor, new Point(0, anchor.Height));
    }

    // ----- Captions -----

    private void EditCaption(AddressBookEntry entry)
    {
        using var dialog = new CaptionDialog(entry.Name, entry.Caption);
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            SaveCaption(entry, dialog.Caption);
        }
    }

    private void SaveCaption(AddressBookEntry entry, string? caption)
    {
        try
        {
            _captions.Set(entry.Key, caption);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ShowBanner(BannerKind.Error, $"The caption for {entry.Name} could not be saved: {e.Message}");
            return;
        }

        if (!IsDisposed)
        {
            Rebuild();
        }
    }

    // ----- Connecting, one PC at a time -----

    private async Task ConnectAsync(AddressBookEntry entry, bool viewOnly)
    {
        if (_connectingKey is not null)
        {
            return;
        }

        var host = entry.Host;

        if (_connection is not null)
        {
            if (_connectedKey == entry.Key)
            {
                BringWindowForward();
                return;
            }

            var current = _connection.Session.HostName;
            if (!Ask(
                    $"Switch to {entry.Name}?",
                    $"This PC is connected to {current}. Floo connects to one PC at a time, so {current} will be disconnected.",
                    $"Disconnect and switch"))
            {
                return;
            }

            await DisconnectAsync();
            if (_connection is not null)
            {
                return;
            }
        }

        _sessionLock ??= OutgoingSessionLock.TryTake();
        if (_sessionLock is null)
        {
            ShowBanner(
                BannerKind.Error,
                "This PC already has a connection open in a Floo command window. Floo connects to one PC at a time: close that one first.");
            return;
        }

        HideBanner();
        using var cancel = new CancellationTokenSource();
        _connecting = cancel;
        _connectingKey = entry.Key;
        UpdateRowStates();

        var takeOver = false;
        try
        {
            while (true)
            {
                try
                {
                    var connection = await RemoteConnection.OpenAsync(
                        host, new RemoteOptions { ViewOnly = viewOnly, TakeOver = takeOver }, cancel.Token);
                    if (IsDisposed || _exiting)
                    {
                        await connection.DisposeAsync();
                        return;
                    }

                    Opened(entry, connection);
                    return;
                }
                catch (ConnectException e) when (e.Reason == ConnectFailure.Busy && !takeOver)
                {
                    if (!AskTakeOver(entry.Name, e.InUseBy ?? "another PC"))
                    {
                        return;
                    }

                    takeOver = true;
                }
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            ShowBanner(BannerKind.Info, $"Stopped connecting to {entry.Name}.");
        }
        catch (ConnectException e) when (e.Reason is ConnectFailure.Unreachable or ConnectFailure.TimedOut)
        {
            ShowBanner(BannerKind.Error, entry.Presence == Presence.Offline
                ? $"{e.Message} Tailscale says {entry.Name} is offline: is it switched on and connected to Tailscale?"
                : $"{e.Message} Is Floo installed on {entry.Name}, and is it awake? Floo has to be installed there with FlooInstall.exe.");
        }
        catch (ConnectException e) when (e.Reason == ConnectFailure.VersionMismatch)
        {
            if (e.HostIsOlder)
            {
                ShowBanner(
                    BannerKind.Warning,
                    $"{entry.Name} runs an older Floo than this PC, and the two cannot connect until it is updated.",
                    dismissable: true,
                    ($"Update {entry.Name}", () => _ = UpdateOtherPcAsync(entry)));
            }
            else
            {
                ShowBanner(
                    BannerKind.Warning,
                    $"{entry.Name} runs a newer Floo than this PC. Update this PC to connect to it.",
                    dismissable: true,
                    ("Update this PC", () => _ = CheckThenUpdateAsync()));
            }
        }
        catch (ConnectException e)
        {
            ShowBanner(BannerKind.Error, e.Message);
        }
        catch (Exception e) when (e is IOException or ProtocolException or InvalidDataException or CryptographicException)
        {
            ShowBanner(BannerKind.Error, $"The connection to {entry.Name} failed: {e.Message}");
        }
        finally
        {
            _connecting = null;
            _connectingKey = null;
            if (_connection is null)
            {
                _sessionLock?.Dispose();
                _sessionLock = null;
            }

            UpdateRowStates();
        }
    }

    private void Opened(AddressBookEntry entry, RemoteConnection connection)
    {
        _connection = connection;
        _connectedKey = entry.Key;
        _hasFloo[entry.Key] = true;
        _probedAt[entry.Key] = DateTime.UtcNow;
        _windowClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var window = connection.CreateWindow();
        window.Icon = Icon;
        window.FormClosed += async (_, _) => await ClosedAsync(entry, window, connection);
        _window = window;
        window.Show();

        var what = connection.ViewOnly ? "Watching" : "Connected to";
        var notes = connection.Notes.Count > 0 ? " " + string.Join(' ', connection.Notes) : string.Empty;
        ShowBanner(
            BannerKind.Info,
            $"{what} {connection.Session.HostName}. Close its window or choose Disconnect to end the session.{notes}",
            dismissable: false,
            ("Show its window", BringWindowForward),
            ("Disconnect", () => _ = DisconnectAsync()));
        UpdateRowStates();
    }

    private async Task ClosedAsync(AddressBookEntry entry, ViewerForm window, RemoteConnection connection)
    {
        var reason = window.EndReason;
        try
        {
            await connection.DisposeAsync();
        }
        catch (Exception)
        {
            // Tidying up a connection that is already gone can fail in many small ways. None of
            // them matter here, and none may take the address book down with it.
        }

        _connection = null;
        _window = null;
        _connectedKey = null;
        _sessionLock?.Dispose();
        _sessionLock = null;
        _windowClosed?.TrySetResult();

        if (_exiting)
        {
            Close();
            return;
        }

        if (IsDisposed)
        {
            return;
        }

        if (reason is null)
        {
            HideBanner();
        }
        else
        {
            ShowBanner(BannerKind.Warning, $"Disconnected from {entry.Name}. {reason}");
            BringForward();
        }

        UpdateRowStates();
    }

    private async Task DisconnectAsync()
    {
        if (_window is not { } window || _windowClosed is not { } closed)
        {
            return;
        }

        window.Close();
        await closed.Task;
    }

    private void BringWindowForward()
    {
        if (_window is not { IsDisposed: false } window)
        {
            return;
        }

        window.BringForward();
    }

    private bool AskTakeOver(string host, string inUseBy)
    {
        var takeOver = new TaskDialogButton("Take over");
        var page = new TaskDialogPage
        {
            Caption = "Floo",
            Heading = $"{host} is in use",
            Text = $"{inUseBy} is using {host} right now. A PC can be used from one other PC at a time.\n\n" +
                   $"If you take over, {inUseBy} is disconnected.",
            Icon = TaskDialogIcon.Warning,
            Buttons = { takeOver, TaskDialogButton.Cancel },
            DefaultButton = TaskDialogButton.Cancel,
        };
        return AskWith(page) == takeOver;
    }

    // ----- The admin panel -----

    /// <summary>
    /// Opens the admin panel after the password: the first time, choosing one. The Floo service
    /// checks the password and keeps the settings, so the panel needs Floo installed here.
    /// </summary>
    private async Task OpenAdminPanelAsync()
    {
        while (true)
        {
            var access = await LocalAccess.GetAsync();
            if (IsDisposed || !Visible)
            {
                return;
            }

            if (access is null)
            {
                TaskDialog.ShowDialog(this, new TaskDialogPage
                {
                    Caption = "Floo",
                    Heading = "The admin panel needs Floo installed on this PC",
                    Text = "The Floo service keeps the admin panel's settings and password, and it is not running here. " +
                           "Install Floo on this PC with FlooInstall.exe, then open the admin panel again.",
                    Icon = TaskDialogIcon.Information,
                    Buttons = { TaskDialogButton.OK },
                });
                return;
            }

            string password;
            using (var dialog = new PasswordDialog(access.PasswordSet ? PasswordMode.Enter : PasswordMode.Create))
            {
                var result = dialog.ShowDialog(this);
                if (result == DialogResult.Retry)
                {
                    // An administrator removed a forgotten password: start again, choosing a new one.
                    continue;
                }

                if (result != DialogResult.OK)
                {
                    return;
                }

                password = dialog.Password;
            }

            // Read again now that the password is accepted: another window may have saved in between.
            access = await LocalAccess.GetAsync() ?? access;
            var networkPcs = (_tailnet?.Peers ?? []).Where(p => p.IsNetworkPc).ToList();
            using var panel = new AdminPanelForm(ThisPcName, access.Settings, password, networkPcs);
            var saved = panel.ShowDialog(this) == DialogResult.OK;
            if (saved)
            {
                ShowBanner(BannerKind.Good, "The admin panel's settings are saved. They apply to new connections from now on.");
            }

            await RefreshAsync();
            if (panel.UpdateRequested)
            {
                await CheckThenUpdateAsync();
            }

            return;
        }
    }
    // ----- Banner and questions -----

    private enum BannerKind
    {
        Info,
        Good,
        Warning,
        Error,
    }

    private void ShowBanner(BannerKind kind, string text, bool dismissable = true, params (string Label, Action Act)[] actions)
    {
        if (IsDisposed)
        {
            return;
        }

        (_banner.BackColor, _bannerText.ForeColor) = kind switch
        {
            BannerKind.Good => (Theme.InfoBack, Theme.GoodText),
            BannerKind.Warning => (Theme.WarnBack, Theme.WarnText),
            BannerKind.Error => (Theme.ErrorBack, Theme.ErrorText),
            _ => (Theme.InfoBack, Theme.Text),
        };
        _bannerText.Text = text;

        foreach (Control old in _bannerActions.Controls.Cast<Control>().ToList())
        {
            old.Dispose();
        }

        _bannerActions.Controls.Clear();
        foreach (var (label, act) in actions)
        {
            _bannerActions.Controls.Add(BannerLink(label, act));
        }

        if (dismissable)
        {
            _bannerActions.Controls.Add(BannerLink("Dismiss", HideBanner));
        }

        _banner.Visible = true;
        WrapLabels();
    }

    private LinkLabel BannerLink(string text, Action act)
    {
        var link = new LinkLabel
        {
            Text = text,
            AutoSize = true,
            LinkColor = Theme.Accent,
            ActiveLinkColor = Theme.Accent,
            LinkBehavior = LinkBehavior.HoverUnderline,
            Margin = new Padding(0, 0, Px(16), 0),
        };
        link.LinkClicked += (_, _) => act();
        return link;
    }

    private void HideBanner()
    {
        if (!IsDisposed)
        {
            _banner.Visible = false;
        }
    }

    private bool Ask(string heading, string text, string yes)
    {
        var yesButton = new TaskDialogButton(yes);
        var page = new TaskDialogPage
        {
            Caption = "Floo",
            Heading = heading,
            Text = text,
            Buttons = { yesButton, TaskDialogButton.Cancel },
            DefaultButton = yesButton,
        };
        return AskWith(page) == yesButton;
    }

    /// <summary>Shows a question over this window, bringing it back first if it was put away meanwhile.</summary>
    private TaskDialogButton AskWith(TaskDialogPage page)
    {
        if (!Visible)
        {
            BringForward();
        }

        return TaskDialog.ShowDialog(this, page);
    }

    private Button FooterButton(string text, string tip)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(0, 32),
            Padding = new Padding(10, 0, 10, 0),
            Margin = new Padding(4, 0, 8, 0),
            UseVisualStyleBackColor = true,
        };
        _tips.SetToolTip(button, tip);
        return button;
    }

    /// <summary>This PC's name as Tailscale has it, like every other name in the list; its computer name until Tailscale answers.</summary>
    private string ThisPcName => _tailnet?.Self?.Name ?? DeviceNames.Local;

    private int Px(int logical) => LogicalToDeviceUnits(logical);
}
