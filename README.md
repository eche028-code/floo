# Floo

A self-hosted remote desktop tool for one person's own Windows PCs. The same install goes
on every PC: the **host** half lets that PC be controlled, the **viewer** half controls
another one. The PCs talk directly to each other over Tailscale.

Opening Floo shows an address book of your PCs: which are online, a Connect button for each,
and the way to pair with more. Any of your PCs can connect to any other, one at a time.

## Status

| Phase | What it delivers | State |
|---|---|---|
| 0 Groundwork | Pairing, encrypted connection, ping | Built; two-PC test pending |
| 1 See and control | Live screen, keyboard and mouse | Built and tested on one PC; two-PC test and tuning pending |
| 2 Clipboard | Text and pictures, both directions | Built and tested on one PC; two-PC test pending |
| 3 Always on | Installer, Windows service, login screen, survives restart | Installed and running on one PC; restart, login screen and two-PC test pending |
| Address book | Floo's window: your PCs, online or not, connect, pair; one connection at a time | Built; windows checked as drawings with made-up PCs; never connected from the window yet |
| Updates | One-click update from signed GitHub releases, for this PC and your other PCs | 0.5.0 released and installed on one PC, whose service fetches and checks releases; no PC has updated with the button yet (that needs a 0.5.1) |
| 4 Polish | Full screen, reconnect, tray status | Not started |

Still open:

- **Phase 3 is installed on one PC but unproven where it matters.** `FlooInstall.exe --quiet`
  has been run on one PC, with no viewer address, so its firewall rule admits the whole
  Tailscale range. Confirmed there, partly with `floo-host doctor`: the "Floo Host"
  service runs as SYSTEM, starts with Windows and is set to restart itself if it fails; it
  started the agent in the signed-in session, and the agent listens on the Tailscale address;
  Floo is listed under Installed apps with an Uninstall button; the three Start Menu entries,
  the firewall rule and the Ctrl+Alt+Del policy are in place. Still unproven: a viewer
  connecting to the service (none has been paired with it), capture of the login screen,
  lock screen and UAC prompts, Ctrl+Alt+Del, coming back after a restart (that PC has not
  restarted since), upgrading in place, and uninstalling.
- **The address book has not yet connected to a real PC.** Its windows have been drawn and
  checked with made-up PCs, it starts and closes cleanly, and it reads the real Tailscale
  device list. The rules underneath it (a second viewer turned away, taking over, one
  session per PC) are covered by loopback tests. A connection made from the window itself is
  untried.
- **Updating is untried on a real PC.** The pieces are tested on their own: the signature and
  download checks, a PC asking another to update over a real loopback connection, and the
  file swap, including its roll-back. A whole update (GitHub, service, installer, window
  reopening) can first be tried when a second release exists, since 0.5 has nothing newer to
  update to.
- **Floo 0.5.0 connects only between Windows 11 PCs.** It insisted on TLS 1.3, which Windows
  10 does not have, so on Windows 10 every connection failed. The code after 0.5.0 also
  accepts TLS 1.2, and all its tests pass on a Windows 10 PC; it is not released yet. Until a
  PC on 0.5.0 is updated, a Windows 10 PC cannot connect to it or ask it to update, so update
  that PC from its own Floo window.
- **Floo before 0.5 cannot update itself.** Each PC with 0.4 or older needs 0.5's
  `FlooInstall.exe` run on it once by hand (it upgrades in place, keeping its key and paired
  devices). From then on the Update button does it.
- The two-PC test. Keyboard, mouse and clipboard sharing cannot be tried from a PC to itself.
- GPU video encoding. Compression currently runs on the CPU with Microsoft's built-in encoder.
- Picture quality tuning. Text is sharp but fine coloured detail is softened a little.
- In view-only mode the remote pointer is not drawn.
- After a sign-out the screen moves to a new Windows session and the viewer is disconnected.
  Reconnecting by hand works; automatic reconnect is Phase 4.
- The installer and programs are not code-signed, so Windows may warn before running the
  installer on a PC it was copied to ("More info", then "Run anyway").

## Install

Run `FlooInstall.exe` on each PC. Windows asks for administrator rights, then the installer
explains what it will do, asks which PC may connect, and waits for a yes. It:

1. Copies the program to `C:\Program Files\Floo`. The service runs as SYSTEM, so its files
   must sit where only administrators can replace them.
2. Adds a Windows service, "Floo Host", that starts with Windows and restarts itself if it fails.
3. Adds one inbound firewall rule, "Floo host", for TCP port 38417, from the address you gave
   or from the whole Tailscale range (100.64.0.0/10) if you gave none.
4. Sets the Windows policy that lets a service press Ctrl+Alt+Del.
5. Lists Floo under **Settings > Apps > Installed apps**, with an Uninstall button.
6. Adds three Start Menu entries.
7. Starts the service.

Running a newer `FlooInstall.exe` over an older install upgrades it in place.

For scripts: `FlooInstall.exe --quiet --allow-from 100.x.x.x` asks nothing. `--view-only`,
`--no-clipboard` and `--no-sas` (leave the Ctrl+Alt+Del policy alone) are also accepted.

