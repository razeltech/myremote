using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MyRemote.Core.Interfaces;
using MyRemote.Core.Models;
using MyRemote.Network.Protocol;
using MyRemote.Security;

namespace MyRemote.Network;

/// <summary>
/// TLS-encrypted peer-to-peer session transport for LAN and direct IP connections.
/// </summary>
/// <remarks>
/// Security sequence (host = TLS server):
/// TLS 1.2/1.3 → host sends signed <see cref="HostHelloPayload"/> bound to its certificate → controller verifies the
/// signature, the self-certifying Device ID and its pinned key → controller sends a signed Hello → host verifies →
/// only then the consent dialog is shown. Before that, frames are capped at
/// <see cref="SessionHandshake.MaxHandshakeFrameBytes"/>. The certificate is self-signed, so TLS alone does not
/// authenticate the host; the signed, certificate-bound HostHello does.
/// </remarks>
public sealed class RemotePeerTransport(
    ISessionManager sessionManager,
    ISecurityService securityService,
    IDeviceSigner signer,
    PeerTrustService trust,
    ILogger<RemotePeerTransport> logger) : IPeerTransport, ISessionFrameSink, IDisposable
{
    /// <summary>How long the host's consent dialog may stay open before the request is auto-rejected.</summary>
    public static readonly TimeSpan ApprovalTimeout = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private TcpListener? _listener;
    private CancellationTokenSource? _listenerCts;
    private TcpClient? _activeClient;
    private SslStream? _activeStream;
    private CancellationTokenSource? _sessionCts;
    private X509Certificate2? _serverCert;

    public Func<SessionRequest, CancellationToken, Task<SessionApprovalResult>>? IncomingApprovalHandler { get; set; }

    public event EventHandler<byte[]>? ScreenFrameReceived;
    public event EventHandler<byte[]>? ScreenTilesReceived;
    public event EventHandler<byte>? CursorShapeReceived;
    public event EventHandler<PeerFeature>? PeerFeaturesReceived;
    public event EventHandler<CopiedFilesPayload>? CopiedFilesReceived;
    public event EventHandler<bool>? CopiedFilesRequested;
    public event EventHandler<FileDecisionPayload>? FilesReadyReceived;
    public bool ExpectsFiles { get; set; }
    public event EventHandler<byte[]>? InputCommandPayloadReceived;
    public event EventHandler<byte[]>? MonitorListPayloadReceived;
    public event EventHandler<int>? SelectMonitorRequested;
    public event EventHandler<QualityPayload>? QualitySettingsReceived;
    public event EventHandler<string>? ClipboardTextReceived;
    public event EventHandler<ChatPayload>? ChatReceived;
    public event EventHandler<byte[]>? FileOfferPayloadReceived;
    public event EventHandler<FileDecisionPayload>? FileDecisionReceived;
    public event EventHandler<FileChunkPayload>? FileChunkReceived;
    public event EventHandler<string>? FileCompleteReceived;
    public event EventHandler<byte[]>? VoiceAudioReceived;
    public event EventHandler<byte[]>? WallpaperReceived;
    public event EventHandler? ControlRequested;
    public event EventHandler<SessionPermissions>? PermissionsRequested;
    public DateTime LastReceivedUtc { get; private set; } = DateTime.UtcNow;
    public event EventHandler<SessionPermissions>? PermissionsUpdated;
    public event EventHandler<string>? SessionDisconnected;

    /// <summary>Raised when a connection is blocked for a security reason (shown to the user).</summary>
    public event EventHandler<string>? SecurityAlert;

    public bool IsSessionActive => _activeStream is not null && sessionManager.State == ConnectionState.Connected;

    public bool IsCongested => false;
    public int FrameBudgetBytes => 512 * 1024;

    /// <summary>True when the last outgoing attempt never reached the other PC (no TCP connection: firewall/offline).</summary>
    public bool LastFailureUnreachable { get; private set; }

    public void StartListening(DeviceIdentity localIdentity, int listenPort)
    {
        StopListening();
        _serverCert ??= TlsCertificateHelper.CreateEphemeralServerCertificate(localIdentity.DeviceId);
        _listener = new TcpListener(IPAddress.Any, listenPort);
        _listener.Start();
        _listenerCts = new CancellationTokenSource();
        var ct = _listenerCts.Token;
        _ = Task.Run(() => AcceptLoopAsync(localIdentity, ct), ct);
        logger.LogInformation("Listening for incoming TLS connections on port {Port}", listenPort);
    }

    public void StopListening()
    {
        _listenerCts?.Cancel();
        _listenerCts?.Dispose();
        _listenerCts = null;
        try { _listener?.Stop(); } catch { /* ignore */ }
        _listener = null;
    }

    // ───────────────────────────── Controller ─────────────────────────────

    /// <param name="expectedDeviceId">The Device ID the user wants (from LAN discovery); null when dialing a raw IP.</param>
    public async Task<SessionApprovalResult> ConnectAsync(
        DeviceIdentity localIdentity,
        string localDisplayName,
        string hostIp,
        int port,
        SessionPermissions requestedPermissions,
        CancellationToken cancellationToken = default,
        string? expectedDeviceId = null,
        bool resume = false)
    {
        if (!sessionManager.TryTransition(ConnectionState.Idle, ConnectionState.Connecting))
        {
            return Fail("Another session is already active.");
        }

        TcpClient? client = null;
        SslStream? ssl = null;
        bool tcpConnected = false;
        LastFailureUnreachable = false;

        try
        {
            client = new TcpClient { NoDelay = true }; // mouse and keys must not wait to be bundled
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                // A PC found by LAN discovery answers within milliseconds; don't make the user wait long.
                connectCts.CancelAfter(TimeSpan.FromSeconds(expectedDeviceId is null ? 10 : 4));
                await client.ConnectAsync(hostIp, port, connectCts.Token).ConfigureAwait(false);
            }
            tcpConnected = true;

            // Self-signed certificate: accepted here, authenticated below via the signed HostHello bound to it.
            ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "myremote",
                EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13
            }, cancellationToken).ConfigureAwait(false);

            if (ssl.RemoteCertificate is null) throw new InvalidDataException("Host presented no certificate.");
            var binding = SessionHandshake.TlsBinding(ssl.RemoteCertificate);

            // 1. Verify who we are talking to.
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            handshakeCts.CancelAfter(TimeSpan.FromSeconds(15));
            var hostHelloFrame = await WireFraming.ReadFrameAsync(ssl, handshakeCts.Token, SessionHandshake.MaxHandshakeFrameBytes).ConfigureAwait(false);
            if (hostHelloFrame is null || hostHelloFrame.Type != WireMessageType.HostHello)
            {
                return AbortController(ssl, client, "The remote PC runs an older MyRemote version. Update MyRemote on both PCs.");
            }

            var hostHello = JsonSerializer.Deserialize<HostHelloPayload>(hostHelloFrame.Payload);
            var (host, error) = SessionHandshake.VerifyHostHello(hostHello, binding, expectedDeviceId);
            if (host is null)
            {
                SecurityAlert?.Invoke(this, error!);
                return AbortController(ssl, client, error!);
            }

            var trustLevel = await trust.CheckAsync(host, cancellationToken).ConfigureAwait(false);
            if (trustLevel == PeerTrust.KeyMismatch)
            {
                var msg = PeerTrustService.MismatchMessage(host.DeviceId);
                SecurityAlert?.Invoke(this, msg);
                return AbortController(ssl, client, msg);
            }

            // 2. Prove who we are and ask for consent.
            sessionManager.TryTransition(ConnectionState.Connecting, ConnectionState.AwaitingHostApproval);
            var hello = SessionHandshake.CreateHello(signer, localIdentity.DeviceId, localDisplayName, requestedPermissions, binding, hostHello!) with { Resume = resume };
            await WireFraming.WriteJsonAsync(ssl, WireMessageType.HelloRequest, hello, cancellationToken).ConfigureAwait(false);

            // The host user may take a while to click Accept; wait a little longer than the host-side timeout.
            using var approvalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            approvalCts.CancelAfter(ApprovalTimeout + TimeSpan.FromSeconds(10));
            var responseFrame = await WireFraming.ReadFrameAsync(ssl, approvalCts.Token, SessionHandshake.MaxHandshakeFrameBytes).ConfigureAwait(false);
            if (responseFrame is null || responseFrame.Type != WireMessageType.ApprovalResponse)
            {
                return AbortController(ssl, client, "Host closed the connection before responding.");
            }

            var approval = JsonSerializer.Deserialize<ApprovalPayload>(responseFrame.Payload);
            if (approval is null || !approval.Approved || string.IsNullOrWhiteSpace(approval.SessionToken))
            {
                return AbortController(ssl, client, approval?.Reason ?? "Connection rejected by host.");
            }

            await trust.PinAsync(host, host.DeviceId, CancellationToken.None).ConfigureAwait(false);

            _activeClient = client;
            _activeStream = ssl;
            _sessionCts = new CancellationTokenSource();

            var session = new RemoteSession(
                SessionId: Guid.NewGuid().ToString("N"),
                LocalDeviceId: localIdentity.DeviceId,
                RemoteDeviceId: host.DeviceId,
                RemoteDisplayName: host.DeviceId,
                RemoteEndpoint: $"{hostIp}:{port}",
                IsHost: false,
                Transport: TransportMode.LanDirect,
                GrantedPermissions: approval.GrantedPermissions & requestedPermissions,
                StartedAtUtc: DateTimeOffset.UtcNow,
                SessionToken: approval.SessionToken,
                RemoteSecurityCode: host.SecurityCode,
                RemoteIsKnownDevice: trustLevel == PeerTrust.Known);

            var sessionToken = _sessionCts.Token; // starting the session may end it at once
            sessionManager.StartSession(session);
            _ = Task.Run(() => ReadLoopAsync(ssl, isHost: false, sessionToken));

            return new SessionApprovalResult(true, session.GrantedPermissions, approval.SessionToken, null);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Outgoing connection to {Host}:{Port} failed: {Message}", hostIp, port, ex.Message);
            LastFailureUnreachable = !tcpConnected;
            var reason = ex switch
            {
                OperationCanceledException when !tcpConnected => $"{hostIp}:{port} did not respond (Windows Firewall on that PC may block MyRemote).",
                OperationCanceledException => "The remote PC did not answer in time.",
                SocketException se when se.SocketErrorCode == SocketError.ConnectionRefused
                    => $"{hostIp}:{port} refused the connection (MyRemote not running there, or a firewall blocks TCP {port}).",
                SocketException se when se.SocketErrorCode == SocketError.TimedOut
                    => $"{hostIp}:{port} did not respond (wrong address, or a firewall blocks TCP {port}).",
                _ => ex.Message
            };
            return AbortController(ssl, client, reason);
        }
    }

    private SessionApprovalResult AbortController(SslStream? ssl, TcpClient? client, string reason)
    {
        try { ssl?.Dispose(); } catch { /* ignore */ }
        try { client?.Dispose(); } catch { /* ignore */ }
        logger.LogWarning("Outgoing LAN connection failed: {Reason}", reason);
        sessionManager.EndSession($"Connection failed: {reason}");
        return Fail(reason);
    }

    // ───────────────────────────── Host ─────────────────────────────

    private async Task AcceptLoopAsync(DeviceIdentity localIdentity, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                client.NoDelay = true;
                _ = Task.Run(() => HandleIncomingClientAsync(client, localIdentity, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error accepting incoming TCP client");
            }
        }
    }

    private async Task HandleIncomingClientAsync(TcpClient client, DeviceIdentity localIdentity, CancellationToken ct)
    {
        var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
        SslStream? ssl = null;
        bool claimedState = false;

        try
        {
            // Per-source and global limits: rotating source addresses cannot flood the user with dialogs.
            if (!securityService.CheckRateLimit(remoteIp, maxRequestsPerWindow: 5, windowSeconds: 30) ||
                !securityService.CheckRateLimit("lan:global", maxRequestsPerWindow: 20, windowSeconds: 60))
            {
                logger.LogWarning("Rate-limited incoming connection from {RemoteIp}", remoteIp);
                client.Dispose();
                return;
            }

            // Claim the single session slot atomically so a second request cannot open a second consent dialog.
            if (!sessionManager.TryTransition(ConnectionState.Idle, ConnectionState.AwaitingHostApproval))
            {
                logger.LogInformation("Rejected incoming connection from {RemoteIp}: another session is active or pending", remoteIp);
                client.Dispose();
                return;
            }
            claimedState = true;

            ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            handshakeCts.CancelAfter(TimeSpan.FromSeconds(15));
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = _serverCert,
                ClientCertificateRequired = false,
                EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13
            }, handshakeCts.Token).ConfigureAwait(false);

            var binding = SessionHandshake.TlsBinding(_serverCert!);
            var hostHello = SessionHandshake.CreateHostHello(signer, localIdentity.DeviceId, binding);
            await WireFraming.WriteJsonAsync(ssl, WireMessageType.HostHello, hostHello, handshakeCts.Token).ConfigureAwait(false);

            var helloFrame = await WireFraming.ReadFrameAsync(ssl, handshakeCts.Token, SessionHandshake.MaxHandshakeFrameBytes).ConfigureAwait(false);
            if (helloFrame is null || helloFrame.Type != WireMessageType.HelloRequest)
            {
                throw new InvalidDataException("Expected HelloRequest.");
            }

            var hello = JsonSerializer.Deserialize<HelloPayload>(helloFrame.Payload);
            var (requester, rejectReason) = SessionHandshake.VerifyHello(hello, binding, hostHello.HostNonce, localIdentity.DeviceId);
            var trustLevel = PeerTrust.New;
            if (requester is not null)
            {
                trustLevel = await trust.CheckAsync(requester, ct).ConfigureAwait(false);
                if (trustLevel == PeerTrust.KeyMismatch)
                {
                    rejectReason = PeerTrustService.MismatchMessage(requester.DeviceId);
                    SecurityAlert?.Invoke(this, rejectReason);
                }
            }

            if (rejectReason is not null)
            {
                logger.LogWarning("Rejecting {RemoteIp}: {Reason}", remoteIp, rejectReason);
                await WireFraming.WriteJsonAsync(ssl, WireMessageType.ApprovalResponse,
                    new ApprovalPayload(false, SessionPermissions.None, null, rejectReason), ct).ConfigureAwait(false);
                return;
            }

            var displayName = InputSanitizer.DisplayName(hello!.DisplayName, requester!.DeviceId);
            var request = new SessionRequest(
                RequestId: Guid.NewGuid().ToString("N"),
                RequesterDeviceId: requester.DeviceId,
                RequesterDisplayName: displayName,
                RequesterIpAddress: remoteIp,
                RequestedPermissions: hello.RequestedPermissions,
                RequestedAtUtc: DateTimeOffset.UtcNow,
                Nonce: hello.Nonce,
                SecurityCode: requester.SecurityCode,
                IsKnownDevice: trustLevel == PeerTrust.Known,
                IsResume: hello.Resume);

            using var approvalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            approvalCts.CancelAfter(ApprovalTimeout);
            SessionApprovalResult approval = IncomingApprovalHandler is not null
                ? await IncomingApprovalHandler(request, approvalCts.Token).ConfigureAwait(false)
                : Fail("No host approval handler registered.");

            if (!approval.Approved || string.IsNullOrWhiteSpace(approval.SessionToken))
            {
                await WireFraming.WriteJsonAsync(ssl, WireMessageType.ApprovalResponse,
                    new ApprovalPayload(false, SessionPermissions.None, null, approval.Reason ?? "Rejected by host."), ct).ConfigureAwait(false);
                return;
            }

            // Never grant more than was requested.
            var granted = approval.GrantedPermissions & hello.RequestedPermissions;
            await WireFraming.WriteJsonAsync(ssl, WireMessageType.ApprovalResponse,
                new ApprovalPayload(true, granted, approval.SessionToken, null), ct).ConfigureAwait(false);

            await trust.PinAsync(requester, displayName, CancellationToken.None).ConfigureAwait(false);

            _activeClient = client;
            _activeStream = ssl;
            _sessionCts = new CancellationTokenSource();
            var sessionToken = _sessionCts.Token; // starting the session may end it at once
            claimedState = false; // ownership passes to the session; ReadLoopAsync cleans up

            sessionManager.StartSession(new RemoteSession(
                SessionId: request.RequestId,
                LocalDeviceId: localIdentity.DeviceId,
                RemoteDeviceId: requester.DeviceId,
                RemoteDisplayName: displayName,
                RemoteEndpoint: remoteIp,
                IsHost: true,
                Transport: TransportMode.LanDirect,
                GrantedPermissions: granted,
                StartedAtUtc: DateTimeOffset.UtcNow,
                SessionToken: approval.SessionToken,
                RemoteSecurityCode: requester.SecurityCode,
                RemoteIsKnownDevice: trustLevel == PeerTrust.Known));
            await ReadLoopAsync(ssl, isHost: true, sessionToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Incoming session handling failed for {RemoteIp}: {Message}", remoteIp, ex.Message);
        }
        finally
        {
            if (claimedState)
            {
                // Request never became a session: release the slot and the socket.
                ssl?.Dispose();
                client.Dispose();
                sessionManager.EndSession("Incoming request not completed");
            }
        }
    }

    // ───────────────────────────── Session ─────────────────────────────

    private async Task ReadLoopAsync(SslStream stream, bool isHost, CancellationToken ct)
    {
        string reason = "Connection closed";
        bool lost = true; // a deliberate end arrives as a message and is handled by the dispatcher
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await WireFraming.ReadFrameAsync(stream, ct).ConfigureAwait(false);
                if (frame is null)
                {
                    reason = "Connection lost";
                    break;
                }
                if (!ReferenceEquals(_activeStream, stream)) break; // this session is over

                try
                {
                    SessionFrameDispatcher.Dispatch(this, frame.Type, frame.Payload, isHost);
                }
                catch (JsonException ex)
                {
                    logger.LogDebug(ex, "Malformed {Type} frame ignored", frame.Type);
                }
            }
        }
        catch (OperationCanceledException)
        {
            reason = "Session terminated";
            lost = false;
        }
        catch (Exception ex)
        {
            logger.LogInformation("Session read loop ended: {Message}", ex.Message);
            reason = $"Connection lost: {ex.Message}";
        }
        finally
        {
            CleanupActiveSession(reason, stream, lost);
        }
    }

    // ISessionFrameSink (used by SessionFrameDispatcher)
    ISessionManager ISessionFrameSink.Sessions => sessionManager;
    ISecurityService ISessionFrameSink.Security => securityService;
    void ISessionFrameSink.RaiseScreenFrame(byte[] p) => ScreenFrameReceived?.Invoke(this, p);
    void ISessionFrameSink.RaiseScreenTiles(byte[] p) => ScreenTilesReceived?.Invoke(this, p);
    void ISessionFrameSink.RaiseCursorShape(byte shape) => CursorShapeReceived?.Invoke(this, shape);
    void ISessionFrameSink.RaisePeerFeatures(PeerFeature f) => PeerFeaturesReceived?.Invoke(this, f);
    void ISessionFrameSink.RaiseCopiedFiles(CopiedFilesPayload c) => CopiedFilesReceived?.Invoke(this, c);
    void ISessionFrameSink.RaiseCopiedFilesRequest(bool start) => CopiedFilesRequested?.Invoke(this, start);
    void ISessionFrameSink.RaiseFilesReady(FileDecisionPayload r) => FilesReadyReceived?.Invoke(this, r);
    void ISessionFrameSink.RaiseMonitorList(byte[] p) => MonitorListPayloadReceived?.Invoke(this, p);
    void ISessionFrameSink.RaiseInput(byte[] p) => InputCommandPayloadReceived?.Invoke(this, p);
    void ISessionFrameSink.RaiseSelectMonitor(int i) => SelectMonitorRequested?.Invoke(this, i);
    void ISessionFrameSink.RaiseQuality(QualityPayload q) => QualitySettingsReceived?.Invoke(this, q);
    void ISessionFrameSink.RaiseClipboard(string t) => ClipboardTextReceived?.Invoke(this, t);
    void ISessionFrameSink.RaiseChat(ChatPayload c) => ChatReceived?.Invoke(this, c);
    void ISessionFrameSink.RaiseFileOffer(byte[] p) => FileOfferPayloadReceived?.Invoke(this, p);
    void ISessionFrameSink.RaiseFileDecision(FileDecisionPayload d) => FileDecisionReceived?.Invoke(this, d);
    void ISessionFrameSink.RaiseFileChunk(FileChunkPayload c) => FileChunkReceived?.Invoke(this, c);
    void ISessionFrameSink.RaiseFileComplete(string id) => FileCompleteReceived?.Invoke(this, id);
    void ISessionFrameSink.RaiseVoice(byte[] pcm) => VoiceAudioReceived?.Invoke(this, pcm);
    void ISessionFrameSink.RaiseWallpaper(byte[] jpeg) => WallpaperReceived?.Invoke(this, jpeg);
    void ISessionFrameSink.RaiseControlRequest() => ControlRequested?.Invoke(this, EventArgs.Empty);
    void ISessionFrameSink.RaisePermissionRequest(SessionPermissions requested) => PermissionsRequested?.Invoke(this, requested);
    void ISessionFrameSink.Touch() => LastReceivedUtc = DateTime.UtcNow;
    void ISessionFrameSink.RaisePermissions(SessionPermissions p) => PermissionsUpdated?.Invoke(this, p);
    void ISessionFrameSink.RemoteDisconnect(string reason) => CleanupActiveSession(reason);

    public async Task SendRawAsync(WireMessageType type, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        var stream = _activeStream;
        if (stream is null) return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_activeStream is null) return;
            await WireFraming.WriteFrameAsync(_activeStream, type, payload, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "SendRawAsync failed for {Type}", type);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task SendTokenJsonAsync<T>(WireMessageType type, T data, CancellationToken ct = default)
    {
        var token = sessionManager.CurrentSession?.SessionToken;
        if (string.IsNullOrEmpty(token)) return Task.CompletedTask;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new TokenEnvelope<T>(token, data));
        return SendRawAsync(type, bytes, ct);
    }

    public async Task DisconnectAsync(string reason = "Disconnected by user")
    {
        // End first, say goodbye second: "End" must work at once, also when the other PC no longer reads.
        if (Detach(null) is not { } old) return;
        EndSession(reason, lost: false);
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromMilliseconds(700));
            await _writeLock.WaitAsync(limit.Token).ConfigureAwait(false);
            try { await WireFraming.WriteFrameAsync(old.Stream, WireMessageType.Disconnect, Encoding.UTF8.GetBytes(reason), limit.Token).ConfigureAwait(false); }
            finally { _writeLock.Release(); }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            logger.LogDebug("Goodbye not delivered: {Message}", ex.Message);
        }
        Close(old);
    }

    public void Drop(string reason) => CleanupActiveSession(reason, null, lost: true);

    public bool ConnectionLost { get; private set; }

    private readonly Lock _sessionLock = new();

    private sealed record ActiveConnection(SslStream Stream, TcpClient? Client, CancellationTokenSource? Cts);

    /// <summary>Takes the connection out of use. With <paramref name="only"/>: only if that is still the active one.</summary>
    private ActiveConnection? Detach(SslStream? only)
    {
        lock (_sessionLock)
        {
            if (_activeStream is not { } stream || (only is not null && !ReferenceEquals(only, stream))) return null;
            var old = new ActiveConnection(stream, _activeClient, _sessionCts);
            _activeStream = null;
            _activeClient = null;
            _sessionCts = null;
            return old;
        }
    }

    private static void Close(ActiveConnection old)
    {
        try { old.Cts?.Cancel(); } catch (ObjectDisposedException) { /* already closed */ }
        old.Cts?.Dispose();
        try { old.Stream.Dispose(); } catch { /* ignore */ }
        try { old.Client?.Dispose(); } catch { /* ignore */ }
    }

    private void EndSession(string reason, bool lost)
    {
        if (sessionManager.CurrentSession is null && sessionManager.State == ConnectionState.Idle) return;
        ConnectionLost = lost;
        sessionManager.EndSession(reason);
        SessionDisconnected?.Invoke(this, reason);
    }

    /// <summary>The read loop of an earlier session passes its own stream, so that it can never end a newer session.</summary>
    private void CleanupActiveSession(string reason, SslStream? only = null, bool lost = false)
    {
        if (Detach(only) is not { } old) return; // another transport may hold the session
        Close(old);
        EndSession(reason, lost);
    }

    private static SessionApprovalResult Fail(string reason) => new(false, SessionPermissions.None, null, reason);

    public void Dispose()
    {
        StopListening();
        CleanupActiveSession("Transport disposed");
        _serverCert?.Dispose();
        _writeLock.Dispose();
    }
}
