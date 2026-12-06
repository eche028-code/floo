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
/// The window that opens when you start Floo: the PCs this one can connect to, whether each
/// is online, and the way to pair with more.
///
/// Floo connects to one PC at a time. While a session is open its row says so, and choosing
/// another PC offers to switch. The same rule holds across programs: a "floo-viewer connect"
/// in a command window and this window cannot both have a session open.
/// </summary>
internal sealed partial class AddressBookForm : Form
{
    private const int RefreshSeconds = 15;

    private readonly TrustStore _hosts;
    private readonly Func<CancellationToken, Task<TailnetSnapshot?>> _readTailnet;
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

    private AddressBookView? _view;
    private TailnetSnapshot? _tailnet;
    private string _layoutKey = string.Empty;
    private bool _showOthers;
    private bool _othersToggled;
    private bool _refreshing;
    private DateTime _lastRefresh;

    // The one session this PC may have open, and the one attempt that may be under way.
    private OutgoingSessionLock? _sessionLock;
    private CancellationTokenSource? _connecting;
    private string? _connectingKey;
    private RemoteConnection? _connection;
    private ViewerForm? _window;
    private string? _connectedKey;
    private TaskCompletionSource? _windowClosed;
    private bool _closeWhenDisconnected;

    public AddressBookForm(TrustStore hosts, Func<CancellationToken, Task<TailnetSnapshot?>> readTailnet)
    {
        _hosts = hosts;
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

        // Bottom band: pairing, both ways.
        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Theme.Band,
            Padding = new Padding(16, 12, 16, 12),
            WrapContents = true,
        };
        var add = FooterButton("Add a PC...", "Pair with another PC so that this one can connect to it");
        add.Click += (_, _) => OpenAddPc(null);
        var share = FooterButton("Let another PC connect to this one...", "Show a one-time code that lets another PC connect to this one");
        share.Click += async (_, _) => await LetAnotherPcConnectAsync();
        footer.Controls.Add(add);
        footer.Controls.Add(share);

        BuildUpdateStrip();

        // Docked in reverse order of adding: footer, header, updates, banner, then the list fills the rest.
        Controls.Add(_list);
        Controls.Add(_banner);
        Controls.Add(_updateStrip);
        Controls.Add(header);
        Controls.Add(footer);

