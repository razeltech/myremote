# MyRemote — Project Guide (read this first)

Consent-first Windows→Windows remote desktop. C# / .NET 9 / WPF. ~10k LOC. Version **1.1.0** (wire protocol v6).
Owner goal: the owner's **own security-first** remote desktop for supporting their clients (small private
distribution, not for sale), **zero running cost** (no paid servers), no AnyDesk-style session limits. Do not suggest
third-party tools as replacements. Keep AI/assistant names out of file and folder names.

Read next: [SECURITY.md](SECURITY.md) (threat model + contributor rules), [NETWORKING.md](NETWORKING.md)
(connection paths), [TODO.md](TODO.md) (task status), [ROADMAP.md](ROADMAP.md) (phases). Older docs
(ARCHITECTURE/PROGRESS/TEST_REPORT/DEVELOPMENT_PLAN/prompt.md) are historical; trust the code and this file.

## Build / test / ship
```powershell
dotnet build MyRemote.sln -c Release           # 0 warnings expected
dotnet test tests/MyRemote.Tests                 # 164 tests; WebRtcLiveDiagnosticTests use the real internet (0.peerjs.com)
dotnet publish src/MyRemote.Desktop/MyRemote.Desktop.csproj -c Release -r win-x64 --self-contained true -o release -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:IncludeAllContentForSelfExtract=true -p:EnableCompressionInSingleFile=true
```
Runtime data: `%LOCALAPPDATA%\MyRemote\` (`myremote.db` SQLite, `logs\`). Received files: `Downloads\MyRemote`.
Opt-in probes: `MYREMOTE_UPNP_PROBE=1` → `Upnp_ReadOnlyProbe` (never opens a port); `MYREMOTE_TURN_URL/USER/PASS` → `Turn_Relay_Probe`.

## Projects (Desktop → everything; libs → Core)
| Project | TFM | Contents |
|---|---|---|
| `Core` | net9.0 | Models (`SessionModels.cs`: `ConnectionState`, `SessionPermissions`, `TransportMode` incl. `InternetReverse`, `SessionRequest`/`RemoteSession` with security code + known flag, `KnownPeer`, `AppSettings`), interfaces (`IRepositories.cs`: `IDeviceSigner`, `IKnownPeersRepository`, `ISessionManager` with atomic `TryTransition`), `SessionManager`, `RollingFileLogger` |
| `Security` | net9.0 | `DeviceKeyCrypto` (self-certifying Device ID = PBKDF2(SPKI) → 9 digits; security code; ECDSA verify), `InputSanitizer` (names/chat), `SecurityService` (session tokens, rate limits) |
| `Storage` | net9.0-windows | `SqliteDeviceIdentityProvider` (= `IDeviceSigner`; DPAPI-protected key; ID derived from key), `SqliteKnownPeersRepository`, `SqliteSettingsRepository` (TURN password DPAPI), history |
| `ScreenCapture` | net9.0-windows | `ScreenGrabber` (reusable GDI buffer) → `ScreenTileEncoder` (changed 64-px cells, byte budget, half size for large changes, sharpening when quiet) → `ScreenTileCodec` (strict parser). `Win32ScreenCaptureService` = whole JPEG for 1.0.x viewers. `JpegInfo` (header check against decompression bombs) |
| `Input` | net9.0-windows | `SendInput` injector gated by token + permission |
| `Network` | net9.0 | transports (below), `Protocol/` (`WireFraming`, `WireMessages`, `SessionHandshake`), `SessionFrameDispatcher` (all in-session rules), `PeerTrustService` (pinning), `Reverse/` (UPnP, dial-back, frame channels), LAN discovery, STUN diagnostics |
| `FileTransfer` | net9.0 | ordered chunk writes, size guard, sanitized names, SHA-256, Mark of the Web; `FileBundle` (safe pack/unpack for copy and paste) |
| `Desktop` | net9.0-windows | WPF exe. `App.xaml.cs` = DI root + tray + single instance. `RemoteSessionCoordinator` = glue. `MainWindow` (host dashboard, chat, Known devices, Ctrl+Alt+F12), `HostSessionWindow` (consent, then session panel), `SessionViewerWindow` (controller), `ClipboardMonitor`, `VoiceAudioService` |
| `Tests` | xUnit | `TestNodes.cs` (simulated installs), `SecurityHardeningTests` (attack tests), `Phase0RegressionTests`, live internet tests |

## Security handshake (both transports) — `Protocol/SessionHandshake.cs`
1. Channel opens (TLS or WebRTC DTLS). Before authentication: frames ≤ 8 KB only.
2. **Host → `HostHello`** {DeviceId, PublicKey, HostNonce, Signature over (binding, nonce, id)}.
3. Controller verifies: key derives the claimed ID, ID equals the one dialed (`expectedDeviceId`), signature over
   **its own view** of the channel binding (`tls:`+cert hash / `dtls:`+sorted SDP fingerprints) → MITM detected; pin check.
4. **Controller → `HelloRequest`** signed over (binding, host nonce, own nonce, both IDs, permissions, display name).
5. Host verifies the same way (internet: ID must equal the OFFER's sender), pin check → **consent dialog** (shows
   verified ID, security code, NEW/known) → `ApprovalResponse` (granted ∩ requested + 256-bit session token) → pin
   both keys → `SessionManager.StartSession` → frame limit raised to 16 MB.
6. In session: `SessionFrameDispatcher.Dispatch` enforces direction + token + permission for every message.
Never sign without `SessionHandshake.IsUsableBinding`. Bump `ProtocolInfo.CurrentVersion` on incompatible changes.

## Transports
- **`RemotePeerTransport`: LAN / direct IP.** TCP 48720, host = TLS server (self-signed cert; trust comes from the
  signed HostHello bound to it). `ConnectAsync(..., expectedDeviceId)`: discovery-based connects pass the announced ID.
- **`WebRtcPeerTransport`: internet by Device ID.** Free PeerJS signaling (`0.peerjs.com`, peer id `myremote-<digits>`).
  Each connection is an `Attempt` (stale callbacks are ignored by reference check). Candidate **channels** race:
  - `DataChannelFrameChannel`: direct WebRTC (STUN; optional own TURN; no public TURN; OpenRelay is dead).
  - `TlsFrameChannel` via `Reverse/`: one-time TLS listener (random port, one-time cert + ticket, UPnP lease 2 min,
    IPv6/LAN addresses) advertised in the OFFER (`myremoteReverse`, host dials controller after 2.5 s) **and** in the
    ANSWER (controller dials host after ~3.5 s). The dialer filters targets with `ReverseEndpointPolicy`
    (public or own subnet only) and pins the cert hash.
  - Controller: the first channel delivering a valid HostHello wins; host: the first channel to open wins. Losers,
    the listener and the router port are closed immediately.
  - Controller phases and errors: answer (15 s; `EXPIRE` = offline) → verified channel (30 s; "no network path…")
    → consent (60 s + margin). `ActivePath` gives the path label shown in the viewer.
  - Test seam: `TestDisableDirectPath` forces the reverse path; `UpnpPortMapper.Enabled=false` in tests.
- Routing in `MainViewModel.ConnectAsync`: ID found by LAN discovery → LAN (with expected ID); ID → internet; `IP[:port]` → LAN.

## Session flow after consent
`RemoteSessionCoordinator.OnSessionChanged` (new SessionId, IsHost) starts `StreamAsync`. The viewer announces its
abilities in `QualitySettings.Features`; the host answers with `PeerFeatures`. **Never send message types above 22 to a
peer that did not announce them** (1.0.x closes a TLS session on unknown types). `LinkSpeed` keeps the WebRTC queue at
about 0.1 s of the measured speed; all data shares one ordered channel, so queue = input delay. `SctpTuning` sets a
private field of SIPSorcery (a test notices if it is renamed). `RemoteScreenPainter` must never drop an update.
Files: offer → question on the host → `FileAccept` → binary chunks → SHA-256 + Mark of the Web. Copy and paste:
`FilePasteService` (both roles), viewer part in `SessionViewerWindow.Files.cs`. `ClipboardMonitor`
syncs automatically (text, ≤ 256 KB) only with the Clipboard permission. Chat goes both ways (sanitized, capped).
Host controls: permission tiles (token-checked `PermissionUpdate`), End session, **Ctrl+Alt+F12**.

## Both directions at once
The app has two `RemoteSessionCoordinator`s (created in `App.xaml.cs`): the main one for whoever connects to this PC, and
the one given to `UseForOutgoing` for sessions this PC starts. Each has its own `SessionManager`, transports and files; the
main one owns the listener, discovery, clipboard monitor and host panel. Only one registration per Device ID is possible,
so the outgoing `WebRtcPeerTransport` uses the main one's signaling (`ShareSignalingWith`); messages are handed to the
side that is connecting to their sender. The same PC cannot be connected in both directions. While somebody is connected
here, `SessionViewerWindow.Privacy.cs` keeps viewer windows out of the captured picture.

## Lost connection and reconnect
- **Ended or lost?** `IPeerTransport.ConnectionLost` is set before `SessionDisconnected`. `DisconnectAsync` = a person
  ended it: the local session ends at once, then the goodbye gets up to about 1.5 s to leave before the channel closes.
  `Drop` = the link is dead (the watchdog after 15 s without data), no goodbye. Never close a channel right after sending.
- **Host:** `SessionResume` holds the device ID and permissions of a lost session for 2 minutes and answers every request
  first (`HandleIncomingApprovalAsync`). `HostSessionWindow.SetWaiting` shows it; without that window there is no waiting.
- **Helper:** `SessionViewerWindow.Reconnect.cs` keeps the window and replaces `_transport`;
  `RemoteSessionCoordinator.ReconnectAsync` tries the local address first, then the internet, with `Resume = true` in the
  hello. Every try is a complete new handshake, session and token. Both PCs must announce `PeerFeature.Resume`.
- The monitor list arrives before the viewer window exists, so the coordinator keeps it (`RemoteMonitorList`).

## Conventions
- Primary constructors, records for DTOs, `ConfigureAwait(false)` in libs, System.Text.Json defaults.
- Transports raise events on network threads; UI work goes through `Application.Current.Dispatcher`.
- Every new message: add it to `SessionFrameDispatcher` (direction, token, permission) plus an attack test.
- No unattended access without an explicit opt-in design (see ROADMAP). Consent is the core control.
- Version: `<Version>` in `MyRemote.Desktop.csproj` is the only source; add a CHANGELOG entry per release.
- Python patch scripts / heredocs can mangle `\r\n` escapes in C# strings; check SSDP/SOAP strings after edits.

## Known limitations (open work)
- Both sides behind CGNAT with no IPv6 → no free path (needs a relay: planned "home relay" mode or own TURN).
  The developer's own network is CGNAT (router WAN 172.16.x.x), so path 2 doesn't work there.
- Signaling metadata is visible to `0.peerjs.com` (IDs, IPs in setup messages). Next: encrypt signaling for known devices.
- Reconnect covers two minutes and needs MyRemote running on both PCs (not after a restart); video is JPEG parts (next: scroll detection, DXGI, H.264); no UAC/lock-screen control (Phase 4 service);
  input lacks Unicode text.
- Unsigned exe → SmartScreen warning (code signing in Phase 6).

## Where to change what
- New permission → `SessionPermissions` + `HostSessionWindow` tile + `SessionFrameDispatcher`.
- Capture/codec → implement `IScreenCaptureService`, swap the DI registration in `App.xaml.cs`.
- Connection paths → `WebRtcPeerTransport` (attempt/channel logic), `Reverse/*`.
- Trust UI → `MainViewModel.KnownDevices` / `ForgetKnownDeviceAsync`, Settings section in `MainWindow.xaml`.
- Troubleshooting: the logs show each ICE candidate, the channel candidates ("Channel candidate open: …"),
  "Remote PC verified as … over …", UPnP results and every security rejection.
