# Changelog

## [1.1.2] - 2026-12-16 — In-app self-update, versioned executable, and title bar version
Works with `1.0.0`, `1.1.0`, and `1.1.1` on the other PC.

### Updates & Packaging
- **One-click verified in-app self-update:** Clicking **Update now** on the update banner downloads the newer release executable with live progress, verifies its PE header and SHA-256 checksum against GitHub Releases, swaps the portable executable safely after exit, and relaunches automatically (preserving all settings, Device ID, and known devices).
- **Versioned executable & window title:** Published binaries are named `MyRemote-<version>.exe` (with `.pdb` debug symbols omitted from `release/`), and the main window title displays `MyRemote <version>`.
- **Installer script update:** `installer/Install-MyRemote.ps1` now locates any `MyRemote*.exe` in `release/`.

## [1.1.1] - 2026-12-16 — Floating host bar, chat toast, update check, and permission request fix
Works with `1.0.0` and `1.1.0` on the other PC.

### Host session & notifications
- **Floating control bar when minimized:** Minimizing the host session panel during an active or waiting session now switches to a compact, draggable, always-on-top bar showing connection status, timer, quick **Controls** dropdown, **Mic** toggle, **Restore**, and **End** buttons. The remote helper cannot click, toggle, or drag this bar.
- **Incoming chat popup notification:** When a chat message arrives while the host session panel is minimized/inactive (or while the viewer chat drawer is closed/inactive), a non-focus-stealing toast pops up at bottom-right; clicking it opens and focuses the chat.
- **Auto-detect update notification:** On startup (and via **Check for updates** in About), MyRemote checks GitHub Releases asynchronously and shows a dismissible update banner with **Download** and **Release notes** links when a newer version is available.

### Fixed
- **Repeated permission requests getting stuck or dropped:** Sequential or fast permission requests (for example asking for Control and then File transfer, or asking again after a prompt) no longer leave the viewer stuck in *"waiting for the remote user"* or block other permissions behind a single global 10 s timer. Cooldowns are now tracked per permission, concurrent requests merge into the open host prompt, and answering directly via a permission tile clears the pending prompt.

## [1.1.0] - 2026-12-16 — Smoother, more reliable, both directions
Works with 1.0.0 on the other PC. The new features need 1.1.0 on both.

### Connections
- **Fixed: after changing the network (Wi-Fi, hotspot, cable) the PC stayed offline until MyRemote was restarted.** It
  now goes online again by itself within a few seconds, also when the network went away without notice.
- **Fixed: the other PC answered, but no connection was made.** Some internet providers move a PC to another public port
  when the other PC's packet arrives first. Each PC now opens its own side of the path before the other one starts
  sending, and makes further attempts on new ports.
- **Mobile hotspot to normal Wi-Fi** has a better chance: when one network uses another port for every connection, the
  other PC opens the small range of ports around it. Two such networks together still need a relay.
- **Reconnects by itself after a lost connection.** The viewer stays open and continues for up to two minutes, on the
  local network or over the internet. The helped person does not click Accept again; their session panel shows who may
  come back and for how long, and **End session**, closing the panel or Ctrl+Alt+F12 stops it. Only the same verified
  device can continue, with at most the permissions it had. A session that somebody ended is never continued.
- The "could not connect" message says which network is in the way, when that can be measured.

### Both directions at once
- **Somebody can connect to your PC while you are connected to another one.** Each session has its own permissions.
- While somebody is connected to your PC, the window showing the other PC is left out of what they see, and they cannot
  operate it.

### Smoother
- **Only the parts of the screen that change are sent**, instead of the whole screen every time. Typing shows up much
  sooner on slow connections, and text is sent at full size. Large changes arrive quickly in lower quality and turn
  sharp a moment later.
- Mouse, keyboard and picture no longer wait behind a long queue of picture or file data.
- The pointer shows the shape it has on the remote PC (text, hand, resize).

### Copy and paste of files and folders
- **To the remote PC:** copy files here, press Ctrl+V there. Or drag them onto the picture.
- **From the remote PC:** copy files there, choose **Copy to this PC**, then paste.
- The person being helped is asked before files enter or leave their PC: decline, allow once, or allow for this session.
- **Send files** takes several files at once.

### Also fixed
- Ending a session over the internet could look like a lost connection on the other PC. The reason now arrives.
- The list of screens could get lost at the start: no screen picker, and wrong mouse positions with several screens.
- On a local network, the rest of an old connection could end a session that had just started.
- **End** could hang for a while when the connection was already dead; a dead connection is noticed after 15 seconds.
- Letting go of the mouse outside the picture, or losing the connection in the middle of a drag or shortcut, left the
  button or key pressed on the remote PC.
- The last mouse position could be lost, so the pointer stopped next to the target.
- Copied text could be sent back to the PC it came from.
- Picture settings of one helper were kept for the next one.
- A half-received file stayed on disk when the session ended.

## [1.0.0] - 2026-11-30 — First public release
Wire protocol v6. Both PCs must run the same version.

### Consent and control
- Every connection needs a yes on the other PC. The request window shows who is connecting, their verified
  identity and security code, and permission tiles (control, clipboard, files, voice, chat, protect system tools).
  Accept unlocks after 1.5 s; unanswered requests are declined automatically.
- After Accept the same window becomes the **session panel**: timer, permissions that can be changed at any time,
  Allow / Deny for the helper's requests, chat, microphone and End session. It moves to the bottom-right corner,
  and the main window minimizes so the helper sees the desktop.
- The helper can **ask for more access** during a session (⚙ menu, or **Ask them** on "not allowed" messages).
  Asking never grants anything by itself; at most one prompt every 10 s.
- The helper can never operate MyRemote's own windows. They may only move them by the title bar or minimize them.
  **Protect system tools** (on by default) also blocks Command Prompt, PowerShell, Windows Terminal, Task Manager,
  Registry Editor, Windows Security and MMC. **Ctrl+Alt+F12** ends a session at any time.

### Identity and security
- Device IDs are derived from each PC's own security key (protected with Windows DPAPI). Connections use a signed
  handshake bound to the encrypted channel; known devices are pinned, new ones are clearly marked.
- Every message is checked for direction, session token and permission; sizes and rates are limited before consent.
- Received files are marked as downloaded from the internet, so Windows warns before running them.

### Connections (no paid servers)
- Same network: automatic discovery and direct TLS connection.
- Different networks: connect by Device ID through a free signaling service, then directly between the PCs
  (WebRTC, both PCs try to reach each other), with encrypted dial-back as a fallback.
- Recent cards show **Online / Offline**; a PC only tells devices it already knows that it is online.
- Not possible yet: both PCs behind carrier-grade NAT (needs a relay server).

### Session
- Screen with multiple monitors, quality presets (automatic on slow links), full screen (F11).
- Mouse and keyboard, including shortcuts (Alt+Tab, Windows key…) while the session window is focused.
- Clipboard text, file transfer with SHA-256 verification, chat, two-way voice.
- Heartbeats detect dead connections; **Reconnect** after a session ends.

### App
- Main window with your Device ID, Copy ID / Invite, Recent and On this network tabs with wallpaper cards.
- Themed dialogs throughout, Connecting dialog with a working Cancel (the app never freezes while connecting).
- Settings: General, Incoming requests (defaults, only known devices may ask), Viewing, Connection, Known devices,
  Network test. Session history, logs viewer (local time), light and dark theme, tray icon.
- One portable `MyRemote.exe`, no installation.
