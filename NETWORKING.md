# MyRemote Networking Guide

## Ports used
| Port | Protocol | Purpose |
|---|---|---|
| `48720` (configurable) | TCP | LAN / direct-IP TLS session |
| `48721` (configurable) | UDP | LAN peer discovery broadcast |
| outbound 443 | TCP (WebSocket) | Internet signaling (PeerJS protocol) |
| outbound UDP (random) | UDP | WebRTC ICE / STUN / TURN |
| one random TCP port per attempt | TCP | Free dial-back connection (only during a connection attempt, ticket-protected) |

## LAN mode (offline)
PCs on the same Wi-Fi/Ethernet subnet discover each other automatically. No internet or server needed.

## Internet mode: how a connection is made (all free, automatic)
You type the other PC's Device ID. Then MyRemote tries every free path **at the same time** and uses the first one
where the other PC proves its identity. You don't configure anything.

| # | Path | Works when | Cost |
|---|---|---|---|
| 1 | **Direct P2P** (WebRTC hole punching via STUN) | Most home networks, many provider NATs | free |
| 2 | **Client dials back to you**: your MyRemote opens a one-time port on your router (UPnP) or uses IPv6 | Your router has a *public* IP and UPnP, or you have IPv6 | free |
| 3 | **You dial the client**: the same thing on the client's side | The client's router has a public IP and UPnP, or the client has IPv6 | free |
| 4 | Own TURN relay (optional) | Always, but needs a VPS | ~€4/month |

The **signaling server** (`0.peerjs.com`, free) only forwards the small connection-setup messages so the two PCs can
find each other. It never sees screen data and cannot impersonate anyone (see SECURITY.md).

Your IP address is never typed or shared by hand. The app finds it itself and gives it only to the PC you are
connecting to, as part of the setup.

### Who sends first
Many provider NATs move a PC to another public port when the other PC's packet arrives before its own first packet.
To prevent that, the PC that starts holds back its public address until it knows the other one's. Each PC then sends
one tiny packet with a short lifetime, which opens its own provider's NAT and expires before reaching the other PC.
Only after that do the normal connection checks start (`PathOpener.cs`). If no path opens, up to three more attempts
are made on new ports. The log line `Network type for direct connections` says how your network behaves:
`Friendly` (direct connections normally work), `Strict` (a new port for every destination) or `Blocked` (no UDP).

### One strict network (for example a mobile hotspot)
A `Strict` network uses another port for every destination, so the port it announces is not the one the other PC will
see. But mobile providers usually give one customer a small block of neighbouring ports. When the other PC's network is
`Friendly`, that PC therefore opens its side for about 190 ports around the announced one, with tiny packets that expire
on the way. The strict PC's checks then get in from whichever port it was given. This works if the provider stays in
that range; some choose ports completely at random, and then it cannot work. If **both** networks are `Strict`, there is
no free direct path.

### When the connection is lost during a session
Both PCs notice it at once if the connection was closed, otherwise after about 15 seconds without any data. From then on
the helper's PC tries again for two minutes: first at the local address, then over the internet with all the paths above.
So it also works after changing from Wi-Fi to a hotspot, as long as the new network allows a connection. Both PCs need 1.1.0.
What the other PC checks before it lets the session continue is described in [SECURITY.md](SECURITY.md).

### When can't it connect?
Mostly when **both** sides are unreachable: both behind provider NAT (CGNAT) or mobile data, no UPnP and no IPv6, *and*
hole punching fails, usually because at least one network is `Strict`. Then something with a public address must sit in the middle. Free fixes:
- **Ask your internet provider for a public IPv4** (often free or cheap). After that, path 2 works automatically.
- **Enable IPv6** on your router if your provider offers it.
- Use another network for that session (for example a phone hotspot often has IPv6).
- Later: run a MyRemote relay on any always-on PC at home that has a public IP (planned).

**Measured on the developer PC (2026-11-28):** the router supports UPnP, but its outside address is
`172.16.x.x`, a *private* address. The provider puts this connection behind its own NAT (CGNAT), so path 2 can't
work from this network. MyRemote detects that and skips it. Paths 1 and 3 still work. Check your own network:
```powershell
$env:MYREMOTE_UPNP_PROBE="1"; dotnet test tests/MyRemote.Tests --filter Upnp_ReadOnlyProbe --logger "console;verbosity=detailed"
```
`publicUsable=True` means this network can act as the server. The probe never opens a port.

