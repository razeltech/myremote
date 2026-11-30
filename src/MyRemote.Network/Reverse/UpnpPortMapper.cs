using System.Net;
using System.Net.Sockets;
using System.Security;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;

namespace MyRemote.Network.Reverse;

/// <summary>
/// Minimal UPnP-IGD client: finds the home router and opens/closes a temporary TCP port mapping so the client PC can
/// dial back to this PC without any paid server.
/// </summary>
/// <remarks>
/// Safety: only routers that answer from a private LAN address are used, the description XML is parsed with DTDs
/// prohibited (no XXE), responses are size-limited, and mappings use a short lease and are deleted after use.
/// </remarks>
public sealed class UpnpPortMapper(ILogger<UpnpPortMapper> logger)
{
    private static readonly IPEndPoint SsdpEndpoint = new(IPAddress.Parse("239.255.255.250"), 1900);
    private const int MaxResponseBytes = 64 * 1024;
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(3)
    })
    { Timeout = TimeSpan.FromSeconds(4), MaxResponseContentBufferSize = MaxResponseBytes };

    private readonly SemaphoreSlim _discoverLock = new(1, 1);
    private Gateway? _gateway;
    private DateTime _discoveredAtUtc = DateTime.MinValue;

    private sealed record Gateway(Uri ControlUrl, string ServiceType, IPAddress LocalAddress);

    public bool HasGateway => _gateway is not null;

    /// <summary>When false (tests, or user opted out) the router is never contacted.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Finds the router (cached for 10 minutes). Returns false when UPnP is unavailable or disabled.</summary>
    public async Task<bool> DiscoverAsync(CancellationToken ct = default)
    {
        if (!Enabled) return false;
        if (_gateway is not null && DateTime.UtcNow - _discoveredAtUtc < TimeSpan.FromMinutes(10)) return true;

        await _discoverLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_gateway is not null && DateTime.UtcNow - _discoveredAtUtc < TimeSpan.FromMinutes(10)) return true;
            _gateway = await DiscoverCoreAsync(ct).ConfigureAwait(false);
            _discoveredAtUtc = DateTime.UtcNow;
            logger.LogInformation(_gateway is null
                ? "UPnP: no router with port mapping found (reverse connections to this PC unavailable on this network)"
                : "UPnP: router found at {Url}", _gateway?.ControlUrl.Host);
            return _gateway is not null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogInformation("UPnP discovery failed: {Message}", ex.Message);
            _gateway = null;
            return false;
        }
        finally
        {
            _discoverLock.Release();
        }
    }

    public IPAddress? LocalAddress => _gateway?.LocalAddress;

    public async Task<IPAddress?> GetExternalAddressAsync(CancellationToken ct = default)
    {
        var gw = _gateway;
        if (gw is null) return null;
        var xml = await SoapAsync(gw, "GetExternalIPAddress", "", ct).ConfigureAwait(false);
        var value = xml?.Descendants().FirstOrDefault(e => e.Name.LocalName == "NewExternalIPAddress")?.Value;
        return IPAddress.TryParse(value, out var ip) ? ip : null;
    }

    /// <summary>Maps externalPort → this PC's internalPort (TCP). Tries a lease first; falls back to "until deleted".</summary>
    public async Task<bool> AddTcpMappingAsync(int externalPort, int internalPort, TimeSpan lease, string description, CancellationToken ct = default)
    {
        var gw = _gateway;
        if (gw is null) return false;

        foreach (var leaseSeconds in new[] { (int)lease.TotalSeconds, 0 })
        {
            var args =
                "<NewRemoteHost></NewRemoteHost>" +
                $"<NewExternalPort>{externalPort}</NewExternalPort>" +
                "<NewProtocol>TCP</NewProtocol>" +
                $"<NewInternalPort>{internalPort}</NewInternalPort>" +
                $"<NewInternalClient>{gw.LocalAddress}</NewInternalClient>" +
                "<NewEnabled>1</NewEnabled>" +
                $"<NewPortMappingDescription>{SecurityElement.Escape(description)}</NewPortMappingDescription>" +
                $"<NewLeaseDuration>{leaseSeconds}</NewLeaseDuration>";
            var result = await SoapAsync(gw, "AddPortMapping", args, ct).ConfigureAwait(false);
            if (result is not null)
            {
                logger.LogInformation("UPnP: opened TCP {Port} (lease {Lease}s)", externalPort, leaseSeconds);
                return true;
            }
        }

        return false;
    }

    public async Task DeleteTcpMappingAsync(int externalPort, CancellationToken ct = default)
    {
        var gw = _gateway;
        if (gw is null) return;
        var args = $"<NewRemoteHost></NewRemoteHost><NewExternalPort>{externalPort}</NewExternalPort><NewProtocol>TCP</NewProtocol>";
        if (await SoapAsync(gw, "DeletePortMapping", args, ct).ConfigureAwait(false) is not null)
        {
            logger.LogInformation("UPnP: closed TCP {Port}", externalPort);
        }
    }

    // ───────────────────────────── internals ─────────────────────────────

    private static readonly string[] SearchTargets =
    [
        "urn:schemas-upnp-org:device:InternetGatewayDevice:1",
        "urn:schemas-upnp-org:device:InternetGatewayDevice:2",
        "urn:schemas-upnp-org:service:WANIPConnection:1",
        "urn:schemas-upnp-org:service:WANPPPConnection:1"
    ];

    private async Task<Gateway?> DiscoverCoreAsync(CancellationToken ct)
    {
        // Send the search from every real LAN IPv4 address: with Hyper-V/WSL/VPN adapters present, the default
        // multicast route often points at a virtual adapter and the router never sees the request.
        var localAddresses = ReverseEndpointPolicy.AdvertisableLocalAddresses()
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && IsPrivateV4(a))
            .Take(4)
            .ToList();
        if (localAddresses.Count == 0) localAddresses.Add(IPAddress.Any);

        var sockets = new List<UdpClient>();
        try
        {
            foreach (var local in localAddresses)
            {
                try
                {
                    var udp = new UdpClient(AddressFamily.InterNetwork);
                    udp.Client.Bind(new IPEndPoint(local, 0));
                    if (!local.Equals(IPAddress.Any))
                    {
                        udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());
                    }
                    sockets.Add(udp);
                    foreach (var st in SearchTargets)
                    {
                        var msg = Encoding.ASCII.GetBytes(
                            "M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\n" +
                            $"ST: {st}\r\n\r\n");
                        await udp.SendAsync(msg, SsdpEndpoint, ct).ConfigureAwait(false);
                    }
                }
                catch (SocketException ex)
                {
                    logger.LogDebug("UPnP: cannot search from {Local}: {Message}", local, ex.Message);
                }
            }

            var deadline = DateTime.UtcNow.AddSeconds(3);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var receives = sockets.ToDictionary(s => s, s => (Task<UdpReceiveResult>?)null);

            while (DateTime.UtcNow < deadline && sockets.Count > 0)
            {
                foreach (var sck in sockets)
                {
                    receives[sck] ??= sck.ReceiveAsync(ct).AsTask();
                }

                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) break;
                var pending = receives.Values.Where(t => t is not null).Cast<Task>().ToList();
                var finished = await Task.WhenAny(pending.Append(Task.Delay(remaining, ct))).ConfigureAwait(false);
                var done = receives.FirstOrDefault(kv => ReferenceEquals(kv.Value, finished));
                if (done.Key is null) break; // timeout

                receives[done.Key] = null;
                UdpReceiveResult res;
                try { res = await (Task<UdpReceiveResult>)finished; }
                catch (Exception) { continue; }

                var location = ParseLocation(Encoding.ASCII.GetString(res.Buffer));
                if (location is null || !seen.Add(location.ToString())) continue;

                // The description must come from the device that answered, on the local network.
                if (!IPAddress.TryParse(location.Host, out var locHost) || !locHost.Equals(res.RemoteEndPoint.Address) || !IsPrivateV4(locHost))
                {
                    logger.LogDebug("UPnP: ignoring answer from {From} with location {Location}", res.RemoteEndPoint, location);
                    continue;
                }

                var gw = await TryReadGatewayAsync(location, ct).ConfigureAwait(false);
                if (gw is not null) return gw;
            }

            return null;
        }
        finally
        {
            foreach (var sck in sockets) sck.Dispose();
        }
    }

    internal static Uri? ParseLocation(string ssdpResponse)
    {
        foreach (var line in ssdpResponse.Split("\r\n"))
        {
            if (line.StartsWith("LOCATION:", StringComparison.OrdinalIgnoreCase) &&
                Uri.TryCreate(line["LOCATION:".Length..].Trim(), UriKind.Absolute, out var uri) &&
                uri.Scheme == Uri.UriSchemeHttp)
            {
                return uri;
            }
        }
        return null;
    }

    private async Task<Gateway?> TryReadGatewayAsync(Uri location, CancellationToken ct)
    {
        try
        {
            var xmlText = await Http.GetStringAsync(location, ct).ConfigureAwait(false);
            var (controlUrl, serviceType) = ParseDescription(xmlText, location) ?? default;
            if (controlUrl is null) return null;

            // Which of our addresses faces the router (needed as NewInternalClient).
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(new IPEndPoint(IPAddress.Parse(location.Host), location.Port));
            var local = ((IPEndPoint)probe.LocalEndPoint!).Address;
            return new Gateway(controlUrl, serviceType!, local);
        }
        catch (Exception ex) when (ex is HttpRequestException or XmlException or TaskCanceledException or SocketException or InvalidOperationException)
        {
            logger.LogDebug("UPnP: could not read {Location}: {Message}", location, ex.Message);
            return null;
        }
    }

    /// <summary>Extracts the WAN connection service control URL from an IGD description document.</summary>
    internal static (Uri? ControlUrl, string? ServiceType)? ParseDescription(string xmlText, Uri location)
    {
        var doc = SafeParse(xmlText);
        if (doc is null) return null;

        foreach (var svc in doc.Descendants().Where(e => e.Name.LocalName == "service"))
        {
            var type = svc.Elements().FirstOrDefault(e => e.Name.LocalName == "serviceType")?.Value?.Trim();
            var control = svc.Elements().FirstOrDefault(e => e.Name.LocalName == "controlURL")?.Value?.Trim();
            if (type is null || control is null) continue;
            if (!type.Contains("WANIPConnection", StringComparison.Ordinal) && !type.Contains("WANPPPConnection", StringComparison.Ordinal)) continue;

            if (!Uri.TryCreate(location, control, out var controlUrl)) continue;
            // Never let the description send us somewhere other than the router itself.
            if (!string.Equals(controlUrl.Host, location.Host, StringComparison.OrdinalIgnoreCase) || controlUrl.Scheme != Uri.UriSchemeHttp) continue;
            return (controlUrl, type);
        }

        return null;
    }

    private static XDocument? SafeParse(string xml)
    {
        if (xml.Length > MaxResponseBytes) return null;
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxResponseBytes };
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            return XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private async Task<XDocument?> SoapAsync(Gateway gw, string action, string args, CancellationToken ct)
    {
        var body =
            "<?xml version=\"1.0\"?>" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
            $"<s:Body><u:{action} xmlns:u=\"{gw.ServiceType}\">{args}</u:{action}></s:Body></s:Envelope>";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, gw.ControlUrl)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/xml")
            };
            req.Headers.TryAddWithoutValidation("SOAPAction", $"\"{gw.ServiceType}#{action}\"");
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                logger.LogDebug("UPnP {Action} failed: HTTP {Status} {Body}", action, (int)resp.StatusCode, text.Length > 300 ? text[..300] : text);
                return null;
            }
            return SafeParse(text);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogDebug("UPnP {Action} failed: {Message}", action, ex.Message);
            return null;
        }
    }

    internal static bool IsPrivateV4(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
    }
}
