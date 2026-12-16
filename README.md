# MyRemote

*By [Razel Tech](https://github.com/razeltech)*

**MyRemote** is a free, open-source, consent-first remote desktop for Windows, built with **.NET 9** and **WPF**.
It is made for helping people you know — family, friends, your own clients — without accounts, subscriptions or
time limits, and without anyone being able to get in unnoticed.

![Main window](docs/screenshots/main-home.png)

## Why MyRemote
- **Nobody gets in without a yes.** Every connection shows a request window on the other PC. Nothing happens
  until that person clicks Accept; unanswered requests are declined automatically.
- **Verified identity.** Each PC has a Device ID derived from its own security key. Connections are signed
  and checked end to end, so no one can pretend to be your PC — even the connection service in between can't.
  First-time connections are marked *NEW device* with a security code you can compare.
- **The person being helped stays in charge.** They choose what you may do and can change it at any time.
  MyRemote's own windows and (optionally) system tools such as Command Prompt, PowerShell, Task Manager and
  Registry Editor can't be operated remotely. **Ctrl+Alt+F12** ends a session instantly.
- **Free to run.** Same network: direct and encrypted, no internet needed. Different networks: connects by
  Device ID through a free signaling service, then directly between the PCs — no paid servers.
- **Portable.** One `MyRemote.exe`, no installation, no runtime to install.

## A session, step by step

| 1. Connect by Device ID | 2. They decide | 3. During the session |
|---|---|---|
| ![Connecting](docs/screenshots/dialog-connecting.png) | ![Request](docs/screenshots/host-request.png) | ![Session panel](docs/screenshots/host-session.png) |
| Type their ID or click a recent card (green = online). | Verified identity, permission tiles, auto-decline. | Change permissions, answer requests, chat, mic, end. |

## Features
- Screen view with multiple monitors, quality presets and full screen (`F11`); only changed parts are sent, which keeps slow links usable
- Mouse and keyboard, including shortcuts (Alt+Tab, Windows key…) while the session window is focused
- Ask for more access during a session (control, clipboard, files, voice, chat) — the other side allows or denies
- Clipboard text sync, copy and paste of files and folders in both directions (the helped person is asked), chat, two-way voice
- Reconnects by itself after a lost connection (Wi-Fi drop, change of network) for up to two minutes; the helped person sees it and can stop it
- Both directions at once: somebody can connect to your PC while you help another one, without seeing that PC
- Recent connections as cards with wallpaper preview and online / offline status
- Known devices, session history, logs viewer (local time), light and dark theme
- Local network discovery; Windows Firewall rule offered with one click

## What it can't do (yet)
- Connect when **both** PCs are behind strict provider networks (typical for mobile data/hotspots) — that needs a relay
  server. With one of them it depends on the provider. See [NETWORKING.md](NETWORKING.md).
- UAC prompts, the lock screen and Ctrl+Alt+Del (would need a Windows service).
- Unattended access — by design, someone must accept every session. Only a session that was cut off can continue, for two minutes.

## Download & run
Download `MyRemote.exe` from the [Releases](https://github.com/razeltech/myremote/releases) page and double-click
it (Windows 10/11, x64). Both PCs should run the same version. Windows SmartScreen may warn because the exe isn't
code-signed: choose *More info → Run anyway*.

## Build from source
Requires the **.NET 9 SDK** on Windows:
```powershell
dotnet build MyRemote.sln -c Release
dotnet test tests/MyRemote.Tests/MyRemote.Tests.csproj -c Release
dotnet publish src/MyRemote.Desktop/MyRemote.Desktop.csproj -c Release -r win-x64 --self-contained true -o release -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:IncludeAllContentForSelfExtract=true -p:EnableCompressionInSingleFile=true
```
Some tests use the internet (the free signaling service) to check real connections.

The screenshots above are rendered by `tests/MyRemote.Tests/UiPreviewTests.cs` from made-up demo data
(set `MYREMOTE_RENDER_DIR` to a folder to regenerate them).

## Documentation
- [Architecture](ARCHITECTURE.md)
- [Security model](SECURITY.md)
- [Networking: how PCs find and reach each other](NETWORKING.md)
- [Free serverless signaling setup & capacity guide](signaling/README.md)
- [Installation](INSTALLATION.md)
- [Troubleshooting](TROUBLESHOOTING.md)
- [Test report](TEST_REPORT.md)
- [Changelog](CHANGELOG.md)

## Author
**MyRemote** is made and maintained by **[Razel Tech](https://github.com/razeltech)**.
Bug reports and ideas are welcome in the [issues](https://github.com/razeltech/myremote/issues).

## License
[MIT License](LICENSE) · Copyright © 2026 Razel Tech
