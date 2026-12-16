using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyRemote.Network.Protocol;
using MyRemote.Network.Reverse;
using MyRemote.ScreenCapture;
using SIPSorcery.Net;
using Xunit.Abstractions;

namespace MyRemote.Tests;

/// <summary>
/// Compares version 1.0 (whole pictures, long queue) with the current way on a slow simulated link.
/// Runs only when MYREMOTE_MEASURE is set, because it takes a minute and depends on the PC's load.
/// </summary>
public class SmoothnessMeasurement(ITestOutputHelper output)
{
    private const int BytesPerSecond = 300 * 1024, OneWayMs = 30;

    [Fact]
    public async Task PictureAndMouseDelay()
    {
        if (Environment.GetEnvironmentVariable("MYREMOTE_MEASURE") is null) return;
        foreach (bool old in new[] { true, false })
        {
            await PictureAsync(old, "typing", 150, (f, r) => { int x = 200 + r.Next(100) * 8; Glyph(f, r, x, 300); return new TileRect(x, 300, 7, 14); });
            await PictureAsync(old, "scrolling", 700, (f, r) => { Text(f, r, 300, 100, 1300, 850, full: true); return new TileRect(320, 128, 1216, 768); });
            await MouseDuringFileAsync(old);
        }
    }

    /// <summary>The setting is a private field of the library: notice when an update of the library renames it.</summary>
    [Fact]
    public async Task FasterSending_IsReallySwitchedOn()
    {
        await using var link = await Link.OpenAsync(tuned: true);
        Assert.True(SctpTuning.Apply(link.A.Owner));
        Assert.False(SctpTuning.Apply(null));
    }

    private async Task PictureAsync(bool old, string what, int everyMs, Func<RawFrame, Random, TileRect> change)
    {
        await using var link = await Link.OpenAsync(tuned: !old);
        var random = new Random(1);
        var screen = new RawFrame();
        screen.Resize(1920, 1080);
        Array.Fill(screen.Pixels, (byte)255);
        Text(screen, random, 0, 0, 1920, 1080);

        var clock = Stopwatch.StartNew();
        var delays = new List<double>();
        var arrivals = new Dictionary<int, double>();
        var sent = new Queue<(int Version, IReadOnlyList<ScreenTile>? Tiles)>();
        var shown = new int[30 * 17]; // newest change visible in each 64-pixel cell
        var areas = new Dictionary<int, TileRect>();
        int got = 0;
        long bytes = 0;
        link.B.FrameReceived += (_, _, p) =>
        {
            lock (sent)
            {
                bytes += p.Length;
                got++;
                var (version, tiles) = sent.Dequeue();
                if (tiles is null) Array.Fill(shown, version);
                else foreach (var a in tiles.Select(t => t.Area))
                    for (int y = a.Y / 64; y * 64 < a.Y + a.Height; y++)
                        for (int x = a.X / 64; x * 64 < a.X + a.Width; x++) shown[y * 30 + x] = version;
                foreach (var (v, a) in areas)
                {
                    if (arrivals.ContainsKey(v)) continue;
                    bool all = true;
                    for (int y = a.Y / 64; y * 64 < a.Y + a.Height; y++)
                        for (int x = a.X / 64; x * 64 < a.X + a.Width; x++) all &= shown[y * 30 + x] >= v;
                    if (all) arrivals[v] = clock.Elapsed.TotalMilliseconds;
                }
            }
        };

        var made = new Dictionary<int, double>();
        var encoder = new ScreenTileEncoder();
        int versionNow = 0, level = 0, skips = 0;
        double nextChange = 4000, windowStart = 0;
        (int Q, double S)[] levels = [(0, 1.0), (-15, 0.85), (-25, 0.7), (-35, 0.55)];
        while (clock.ElapsedMilliseconds < 16000)
        {
            double now = clock.Elapsed.TotalMilliseconds;
            if (now >= nextChange && now < 14000) { var area = change(screen, random); lock (sent) areas[++versionNow] = area; made[versionNow] = now; nextChange += everyMs; }
            if (old)
            {
                if (link.RawQueue > 256 * 1024) { skips++; await Task.Delay(10); continue; }
                if (now - windowStart > 2000)
                {
                    if (skips >= 60 && level < 3) level++; else if (skips <= 10 && level > 0) level--;
                    skips = 0; windowStart = now;
                }
                var jpeg = Whole(screen, 75 + levels[level].Q, 0.85 * levels[level].S);
                lock (sent) sent.Enqueue((versionNow, null));
                await link.A.SendAsync(WireMessageType.ScreenFrame, jpeg, default);
            }
            else
            {
                if (link.A.IsCongested) { await Task.Delay(5); continue; }
                int budget = link.A.FrameBudgetBytes;
                var u = encoder.Next(screen, 70, 90, budget, DateTime.UtcNow);
                if (u is not null)
                {
                    lock (sent) sent.Enqueue((versionNow, u.Tiles));
                    await link.A.SendAsync(WireMessageType.ScreenTiles, ScreenTileCodec.Write(u), default);
                }
            }
            await Task.Delay((int)Math.Max(2, 33 - (clock.Elapsed.TotalMilliseconds - now)));
        }
        await Task.Delay(2500);
        lock (sent) foreach (var (v, at) in made) if (arrivals.TryGetValue(v, out var a)) delays.Add(a - at);
        delays.Sort();
        output.WriteLine($"{(old ? "1.0" : "now")} {what,-10} change visible after: median {delays[delays.Count / 2],5:0} ms, slowest tenth {delays[delays.Count * 9 / 10],5:0} ms ({delays.Count}/{made.Count} seen), {got} updates, {bytes / 1024} KB");
    }

