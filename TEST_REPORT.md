# MyRemote Test Report

## Automated Test Suite (`MyRemote.Tests`)
- **Command:** `dotnet test tests/MyRemote.Tests/MyRemote.Tests.csproj`
- **Result for 1.1.2 (2026-12-16, Release):** 170 passed, 0 failed, 0 skipped.
- **Result for 1.1.1 (2026-12-16, Release):** 169 passed, 0 failed, 0 skipped.
- **Result for 1.1.0 (2026-12-16, Release):** 164 passed, 0 failed, 0 skipped, twice in a row.

### Coverage Matrix
| Area | Status | Notes |
|---|---|---|
| Device ID generation & SQLite persistence | Unit tested | Verified across DB re-opens |
| Settings & Session History SQLite repos | Unit tested | Verified read/write/update |
| SessionManager state machine & permission revocation | Unit tested | Verified live revocation |
| SecurityService (CSPRNG tokens, constant-time check, rate limit) | Unit tested | Verified sliding window |
| RollingFileLogger secret redaction | Unit tested | Redacts tokens & passwords |
| Win32ScreenCaptureService monitor enumeration | Unit tested | Verified >= 1 monitor |
| Win32InputInjector authorization & token gate | Unit tested | Rejects missing perm / bad token |
| FileTransferService permission, path sanitization, SHA-256 | Unit tested | Verified corruption rejection |
| WireFraming oversized/malformed frame rejection | Unit tested | Throws `InvalidDataException` |
| STUN RFC 5389 XOR-MAPPED-ADDRESS parser | Unit tested | Verified IPv4:Port decoding |
| Loopback TLS session (reject, approve, stream, disconnect) | Integration tested | Verified on `127.0.0.1` |
| WPF Desktop launch & shutdown | Manually verified | Verified `MainWindowTitle` & exit |
| Signed handshake, identity, limits before consent | Attack tests | `SecurityHardeningTests` |
| Internet paths through provider NATs | Simulated network | `PathOrderingTests` (two port-changing NATs, local signaling) |
| Changed screen parts, copy and paste of files | Unit + integration tested | `SmoothControlAndPasteTests`, `LiveSessionTests` |
| Who may continue a lost session | Unit tested | Other device, too late, ended by the user, used twice, more permissions: all refused |
| Lost connection, local network | Integration tested | Cable pulled between two complete PCs (simulated): same window, same permissions, new token |
| Lost connection, internet | Integration tested | Path goes silent (simulated): noticed after about 17 s, continued about 2 s later |
| Going online again after a network change | Integration tested | Fails with the old code, three changes in a row with the new one |
| Strict mobile network with a friendly one | Integration tested | Simulated; fails without the extra ports |
| Helping one PC while another connects here | Integration tested | Three complete PCs (simulated), separate permissions and endings |
| Window of the other PC not in the captured picture | Verified with a real window | 0 % visible while hidden |
| Two physical PCs | Partly verified | Same Wi-Fi: session, permissions and copied files. Two different home networks: session. Open points: checklist in TODO.md |
