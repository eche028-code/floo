# Floo

A self-hosted remote desktop tool for one person's own Windows PCs. The same install goes
on every PC: the **host** half lets that PC be controlled, the **viewer** half controls
another one. The PCs talk directly to each other over Tailscale.

Opening Floo shows an address book of your Windows PCs on Tailscale: which are online, which
run Floo, and a Connect button for each. There is no pairing: Tailscale already knows which
devices are yours. Each PC's password-protected admin panel decides which of your PCs may
connect to it and which it may connect to; out of the box, all of them. Any of your PCs can
connect to any other, one at a time. Each PC can carry a caption of your own, such as where
it is or who uses it, shown next to its name; captions are kept on the PC you add them on,
for your Windows account only.

## Status

| Phase | What it delivers | State |
|---|---|---|
| 0 Groundwork | Encrypted connection | Works between a Windows 10 and a Windows 11 PC, both ways |
| 1 See and control | Live screen, keyboard and mouse | Works between two PCs, both ways; tuning pending |
| 2 Clipboard | Text and pictures, both directions | Works between two PCs: copy on one, paste on the other |
| 3 Always on | Installer, Windows service, login screen, survives restart | Running as a service that another PC connects to; upgrading in place works; restart, login screen and uninstalling pending |
| Address book | Floo's window: your PCs on Tailscale, online or not, Floo or not, connect; one connection at a time | Connects between two PCs, both ways |
| Admin panel | Password-protected: who may connect in, where this PC may connect to, updates, password. Replaces pairing | Its default, all your PCs, admits a real second PC; limiting who may connect is untried between two PCs |
| Updates | One-click update from signed GitHub releases, for this PC and your other PCs | 0.6.8 is released on GitHub; the Windows 11 PC updated itself to 0.6.4 with the button. Updating another PC from the address book is untried |
| 4 Polish | Full screen, reconnect, tray status | Full screen works between two PCs, with the tab that 0.6.8 keeps at the top of the screen; closing to a tray icon released in 0.6.6, not yet tried while connected to a real second PC; reconnect and showing status on the icon not started |

The two-PC test was made with 0.6.0, from the address book. 0.6.1 adds Tailscale machine names
and drops the `floo-viewer` command-line program. 0.6.2 has Floo's service start Tailscale's
service again if it stays stopped. 0.6.3 opens the remote screen full screen. 0.6.4 lets each
PC in the address book carry a caption of your own. 0.6.5's installer no longer asks which PCs
may connect. 0.6.6 keeps Floo running as a tray icon when its window is closed. 0.6.7
sends right Shift, Num Lock and Pause to the remote PC correctly; right Shift used to do
nothing there. 0.6.8 keeps a small tab with the PC's name at the top of the screen while full
screen.

