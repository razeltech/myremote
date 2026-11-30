# Changelog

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