        _refreshTimer.Tick += async (_, _) => await RefreshAsync();
        _updateTimer.Tick += async (_, _) => await CheckForUpdatesAsync(asked: false);
    }

    /// <summary>Brings this window to the front, for when Floo is started a second time.</summary>
    public void BringForward()
    {
        if (WindowState == FormWindowState.Minimized)
        {
            WindowState = FormWindowState.Normal;
        }

        Show();
        Activate();
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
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
        if (_connection is not null && !_closeWhenDisconnected)
        {
            e.Cancel = true;
            if (e.CloseReason == CloseReason.UserClosing &&
                !Ask(
                    $"Disconnect from {_connection.Session.HostName}?",
                    $"Closing Floo also closes the connection to {_connection.Session.HostName}.",
                    "Disconnect and close"))
            {
                return;
            }

            _closeWhenDisconnected = true;
            _ = DisconnectAsync();
            return;
        }

        _connecting?.Cancel();
        _refreshTimer.Stop();
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _refreshTimer.Dispose();
            _updateTimer.Dispose();
            _http.Dispose();
            _tips.Dispose();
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
            var hosts = Task.Run(() => _hosts.Peers);
            var tailnet = await _readTailnet(CancellationToken.None);
            IReadOnlyList<PeerRecord> paired;
            try
            {
                paired = await hosts;
            }
            catch (InvalidDataException e)
            {
                ShowBanner(BannerKind.Error, e.Message);
                paired = [];
            }

            if (IsDisposed)
            {
                return;
            }

            _tailnet = tailnet;
            _view = AddressBook.Build(paired, tailnet, DeviceNames.Local);
            _lastRefresh = DateTime.UtcNow;
            Render();
        }
        finally
        {
            _refreshing = false;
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
            null => $"This PC: {DeviceNames.Local}  ·  Tailscale was not found, so Floo cannot tell which PCs are online.",
            { Running: false } => $"This PC: {DeviceNames.Local}  ·  Tailscale is not connected. Start it to reach your other PCs.",
            _ => $"This PC: {DeviceNames.Local}  ·  {view.Self?.Address.ToString() ?? "not found on Tailscale"}",
        };
        _thisPc.ForeColor = _tailnet is { Running: true } ? Theme.Muted : Theme.WarnText;

        if (!_othersToggled)
        {
            _showOthers = view.Paired.Count == 0;
        }

        var key = string.Join('|', view.Paired.Select(e => e.Key)) + '#' +
                  (_showOthers ? string.Join('|', view.Others.Select(e => e.Key)) : $"{view.Others.Count} hidden") +
                  $"@{DeviceDpi}";
        if (key != _layoutKey)
        {
            Rebuild(view);
            _layoutKey = key;
        }
        else
        {
            var latest = view.Paired.Concat(view.Others).ToDictionary(e => e.Key);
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

    private void Rebuild(AddressBookView view)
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

        AddToStack(SectionLabel("PCS YOU CAN CONNECT TO"));
        if (view.Paired.Count == 0)
        {
            AddToStack(Note(
                "None yet. To connect to another PC, pair with it once: on that PC, open Floo and choose " +
                "\"Let another PC connect to this one\". Then choose \"Add a PC\" here and type the code it shows."));
        }

        foreach (var entry in view.Paired)
        {
            AddRow(new PcRow(entry, Px, OnPrimary, ShowMenu));
        }

        if (view.Others.Count > 0)
        {
            var toggle = new LinkLabel
            {
                Text = _showOthers
                    ? $"Hide the other Windows PCs on your Tailscale network ({view.Others.Count})"
                    : $"Show the other Windows PCs on your Tailscale network ({view.Others.Count})",
                AutoSize = true,
                LinkColor = Theme.Accent,
                ActiveLinkColor = Theme.Accent,
                LinkBehavior = LinkBehavior.HoverUnderline,
                Margin = new Padding(Px(20), Px(18), 0, Px(6)),
            };
            toggle.LinkClicked += (_, _) =>
            {
                _showOthers = !_showOthers;
                _othersToggled = true;
                Render();
            };
            AddToStack(toggle);

            if (_showOthers)
            {
                AddToStack(Note(
                    "Not paired yet. Pairing needs a code from the PC itself, so being on the network lets no one in."));
                foreach (var entry in view.Others)
                {
                    AddRow(new PcRow(entry, Px, OnPrimary, onMore: null));
                }
            }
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
        if (!row.Entry.IsPaired)
        {
            OpenAddPc(row.Entry);
            return;
        }

        switch (row.State)
        {
            case RowState.Connected:
                _ = DisconnectAsync();
                break;
            case RowState.Connecting:
                _connecting?.Cancel();
                break;
            case RowState.Idle:
                _ = ConnectAsync(row.Entry, viewOnly: row.Entry.IsThisPc);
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
            menu.Items.Add("Connect", null, (_, _) => _ = ConnectAsync(entry, viewOnly: entry.IsThisPc));
            menu.Items.Add("Watch only (no keyboard or mouse)", null, (_, _) => _ = ConnectAsync(entry, viewOnly: true));
        }

        if (!entry.IsThisPc)
        {
            var update = menu.Items.Add($"Update Floo on {entry.Name}", null, (_, _) => _ = UpdateOtherPcAsync(entry));
            update.Enabled = row.State != RowState.Connecting;
        }

        menu.Items.Add(new ToolStripSeparator());
        var remove = menu.Items.Add("Remove from this list...", null, async (_, _) => await RemoveAsync(entry));
        remove.Enabled = row.State != RowState.Connected;
        menu.Closed += (_, _) => BeginInvoke(menu.Dispose);
        menu.Show(anchor, new Point(0, anchor.Height));
    }

    private async Task RemoveAsync(AddressBookEntry entry)
    {
        if (entry.Host is not { } host ||
            !Ask(
                $"Remove {host.Name}?",
                $"This PC will not be able to connect to {host.Name} until you pair with it again.\n\n" +
                $"{host.Name} still lists this PC as allowed in. To take that away too, run " +
                $"\"floo-host revoke {DeviceNames.Local}\" on {host.Name}.",
                "Remove"))
        {
            return;
        }

        _hosts.Remove(host.Name);
        await RefreshAsync();
    }

    // ----- Connecting, one PC at a time -----

    private async Task ConnectAsync(AddressBookEntry entry, bool viewOnly)
    {
        if (_connectingKey is not null || entry.Host is not { } host)
        {
            return;
        }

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
                    if (IsDisposed || _closeWhenDisconnected)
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
                : $"{e.Message} Is Floo installed on {entry.Name}, and is it awake?");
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

        if (_closeWhenDisconnected)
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

        if (window.WindowState == FormWindowState.Minimized)
        {
            window.WindowState = FormWindowState.Normal;
        }

        window.Activate();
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
        return TaskDialog.ShowDialog(this, page) == takeOver;
    }

    // ----- Pairing -----

    private async void OpenAddPc(AddressBookEntry? preset)
    {
        var candidates = (_view?.Others ?? [])
            .Concat((_view?.Paired ?? []).Where(e => e.Device is not null && !e.IsThisPc))
            .Select(e => e.Device!)
            .ToList();
        using var dialog = new AddPcForm(_hosts, candidates, preset?.Device);
        if (dialog.ShowDialog(this) != DialogResult.OK || dialog.PairedName is not { } name)
        {
            return;
        }

        ShowBanner(
            BannerKind.Good,
            $"Paired with {name}. This PC can now connect to it. For {name} to connect to this PC as well, " +
            "choose \"Let another PC connect to this one\" here and \"Add a PC\" on it.");
        await RefreshAsync();
    }

    private async Task LetAnotherPcConnectAsync()
    {
        var (state, problem) = await Task.Run(() => (LocalHost.Probe(out var why), why));
        switch (state)
        {
            case LocalHostState.Reachable:
                using (var dialog = new PairingCodeForm())
                {
                    dialog.ShowDialog(this);
                }

                break;

            case LocalHostState.NeedsAdministrator when !IsElevated():
                // The installed service decides who may control this PC, so only an administrator may add to that list.
                try
                {
                    using var elevated = Process.Start(new ProcessStartInfo(Environment.ProcessPath ?? Application.ExecutablePath)
                    {
                        UseShellExecute = true,
                        Verb = "runas",
                        ArgumentList = { Program.PairingCodeArgument },
                    });
                    ShowBanner(BannerKind.Info, "The code opens in its own window once you approve the Windows prompt.");
                }
                catch (Win32Exception e) when (e.NativeErrorCode == 1223)
                {
                    ShowBanner(BannerKind.Info, "Cancelled at the Windows prompt. Nothing was changed.");
                }

                break;

            case LocalHostState.NotRunning:
                TaskDialog.ShowDialog(this, new TaskDialogPage
                {
                    Caption = "Floo",
                    Heading = "This PC is not set up to be connected to",
                    Text = "To let your other PCs see and control this one, install Floo on it with FlooInstall.exe. " +
                           "This PC can still connect to others without it.",
                    Icon = TaskDialogIcon.Information,
                    Buttons = { TaskDialogButton.OK },
                });
                break;

            default:
                ShowBanner(BannerKind.Error, LocalHost.Explain(state, problem));
                break;
        }
    }

    private static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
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
        return TaskDialog.ShowDialog(this, page) == yesButton;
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

    private int Px(int logical) => LogicalToDeviceUnits(logical);
}
