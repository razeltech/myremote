# MyRemote — TODO (security-first, zero-cost connections)

Legend: [x] done & tested · [~] done, needs real-hardware check · [ ] open

## Track A — Hardening: nobody gets in without consent, malformed input can't hurt
- [x] A1 Pre-consent limits: before a session exists only handshake messages are accepted, max 8 KB, bounded reassembly buffers (both transports)
- [x] A2 Message direction gating: file offers/chunks only accepted by the host, screen frames only by the controller (LAN + Internet)
- [x] A3 Global rate limits (not just per IP/peer) so rotating IDs can't spam consent dialogs
- [x] A4 Sanitize requester name (length, control and right-to-left override characters) so the consent dialog can't be spoofed
- [x] A5 Consent dialog: Accept enabled only after 1.5 s (no accidental Enter/click), clear "only accept if you asked for help" warning
- [x] A6 Controller: refuse oversized JPEG frames (decompression bombs), cap monitor list
- [x] A7 Received files get the Windows "downloaded from internet" mark so SmartScreen warns before running them
- [x] A8 TURN password encrypted at rest with Windows DPAPI
- [x] A9 Emergency hotkey Ctrl+Alt+F12 on the host ends any session instantly
- [x] A10 Chat/clipboard size limits

## Track B — Verified identity (no one can pretend to be your client or you)
- [x] B1 Persistent device key (ECDSA P-256), private key protected with DPAPI
- [x] B2 Self-certifying Device ID: ID derived from the public key with a slow hash, so faking a specific ID costs days of GPU time
- [x] B3 Mutual signed handshake bound to the encrypted channel (TLS cert / DTLS fingerprints) → man-in-the-middle detected, even through the public signaling server
- [x] B4 Trust-on-first-use pinning of every device's key; changed key = blocked with a warning
- [x] B5 Security code shown on both PCs (compare over the phone on first contact)
- [x] B6 Settings → Known devices list with "Forget"
- [x] B7 LAN TLS no longer blindly trusts: certificate is bound into the signed handshake

## Track C — Connect without paying for servers
- [~] C1 UPnP router port mapping with short lease + cleanup (technician PC becomes the server)
- [~] C2 Reverse connection: client PC dials out to the technician over TLS (works when the client is on mobile data / CGNAT)
- [x] C3 Dial-back target checks (public addresses or same LAN only, port range, one attempt) so the feature can't be abused to probe networks
- [x] C4 One-time ticket + ephemeral certificate pin per attempt; port closed after use
- [~] C5 IPv6 addresses included automatically
- [~] C6 Race direct WebRTC vs reverse TCP, first verified channel wins; status shows which path was used
- [x] C7 Mirror direction: the technician also dials the CLIENT's one-time listener (when the client is the reachable one)
- [x] C8 UPnP discovery on every real adapter (Hyper-V/WSL adapters hid the router) + CGNAT detection
  - Measured here: router found, but its WAN address is 172.16.x.x → **your ISP uses CGNAT**, so this PC can't be the server from this network. Direct P2P and "you dial the client" still work.

## Track D — Docs & verification
- [x] D1 SECURITY.md threat model rewrite
- [x] D2 Tests for every item above (69 tests, all passing; includes live end-to-end tests of every path)
- [x] D3 PROJECT_GUIDE.md / ROADMAP.md / CHANGELOG.md / NETWORKING.md updated
- [x] D4 Morning checklist (below)

## Track E — Usability quick wins
- [x] E1 Remote mouse pointer drawn into the screen image (verified on a real capture)
- [x] E2 Keyboard scancodes + extended-key flag (arrows, Home/End, Delete, right Ctrl/Alt)

## Test checklist for 1.1.0 (two PCs, 1.1.0 on both)
Connections
- [ ] Change the network while MyRemote runs (Wi-Fi → hotspot → Wi-Fi): the status goes back to online by itself
- [ ] Hotspot ↔ Wi-Fi, in both directions. If it fails, keep both logs (Logs page → Copy)
- [ ] Turn Wi-Fi off and on during a session, on either PC → "Reconnecting…", then it continues, no new Accept
- [ ] While waiting, press **End session** on the helped PC → the helper gets "The session was ended on the remote PC"
- [ ] End a session normally from each side → the other side sees why, and nothing reconnects
- [ ] 1.1.0 with 1.0.0 on the other PC still connects, in both directions

Both directions (three PCs)
- [ ] Connect to PC B, then let PC C connect to this PC: both work; C does not see the window with B's screen
- [ ] End one of the two: the other one continues

Working
- [x] Same Wi-Fi: request → Accept, screen, ask for clipboard and files, copy files from the remote PC (2026-12-16)
- [ ] Typing, dragging and scrolling feel direct; letting go of the mouse outside the picture ends the drag
- [ ] Copy files here, Ctrl+V on the remote PC → question there → files appear
- [ ] Decline, and "Allow for this session" (no second question in the same direction)
- [ ] Turn Control off, lose the connection → Control is still off afterwards
- [ ] PC with two screens: the picker is there from the start, and the second screen stays selected after a reconnect
- [ ] Voice both ways, chat, Ctrl+Alt+F12

## Field tests during development (summary)
- Same Wi-Fi: identity, consent, viewer, discovery, firewall prompt, wallpaper cards, chat, two-way voice — fixed and verified.
- Different networks: connection worked in one direction only → both PCs now try to reach each other;
  false "same network" detection and the freeze while connecting were fixed.
- 2026-12-16: hotspot → Wi-Fi failed; the hotspot uses another port for every connection, always within one block of 64.
  1.1.0 opens those ports on the other side (works in the simulation, still to be tested for real).
- Remaining limit: two PCs that are both behind such networks need a relay (see NETWORKING.md).

## Pending (priority order) — UI redesign comes last
### P1 · Must work before giving it to clients
- [~] Reconnect automatically after a lost connection (1.1.0; needs a check on two real PCs)
- [x] Keyboard: Alt+Tab / Win key / Ctrl+Esc go to the remote PC
- [ ] Type any language (Unicode input)
- [x] Clipboard: copy/paste files and folders (1.1.0)
- [ ] Clipboard: copy/paste images
- [ ] Scroll detection: move the picture instead of sending it again
- [ ] File manager: browse the remote PC's folders, download as well as upload
- [ ] Multi-monitor: "all screens" view
### P2 · Support-grade
- [ ] UAC prompts / lock screen / Ctrl+Alt+Del (optional Windows service, "install mode")
- [ ] Faster video: DXGI capture + changed areas only + H.264 (big bandwidth win on internet links)
- [ ] Both-sides-CGNAT case: free "home relay" (needs one PC with a public IP)
- [ ] Encrypt signaling metadata for known devices
- [ ] Decision: unattended access (password + per-PC opt-in) yes/no
### P3 · Product polish
- [ ] Main page: favorites (star), rename cards, list/grid toggle
- [ ] Session recording, end-of-session summary
- [ ] Installer, code signing (no SmartScreen warning), auto-update
- [ ] Visual redesign of all windows (last)

## Later
- Encrypt signaling messages end-to-end for known devices
- DXGI capture + H.264, Windows service for UAC/lock screen, code signing
