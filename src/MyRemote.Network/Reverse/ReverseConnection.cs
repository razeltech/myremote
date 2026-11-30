using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MyRemote.Network.Protocol;

namespace MyRemote.Network.Reverse;

/// <summary>
/// Controller side of a dial-back attempt: a one-time TLS listener (random port, one-time certificate and ticket),
/// optionally exposed through a short UPnP lease. Lives only for one connection attempt.
/// </summary>
internal sealed class ReverseListener : IAsyncDisposable
{
    private const int MaxAcceptedConnections = 16;
    private static readonly TimeSpan PortLease = TimeSpan.FromMinutes(2);

    private readonly TcpListener _listener;
    private readonly X509Certificate2 _cert;
    private readonly byte[] _ticket;
    private readonly UpnpPortMapper _upnp;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _cts = new();
    private bool _mapped;

    private readonly string _kind;

    private ReverseListener(TcpListener listener, X509Certificate2 cert, byte[] ticket, UpnpPortMapper upnp, ILogger logger, string kind)
    {
        _kind = kind;
        _listener = listener;
        _cert = cert;
        _ticket = ticket;
        _upnp = upnp;
        _logger = logger;
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public ReverseOfferInfo? Offer { get; private set; }

    /// <summary>Raised once per connection that presented the correct ticket (still unauthenticated as a device).</summary>
    public event Action<TlsFrameChannel>? ChannelOpened;

    public static async Task<ReverseListener?> StartAsync(UpnpPortMapper upnp, ILogger logger, CancellationToken ct,
        string kind = "Reverse connection (client dialed back to you)")
    {
        TcpListener? listener = null;
        try
        {
            listener = new TcpListener(IPAddress.IPv6Any, 0);
            listener.Server.DualMode = true;
            listener.Start(backlog: 4);

            var cert = TlsCertificateHelper.CreateEphemeralServerCertificate("reverse");
            var ticket = RandomNumberGenerator.GetBytes(32);
            var rl = new ReverseListener(listener, cert, ticket, upnp, logger, kind);
            await rl.PublishAsync(ct).ConfigureAwait(false);
            if (rl.Offer is null)
            {
                await rl.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            _ = Task.Run(rl.AcceptLoopAsync);
            return rl;
        }
        catch (Exception ex) when (ex is SocketException or CryptographicException)
        {
            logger.LogInformation("Reverse listener unavailable: {Message}", ex.Message);
            listener?.Stop();
            return null;
        }
    }

    private async Task PublishAsync(CancellationToken ct)
    {
        var endpoints = new List<string>();
        int port = Port;

        // Public IPv4 through the router (only if the router itself has a public address: no double NAT / CGNAT).
        using (var upnpCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            upnpCts.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                if (await _upnp.DiscoverAsync(upnpCts.Token).ConfigureAwait(false))
                {
                    var external = await _upnp.GetExternalAddressAsync(upnpCts.Token).ConfigureAwait(false);
                    if (external is not null && ReverseEndpointPolicy.IsAllowedTarget(external, []))
                    {
                        if (await _upnp.AddTcpMappingAsync(port, port, PortLease, "MyRemote session (temporary)", upnpCts.Token).ConfigureAwait(false))
                        {
                            _mapped = true;
                            endpoints.Add(new IPEndPoint(external, port).ToString());
                        }
                    }
                    else
                    {
                        _logger.LogInformation("Router's external address {Ip} is not public (double NAT / CGNAT); skipping router port", external);
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _logger.LogInformation("UPnP did not answer in time; skipping router port");
            }
        }

        // Same-LAN IPv4 and global IPv6 (no router mapping needed for IPv6, only the Windows firewall).
        foreach (var ip in ReverseEndpointPolicy.AdvertisableLocalAddresses())
        {
            if (endpoints.Count >= ReverseEndpointPolicy.MaxEndpoints) break;
            endpoints.Add(new IPEndPoint(ip, port).ToString());
        }

        if (endpoints.Count == 0) return;
        Offer = new ReverseOfferInfo(
            endpoints.Distinct().Take(ReverseEndpointPolicy.MaxEndpoints).ToArray(),
            Convert.ToHexString(SHA256.HashData(_cert.RawData)),
            Convert.ToBase64String(_ticket));
        _logger.LogInformation("Reverse connection offered on {Count} address(es), port {Port} (router mapping: {Mapped})", Offer.Endpoints.Length, port, _mapped);
    }

    private async Task AcceptLoopAsync()
    {
        int accepted = 0;
        try
        {
            while (!_cts.IsCancellationRequested && accepted < MaxAcceptedConnections)
            {
                var tcp = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                accepted++;
                _ = Task.Run(() => HandleAsync(tcp));
            }
        }
        catch (Exception) when (_cts.IsCancellationRequested)
        {
            // disposed
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Reverse accept loop ended: {Message}", ex.Message);
        }
    }

    private async Task HandleAsync(TcpClient tcp)
    {
        SslStream? ssl = null;
        try
        {
            using var hsCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            hsCts.CancelAfter(TimeSpan.FromSeconds(8));
            ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = _cert,
                EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13
            }, hsCts.Token).ConfigureAwait(false);

            var first = await WireFraming.ReadFrameAsync(ssl, hsCts.Token, 512).ConfigureAwait(false);
            var hello = first?.Type == WireMessageType.ReverseHello ? JsonSerializer.Deserialize<ReverseHelloPayload>(first.Payload) : null;
            byte[] presented = [];
            try { presented = Convert.FromBase64String(hello?.Ticket ?? ""); } catch (FormatException) { }

            if (!CryptographicOperations.FixedTimeEquals(presented, _ticket))
            {
                _logger.LogWarning("Reverse connection from {Remote} dropped: wrong ticket", tcp.Client.RemoteEndPoint);
                ssl.Dispose();
                tcp.Dispose();
                return;
            }

            var channel = new TlsFrameChannel(tcp, ssl, SessionHandshake.TlsBinding(_cert), _kind);
            ChannelOpened?.Invoke(channel);
            channel.StartReading();
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Reverse connection rejected: {Message}", ex.Message);
            try { ssl?.Dispose(); } catch { /* ignore */ }
            tcp.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { /* ignore */ }
        if (_mapped)
        {
            _mapped = false;
            using var delCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await _upnp.DeleteTcpMappingAsync(Port, delCts.Token).ConfigureAwait(false); } catch { /* lease expires anyway */ }
        }
        // The certificate is not disposed here: an accepted channel may still be using it.
    }
}

/// <summary>Host side: dials the controller's advertised endpoints (filtered by <see cref="ReverseEndpointPolicy"/>).</summary>
internal static class ReverseDialer
{
    public static async Task<TlsFrameChannel?> DialAsync(ReverseOfferInfo offer, ILogger logger, CancellationToken ct,
        string kind = "Reverse connection (this PC dialed out)")
    {
        var targets = ReverseEndpointPolicy.FilterAllowed(offer.Endpoints, ReverseEndpointPolicy.LocalSubnets());
        if (targets.Count == 0)
        {
            logger.LogInformation("Reverse dial skipped: no permitted addresses offered");
            return null;
        }

        byte[] expectedCertHash;
        try { expectedCertHash = Convert.FromHexString(offer.CertSha256); }
        catch (FormatException) { return null; }
        if (expectedCertHash.Length != 32 || string.IsNullOrEmpty(offer.Ticket) || offer.Ticket.Length > 64) return null;

        foreach (var target in targets)
        {
            if (ct.IsCancellationRequested) break;
            TcpClient? tcp = null;
            SslStream? ssl = null;
            try
            {
                using var dialCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                dialCts.CancelAfter(TimeSpan.FromSeconds(6));
                tcp = new TcpClient(target.AddressFamily);
                await tcp.ConnectAsync(target, dialCts.Token).ConfigureAwait(false);

                X509Certificate? serverCert = null;
                ssl = new SslStream(tcp.GetStream(), false, (_, cert, _, _) =>
                {
                    // Pin the one-time certificate advertised in the (signed-later) offer.
                    serverCert = cert;
                    return cert is not null && CryptographicOperations.FixedTimeEquals(SHA256.HashData(cert.GetRawCertData()), expectedCertHash);
                });
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "myremote",
                    EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13
                }, dialCts.Token).ConfigureAwait(false);

                await WireFraming.WriteJsonAsync(ssl, WireMessageType.ReverseHello, new ReverseHelloPayload(offer.Ticket), dialCts.Token).ConfigureAwait(false);
                logger.LogInformation("Reverse connection established to {Target}", target);
                var channel = new TlsFrameChannel(tcp, ssl, SessionHandshake.TlsBinding(serverCert!), kind);
                return channel;
            }
            catch (Exception ex)
            {
                logger.LogInformation("Reverse dial to {Target} failed: {Message}", target, ex.Message);
                try { ssl?.Dispose(); } catch { /* ignore */ }
                tcp?.Dispose();
            }
        }

        return null;
    }
}
