# Porthole

A self-hosted remote desktop tool for one person's own Windows PCs. The same build goes on
every PC: the **host** half runs on the PC being controlled, the **viewer** half on the PC
you are sitting at. The PCs talk directly to each other over Tailscale.

"Porthole" is a working name.

## Status

| Phase | What it delivers | State |
|---|---|---|
| 0 Groundwork | Pairing, encrypted connection, ping | Built; two-PC test pending |
| 1 See and control | Live screen, keyboard and mouse | Built and tested on one PC; two-PC test and tuning pending |
| 2 Clipboard | Text and pictures, both directions | Built and tested on one PC; two-PC test pending |
| 3 Always on | Windows service, login screen, survives restart | Not started |
| 4 Polish | Full screen, reconnect, tray status | Not started |

Still open in Phases 1 and 2:

- The two-PC test. Keyboard, mouse and clipboard sharing cannot be tried from a PC to itself.
- GPU video encoding. Compression currently runs on the CPU with Microsoft's built-in encoder.
- Picture quality tuning. Text is sharp but fine coloured detail is softened a little.
- In view-only mode the remote pointer is not drawn.
- The host runs as an ordinary app, so it cannot type into administrator windows or UAC
  prompts, and it stops at the lock screen. Phase 3 removes these limits.

## Build and test

Needs the .NET 10 SDK.

```powershell
dotnet build Porthole.slnx
```

```powershell
dotnet test Porthole.slnx
```

Self-contained executables for a PC without .NET installed (run once per project):

```powershell
dotnet publish src/Porthole.Host -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=embedded -o publish
```

```powershell
dotnet publish src/Porthole.Viewer -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=embedded -o publish
```

## Use it

On the PC to be controlled, first check that it can capture, compress, inject input and use
the clipboard. The check does not disturb the desktop or touch what you have copied:

```powershell
.\porthole-host.exe check
```

Then start it. The first time, add `--pair` to get a one-time code:

```powershell
.\porthole-host.exe run --pair
```

On the other PC, pair once with the address and code the host printed:

```powershell
.\porthole-viewer.exe pair <address> <code>
```

From then on, open the remote screen with no code:

```powershell
.\porthole-viewer.exe connect <host name>
```

Click the viewer window to send it your keyboard; click any other window to get your
keyboard back. Ctrl+Alt+Del and Win+L always stay with the PC you are sitting at.

Copy on one PC and paste on the other. See "How the clipboard is shared" below.

Other commands:

| Command | What it does |
|---|---|
| `porthole-host run --view-only` | Viewers can watch but not control; clipboard not shared |
| `porthole-host run --no-clipboard` | Full control, but clipboards stay separate |
| `porthole-viewer connect <host> --no-clipboard` | The same choice, made on the viewer |
| `porthole-host list` / `revoke <name>` | Show or remove paired viewers |
| `porthole-viewer connect <host> --view-only` | Watch without sending input |
| `porthole-viewer ping <host>` | Measure the round trip |
| `porthole-viewer watch <host>` | Receive the screen without showing it, and print speeds |
| `porthole-viewer list` / `forget <host>` | Show or remove paired hosts |

Pairing is one-directional. To control in the other direction, run the host on the second PC
and pair the first PC's viewer with it.

The host PC needs an inbound Windows Firewall rule for TCP port 38417, limited to the other
PC's Tailscale address.

Only one viewer has the screen at a time. A new connection takes over from an older one.

## How trust works

- Each PC makes its own key pair the first time it runs. The private key is stored encrypted
  with Windows DPAPI under `%LOCALAPPDATA%\Porthole`.
- A pairing code carries part of the host's key hash and a one-time secret. The viewer checks
  the host's key against the code before sending the secret, so a machine in between cannot
  pose as the host. The code works once, expires after 5 minutes, and closes after 5 wrong guesses.
- After pairing, every connection is TLS 1.3 with a certificate on both sides. Each side
  accepts only the exact key it pinned at pairing.
- The host listens on its Tailscale address only.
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
- **When:** only during a `connect` session with control. On connecting, whatever is already
  on the viewer's clipboard is offered to the host, so "copy here, connect, paste there" works.
  After that, each new copy on either PC goes to the other.
- **Everything you copy is shared, passwords included,** for as long as the session is open.
  Use `--no-clipboard` on either side to turn sharing off.
- Large content travels in 32 KB pieces so that video and input are not held up behind it.
- Content placed on a clipboard by Porthole is never sent back, so the two PCs cannot pass
  the same thing back and forth.

## Layout

- `src/Porthole.Core` wire protocol (`Wire/`), identity and pairing (`Security/`), connection
  and session logic for both sides (`Net/`), and clipboard sharing rules (`Clipboard/`).
  The frame format is documented in `Wire/Protocol.cs`.
- `src/Porthole.Desktop` the Windows clipboard, and its self-check.
- `src/Porthole.Media` screen capture (`Capture/`), H.264 encoder and decoder (`Codec/`),
  pixel conversion, and the self-check (`Diagnostics/`).
- `src/Porthole.Host` the host program: screen sharing session and input injection.
- `src/Porthole.Viewer` the viewer program: window, decoding, keyboard and mouse capture.
- `tests/Porthole.Tests` unit tests and loopback integration tests. They use made-up pictures
  and stand-in clipboards, and never look at the real screen or the real clipboard.