    private async Task MouseDuringFileAsync(bool old)
    {
        await using var link = await Link.OpenAsync(tuned: !old);
        var clock = Stopwatch.StartNew();
        var delays = new List<double>();
        link.B.FrameReceived += (_, type, p) =>
        {
            if (type == WireMessageType.InputCommand) lock (delays) delays.Add(clock.Elapsed.TotalMilliseconds - BitConverter.ToDouble(p));
        };
        using var stop = new CancellationTokenSource(10_000);
        var file = Task.Run(async () =>
        {
            var chunk = new byte[old ? 64 * 1024 : 15 * 1024];
            while (!stop.IsCancellationRequested)
            {
                if (old)
                {
                    while (link.RawQueue > 1024 * 1024) await Task.Delay(10);
                    await link.A.SendAsync(WireMessageType.ScreenFrame, chunk, default); // any type without its own waiting
                }
                else await link.A.SendAsync(WireMessageType.FileChunk, chunk, default);
            }
        });
        await Task.Delay(3000);
        while (!stop.IsCancellationRequested)
        {
            await link.A.SendAsync(WireMessageType.InputCommand, BitConverter.GetBytes(clock.Elapsed.TotalMilliseconds), default);
            await Task.Delay(50);
        }
        await file;
        await Task.Delay(5000);
        lock (delays)
        {
            delays.Sort();
            output.WriteLine($"{(old ? "1.0" : "now")} mouse while sending a file: median {delays[delays.Count / 2]:0} ms, slowest tenth {delays[delays.Count * 9 / 10]:0} ms");
        }
    }

    private static void Glyph(RawFrame f, Random r, int x, int y)
    {
        for (int i = 0; i < 14; i++)
            for (int j = 0; j < 7; j++)
                Array.Fill(f.Pixels, (byte)(r.Next(3) == 0 ? 40 : 255), ((y + i) * f.Width + x + j) * 4, 4);
    }

    private static void Text(RawFrame f, Random r, int x, int y, int w, int h, bool full = false)
    {
        for (int line = y + 4; line + 14 < y + h; line += 20)
        {
            int length = full ? w / 8 : r.Next(w / 8);
            for (int c = 0; c < w / 8 - 1; c++)
            {
                if (c < length && r.Next(6) != 0) Glyph(f, r, x + c * 8, line);
                else for (int i = 0; i < 14; i++) Array.Fill(f.Pixels, (byte)255, ((line + i) * f.Width + x + c * 8) * 4, 28);
            }
        }
    }

