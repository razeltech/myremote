using System.Net;
using System.Net.Sockets;
using SIPSorcery.Net;

namespace MyRemote.Network;

/// <summary>How this network treats direct connections.</summary>
public enum NatKind
{
    Unknown,
    /// <summary>One public port for all destinations: direct connections normally work.</summary>
    Friendly,
    /// <summary>A different public port per destination: the other PC cannot know where to send.</summary>
    Strict,
    /// <summary>No answer over UDP at all.</summary>
    Blocked
}

/// <summary>Asks two public STUN servers from one socket and compares the public port they see.</summary>
internal static class NatProbe
{
    public static async Task<NatKind> RunAsync(string stunServer, CancellationToken ct)
    {
        string[] servers = [string.IsNullOrWhiteSpace(stunServer) ? "stun.l.google.com:19302" : stunServer, "stun.cloudflare.com:3478"];
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        var seen = new List<IPEndPoint>();
        bool resolved = false;
        foreach (var server in servers)
        {
            var target = await ResolveAsync(server, ct).ConfigureAwait(false);
            if (target is null) continue;
            resolved = true;
            if (await AskAsync(udp, target, ct).ConfigureAwait(false) is { } mapped) seen.Add(mapped);
        }
        return Classify(seen, resolved);
    }

    internal static NatKind Classify(IReadOnlyList<IPEndPoint> seen, bool anyServerResolved) => seen.Count switch
    {
        0 => anyServerResolved ? NatKind.Blocked : NatKind.Unknown,
        1 => NatKind.Unknown,
        _ => seen.All(e => e.Equals(seen[0])) ? NatKind.Friendly : NatKind.Strict
    };

    private static async Task<IPEndPoint?> ResolveAsync(string server, CancellationToken ct)
    {
        server = server.Replace("stun:", "", StringComparison.OrdinalIgnoreCase).Trim();
        var parts = server.Split(':');
        int port = parts.Length > 1 && int.TryParse(parts[1], out var p) && p is > 0 and <= 65535 ? p : 3478;
        try
        {
            var ips = await Dns.GetHostAddressesAsync(parts[0], AddressFamily.InterNetwork, ct).ConfigureAwait(false);
            return ips.Length == 0 ? null : new IPEndPoint(ips[0], port);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException) { return null; }
    }

    private static async Task<IPEndPoint?> AskAsync(UdpClient udp, IPEndPoint server, CancellationToken ct)
    {
        var request = new STUNMessage(STUNMessageTypesEnum.BindingRequest);
        var bytes = request.ToByteBuffer(null, false);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                await udp.SendAsync(bytes, server, ct).ConfigureAwait(false);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromMilliseconds(800));
                while (true)
                {
                    var res = await udp.ReceiveAsync(limit.Token).ConfigureAwait(false);
                    if (!res.RemoteEndPoint.Equals(server) || res.Buffer.Length < 20) continue;
                    var msg = STUNMessage.ParseSTUNMessage(res.Buffer, res.Buffer.Length);
                    if (msg is null || !msg.Header.TransactionId.AsSpan().SequenceEqual(request.Header.TransactionId)) continue;
                    foreach (var a in msg.Attributes)
                    {
                        if (a is STUNXORAddressAttribute x) return x.GetIPEndPoint();
                    }
                    return null;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* try again */ }
            catch (SocketException) { /* try again */ }
        }
        return null;
    }
}
