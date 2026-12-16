# MyRemote Serverless Signaling (`cloudflare-worker`)

A self-hosted, **zero-VPS**, PeerJS-compatible WebSocket signaling server for **MyRemote** built on **Cloudflare Workers + SQLite-backed Durable Objects** with WebSocket Hibernation.

By default, MyRemote uses the public PeerJS server (`0.peerjs.com`) only for the initial 2-second handshake (so two PCs can exchange ICE/WebRTC offers by 9-digit Device ID). Once connected, all screen frames, mouse/keyboard input, and files flow **directly PC-to-PC**.

Deploying this worker gives you **your own signaling domain** (`wss://myremote-signaling.<your-subdomain>.workers.dev/peerjs`) for **\$0/month** on Cloudflare's Free Plan—with zero `0.peerjs.com` outages or stale `ID-TAKEN` lockouts.

---

## Folder Structure

```text
signaling/
├── README.md
└── cloudflare-worker/
    ├── package.json
    ├── wrangler.toml              # Configured with SQLite Durable Objects (Free Plan compatible)
    ├── src/
    │   ├── core.js                # Pure signaling protocol, validation, rate limits, hibernation restore
    │   └── index.js               # Cloudflare Worker + SignalingRoom Durable Object
    └── test/
        └── protocol.test.mjs      # Offline unit tests (node --test)
```

---

## Protocol & Hardening Highlights

1. **100% compatible with existing `MyRemote.exe` builds (`1.0.0`–`1.1.2`):**
   - Accepts `wss://<host>/peerjs?key=peerjs&id=<peerId>&token=<token>&version=1.5.4`.
   - Sends `{"type":"OPEN"}` upon registration.
   - Forwards `OFFER`, `ANSWER`, `CANDIDATE`, and `LEAVE` between peers.
   - Returns `{"type":"EXPIRE","src":"<dst>"}` immediately when the target peer is offline (no 30 s hang).
2. **Fixes stale `ID-TAKEN` lockouts:**
   - When the same PC reconnects with the same `SignalingToken` (e.g., after a Wi-Fi switch), the worker replaces the old socket cleanly instead of blocking the Device ID for 60 seconds.
   - A different token attempting to claim an active Device ID is still rejected with `ID-TAKEN`.
3. **Edge security & abuse controls:**
   - Overwrites `src` on every forwarded message with the authenticated sender ID (`senderPeerId`)—clients cannot spoof `src`.
   - Enforces `256 KB` max payload size (matching `WebRtcPeerTransport.cs`).
   - Enforces a per-connection sliding-window rate limit (`60` messages per `10` seconds) and caps active peers per room (`10,000`).
4. **WebSocket Hibernation + Edge Heartbeat Auto-Response:**
   - Uses Cloudflare's `this.ctx.setWebSocketAutoResponse` so `MyRemote`'s 20-second `{"type":"HEARTBEAT"}` message is answered at the edge **without waking the Durable Object from hibernation** (keeping compute duration near zero).

---

## How Far Can We Give This for Free?

Cloudflare Workers Free Plan quotas (resetting daily at `00:00 UTC`):

| Resource | Cloudflare Free Plan Quota | How MyRemote Uses It |
|---|---|---|
| **Requests** | **100,000 / day** | HTTP upgrades + incoming WebSocket application messages |
| **Duration (Durable Objects)** | **13,000 GB-s / day** | Near `0` while idle thanks to WebSocket Hibernation + `setWebSocketAutoResponse` |
| **Storage (SQLite DO)** | **5 GB** | Minimal (only tiny socket attachments) |

### Practical Capacity Estimate

1. **With current `MyRemote` (`1.0.0`–`1.1.2`) unchanged:**
   - Each connected client sends a JSON `{"type":"HEARTBEAT"}` message every `20` seconds = `4,320` messages per 24-hour day if left open all day.
   - Because `setWebSocketAutoResponse` prevents waking the Durable Object on `HEARTBEAT`, **compute duration stays negligible**, so the **100,000/day request cap** is the only limit:
     - **~23 PCs running 24/7 all day**, OR
     - **~150–300 real-world support users/day** if each user runs MyRemote for 1–2 hours during sessions (~180–360 heartbeats per user).
2. **With a small future client optimization (`v1.1.3+`):**
   - `WebRtcPeerTransport.cs` already enables WebSocket protocol-level keepalive (`KeepAliveInterval = 15 s`), and protocol `ping`/`pong` frames are **free** on Cloudflare.
   - If the client drops the redundant 20-second JSON `{"type":"HEARTBEAT"}` (or sends it only every 5+ minutes), each remote session uses only **~20–30 signaling messages** (`OFFER`, `ANSWER`, candidates, online probes):
     - **100,000 requests/day ≈ 3,000+ remote support sessions every single day for \$0/month.**
3. **If you outgrow the Free Plan:**
   - Upgrading to Cloudflare's **Workers Paid Plan (\$5/month)** gives **10,000,000 Worker requests/month**, **1,000,000 Durable Object requests/month**, and **400,000 GB-s/month**—enough for tens of thousands of daily sessions at ~\$5/month before any overage (\$0.15 per extra million requests).

### What This Server Does *Not* Do
- **No screen/file relay:** Signaling only carries ~2 KB connection handshakes. If two PCs are both behind strict cellular CGNAT and direct P2P fails, a **TURN relay** is still required (not a signaling server).
- **No access to session data:** All session traffic stays end-to-end encrypted PC-to-PC with ECDSA-verified handshakes.

---

## Run Tests Locally

Requires Node.js 20+:

```powershell
cd signaling/cloudflare-worker
npm test
```

All 5 unit tests run offline via `node --test test/protocol.test.mjs`.

---

## Deploy Tomorrow (5 Minutes)

1. Install dependencies and authenticate Wrangler (one time):
   ```powershell
   cd signaling/cloudflare-worker
   npm install
   npx wrangler login
   ```
2. Deploy to Cloudflare's Free Plan:
   ```powershell
   npm run deploy
   ```
   Wrangler prints your live worker URL, e.g.:
   `https://myremote-signaling.<your-subdomain>.workers.dev`
3. Verify the deployment:
   ```powershell
   Invoke-RestMethod https://myremote-signaling.<your-subdomain>.workers.dev/health
   ```
   Expected response: `{"status":"ok","service":"myremote-signaling","peersOnline":0}`.
4. **Use it in MyRemote:**
   - Open **MyRemote → Menu → Settings → Connection → Signaling server URL** and paste:
     `wss://myremote-signaling.<your-subdomain>.workers.dev/peerjs`
   - Or bake that URL directly into `DefaultPeerJsHost` in `src/MyRemote.Network/WebRtcPeerTransport.cs` for your next app release so every user connects to your server automatically.