    private static byte[] Whole(RawFrame f, int quality, double scale)
    {
        BitmapSource s = BitmapSource.Create(f.Width, f.Height, 96, 96, PixelFormats.Bgr32, null, f.Pixels, f.Width * 4);
        s = new TransformedBitmap(s, new ScaleTransform(scale, scale));
        var e = new JpegBitmapEncoder { QualityLevel = quality };
        e.Frames.Add(BitmapFrame.Create(s));
        using var ms = new MemoryStream();
        e.Save(ms);
        return ms.ToArray();
    }

    /// <summary>Two real WebRTC connections with a slow line between them.</summary>
    private sealed class Link : IAsyncDisposable
    {
        private readonly RTCPeerConnection _a = new(null), _b = new(null);
        private readonly List<UdpClient> _sockets = [];
        private RTCDataChannel _dc = null!;
        public DataChannelFrameChannel A { get; private set; } = null!;
        public DataChannelFrameChannel B { get; private set; } = null!;
        public ulong RawQueue => _dc.bufferedAmount;

        public static async Task<Link> OpenAsync(bool tuned)
        {
            var l = new Link();
            l._dc = await l._a.createDataChannel("x");
            l.A = new DataChannelFrameChannel(l._dc, () => "t") { Owner = tuned ? l._a : null, MaxFrameBytes = 16 << 20 };
            l._b.ondatachannel += d => l.B = new DataChannelFrameChannel(d, () => "t") { Owner = tuned ? l._b : null, MaxFrameBytes = 16 << 20 };
            static string NoCandidates(string sdp) => string.Join("\n", sdp.Split('\n').Where(x => !x.StartsWith("a=candidate", StringComparison.Ordinal)));
            var offer = l._a.createOffer();
            await l._a.setLocalDescription(offer);
            l._b.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = NoCandidates(offer.sdp) });
            var answer = l._b.createAnswer();
            await l._b.setLocalDescription(answer);
            l._a.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.answer, sdp = NoCandidates(answer.sdp) });

            UdpClient forA = New(), forB = New(); // forB: where A sends to
            l._sockets.AddRange([forA, forB]);
            _ = Pump(forB, forA, l._b.GetRtpChannel().RTPPort);
            _ = Pump(forA, forB, l._a.GetRtpChannel().RTPPort);
            static string Candidate(UdpClient u) => $"1 1 udp 2113937663 127.0.0.1 {((IPEndPoint)u.Client.LocalEndPoint!).Port} typ host";
            l._a.addIceCandidate(new RTCIceCandidateInit { candidate = Candidate(forB), sdpMid = "0" });
            l._b.addIceCandidate(new RTCIceCandidateInit { candidate = Candidate(forA), sdpMid = "0" });
            for (int i = 0; i < 200 && (l.B is null || !l.A.IsOpen || !l.B.IsOpen); i++) await Task.Delay(50);
            Assert.True(l.B is { IsOpen: true }, "the simulated link did not open");
            return l;
        }

        private static UdpClient New()
        {
            var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            u.Client.IOControl(unchecked((int)0x9800000C), new byte[4], null); // ignore "port unreachable"
            u.Client.ReceiveBufferSize = 4 << 20;
            return u;
        }

        private static async Task Pump(UdpClient from, UdpClient to, int port)
        {
            var line = Channel.CreateUnbounded<(double At, byte[] Data)>();
            var clock = Stopwatch.StartNew();
            var target = new IPEndPoint(IPAddress.Loopback, port);
            _ = Task.Run(async () =>
            {
                await foreach (var (at, data) in line.Reader.ReadAllAsync())
                {
                    while (clock.Elapsed.TotalMilliseconds < at) await Task.Delay(1);
                    try { to.Send(data, target); } catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return; }
                }
            });
            double free = 0;
            try
            {
                while (true)
                {
                    var packet = (await from.ReceiveAsync()).Buffer;
                    double now = clock.Elapsed.TotalMilliseconds;
                    if (free - now > 250) continue; // the router's buffer is full: packet lost
                    free = Math.Max(free, now) + packet.Length * 1000.0 / BytesPerSecond;
                    line.Writer.TryWrite((free + OneWayMs, packet));
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { line.Writer.TryComplete(); }
        }

        public ValueTask DisposeAsync()
        {
            _a.close();
            _b.close();
            foreach (var s in _sockets) s.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
