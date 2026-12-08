using System.Runtime.InteropServices;
using Floo.Core;
using Floo.Core.Update;

namespace Floo.App;

/// <summary>
/// Floo's icon in the notification area, at the right end of the taskbar.
///
/// Closing the window only puts it away there: a session to another PC carries on, and the icon
/// or starting Floo again brings the window back. Exit, in the icon's menu, closes Floo for good.
/// </summary>
internal sealed partial class AddressBookForm
{
    private readonly NotifyIcon _tray = new();
    private readonly ContextMenuStrip _trayMenu = new();

    /// <summary>Set once Floo is closing for good, rather than going to the notification area.</summary>
    private bool _exiting;

    private void BuildTrayIcon()
    {
        var open = _trayMenu.Items.Add("Open Floo", null, (_, _) => Open());
        open.Font = new Font(open.Font, FontStyle.Bold);
        _trayMenu.Items.Add(new ToolStripSeparator());

        // Once the menu is done with the click, since exiting disposes the menu.
        _trayMenu.Items.Add("Exit", null, (_, _) => BeginInvoke(AskThenExit));

        _tray.Text = "Floo";
        _tray.Icon = Theme.AppIcon is { } icon ? new Icon(icon, SystemInformation.SmallIconSize) : null;
        _tray.ContextMenuStrip = _trayMenu;
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                Open();
            }
        };
        _tray.BalloonTipClicked += (_, _) => Open();
    }

    private void DisposeTrayIcon()
    {
        var icon = _tray.Icon;
        _tray.Dispose();
        _trayMenu.Dispose();
        icon?.Dispose();
    }

    /// <summary>The person opens Floo: from its icon, or by starting it a second time.</summary>
    public void Open()
    {
        var wasAway = !Visible;
        BringForward();
        if (wasAway)
        {
            _ = RestartIfUpdatedAsync();
        }
    }

    /// <summary>Brings this window to the front, out of the notification area if it is there.</summary>
    private void BringForward()
    {
        var wasAway = !Visible;
        Show();
        if (WindowState == FormWindowState.Minimized)
        {
            WindowState = FormWindowState.Normal;
        }

        // The monitor it was on may have been unplugged while it was away.
        if (wasAway && !Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(Bounds)))
        {
            CenterToScreen();
        }

        // The question that is open, if there is one: this window takes no clicks until it is answered.
        SetForegroundWindow(GetLastActivePopup(Handle));

        if (wasAway)
        {
            _refreshTimer.Start();
        }
    }

    /// <summary>Closing the window: puts it away and leaves the icon.</summary>
    private void HideToTray()
    {
        // As closing always did: a remote screen should not open by itself after this.
        _connecting?.Cancel();
        _refreshTimer.Stop();
        Hide();

        if (FirstTime.Take(AppPaths.DataDirectory("viewer"), "tray-notice"))
        {
            _tray.ShowBalloonTip(
                10_000,
                "Floo is still running",
                "Click its icon down here to open it again. To close it for good, right-click the icon and choose Exit.",
                ToolTipIcon.None);
        }
    }

    /// <summary>Exit in the icon's menu.</summary>
    private void AskThenExit()
    {
        if (IsDisposed)
        {
            return;
        }

        if (Visible && !CanFocus)
        {
            // A question or the admin panel is open. Show it, so that it is answered first.
            BringForward();
            return;
        }

        if (_connection is not null &&
            !Ask(
                $"Disconnect from {_connection.Session.HostName}?",
                $"Exiting Floo also closes the connection to {_connection.Session.HostName}.",
                "Disconnect and exit"))
        {
            return;
        }

        ExitNow();
    }

    /// <summary>Closes Floo for good, without asking. A session is ended first.</summary>
    public void ExitNow()
    {
        _exiting = true;
        if (_connection is not null)
        {
            // The window closes once the session has.
            _ = DisconnectAsync();
        }
        else
        {
            Close();
        }
    }

    /// <summary>
    /// Floo may have been updated while its window was away, by another PC or by running the
    /// installer. Then this is still the old version, so it makes way for the new one. Only when
    /// the person opens Floo: a window that comes back by itself has something to say.
    /// </summary>
    private async Task RestartIfUpdatedAsync()
    {
        var installed = await LocalUpdate.ServiceVersionAsync(CancellationToken.None);
        if (installed is not null && FlooVersion.IsNewer(installed, AppInfo.Version) &&
            !IsDisposed && CanFocus && !_exiting && !_updating && _connection is null && _connectingKey is null)
        {
            RestartForNewVersion();
        }
    }

    [LibraryImport("user32.dll")]
    private static partial nint GetLastActivePopup(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);
}