0.6.8 is released: https://github.com/eche028-code/floo/releases/tag/v0.6.8. Its 237 tests
pass on the Windows 11 PC, which now runs it, and the tab works when connected from there to
another PC. So does right Shift, fixed in 0.6.7; Num Lock and Pause, fixed with it, are not yet
confirmed between two PCs.
The release key is now on two PCs, so either can make releases. Both PCs ran 0.6.2
(https://github.com/eche028-code/floo/releases/tag/v0.6.2), whose tests pass on a Windows 10
PC and on a Windows 11 PC. Neither 0.6.0 nor 0.6.1 was published.
- The Windows 10 PC, asked from the Windows 11 PC's address book, answers that it already
  has 0.6.2.
- The Windows 11 PC, where Floo was first installed and releases are made, was updated by
  hand from 0.5.0 to a build of the release commit.

Still open:

- **Updating another PC with the button is untried.** Updating a PC itself works: on the
  Windows 11 PC, "Check for updates" found 0.6.4, and Update downloaded it, checked its
  signature, installed it and reopened Floo, which said it now had 0.6.4 (it had 0.6.3). The
  service and both programs are 0.6.4 afterwards. Running `FlooInstall.exe --update` by hand
  had earlier upgraded two PCs in place, keeping the firewall rule, the Ctrl+Alt+Del setting
  and any access settings. Between two real PCs, "Update Floo on..." in the address book
  reaches the other PC, whose service reads GitHub's newest release and answers; that PC
  downloading and installing it is not yet seen.
- **Phase 3 is proven only in part.** On the PC where it was first installed, confirmed partly
  with `floo-host doctor`: the "Floo Host" service runs as SYSTEM, starts with Windows and
  restarts itself if it fails; it starts the agent in the signed-in session, and the agent
  listens on the Tailscale address; another PC connects to it; Floo is listed under Installed
  apps with an Uninstall button; the Start Menu entries, the firewall rule and the
  Ctrl+Alt+Del policy are in place. Still unproven: capture of the login screen, lock screen
  and UAC prompts, Ctrl+Alt+Del, coming back after a restart, and uninstalling.
- **A PC on 0.5.0 cannot reach or be reached from a newer one.** 0.5.0 insisted on TLS 1.3,
  which Windows 10 does not have, and it admits only PCs paired with it, while pairing is gone
  from 0.6 on. So a newer Floo cannot connect to a PC on 0.5.0, nor ask it to update. Update
  that PC from its own Floo window, which should offer 0.6.8, or run 0.6.8's `FlooInstall.exe`
  on it. A Windows 11 PC on 0.5.0 that was paired with a Windows 11 PC can still connect
  to it once that PC has the new Floo, if its admin panel allows.
- **Floo before 0.5 cannot update itself.** Each PC with 0.4 or older needs the newest
  `FlooInstall.exe` run on it once by hand (it upgrades in place, keeping its key). From
  then on the Update button does it.
- GPU video encoding. Compression currently runs on the CPU with Microsoft's built-in encoder.
- Picture quality tuning. Text is sharp but fine coloured detail is softened a little.
- In view-only mode the remote pointer is not drawn.
- After a sign-out the screen moves to a new Windows session and the viewer is disconnected.
  Reconnecting by hand works; automatic reconnect is Phase 4.
- The installer and programs are not code-signed, so Windows may warn before running the
  installer on a PC it was copied to ("More info", then "Run anyway").

## Install

Run `FlooInstall.exe` on each PC. Windows asks for administrator rights, then the installer
explains what it will do and waits for a yes. It does not ask which PCs may connect: that is
set in Floo's admin panel. It:

1. Copies the program to `C:\Program Files\Floo`. The service runs as SYSTEM, so its files
   must sit where only administrators can replace them.
2. Adds a Windows service, "Floo Host", that starts with Windows and restarts itself if it fails.
3. Adds one inbound firewall rule, "Floo host", for TCP port 38417, from the whole Tailscale
   range (100.64.0.0/10).
4. Sets the Windows policy that lets a service press Ctrl+Alt+Del.
5. Lists Floo under **Settings > Apps > Installed apps**, with an Uninstall button.
6. Adds two Start Menu entries.
7. Starts the service.

Running a newer `FlooInstall.exe` over an older install upgrades it in place.

For scripts: `FlooInstall.exe --quiet` asks nothing. `--view-only`, `--no-clipboard` and
`--no-sas` (leave the Ctrl+Alt+Del policy alone) are also accepted, and so is
`--allow-from 100.x.x.x`, which limits the firewall rule to those addresses on top of what the
admin panel allows. Running the installer again without it opens the rule to the whole
Tailscale range again; the Update button leaves the rule as it is.

### After installing

From the Start Menu:

| Entry | What it does |
|---|---|
| **Floo** | The address book: your PCs, connect to one, and the admin panel |
| **Floo - check this PC** | Checks the settings a restart depends on; changes nothing |

Nothing more is needed to connect: once Floo is installed on two of your PCs, each lists the
other and can connect to it. Open Floo and choose **Admin panel...** once to set its
password; then, if you want, limit which PCs may connect to this one, or which this one may
connect to. See "The admin panel" below.

"Floo - check this PC" matters before you rely on a restart. It checks that Tailscale is set
to "Run unattended", that this PC's Tailscale key will not expire, and that the PC never
sleeps on mains power. Without the first there is no route to the PC until someone signs in.

Floo's service also keeps Tailscale's service running. Tailscale restarts itself after a
crash, but not after a clean stop, a start that failed at boot, or once its own restart
attempts run out. If Tailscale's service stays stopped for a minute, Floo's service starts it
again, and logs that it did. It leaves it alone while a Windows installer runs (Tailscale's
updates use one) and when its service is set to Disabled. To keep Tailscale stopped on
purpose, set its service to Disabled in Services.

### While connected

- The remote screen opens full screen, on the monitor the pointer is on, covering the taskbar.
  A bar at the top of the screen shows for a few seconds, then shrinks to a small tab with the
  PC's name that stays there for as long as the screen is full screen. Point at the tab, or at
  the top edge beside it, to open the bar again. It has the PC's name, the frame rate and ping,
  and **Ctrl+Alt+Del**, **Minimise**, **Exit full screen** and **Disconnect**. Clicking it
  leaves the keyboard with the remote PC.
- **Ctrl+Alt+Break** (Ctrl+Alt+Pause) switches between full screen and a window, as in
  Windows Remote Desktop. In a window it is also in the window's menu (right-click the title
  bar). A window opens at the remote screen's size, or as large as fits.