### Windows Firewall
The first time MyRemote listens, Windows asks whether to allow it. Click **Allow** (Private, and Public if you use
café or hotspot networks). If you clicked Cancel, open *Windows Security → Firewall → Allow an app* and tick MyRemote.

### Error messages
The controller's error message tells you which step failed:
| Message | Meaning | Fix |
|---|---|---|
| "Remote PC … is offline" / "did not answer" | MyRemote isn't running on the other PC, it's offline, or it's busy | Start MyRemote there and check its "Internet: online" line |
| "Could not open a network path …" | All free paths blocked (see above) | Public IP, IPv6, UPnP, or your own relay |
| "…signature is invalid … man-in-the-middle" | Someone tampered with the connection | Don't connect; try another network |
| "SECURITY WARNING: … different security key" | The ID shows a different key than before | Treat it as impersonation unless you are sure |
| "Version mismatch … Update MyRemote on both PCs" | Different MyRemote versions | Install the same version on both |
| "Device ID … is already registered" | Two copies use the same identity | Close the other copy |

## Optional: your own TURN relay (coturn), about 20 minutes, needs a VPS
Any small Linux VPS with a public IPv4 address works (1 vCPU / 512 MB is enough for a few sessions).

1. **Install** (Ubuntu/Debian):
   ```bash
   sudo apt update && sudo apt install -y coturn
   sudo sed -i 's/#TURNSERVER_ENABLED=1/TURNSERVER_ENABLED=1/' /etc/default/coturn
   ```
2. **Configure** `/etc/turnserver.conf` (replace `PUBLIC_IP` and pick a long random password):
   ```ini
   listening-port=3478
   fingerprint
   lt-cred-mech
   realm=myremote
   user=myremote:CHANGE_ME_LONG_RANDOM_PASSWORD
   external-ip=PUBLIC_IP
   min-port=49160
   max-port=49200
   no-cli
   no-multicast-peers
   # Never relay into private networks (protects the VPS's own network)
   denied-peer-ip=10.0.0.0-10.255.255.255
   denied-peer-ip=172.16.0.0-172.31.255.255
   denied-peer-ip=192.168.0.0-192.168.255.255
   denied-peer-ip=127.0.0.0-127.255.255.255
   denied-peer-ip=169.254.0.0-169.254.255.255
   ```
3. **Open the firewall** (both the VPS firewall and the cloud provider's security group):
   UDP+TCP `3478` and UDP `49160-49200`.
   ```bash
   sudo ufw allow 3478 && sudo ufw allow 49160:49200/udp
   sudo systemctl restart coturn
   ```
4. **Configure MyRemote** on **both** PCs under Settings, then click Save:
   - TURN Relay Server(s): `turn:PUBLIC_IP:3478, turn:PUBLIC_IP:3478?transport=tcp`
   - TURN Username: `myremote`
   - TURN Password: the password from step 2

   The status line should then read "Internet: online as … TURN relay configured".
5. **Verify from Windows** before testing with a client:
   ```powershell
   $env:MYREMOTE_TURN_URL="turn:PUBLIC_IP:3478"; $env:MYREMOTE_TURN_USER="myremote"; $env:MYREMOTE_TURN_PASS="..."
   dotnet test tests/MyRemote.Tests --filter Turn_Relay_Probe --logger "console;verbosity=detailed"
   ```
   It passes only if a `typ relay` candidate appears.

Security notes: use a long random password and give it only to people who use your MyRemote build. The relay sees encrypted traffic only. Per-session expiring credentials are planned (ROADMAP Phase 2).

## Optional: your own signaling server
The public `0.peerjs.com` only sees Device IDs and connection setup messages, never screen data. To remove that dependency too:
```bash
docker run -d --restart unless-stopped -p 9000:9000 peerjs/peerjs-server
```
Then set **Custom Signaling URL** to `ws://PUBLIC_IP:9000/peerjs` on both PCs. For production, put it behind TLS (e.g. Caddy) and use `wss://your.domain/peerjs`. Both PCs must use the **same** signaling server.

## Direct IP / VPN
If the host forwards TCP `48720`, or both PCs share a VPN (ZeroTier/Tailscale/WireGuard) or IPv6, enter `IP:port` in the Connect bar to use the TLS transport directly.
