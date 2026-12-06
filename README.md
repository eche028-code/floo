# Porthole

A self-hosted remote desktop tool for one person's own Windows PCs. The same build goes on
every PC: the **host** half runs on the PC being controlled, the **viewer** half on the PC
you are sitting at. The PCs talk directly to each other over Tailscale.

"Porthole" is a working name.

## Status

| Phase | What it delivers | State |
|---|---|---|
| 0 Groundwork | Pairing, encrypted connection, ping | Done on one PC; two-PC test pending |
| 1 See and control | Live screen, keyboard and mouse | Not started |
| 2 Clipboard | Text and images, both directions | Not started |
| 3 Always on | Windows service, login screen, survives restart | Not started |
| 4 Polish | Full screen, reconnect, tray status | Not started |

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
dotnet publish src/Porthole.Host -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:DebugType=embedded -o publish
```

```powershell
dotnet publish src/Porthole.Viewer -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:DebugType=embedded -o publish
```

## Try it

On the PC to be controlled:

```powershell
.\porthole-host.exe run --pair
```

It prints its Tailscale address and a one-time code. On the other PC:

```powershell
.\porthole-viewer.exe pair <address> <code>
```

```powershell
.\porthole-viewer.exe ping <host name>
```

After pairing, `ping` needs no code. Other commands: `porthole-host list`, `porthole-host revoke <name>`,
`porthole-viewer list`, `porthole-viewer forget <name>`.

Pairing is one-directional. To control in the other direction, run the host on the second PC
and pair the first PC's viewer with it.

The host PC needs an inbound Windows Firewall rule for TCP port 38417, limited to the other
PC's Tailscale address.

## How trust works

- Each PC makes its own key pair the first time it runs. The private key is stored encrypted
  with Windows DPAPI under `%LOCALAPPDATA%\Porthole`.
- A pairing code carries part of the host's key hash and a one-time secret. The viewer checks
  the host's key against the code before sending the secret, so a machine in between cannot
  pose as the host. The code works once, expires after 5 minutes, and closes after 5 wrong guesses.
- After pairing, every connection is TLS 1.3 with a certificate on both sides. Each side
  accepts only the exact key it pinned at pairing.
- The host listens on its Tailscale address only.

## Layout

- `src/Porthole.Core` shared library: wire protocol (`Wire/`), identity and pairing (`Security/`),
  connection logic for both sides (`Net/`). The frame format is documented in `Wire/Protocol.cs`.
- `src/Porthole.Host` and `src/Porthole.Viewer` command-line front ends.
- `tests/Porthole.Tests` unit tests and loopback integration tests.