- Click the viewer window to send it your keyboard; click any other window to get it back.
- **Ctrl+Alt+End** sends Ctrl+Alt+Del to the remote PC. It is also on the full-screen bar and
  in the window's menu. Ctrl+Alt+Del itself and Win+L always stay with the PC you are
  sitting at.
- Copy on one PC and paste on the other. See "How the clipboard is shared" below.
- After the remote PC restarts, connect again: you see its login screen and can sign in.
- One connection at a time, both ways round. A PC controls one other PC at a time: choosing
  another PC in the address book offers to switch. A PC is used from one other PC at a time:
  a second PC that connects is told who is using it, and may **take over**, which disconnects
  the first with a message saying so. A PC that reconnects after a network drop takes over
  its own old connection without asking.

### Uninstall

Settings > Apps > Installed apps > Floo > Uninstall. It removes the service, the firewall
rule, the policy change, the Start Menu entries and the program files. The PC's key and its
admin panel settings and password are kept, so reinstalling brings them back; the
uninstaller says where they are if you want them gone too.

## The address book

Floo.exe opens one window per signed-in user; opening Floo again brings it to the front.

- **Closing the window keeps Floo running** as an icon in the notification area, at the right
  end of the taskbar; a notice says so the first time. Click the icon, or open Floo again, to
  bring the window back. Windows may keep the icon behind the **^** arrow there; drag it out to
  keep it in sight. A connection to another PC carries on, and if it drops, the window comes
  back to say why. While the window is away Floo does not look for which PCs are online.
- **Exit**, in the icon's right-click menu, closes Floo for good, asking first if a connection
  is open. Other PCs can connect to this one either way: that is the service's work, not this
  window's.
- **Your PCs on Tailscale** are your other Windows PCs that this PC's admin panel lets it
  connect to, online ones first. Online status comes from this PC's own Tailscale program.
  A solid green dot means online with Floo answering, a hollow one online but Floo not (yet)
  seen there, grey offline. To tell, Floo opens each online PC's Floo port once a minute and
  closes it again at once; nothing is sent, and Floo's host does not log it.
- **Connect** opens the PC's screen full screen. The row and the strip at the top say
  you are connected; **Disconnect** or closing that window ends it. **...** has "Watch only"
  and "Update Floo on ...".
- PCs the admin panel keeps this PC from connecting to are left out, with a line saying how
  many.
- **Names come from Tailscale.** A PC renamed in Tailscale's admin console (Machines, then
  the PC's menu, then Edit machine name) is shown by that name, hyphens as spaces and each
  word capitalised: `gwelup-server` shows as "Gwelup Server", on every PC, in the address
  book, the admin panel, window titles and messages. A PC never renamed there keeps its
  Windows name.
- **Admin panel...** opens this PC's admin panel.

## The admin panel

Each PC has its own. **Admin panel...** asks for its password; the first time, it asks you to
choose one (at least 6 characters). It has four parts:

1. **Other PCs connecting to this one.** Yes: every one of your PCs on Tailscale may connect.
   No: only the PCs ticked in the list.
2. **This PC connecting to others.** Yes: it may connect to every one of your PCs. No: only to
   the PCs ticked.
3. **Updates.** Checks GitHub for a newer Floo, and offers to update (the same as the strip in
   the main window).
4. **Password.** Changes it.

Nothing changes until **Save**. Changes apply to new connections; a session already open
carries on. For two PCs to connect, both sides must agree: the one connecting must be allowed
to connect out, and the other must let it in.

