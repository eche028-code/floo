using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using Floo.Core;
using Floo.Core.Net;
using Floo.Core.Security;
using Floo.Core.Update;
using Floo.Core.Wire;
using WinFormsTimer = System.Windows.Forms.Timer;

namespace Floo.App;

/// <summary>
/// Keeping Floo up to date, on this PC and on the others.
///
/// The window checks GitHub for a newer release when it opens and every few hours. When there
/// is one, a strip under the header offers it with an Update button. Updating asks your other
/// PCs where Floo answers to update too (each fetches the release itself), then has this
/// PC's service install it; the window closes and the new version opens in its place.
/// </summary>
internal sealed partial class AddressBookForm
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromHours(6);
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(5);

    private readonly TableLayoutPanel _updateStrip = new();
    private readonly Label _updateText = new();
    private readonly FlowLayoutPanel _updateActions = new();
    private readonly LinkLabel _versionLine = new();
    private readonly WinFormsTimer _updateTimer = new() { Interval = (int)CheckEvery.TotalMilliseconds };
    private readonly HttpClient _http = Updater.CreateHttpClient();
    private ReleaseManifest? _latest;
    private bool _checking;
    private bool _updating;

    /// <summary>The version Floo was updated from, when this window opens straight after an update.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string? UpdatedFrom { get; init; }

    /// <summary>Set when this window closed to make way for a newer version, which should open next.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string? RestartAfterUpdateFrom { get; private set; }

    private Control BuildVersionLine()
    {
        const string check = "Check for updates";
        _versionLine.Text = $"Floo {AppInfo.Version}  ·  {check}";
        _versionLine.LinkArea = new LinkArea(_versionLine.Text.Length - check.Length, check.Length);
        _versionLine.AutoSize = true;
        _versionLine.ForeColor = Theme.Muted;
        _versionLine.LinkColor = Theme.Accent;
        _versionLine.ActiveLinkColor = Theme.Accent;
        _versionLine.LinkBehavior = LinkBehavior.HoverUnderline;
        _versionLine.Margin = new Padding(0, 2, 0, 0);
        _versionLine.UseMnemonic = false;
        _versionLine.LinkClicked += async (_, _) => await CheckForUpdatesAsync(asked: true);
        return _versionLine;
    }

    private void BuildUpdateStrip()
    {
        _updateStrip.Dock = DockStyle.Top;
        _updateStrip.AutoSize = true;
        _updateStrip.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _updateStrip.ColumnCount = 1;
        _updateStrip.Padding = new Padding(20, 10, 20, 10);
        _updateStrip.Visible = false;
        _updateText.AutoSize = true;
        _updateText.Margin = Padding.Empty;
        _updateText.UseMnemonic = false;
        _wrapping.Add(_updateText);
        _updateActions.AutoSize = true;
        _updateActions.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _updateActions.Margin = new Padding(0, 6, 0, 0);
        _updateActions.WrapContents = true;
        _updateStrip.Controls.Add(_updateText);
        _updateStrip.Controls.Add(_updateActions);
    }

    private void ShowUpdatedNote()
    {
        if (UpdatedFrom is { } from && FlooVersion.IsNewer(AppInfo.Version, from))
        {
            ShowUpdateStrip(BannerKind.Good, $"Floo is updated: this PC now has {AppInfo.Version} (it had {from}).", ("Dismiss", HideUpdateStrip, false));
        }
    }

    // ----- Finding out -----

    private async Task CheckForUpdatesAsync(bool asked)
    {
        if (_checking || _updating || IsDisposed)
        {
            return;
        }

        _checking = true;
        if (asked)
        {
            ShowUpdateStrip(BannerKind.Info, "Checking GitHub for a newer Floo...");
        }

        try
        {
            var release = await Updater.ForGitHub(_http).GetLatestAsync(CancellationToken.None);
            if (IsDisposed)
            {
                return;
            }

            _latest = release;
            if (FlooVersion.IsNewer(release.Version, AppInfo.Version))
            {
                ShowUpdateAvailable(release);
            }
            else if (asked)
            {
                ShowUpdateStrip(
                    BannerKind.Good,
                    $"Floo is up to date: this PC has {AppInfo.Version}, the newest release.",
                    ("Dismiss", HideUpdateStrip, false));
            }
        }
        catch (UpdateException e)
        {
            // Checked quietly in the background, a failure (no network, say) is not worth a word.
            if (asked && !IsDisposed)
            {
                ShowUpdateStrip(
                    BannerKind.Warning,
                    $"Could not check for updates. {e.Message}",
                    ("Try again", () => _ = CheckForUpdatesAsync(asked: true), false),
                    ("Dismiss", HideUpdateStrip, false));
            }
        }
        finally
        {
            _checking = false;
        }
    }

    private void ShowUpdateAvailable(ReleaseManifest release)
    {
        var actions = new List<(string, Action, bool)> { ("Update...", () => _ = UpdateAsync(), true) };
        if (release.Notes.Length > 0)
        {
            actions.Add(("What's new", () => ShowNotes(release), false));
        }

        actions.Add(("Not now", HideUpdateStrip, false));
        ShowUpdateStrip(BannerKind.Info, $"Floo {release.Version} is available. This PC has {AppInfo.Version}.", [.. actions]);
    }

    private void ShowNotes(ReleaseManifest release) =>
        TaskDialog.ShowDialog(this, new TaskDialogPage
        {
            Caption = "Floo",
            Heading = $"What's new in Floo {release.Version}",
            Text = release.Notes,
            Buttons = { TaskDialogButton.Close },
        });

    /// <summary>For the "Update this PC" offer after a failed connection: look first, then update.</summary>
    private async Task CheckThenUpdateAsync()
    {
        await CheckForUpdatesAsync(asked: true);
        if (_latest is { } release && FlooVersion.IsNewer(release.Version, AppInfo.Version))
        {
            await UpdateAsync();
        }
    }

    // ----- Updating -----

    /// <summary>The Update button: other PCs first, while they can still be reached from here, then this one.</summary>
    private async Task UpdateAsync()
    {
        if (_updating || _latest is not { } release || IsDisposed)
        {
            return;
        }

        // The PCs where Floo answered when last checked. Of those, the ones offline now are named so they can be updated later.
        var others = (_view?.Pcs ?? []).Where(e => e.HasFloo == true).ToList();
        var reachable = others.Where(e => e.Presence != Presence.Offline).ToList();
        var offline = others.Where(e => e.Presence == Presence.Offline).ToList();

        var update = new TaskDialogButton("Update");
        var text = $"This PC has {AppInfo.Version}. Floo downloads {release.Version} from GitHub, checks that it carries " +
                   "Floo's release signature, installs it and opens again, in about a minute.";
        if (_connection is not null)
        {
            text += $"\n\nThe connection to {_connection.Session.HostName} closes first.";
        }

        if (offline.Count > 0)
        {
            text += $"\n\nOffline now, so not updated: {string.Join(", ", offline.Select(e => e.Name))}. " +
                    "Update them later with \"Update Floo on...\" in their menu here.";
        }

        var page = new TaskDialogPage
        {
            Caption = "Floo",
            Heading = $"Update Floo to {release.Version}?",
            Text = text,
            Buttons = { update, TaskDialogButton.Cancel },
            DefaultButton = update,
            Verification = reachable.Count > 0
                ? new TaskDialogVerificationCheckBox($"Also update my other PCs: {string.Join(", ", reachable.Select(e => e.Name))}", true)
                : null,
            Expander = release.Notes.Length > 0
                ? new TaskDialogExpander(release.Notes) { CollapsedButtonText = "What's new", ExpandedButtonText = "What's new" }
                : null,
        };
        if (TaskDialog.ShowDialog(this, page) != update)
        {
            return;
        }

        _updating = true;
        var handedOver = false;
        try
        {
            if (page.Verification?.Checked == true)
            {
                ShowUpdateStrip(BannerKind.Info, $"Asking {Count(reachable.Count, "other PC")} to update...");
                using var identity = await Task.Run(LoadViewerIdentity);
                var results = await Task.WhenAll(reachable.Select(e => AskToUpdateAsync(identity, e, askToTakeOver: false)));
                var problems = results.Where(r => !r.Ok).ToList();
                if (problems.Count > 0 && !AskToCarryOn(problems.Select(r => r.Text)))
                {
                    ShowUpdateStrip(
                        BannerKind.Warning,
                        string.Join(' ', results.Select(r => r.Text)) + " This PC was not updated.",
                        ("Update this PC...", () => _ = UpdateAsync(), true),
                        ("Dismiss", HideUpdateStrip, false));
                    return;
                }
            }

            handedOver = await UpdateThisPcAsync(release);
        }
        finally
        {
            if (!handedOver)
            {
                _updating = false;
            }
        }
    }

    private bool AskToCarryOn(IEnumerable<string> problems)
    {
        var carryOn = new TaskDialogButton("Update this PC now");
        var page = new TaskDialogPage
        {
            Caption = "Floo",
            Heading = "Not every PC was updated",
            Text = string.Join("\n", problems) + "\n\nYou can update those later with \"Update Floo on...\" in their menu here.",
            Icon = TaskDialogIcon.Warning,
            Buttons = { carryOn, TaskDialogButton.Cancel },
            DefaultButton = carryOn,
        };
        return TaskDialog.ShowDialog(this, page) == carryOn;
    }

    /// <summary>"Update Floo on ..." in a PC's menu, and the offer after a version mismatch.</summary>
    private async Task UpdateOtherPcAsync(AddressBookEntry entry)
    {
        ShowBanner(BannerKind.Info, $"Asking {entry.Name} to update Floo...", dismissable: false);
        using var identity = await Task.Run(LoadViewerIdentity);
        var result = await AskToUpdateAsync(identity, entry, askToTakeOver: true);
        ShowBanner(result.Ok ? BannerKind.Good : BannerKind.Error, result.Text);
    }

    private readonly record struct RemoteResult(bool Ok, string Text);

    /// <summary>Asks one PC to update itself. It looks up and checks the release on its own.</summary>
    private async Task<RemoteResult> AskToUpdateAsync(DeviceIdentity identity, AddressBookEntry entry, bool askToTakeOver)
    {
        var host = entry.Host;

        var takeOver = false;
        while (true)
        {
            try
            {
                var reply = await ViewerClient.RequestUpdateAsync(identity, host, DeviceNames.Local, takeOver);
                switch (reply.Status)
                {
                    case UpdateReplyStatus.Started:
                        return new RemoteResult(true, $"{entry.Name} is updating ({reply.Detail}) and will be back in about a minute.");
                    case UpdateReplyStatus.UpToDate:
                        return new RemoteResult(true, $"{entry.Name} already has the newest Floo ({reply.Detail}).");
                    case UpdateReplyStatus.Busy when askToTakeOver && !takeOver && AskUpdateWhileInUse(entry.Name, reply.Detail):
                        takeOver = true;
                        continue;
                    case UpdateReplyStatus.Busy:
                        return new RemoteResult(false, $"{entry.Name} is being used from {reply.Detail}, so it was not updated.");
                    case UpdateReplyStatus.NotAllowed:
                        return new RemoteResult(false, $"{entry.Name} does not let this PC connect, so it was not asked to update. That is set in Floo's admin panel on {entry.Name}.");
                    default:
                        return new RemoteResult(false, $"{entry.Name} could not update: {reply.Detail}");
                }
            }
            catch (ConnectException e) when (e.Reason is ConnectFailure.Unreachable or ConnectFailure.TimedOut)
            {
                return new RemoteResult(false, $"{entry.Name} could not be reached. Is it on, and is Floo installed on it?");
            }
            catch (ConnectException e)
            {
                return new RemoteResult(false, e.Message);
            }
            catch (Exception e) when (e is IOException or ProtocolException or CryptographicException)
            {
                return new RemoteResult(false, $"{entry.Name}: {e.Message}");
            }
        }
    }

    private bool AskUpdateWhileInUse(string host, string inUseBy)
    {
        var anyway = new TaskDialogButton("Update anyway");
        var page = new TaskDialogPage
        {
            Caption = "Floo",
            Heading = $"{host} is in use",
            Text = $"{inUseBy} is using {host} right now. Updating restarts Floo there, which disconnects {inUseBy} for about a minute.",
            Icon = TaskDialogIcon.Warning,
            Buttons = { anyway, TaskDialogButton.Cancel },
            DefaultButton = TaskDialogButton.Cancel,
        };
        return TaskDialog.ShowDialog(this, page) == anyway;
    }

    /// <summary>
    /// Has this PC's service install the release, then waits for it to come back as the new
    /// version and closes this window so that the new one opens. Returns true once the window
    /// is on its way out.
    /// </summary>
    private async Task<bool> UpdateThisPcAsync(ReleaseManifest release)
    {
        if (_connection is not null)
        {
            _closeWhenDisconnected = false;
            await DisconnectAsync();
            if (_connection is not null)
            {
                return false;
            }
        }

        ShowUpdateStrip(BannerKind.Info, $"Updating this PC to Floo {release.Version}...");
        var answer = await LocalUpdate.RequestAsync(
            "Floo on this PC",
            (first, percent) => OnUi(() => ShowUpdateStrip(
                BannerKind.Info,
                percent is { } p ? $"Downloading Floo {first.To}: {p}%" : $"Downloading Floo {first.To}...")),
            CancellationToken.None);

        switch (answer.State)
        {
            case UpdateState.Installing or UpdateState.AlreadyUpdating:
                var to = answer.To.Length > 0 ? answer.To : release.Version;
                ShowUpdateStrip(
                    BannerKind.Info,
                    $"Installing Floo {to}. This window closes and the new version opens by itself in about a minute. " +
                    "PCs connected to this one are disconnected until then.");
                if (await WaitForServiceVersionAsync(to))
                {
                    RestartForNewVersion();
                    return true;
                }

                var last = await LocalUpdate.LastResultAsync(CancellationToken.None);
                ShowUpdateStrip(
                    BannerKind.Error,
                    $"The update to {to} did not finish within {InstallTimeout.TotalMinutes:0} minutes. {last ?? "The Floo service has not come back yet."}",
                    ("Try again", () => _ = UpdateAsync(), true),
                    ("Dismiss", HideUpdateStrip, false));
                return false;

            case UpdateState.UpToDate when FlooVersion.IsNewer(answer.From, AppInfo.Version):
                // The service was updated already; only this window is out of date.
                RestartForNewVersion();
                return true;

            case UpdateState.UpToDate:
                ShowUpdateStrip(BannerKind.Good, $"This PC already has the newest Floo ({answer.From}).", ("Dismiss", HideUpdateStrip, false));
                return false;

            case UpdateState.Unavailable:
                ShowUpdateStrip(
                    BannerKind.Warning,
                    answer.Detail,
                    ("Open the releases page", () => OpenInBrowser(UpdateSource.GitHub.Releases), false),
                    ("Dismiss", HideUpdateStrip, false));
                return false;

            default:
                ShowUpdateStrip(
                    BannerKind.Error,
                    $"This PC was not updated. {answer.Detail}",
                    ("Try again", () => _ = UpdateAsync(), true),
                    ("Dismiss", HideUpdateStrip, false));
                return false;
        }
    }

    /// <summary>Waits for the service to answer again as <paramref name="version"/> (or later).</summary>
    private static async Task<bool> WaitForServiceVersionAsync(string version)
    {
        var deadline = DateTime.UtcNow + InstallTimeout;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            var running = await LocalUpdate.ServiceVersionAsync(CancellationToken.None);
            if (running is not null && !FlooVersion.IsNewer(version, running))
            {
                return true;
            }
        }

        return false;
    }

    private void RestartForNewVersion()
    {
        RestartAfterUpdateFrom = AppInfo.Version;
        _closeWhenDisconnected = true;
        Close();
    }

    // ----- The strip -----

    private void ShowUpdateStrip(BannerKind kind, string text, params (string Label, Action Act, bool Primary)[] actions)
    {
        if (IsDisposed)
        {
            return;
        }

        (_updateStrip.BackColor, _updateText.ForeColor) = kind switch
        {
            BannerKind.Good => (Theme.InfoBack, Theme.GoodText),
            BannerKind.Warning => (Theme.WarnBack, Theme.WarnText),
            BannerKind.Error => (Theme.ErrorBack, Theme.ErrorText),
            _ => (Theme.InfoBack, Theme.Text),
        };
        _updateText.Text = text;

        foreach (var old in _updateActions.Controls.Cast<Control>().ToList())
        {
            old.Dispose();
        }

        _updateActions.Controls.Clear();
        foreach (var (label, act, primary) in actions)
        {
            _updateActions.Controls.Add(primary ? PrimaryButton(label, act) : BannerLink(label, act));
        }

        _updateActions.Visible = actions.Length > 0;
        _updateStrip.Visible = true;
        WrapLabels();
    }

    private void HideUpdateStrip()
    {
        if (!IsDisposed)
        {
            _updateStrip.Visible = false;
        }
    }

    private Button PrimaryButton(string text, Action act)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(0, Px(30)),
            Padding = new Padding(Px(12), 0, Px(12), 0),
            Margin = new Padding(0, 0, Px(16), 0),
            FlatStyle = FlatStyle.Flat,
            BackColor = Theme.Accent,
            ForeColor = Color.White,
            UseVisualStyleBackColor = false,
        };
        button.FlatAppearance.BorderSize = 0;
        button.Click += (_, _) => act();
        return button;
    }

    private void OnUi(Action action)
    {
        if (!IsDisposed && IsHandleCreated)
        {
            BeginInvoke(action);
        }
    }

    private static DeviceIdentity LoadViewerIdentity() =>
        DeviceIdentity.LoadOrCreate(AppPaths.DataDirectory("viewer"), "viewer");

    private static void OpenInBrowser(Uri address)
    {
        try
        {
            Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    private static string Count(int n, string thing) => n == 1 ? $"1 {thing}" : $"{n} {thing}s";
}