### After installing

From the Start Menu:

| Entry | What it does |
|---|---|
| **Floo** | The address book: your PCs, connect to one, or let another PC connect to this one |
| **Floo - check this PC** | Checks the settings a restart depends on; changes nothing |

Pairing is one-directional. To control PC B from PC A: on B, open Floo and choose **Let
another PC connect to this one** (Windows asks for administrator rights; the code shows in
its own window). On A, open Floo, choose **Add a PC**, pick B from the list and type the code.
To control A from B as well, do the same the other way round. With three PCs that all reach
each other, that is six pairings, each done once.

"Floo - check this PC" matters before you rely on a restart. It checks that Tailscale is set
to "Run unattended", that this PC's Tailscale key will not expire, and that the PC never
sleeps on mains power. Without the first there is no route to the PC until someone signs in.

### While connected

- Click the viewer window to send it your keyboard; click any other window to get it back.
- **Ctrl+Alt+End** sends Ctrl+Alt+Del to the remote PC. It is also in the window's menu
  (right-click the title bar). Ctrl+Alt+Del itself and Win+L always stay with the PC you are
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
list of paired devices are kept, so reinstalling needs no new pairing; the uninstaller says
where they are if you want them gone too.

## The address book

Floo.exe opens one window per signed-in user; opening Floo again brings it to the front.

- **PCs you can connect to** are the PCs this one has paired with, in name order. A green dot
  means Tailscale sees the PC online, grey offline, a hollow circle that Floo cannot tell
  (the PC is not on Tailscale, or Tailscale is not running here). Online status comes from
  this PC's own Tailscale program; no other PC is contacted until you connect.
- **Connect** opens the PC's screen in its own window. The row and the strip at the top say
  you are connected; **Disconnect** or closing that window ends it. **...** has "Watch only"
  and "Remove from this list". This PC itself, if paired with itself, opens watch-only.
- **Other Windows PCs on your Tailscale network** lists the ones not paired yet, with a
  **Pair...** button that opens "Add a PC" with that PC picked. Being listed lets no one in:
  pairing always needs the one-time code from the PC itself.
- **Add a PC** pairs so that this PC can connect to another. **Let another PC connect to this
  one** shows this PC's code, so that another PC can connect to this one.

## Updates

Floo updates from the releases published at https://github.com/eche028-code/floo/releases.
It installs one only when someone presses Update.

- **Checking.** Floo's window checks when it opens and every 6 hours while it is open;
  **Check for updates**, next to the version under the title, checks now. A check fetches one
  small file, `floo-update.json`, from the newest release. It sends nothing about this PC.
- **Update.** When a newer version is out, a strip at the top of the window says so, with
  **Update...**, **What's new** and **Not now**. Update... asks once. Then the "Floo Host"
  service downloads the installer, checks it and installs it. There is no administrator
  prompt, because the service already runs as SYSTEM. Floo's window closes, opens again in
  the new version, and says which version it came from.
- **Keeping your PCs in step.** The confirmation has **Also update my other PCs**, ticked, with
  the paired PCs that are online. Each is asked over its Floo connection to update itself the
  same way, and the PC you are at goes last. A PC that is offline, or in use from another PC,
  is left alone and named, so you can update it later with **Update Floo on ...** in its
  **...** menu. That asks before updating a PC in use, because it ends the session there.
- **When versions differ.** Connecting to a PC with an older Floo offers **Update** for that
  PC; connecting to one with a newer Floo offers to update this PC.
- **Who can start one.** On a PC, anyone signed in to it. From another PC, only a paired PC.
  Either way it can only install the newest signed release.
- **What is installed.** Only a release signed with Floo's release key. The key's public half
  is built into every copy of Floo (`src/Floo.Core/Update/ReleaseKeys.cs`); its private half
  stays on the PC that makes releases. The signature covers the installer's size and SHA-256,
  and the installer's own version stamp must match the release. A file changed on GitHub, or a
  release someone else publishes there, is refused.
- **What it changes.** The installer unpacks the new version beside the old one, stops the
  service, moves the old files aside and the new ones in, and starts the service. If any step
  fails, it puts the old files back and starts the old version again, so a failed update does
  not leave the PC unreachable. Paired devices, the firewall rule, the service's settings and
  the Ctrl+Alt+Del policy are left as they were. Files that an open Floo window still uses go
  at the next restart.
- **The log.** Each update is logged to
  `C:\Windows\System32\config\systemprofile\AppData\Local\Floo\host\updates\install.log`. If
  an update fails, Floo's window shows that log's last result.
- **A host run as an app** (`floo-host run`) cannot update itself; only the installed service can.

## Commands

Everything the Start Menu entries do is also a command, in `C:\Program Files\Floo`.
Commands that talk to the service need administrator rights and ask for them themselves.