"Your PCs on Tailscale" means the Windows devices on your Tailscale network. Never included:
phones and other non-Windows devices, devices shared with you from someone else's Tailscale
network, and subnet routers (Tailscale devices that forward traffic for other machines, such
as a gateway for a shop's network), because a connection through one could come from any
machine behind it. The ticked lists keep each PC by Tailscale's own ID for it, so renaming a PC
keeps its tick, and a different device taking its name does not get one.

Forgot the password? **Forgot it?** in the password window removes it, after Windows asks for
administrator rights; the next person to open the panel chooses a new one, and the settings
stay as they were. `floo-host reset-password` does the same from a command window.

## Updates

Floo updates from the releases published at https://github.com/eche028-code/floo/releases.
It installs one only when someone presses Update.

- **Checking.** Floo checks when it starts and every 6 hours while it runs, its window open or not;
  **Check for updates**, next to the version under the title, checks now. A check fetches one
  small file, `floo-update.json`, from the newest release. It sends nothing about this PC.
- **Update.** When a newer version is out, a strip at the top of the window says so, with
  **Update...**, **What's new** and **Not now**. Update... asks once. Then the "Floo Host"
  service downloads the installer, checks it and installs it. There is no administrator
  prompt, because the service already runs as SYSTEM. Floo's window closes, opens again in
  the new version, and says which version it came from.
- **Keeping your PCs in step.** The confirmation has **Also update my other PCs**, ticked, with
  your PCs where Floo answered that are online. Each is asked over its Floo connection to update itself the
  same way, and the PC you are at goes last. A PC that is offline, or in use from another PC,
  is left alone and named, so you can update it later with **Update Floo on ...** in its
  **...** menu. That asks before updating a PC in use, because it ends the session there.
- **When versions differ.** Connecting to a PC with an older Floo offers **Update** for that
  PC; connecting to one with a newer Floo offers to update this PC.
- **Who can start one.** On a PC, anyone signed in to it. From another PC, only one its admin
  panel lets in. Either way it can only install the newest signed release.
- **What is installed.** Only a release signed with Floo's release key. The key's public half
  is built into every copy of Floo (`src/Floo.Core/Update/ReleaseKeys.cs`); its private half
  stays on the PC that makes releases. The signature covers the installer's size and SHA-256,
  and the installer's own version stamp must match the release. A file changed on GitHub, or a
  release someone else publishes there, is refused.
- **What it changes.** The installer unpacks the new version beside the old one, stops the
  service, moves the old files aside and the new ones in, and starts the service. If any step
  fails, it puts the old files back and starts the old version again, so a failed update does
  not leave the PC unreachable. The admin panel's settings and password, the firewall rule,
  the service's settings and the Ctrl+Alt+Del policy are left as they were. Files that an open Floo window still uses go
  at the next restart. A Floo in the notification area meanwhile is still the old version; it
  changes to the new one when you open it.
- **The log.** Each update is logged to
  `C:\Windows\System32\config\systemprofile\AppData\Local\Floo\host\updates\install.log`. If
  an update fails, Floo's window shows that log's last result.
- **A host run as an app** (`floo-host run`) cannot update itself; only the installed service can.

## Commands

Everything the Start Menu entries do is also a command, in `C:\Program Files\Floo`.
Commands that talk to the service need administrator rights and ask for them themselves.

| Command | What it does |
|---|---|
| `floo-host status` / `logs` | What the running host reports; its recent log lines |
| `floo-host doctor` | Check the settings a restart depends on |
| `floo-host reset-password` | Remove a forgotten admin panel password |
| `floo-host check` | Test capture, compression, input and the clipboard on this PC |
| `floo-host uninstall` | Remove Floo from this PC |
| `floo-host run` | Share this PC without the service, while the window stays open |
| `Floo` | The address book window |

`floo-host run` needs no install and no administrator rights, but you add the firewall rule
yourself, and it cannot show the login screen, the lock screen, UAC prompts or administrator
windows. Only the service can. Without the service there is no admin panel, so every one of
your PCs on Tailscale may connect.

## Build

Needs the .NET 10 SDK.

```powershell
dotnet build Floo.slnx
```

```powershell
dotnet test Floo.slnx
```

To make `publish\FlooInstall.exe`, publish the two programs into an empty `build\app`, then
build the installer, which packs that folder inside itself. Delete `build\app` first if it is
there: anything left in it from an earlier build would be installed too.

```powershell
dotnet publish src/Floo.Host -c Release -r win-x64 --self-contained true -p:DebugType=embedded -p:SatelliteResourceLanguages=en -o build/app
```

```powershell
dotnet publish src/Floo.App -c Release -r win-x64 --self-contained true -p:DebugType=embedded -p:SatelliteResourceLanguages=en -o build/app
```

```powershell
dotnet publish src/Floo.Setup -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:PublishTrimmed=true -p:EnableCompressionInSingleFile=true -p:PackPayload=true -p:DebugType=embedded -o publish
```

Adding `-p:FlooNoElevate=true` to the last command makes a copy that does not ask for
administrator rights. It cannot install, but `FlooInstall.exe --extract-only <folder>` unpacks
it for checking the packaging.

## Releasing

Releases are made on the PC that holds the release key.

1. Raise `<Version>` in `Directory.Build.props`, then commit and push to `main`.
2. Run:

   ```powershell
   powershell -ExecutionPolicy Bypass -File tools\release.ps1 -Notes "What changed, in a sentence or two."
   ```

   It stops if the checkout has uncommitted changes or differs from `origin/main`. Then it runs
   the tests, builds `FlooInstall.exe`, signs it, checks the signature, and creates the GitHub
   release `v<version>` with two files: `FlooInstall.exe` and `floo-update.json`. Installed
   copies offer it at their next check.

The release key is managed with `tools/Floo.Release` (`dotnet run --project tools/Floo.Release -- <command>`):

| Command | What it does |
|---|---|
| `new-key` | Make a key. Its public half then goes into `ReleaseKeys.cs` |
| `public-key` | Print the public half and whether this build trusts it |
| `export-key <file>` / `import-key <file>` | Back the key up, unencrypted, for keeping offline; restore it |
| `sign <installer> --notes <text>` | Write `floo-update.json` for an installer |
| `verify <json> [<installer>]` | Check a `floo-update.json`, and the installer against it |

The key is kept at `%USERPROFILE%\.floo-release\signing-key.bin`, encrypted for the Windows
user who made it, and never goes in the repository. Keep an offline backup: without the key
no further release can be installed by the Update button, and every PC would need a new
installer run by hand. To change keys, add the new public key to `ReleaseKeys.cs`, publish one
release signed with the old key, then sign with the new one.

## How always-on works

- **The service** (`floo-host service`) is started by Windows at boot. Services run in an
  isolated session with no screen, so it does not capture anything itself.
- **The agent** (`floo-host agent`) is a second copy of the program that the service starts,
  as SYSTEM, inside the session that owns the physical screen. The agent listens for viewers,
  captures, types and shares the clipboard. If it stops, the service starts it again; if a
  different session takes over the screen, the service moves it there.
- **Protected screens.** Windows shows the login screen, the lock screen and UAC prompts on a
  separate desktop. The agent's capture and input threads move to whichever desktop has the
  screen. Only a SYSTEM process is allowed onto the protected one.
- **Ctrl+Alt+Del.** Windows accepts a software Ctrl+Alt+Del only from a service, and only when
  a policy allows it. The agent asks the service over a pipe that accepts SYSTEM alone.
- **Local commands** (`status`, `logs`) reach the agent over a pipe that accepts only
  administrators and SYSTEM.
- **The admin panel** talks to the service over its own pipe, which anyone signed in may use:
  reading the settings needs nothing, changing them needs the password, which the service
  checks. The agent reads the settings from the service's folder for each connection.
- **Where things are kept.** The service's key, the admin panel's settings (`access.json`) and
  its logs are under `C:\Windows\System32\config\systemprofile\AppData\Local\Floo`, which
  ordinary users cannot read or write. Logs hold device names, addresses and times; never screen content,
  typed keys or clipboard content.

## How trust works

- Each PC makes its own key pair the first time it runs. The private key is stored encrypted
  with Windows DPAPI: under `%LOCALAPPDATA%\Floo` for the viewer and for a host run as an
  app, and under the SYSTEM profile for the service.
- **Who is connecting is told by Tailscale.** Tailscale guarantees that a packet from one of
  its addresses came from the device that address belongs to. When a connection arrives, the
  host asks this PC's Tailscale program which device has the address it came from, and lets
  it in only if that device is one of your Windows PCs (not a phone, not shared in from
  someone else's network, not a subnet router) and the admin panel allows it. This PC itself
  is always allowed.
- What that trusts: Tailscale and your Tailscale account. Anyone who can add a Windows device
  to your Tailscale network, or who controls one of your PCs, can connect to every PC that
  lets all your PCs in. Limit it in the admin panel where that matters.
- **The admin panel's password** is kept only as a salted PBKDF2-SHA256 hash (600,000
  rounds) in the service's own folder. Only the service checks it. Each wrong password costs
  a second, and five in a row lock the panel for a minute. Only an administrator with full
  rights can remove a forgotten one.
- Every connection is TLS with a certificate on both sides: TLS 1.3 when both PCs have it,
  TLS 1.2 when one runs Windows 10, which has no TLS 1.3. Over TLS 1.2 Floo accepts only
  ECDHE key exchange with AES-GCM, so every connection has forward secrecy and authenticated
  encryption; one that falls short is closed. Keys are not pinned: Tailscale already vouches
  for which device has an address.
- Under TLS 1.2 the two certificates, which carry the PCs' names, are sent before encryption
  starts. They still travel inside Tailscale's own encryption.
- The host listens on its Tailscale address only. If Tailscale restarts or the address
  changes, the host starts listening again on the new one.
- Nothing a stranger can send reaches screen capture or input. Those start only after the
  connecting device has been let in.

## How the picture gets across

1. The host captures the primary display with DXGI Desktop Duplication. Windows reports a
   frame only when something changed, so a still screen sends nothing.
2. Each frame is converted to NV12 and compressed as H.264 in low-latency mode: no B-frames,
   one picture out for each picture in.
3. Frames travel on the video channel of the one TLS connection. The viewer acknowledges each
   one; the host pauses capturing when three are unacknowledged, so delay cannot build up
   on a slow link.
4. The viewer decodes on its own thread and draws with Direct2D, scaled to fit the window.
5. The mouse pointer is not part of the picture. The host sends its shape when it changes and
   the viewer shows it as the local pointer, so it follows your hand with no delay.

## How the clipboard is shared

- **What is shared:** plain text, and pictures such as screenshots. When a copy contains both,
  the text is used.
- **What is not shared:** copied files, and formatting (bold, tables, colours). Anything over
  32 MB stays on the PC it was copied on.
- **When:** only during a session with control. On connecting, whatever is already on the
  viewer's clipboard is offered to the host, so "copy here, connect, paste there" works.
  After that, each new copy on either PC goes to the other.
- **Everything you copy is shared, passwords included,** for as long as the session is open.
  Use `--no-clipboard` to turn sharing off.
- Large content travels in 32 KB pieces so that video and input are not held up behind it.
- Content placed on a clipboard by Floo is never sent back, so the two PCs cannot pass the
  same thing back and forth.

## Layout

- `src/Floo.Core` wire protocol (`Wire/`), identity, the admin panel's settings, password and
  service desk (`Security/`), connection and session logic for both sides (`Net/`), and
  clipboard sharing rules (`Clipboard/`). The frame format is documented in
  `Wire/Protocol.cs`. `Net/` also holds the access rules (`ViewerAccess.cs`), what the address
  book is built from (the Tailscale device list, the Floo check, the one-session lock, the
  captions in `PcCaptions.cs`), and the
  local pipes to the host and the service on the same PC. `Update/` checks and downloads signed releases, and asks the
  service on the same PC to install one.
- `src/Floo.Media` screen capture (`Capture/`), H.264 encoder and decoder (`Codec/`), pixel
  conversion, and the video self-check (`Diagnostics/`).
- `src/Floo.Desktop` the Windows clipboard, and its self-check.
- `src/Floo.Host` the host program: the service and agent (`ServiceMode.cs`), the running
  host (`HostRuntime.cs`), screen sharing (`DesktopSession.cs`), input, registering with
  Windows (`Installer.cs`), installing updates (`UpdateServer.cs`), the admin panel's pipe
  (`AccessServer.cs`) and the doctor.
- `src/Floo.Remote` the window that shows another PC's screen, its decoding, keyboard and mouse
  capture, and `RemoteConnection`, which opens a session.
- `src/Floo.App` `Floo.exe`: the address book, its icon in the notification area, the admin
  panel and its password window.
- `src/Floo.Setup` `FlooInstall.exe`: carries the other programs, unpacks them, and swaps
  them in place of an older version (`FileSwap.cs`).
- `tools/Floo.Release` the release key and signing; `tools/release.ps1` publishes a release.
- `tests/Floo.Tests` unit tests and loopback integration tests. They use made-up pictures
  and stand-in clipboards, and never look at the real screen or the real clipboard.
