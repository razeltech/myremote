using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MyRemote.Core.Models;

namespace MyRemote.Network;

/// <summary>
/// Discovers MyRemote peers on the local Wi-Fi/Ethernet subnet via UDP broadcast without internet access.
/// </summary>
public sealed class LanDiscoveryService(ILogger<LanDiscoveryService> logger) : IDisposable
{
    private readonly ConcurrentDictionary<string, DiscoveredPeer> _peers = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public event EventHandler<IReadOnlyList<DiscoveredPeer>>? PeersUpdated;

    public IReadOnlyList<DiscoveredPeer> CurrentPeers =>
        _peers.Values.OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();

    public void Start(DeviceIdentity localIdentity, string displayName, int listenPort, int discoveryPort)
    {
        Stop();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _loopTask = Task.Run(() => RunDiscoveryLoopAsync(localIdentity, displayName, listenPort, discoveryPort, ct), ct);
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _peers.Clear();
    }

    private async Task RunDiscoveryLoopAsync(
        DeviceIdentity localIdentity,
        string displayName,
        int listenPort,
        int discoveryPort,
        CancellationToken ct)
    {
        try
        {
            using var udp = new UdpClient();
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, discoveryPort));
            udp.EnableBroadcast = true;

            var receiveTask = ReceiveLoopAsync(udp, localIdentity.DeviceId, ct);
            logger.LogInformation("LAN discovery active on UDP {Port}", discoveryPort);

            while (!ct.IsCancellationRequested)
            {
                var announcement = new DiscoveryAnnouncement(
                    localIdentity.DeviceId,
                    displayName,
                    listenPort,
                    Environment.OSVersion.VersionString);

                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(announcement));
                // Send to every real network's own broadcast address: a single 255.255.255.255 broadcast leaves through
                // one adapter only, often a Hyper-V/WSL/VPN virtual one, and the other PC never hears it.
                foreach (var target in BroadcastTargets(discoveryPort))
                {
                    try
                    {
                        await udp.SendAsync(bytes, target, ct).ConfigureAwait(false);
                    }
                    catch (SocketException ex)
                    {
                        logger.LogDebug("LAN discovery broadcast to {Target} skipped: {Message}", target, ex.Message);
                    }
                }

                PruneStalePeers();
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }

            await receiveTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "LAN discovery service stopped unexpectedly");
        }
    }

    private async Task ReceiveLoopAsync(UdpClient udp, string localDeviceId, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                var json = Encoding.UTF8.GetString(result.Buffer);
                var msg = JsonSerializer.Deserialize<DiscoveryAnnouncement>(json);
                if (msg is null || string.IsNullOrWhiteSpace(msg.DeviceId) || msg.DeviceId == localDeviceId)
                {
                    continue;
                }

                var peer = new DiscoveredPeer(
                    msg.DeviceId,
                    string.IsNullOrWhiteSpace(msg.DisplayName) ? msg.DeviceId : msg.DisplayName,
                    result.RemoteEndPoint.Address.ToString(),
                    msg.ListenPort,
                    msg.OperatingSystem,
                    DateTimeOffset.UtcNow);

                if (!_peers.ContainsKey(peer.DeviceId))
                {
                    logger.LogInformation("LAN discovery: found {DeviceId} at {Ip}", peer.DeviceId, peer.IpAddress);
                }
                _peers[peer.DeviceId] = peer;
                PeersUpdated?.Invoke(this, CurrentPeers);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Ignore malformed UDP datagrams
            }
        }
    }

    /// <summary>Directed broadcast address of every up, non-virtual IPv4 interface, plus the limited broadcast.</summary>
    internal static List<IPEndPoint> BroadcastTargets(int port)
    {
        var targets = new List<IPEndPoint> { new(IPAddress.Broadcast, port) };
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up ||
                    nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (var u in nic.GetIPProperties().UnicastAddresses)
                {
                    if (u.Address.AddressFamily != AddressFamily.InterNetwork || u.PrefixLength is < 8 or > 30) continue;
                    var ip = u.Address.GetAddressBytes();
                    uint mask = uint.MaxValue << (32 - u.PrefixLength);
                    uint addr = (uint)(ip[0] << 24 | ip[1] << 16 | ip[2] << 8 | ip[3]);
                    uint bcast = addr | ~mask;
                    var b = new IPAddress(new[] { (byte)(bcast >> 24), (byte)(bcast >> 16), (byte)(bcast >> 8), (byte)bcast });
                    if (!targets.Any(t => t.Address.Equals(b))) targets.Add(new IPEndPoint(b, port));
                }
            }
        }
        catch (System.Net.NetworkInformation.NetworkInformationException)
        {
            // fall back to the limited broadcast only
        }
        return targets;
    }

    private void PruneStalePeers()
    {
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-8);
        bool changed = false;
        foreach (var kvp in _peers)
        {
            if (kvp.Value.LastSeenUtc < cutoff && _peers.TryRemove(kvp.Key, out _))
            {
                changed = true;
            }
        }

        if (changed)
        {
            PeersUpdated?.Invoke(this, CurrentPeers);
        }
    }

    public void Dispose() => Stop();

    private sealed record DiscoveryAnnouncement(
        string DeviceId,
        string DisplayName,
        int ListenPort,
        string OperatingSystem);
}
