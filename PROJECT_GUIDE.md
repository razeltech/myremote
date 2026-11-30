# MyRemote — Project Guide (read this first)

Consent-first Windows→Windows remote desktop. C# / .NET 9 / WPF. ~8k LOC. Version **1.0.0** (wire protocol v6).
Owner goal: the owner's **own security-first** remote desktop for supporting their clients (small private
distribution, not for sale), **zero running cost** (no paid servers), no AnyDesk-style session limits. Do not suggest
third-party tools as replacements. Keep AI/assistant names out of file and folder names.

Read next: [SECURITY.md](SECURITY.md) (threat model + contributor rules), [NETWORKING.md](NETWORKING.md)
(connection paths), [TODO.md](TODO.md) (task status), [ROADMAP.md](ROADMAP.md) (phases). Older docs
(ARCHITECTURE/PROGRESS/TEST_REPORT/DEVELOPMENT_PLAN/prompt.md) are historical; trust the code and this file.

## Build / test / ship
```powershell
dotnet build MyRemote.sln -c Release           # 0 warnings expected
dotnet test tests/MyRemote.Tests                 # 69 tests; WebRtcLiveDiagnosticTests use the real internet (0.peerjs.com)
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
| `ScreenCapture` | net9.0-windows | GDI capture → JPEG (monitor list cached 2 s); `JpegInfo` (header check against decompression bombs) |
| `Input` | net9.0-windows | `SendInput` injector gated by token + permission |
| `Network` | net9.0 | transports (below), `Protocol/` (`WireFraming`, `WireMessages`, `SessionHandshake`), `SessionFrameDispatcher` (all in-session rules), `PeerTrustService` (pinning), `Reverse/` (UPnP, dial-back, frame channels), LAN discovery, STUN diagnostics |
| `FileTransfer` | net9.0 | ordered chunk writes, size guard, sanitized names, SHA-256, Mark of the Web |
| `Desktop` | net9.0-windows | WPF exe. `App.xaml.cs` = DI root + tray + single instance. `RemoteSessionCoordinator` = glue. `MainWindow` (host dashboard, chat, Known devices, Ctrl+Alt+F12), `IncomingRequestWindow` (consent), `SessionViewerWindow` (controller), `ClipboardMonitor`, `VoiceAudioService` |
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
`RemoteSessionCoordinator.OnSessionChanged` (new SessionId, IsHost) starts streaming (JPEG, "latest frame wins":
host skips frames while the channel is congested; the viewer drops frames while one is being decoded). Files:
offer → one prompt at a time on the host → `FileAccept` → binary chunks → SHA-256 + Mark of the Web. Clipboard
syncs automatically (text, ≤ 256 KB) only with the Clipboard permission. Chat goes both ways (sanitized, capped).
Host controls: Revoke Input (token-checked `PermissionUpdate`), Terminate, **Ctrl+Alt+F12**.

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
- No reconnect; video is full JPEG (Phase 1: DXGI + dirty rects + H.264); no UAC/lock-screen control (Phase 4 service);
  input lacks Unicode text and Alt+Tab/Win passthrough (scancodes + extended keys done; remote cursor drawn by GDI).
- Unsigned exe → SmartScreen warning (code signing in Phase 6).

## Where to change what
- New permission → `SessionPermissions` + `IncomingRequestWindow` checkbox + `SessionFrameDispatcher`.
- Capture/codec → implement `IScreenCaptureService`, swap the DI registration in `App.xaml.cs`.
- Connection paths → `WebRtcPeerTransport` (attempt/channel logic), `Reverse/*`.
- Trust UI → `MainViewModel.KnownDevices` / `ForgetKnownDeviceAsync`, Settings section in `MainWindow.xaml`.
- Troubleshooting: the logs show each ICE candidate, the channel candidates ("Channel candidate open: …"),
  "Remote PC verified as … over …", UPnP results and every security rejection.
