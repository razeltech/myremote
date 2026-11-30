# MyRemote Security Model (v1.0.0)

MyRemote is built for a small, trusted circle: a technician helping their own clients. The design goal is simple:
**nobody gets into a PC without that PC's user clicking Accept, and nobody can pretend to be someone else.**

## 1. What is protected, and how

| Threat | Protection | Where in code |
|---|---|---|
| Someone connects without permission | Every session needs the host user to click **Accept** in a consent dialog (60 s auto-reject, Accept enabled only after 1.5 s). There is no unattended mode, no password bypass and no auto-accept. | `IncomingRequestWindow`, both transports |
| A second request while one is pending | The host claims the single session slot atomically; other requests are refused without a dialog | `ISessionManager.TryTransition` |
| Impersonating a client's or technician's Device ID | **Self-certifying IDs**: the 9-digit ID is derived from the device's public key (PBKDF2-SHA256, 600k rounds). A peer must sign with the key that "owns" the ID, so faking a chosen ID needs about 10⁹ slow hashes (days of GPU time per target). | `DeviceKeyCrypto`, `SessionHandshake` |
| Man-in-the-middle (including a malicious signaling server swapping connection data) | Both sides sign a transcript that includes a **channel binding**: the TLS certificate hash or both DTLS fingerprints. A relay in the middle runs two different encrypted channels, so the signatures don't verify. | `SessionHandshake.TlsBinding/DtlsBinding` |
| A device key changes for a known ID | **Pinning** (trust on first use): the key is stored after the first accepted session. A different key later is always blocked with a warning. | `PeerTrustService`, Settings → Known devices |
| First-contact impersonation | Both PCs show a **security code** (`XXXX-XXXX-XXXX-XXXX-XXXX`). On first contact, compare it over the phone. The consent dialog marks NEW vs known devices. | sidebar "Security code", consent dialog, viewer title |
| Stolen database / cloned identity | The private key is encrypted with Windows **DPAPI** (current user). Copied to another PC or user, it can't be decrypted, so a new key and new ID are created. | `SqliteDeviceIdentityProvider` |
| Eavesdropping | TLS 1.2/1.3 (LAN and dial-back) or DTLS (WebRTC) on every channel. A TURN relay, if used, sees only ciphertext. | transports |
| Pre-consent attacks (memory/CPU exhaustion, parser bugs) | Before a session exists, only handshake messages up to **8 KB** are accepted, with a small reassembly window and handshake timeouts. Rate limits apply per source **and** globally (20 per minute), so rotating IDs or IPs can't flood dialogs. | `FrameChannels`, `RemotePeerTransport`, `WebRtcPeerTransport` |
| Abusing in-session messages | One dispatcher enforces the **direction** of every message (e.g. only the host accepts files and input; only the controller accepts screen frames), the **session token** and the **permission**. The controller can only narrow its own permissions, and the host never grants more than was requested. | `SessionFrameDispatcher` |
| Spoofed names in the consent dialog | Requester names are sanitized: length limit, control characters, invisible characters and right-to-left overrides are removed. The verified Device ID is shown next to the name. | `InputSanitizer` |
| Malicious host attacking the technician's viewer | JPEG headers are checked before decoding (≤ 8192×8192, no decompression bombs), the monitor list is capped, and the viewer keeps only the latest frame. | `JpegInfo`, `SessionViewerWindow` |
| Malicious files | Every file is accepted explicitly; only one prompt is shown at a time. Files go to `Downloads\MyRemote` with sanitized names (no traversal, no `CON`/`NUL`), are checked with SHA-256, and get the Windows **Mark of the Web** so SmartScreen warns before they run. | `FileTransferService` |
| Dial-back used to probe networks (SSRF) | A PC only dials **public** addresses or addresses inside **its own** subnet: never localhost, link-local, CGNAT, multicast, other private networks or ports < 1024. At most 4 targets, each checked against a pinned one-time certificate. | `ReverseEndpointPolicy`, `ReverseDialer` |
| A dial-back port left open | One random port per attempt, a **one-time ticket** (wrong ticket = silently dropped), a one-time certificate, a 2-minute UPnP lease, closed as soon as a path wins or the attempt ends. The dialing party must also be the device that sent the request. | `ReverseListener` |
| Router attacks through UPnP | Only routers answering from a private LAN address are used. The description XML is parsed with DTDs off (no XXE) and size limits, and the control URL must point at the same router. | `UpnpPortMapper` |
| Secrets on disk | The TURN password is stored DPAPI-encrypted, and logs redact `token=` / `password=`. | `SqliteSettingsRepository`, `RollingFileLogger` |
| The host needs to stop everything now | The **Ctrl+Alt+F12** hotkey works even when the window is hidden, alongside the red banner's **Terminate** and **Revoke Input** buttons. | `MainWindow` |
| Two copies sharing one ID | One instance per Windows user (named mutex) | `App.OnStartup` |

## 2. What MyRemote does NOT protect against (be honest with clients)
- **A user who clicks Accept for a scammer.** Consent is the main control. The dialog warns: "Only accept if YOU asked this person for help." Teach clients this rule.
- **Malware already running on either PC.** It can see the screen anyway.
- **First contact without comparing the security code.** IDs are self-certifying, but for maximum assurance compare the code once.
- **Metadata on the public signaling server** (`0.peerjs.com`). It sees which Device IDs connect, when, and the IP addresses inside connection setup. It **cannot** read sessions or impersonate peers. To remove it, self-host the signaling server (see NETWORKING.md).
- **Denial of service on the signaling server.** Someone could register your Device ID there while you're offline, so you get "ID taken". They still cannot impersonate you.
- **UAC prompts and the lock screen** can't be controlled yet (the app runs as the user; see ROADMAP Phase 4).

## 3. Rules for contributors
1. Every new message type goes through `SessionFrameDispatcher` with a direction, a token check and a permission.
2. Nothing larger than `SessionHandshake.MaxHandshakeFrameBytes` before the peer is authenticated.
3. Never sign without a usable channel binding (`SessionHandshake.IsUsableBinding`).
4. Bump `ProtocolInfo.CurrentVersion` on any incompatible wire change.
5. Treat every string from a peer as hostile (`InputSanitizer`) and every address from a peer as hostile (`ReverseEndpointPolicy`).
6. Add an attack-style test to `SecurityHardeningTests` for every new rule.

## Reporting a problem
This is a private project. If you find a weakness, tell the maintainer directly. Do not post it publicly before it is fixed.
