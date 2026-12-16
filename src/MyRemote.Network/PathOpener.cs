using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using MyRemote.Network.Reverse;
using SIPSorcery.Net;

namespace MyRemote.Network;

/// <summary>
/// Controls who sends first on one WebRTC leg, so provider NATs keep the public port both PCs agreed on.
/// </summary>
/// <remarks>
/// Many routers and provider NATs (Linux based) react badly when the other PC's packet arrives BEFORE our own first
/// packet to it: they silently move us to a different public port, and the two PCs then miss each other.
/// Measured 2026-12-16: port changed 10/10 when the peer sent first, 0/10 when we sent first.
/// <para>The cure, per leg:</para>
/// <list type="number">
/// <item>The side that makes the offer holds back its public address until it knows the peer's.</item>
/// <item>Each side sends one tiny "opener" with a short lifetime (TTL) to the peer's public address. It passes our own
/// NAT and expires on the way, so it can never disturb the peer's NAT.</item>
/// <item>Only then is the address shared, and normal connection checks start.</item>
/// </list>
/// Works when only one of the two PCs has this version; waiting times are then a little longer.
/// </remarks>
internal sealed class PathOpener(
    RTCPeerConnection pc,
    string role,
    bool isOfferer,
    bool peerOpensFirst,
    bool enabled,
    Func<IPAddress, bool> isAllowedTarget,
    ILogger logger,
    CancellationToken ct)
{
    /// <summary>Hops the opener survives: past a home router and the provider's NAT, but not to the other PC.</summary>
    private const int OpenerTtl = 5;
    private const int MaxOpeners = 4;

    /// <summary>The offerer lets the peer's packets arrive first; it starts by itself after this time.</summary>
    internal static readonly TimeSpan OffererCheckDelay = TimeSpan.FromSeconds(1.5);
    /// <summary>An older peer does not open its side on purpose; give it a moment to send.</summary>
    internal static readonly TimeSpan OlderPeerCheckDelay = TimeSpan.FromSeconds(1);
    /// <summary>If the peer never reports a public address, ours is shared anyway after this time.</summary>
    internal static readonly TimeSpan HoldLimit = TimeSpan.FromSeconds(3);

    /// <summary>Too short for STUN, DTLS or RTP, so every receiver ignores it.</summary>
    internal static readonly byte[] OpenerPayload = [0x4D, 0x52, 0x4F];

    /// <summary>How many neighbouring ports are opened for a peer whose network uses another port for every connection.</summary>
    internal const int NearbyPorts = 192;

    /// <summary>
    /// True when the peer's network is "strict" and ours is not. Its packets to us will not come from the port it
    /// announced. Mobile providers usually give one customer a small block of ports (measured 2026-12-16: every
    /// connection within one block of 64), so we open our side for the ports around the announced one. The peer's checks
    /// then get in from whichever of them it was given, and the connection is made to that port.
    /// </summary>
    public Func<bool>? PeerPortIsUncertain { get; init; }

    private static readonly Lock SocketLock = new();

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Action> _held = [];
    private readonly HashSet<string> _remoteSeen = new(StringComparer.Ordinal);
    private bool _released = !enabled || !isOfferer;
    private int _openers;
    private int _nearbyDone;

    private static bool IsPublicCandidate(string text) => text.Contains(" typ srflx", StringComparison.Ordinal);

    /// <summary>Removes our public address from an offer: it is sent separately, once our side is open.</summary>
    public string PrepareOffer(string sdp)
    {
        if (!enabled || !isOfferer) return sdp;
        return string.Concat(sdp.Split('\n')
            .Where(l => !(l.StartsWith("a=candidate", StringComparison.Ordinal) && IsPublicCandidate(l)) &&
                        !l.StartsWith("a=end-of-candidates", StringComparison.Ordinal))
            .Select((l, i) => i == 0 ? l : "\n" + l));
    }

    /// <summary>Sends a local candidate now, or holds it back until our side is open.</summary>
    public void OnLocalCandidate(string text, Action send)
    {
        lock (_lock)
        {
            if (!_released && IsPublicCandidate(text))
            {
                _held[text] = send;
                return;
            }
        }
        send();
    }

    /// <summary>Call when the peer answered: starts the limit on how long our address is held back.</summary>
    public void OnAnswered()
    {
        if (!_released) _ = AfterAsync(HoldLimit, Release);
    }

    /// <summary>Takes the peer's public addresses out of its SDP so they go through <see cref="OnRemoteCandidate"/>.</summary>
    public string TakeRemoteSdp(string sdp, List<RTCIceCandidateInit> publicCandidates)
    {
        if (!enabled) return sdp;
        var keep = new List<string>();
        foreach (var line in sdp.Split('\n'))
        {
            if (line.StartsWith("a=candidate", StringComparison.Ordinal) && IsPublicCandidate(line))
            {
                publicCandidates.Add(new RTCIceCandidateInit { candidate = line[2..].TrimEnd('\r'), sdpMid = "0", sdpMLineIndex = 0 });
            }
            else
            {
                keep.Add(line);
            }
        }
        return string.Join('\n', keep);
    }

    /// <summary>Opens our side towards the peer's public address, then starts connection checks to it.</summary>
    public void OnRemoteCandidate(RTCIceCandidateInit init)
    {
        if (!enabled || !IsPublicCandidate(init.candidate ?? "") || ParseEndPoint(init.candidate!) is not { } target)
        {
            pc.addIceCandidate(init);
            return;
        }

        lock (_lock)
        {
            if (!_remoteSeen.Add(target.ToString())) return; // announced twice
        }

        SendOpener(target);
        if (PeerPortIsUncertain?.Invoke() == true && isAllowedTarget(target.Address) && target.AddressFamily == AddressFamily.InterNetwork &&
            Interlocked.Exchange(ref _nearbyDone, 1) == 0)
        {
            _ = OpenNearbyThenReleaseAsync(target);
        }
        else
        {
            Release();
        }

        var delay = isOfferer ? OffererCheckDelay : peerOpensFirst ? TimeSpan.Zero : OlderPeerCheckDelay;
        if (delay == TimeSpan.Zero) pc.addIceCandidate(init);
        else _ = AfterAsync(delay, () => pc.addIceCandidate(init));
    }

    private void Release()
    {
        List<Action> held;
        lock (_lock)
        {
            if (_released) return;
            _released = true;
            held = [.. _held.Values];
            _held.Clear();
        }
        foreach (var send in held) send();
    }

    private async Task AfterAsync(TimeSpan delay, Action action)
    {
        try
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
            if (!pc.IsClosed) action();
        }
        catch (OperationCanceledException) { /* attempt ended */ }
        catch (Exception ex) { logger.LogDebug("Path step failed ({Role}): {Message}", role, ex.Message); }
    }

    private void SendOpener(IPEndPoint target)
    {
        if (target.AddressFamily != AddressFamily.InterNetwork || !isAllowedTarget(target.Address) ||
            Interlocked.Increment(ref _openers) > MaxOpeners)
        {
            return;
        }

        try
        {
            SendWithTtl(pc.GetRtpChannel().RtpSocket, target, OpenerTtl);
            logger.LogInformation("Opened our side of the path ({Role})", role);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
        {
            logger.LogInformation("Could not open our side of the path ({Role}): {Message}", role, ex.Message);
        }
    }

    /// <summary>The announced port's own block of 64 first, then further away on both sides.</summary>
    internal static List<int> PortsNear(int port)
    {
        int start = port & ~63;
        var ports = Enumerable.Range(start, 64).ToList();
        for (int i = 1; ports.Count < NearbyPorts; i++)
        {
            ports.Add(start - i);
            ports.Add(start + 63 + i);
            if (i > NearbyPorts) break;
        }
        return [.. ports.Where(p => p is >= 1024 and <= 65535 && p != port)];
    }

    private async Task OpenNearbyThenReleaseAsync(IPEndPoint target)
    {
        try
        {
            var socket = pc.GetRtpChannel().RtpSocket;
            int sent = 0;
            foreach (var port in PortsNear(target.Port))
            {
                SendWithTtl(socket, new IPEndPoint(target.Address, port), OpenerTtl);
                if (++sent % 16 == 0) await Task.Delay(5, ct).ConfigureAwait(false); // no burst
            }
            logger.LogInformation("The other network changes its ports; opened {Count} more ports on our side ({Role})", sent, role);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
        {
            logger.LogInformation("Could not open more ports ({Role}): {Message}", role, ex.Message);
        }
        Release();
    }

    internal static void SendWithTtl(Socket socket, IPEndPoint target, int ttl)
    {
        var dst = socket.AddressFamily == AddressFamily.InterNetworkV6
            ? new IPEndPoint(target.Address.MapToIPv6(), target.Port)
            : target;
        lock (SocketLock)
        {
            var normal = (int)socket.GetSocketOption(SocketOptionLevel.IP, SocketOptionName.IpTimeToLive)!;
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.IpTimeToLive, ttl);
            try { socket.SendTo(OpenerPayload, dst); }
            finally { socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.IpTimeToLive, normal); }
        }
    }

    /// <summary>Only literal IP addresses are accepted: a host name in a candidate is never looked up here.</summary>
    internal static IPEndPoint? ParseEndPoint(string candidate)
    {
        // "[candidate:]foundation component protocol priority ADDRESS PORT typ srflx ..."
        var p = candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return p.Length >= 8 && IPAddress.TryParse(p[4], out var ip) && int.TryParse(p[5], out var port) && port is > 0 and <= 65535
            ? new IPEndPoint(ip, port)
            : null;
    }

    /// <summary>Openers are only ever sent to real internet addresses.</summary>
    internal static bool IsInternetAddress(IPAddress ip) => ReverseEndpointPolicy.IsAllowedTarget(ip, []);
}
