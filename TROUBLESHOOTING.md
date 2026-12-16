# MyRemote Troubleshooting Guide

1. **LAN peer does not appear in Discovered LAN Devices:**
   - Ensure both PCs are on the same subnet and Windows Firewall allows UDP `48721` and TCP `48720` on Private networks.
   - Verify "Enable Local Network (LAN) Peer Discovery" is checked in Settings.
2. **Connection rejected or timed out:**
   - The host user must click **Accept** in the request window.
   - Repeated rapid connection attempts from the same IP are rate-limited (5 per 30 seconds).
3. **Mouse or keyboard input does not move on host:**
   - Check that "Mouse & Keyboard Control" (the **Control** tile) is on in the session panel of the other PC.
   - Note: UAC elevation prompts on Windows run on the Secure Desktop and cannot be controlled by non-elevated applications (by design, for Windows security).
4. **"Connection lost. Reconnecting…" during a session:**
   - MyRemote tries for two minutes. The person being helped does not need to click anything; **End session** on their PC stops it.
   - "The session was ended on the remote PC" means that it was ended there, or MyRemote was restarted. Connect again as usual.
   - If the session just ends instead, one of the two PCs has a version older than 1.1.0.
5. **Logs location:**
   - `%LocalAppData%\MyRemote\logs\myremote-YYYY-MM-DD.log`