| Command | What it does |
|---|---|
| `floo-host pair` | Print a one-time code for a new viewer |
| `floo-host status` / `logs` | What the running host reports; its recent log lines |
| `floo-host doctor` | Check the settings a restart depends on |
| `floo-host list` / `revoke <name>` | Show or remove paired viewers |
| `floo-host check` | Test capture, compression, input and the clipboard on this PC |
| `floo-host uninstall` | Remove Floo from this PC |
| `floo-host run --pair` | Share this PC without the service, while the window stays open |
| `Floo` | The address book window |
| `floo-viewer` | The same list as a text menu |
| `floo-viewer connect <host>` | Open a paired PC's screen directly |
| `floo-viewer connect <host> --view-only` | Watch without sending input |
| `floo-viewer connect <host> --no-clipboard` | Keep clipboards separate |
| `floo-viewer connect <host> --take-over` | Connect even if another PC is using it; that PC is disconnected |
| `floo-viewer ping <host>` | Measure the round trip |
| `floo-viewer watch <host>` | Receive the screen without showing it, and print speeds |
| `floo-viewer list` / `forget <host>` | Show or remove paired hosts |

`floo-host run` needs no install and no administrator rights, but you add the firewall rule
yourself, and it cannot show the login screen, the lock screen, UAC prompts or administrator
windows. Only the service can.

## Build

Needs the .NET 10 SDK.

```powershell
dotnet build Floo.slnx
```

```powershell
dotnet test Floo.slnx
```

To make `publish\FlooInstall.exe`, publish the three programs into `build\app`, then build
the installer, which packs that folder inside itself:

```powershell
dotnet publish src/Floo.Host -c Release -r win-x64 --self-contained true -p:DebugType=embedded -p:SatelliteResourceLanguages=en -o build/app
```

```powershell
dotnet publish src/Floo.Viewer -c Release -r win-x64 --self-contained true -p:DebugType=embedded -p:SatelliteResourceLanguages=en -o build/app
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
- **Local commands** (`pair`, `list`, `revoke`, `status`, `logs`) reach the agent over a pipe
  that accepts only administrators and SYSTEM.
- **Where things are kept.** The service's key, its list of paired viewers and its logs are
  under `C:\Windows\System32\config\systemprofile\AppData\Local\Floo`, which ordinary users
  cannot read or write. Logs hold device names, addresses and times; never screen content,
  typed keys or clipboard content.

## How trust works

- Each PC makes its own key pair the first time it runs. The private key is stored encrypted
  with Windows DPAPI: under `%LOCALAPPDATA%\Floo` for the viewer and for a host run as an
  app, and under the SYSTEM profile for the service.
- A pairing code carries part of the host's key hash and a one-time secret. The viewer checks
  the host's key against the code before sending the secret, so a machine in between cannot
  pose as the host. The code works once, expires after 5 minutes, and closes after 5 wrong guesses.
- After pairing, every connection is TLS with a certificate on both sides: TLS 1.3 when both
  PCs have it, TLS 1.2 when one runs Windows 10, which has no TLS 1.3. Over TLS 1.2 Floo
  accepts only ECDHE key exchange with AES-GCM, so every connection has forward secrecy and
  authenticated encryption; one that falls short is closed. Each side accepts only the exact
  key it pinned at pairing.
- Under TLS 1.2 the two certificates, which carry the PCs' names, are sent before encryption
  starts. They still travel inside Tailscale's own encryption.
- The host listens on its Tailscale address only. If Tailscale restarts or the address
  changes, the host starts listening again on the new one.
- Nothing a stranger can send reaches screen capture or input. Those start only after the
  viewer's key has matched a paired one.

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

- `src/Floo.Core` wire protocol (`Wire/`), identity and pairing (`Security/`), connection and
  session logic for both sides (`Net/`), and clipboard sharing rules (`Clipboard/`).
  The frame format is documented in `Wire/Protocol.cs`. `Net/` also holds what the address
  book is built from: the Tailscale device list, the one-session lock, and the local control
  pipe to the host on the same PC. `Update/` checks and downloads signed releases, and asks the
  service on the same PC to install one.
- `src/Floo.Media` screen capture (`Capture/`), H.264 encoder and decoder (`Codec/`), pixel
  conversion, and the video self-check (`Diagnostics/`).
- `src/Floo.Desktop` the Windows clipboard, and its self-check.
- `src/Floo.Host` the host program: the service and agent (`ServiceMode.cs`), the running
  host (`HostRuntime.cs`), screen sharing (`DesktopSession.cs`), input, registering with
  Windows (`Installer.cs`), installing updates (`UpdateServer.cs`) and the doctor.
- `src/Floo.Remote` the window that shows another PC's screen, its decoding, keyboard and mouse
  capture, and `RemoteConnection`, which opens a session. Shared by both programs below.
- `src/Floo.App` `Floo.exe`, the address book: its window, "Add a PC" and the pairing code.
- `src/Floo.Viewer` the `floo-viewer` command: text menu, pairing, connect, ping and watch.
- `src/Floo.Setup` `FlooInstall.exe`: carries the other programs, unpacks them, and swaps
  them in place of an older version (`FileSwap.cs`).
- `tools/Floo.Release` the release key and signing; `tools/release.ps1` publishes a release.
- `tests/Floo.Tests` unit tests and loopback integration tests. They use made-up pictures
  and stand-in clipboards, and never look at the real screen or the real clipboard.
