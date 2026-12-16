using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MyRemote.Core.Models;
using MyRemote.Desktop.Services;
using MyRemote.FileTransfer;
using MyRemote.Network;
using MyRemote.Network.Protocol;
using MyRemote.Network.Reverse;
using MyRemote.ScreenCapture;

namespace MyRemote.Tests;

public class ScreenTileTests
{
    private static RawFrame Frame(int w, int h, byte value = 200)
    {
        var f = new RawFrame();
        f.Resize(w, h);
        Array.Fill(f.Pixels, value);
        return f;
    }

    private static void Fill(RawFrame f, int x, int y, int w, int h, byte value)
    {
        for (int yy = y; yy < y + h; yy++) Array.Fill(f.Pixels, value, (yy * f.Width + x) * 4, w * 4);
    }

    /// <summary>What the viewer does with the updates.</summary>
    private static void Apply(byte[] screen, ScreenTileUpdate u)
    {
        foreach (var t in u.Tiles)
        {
            var px = ScreenTileCodec.Decode(t);
            for (int y = 0; y < t.Area.Height; y++)
                Buffer.BlockCopy(px, y * t.Area.Width * 4, screen, ((t.Area.Y + y) * u.FrameWidth + t.Area.X) * 4, t.Area.Width * 4);
        }
    }

    [Fact]
    public void OnlyChangedPartsAreSent_AndQuietScreenSendsNothing()
    {
        var f = Frame(1920, 1080);
        var enc = new ScreenTileEncoder();
        var now = DateTime.UtcNow;
        var first = enc.Next(f, 85, 85, int.MaxValue / 8, now)!;
        Assert.True(first.StartsFresh);
        Assert.Equal(1920 * 1080, first.Tiles.Sum(t => t.Area.Width * t.Area.Height));
        Assert.Null(enc.Next(f, 85, 85, 1_000_000, now.AddSeconds(5)));

        Fill(f, 650, 500, 10, 10, 20); // a typed letter
        var change = enc.Next(f, 85, 85, 1_000_000, now.AddSeconds(6))!;
        Assert.False(change.StartsFresh);
        var tile = Assert.Single(change.Tiles);
        Assert.Equal(new TileRect(640, 448, 64, 64), tile.Area);
    }

    [Fact]
    public void SmallBudget_EverythingStillArrives_WithTheNewestContent_ThenSharp()
    {
        var f = Frame(1000, 700); // edges that are no multiple of a cell
        var enc = new ScreenTileEncoder();
        var now = DateTime.UtcNow;
        var screen = new byte[f.Pixels.Length];
        var random = new Random(7);
        int updates = 0;
        for (int i = 0; i < 60; i++)
        {
            Fill(f, random.Next(900), random.Next(600), random.Next(1, 100), random.Next(1, 100), (byte)random.Next(256));
            now = now.AddMilliseconds(33);
            if (enc.Next(f, 60, 85, 3000, now) is { } u) { Apply(screen, Roundtrip(u)); updates++; }
        }
        Assert.True(updates > 50);
        for (int i = 0; i < 400; i++)
        {
            now = now.AddMilliseconds(33);
            if (enc.Next(f, 60, 85, 3000, now) is { } u) Apply(screen, Roundtrip(u));
        }
        Assert.Null(enc.Next(f, 60, 85, 3000, now.AddSeconds(1)));
        double error = 0;
        for (int i = 0; i < screen.Length; i++) if (i % 4 != 3) error += Math.Abs(screen[i] - f.Pixels[i]);
        Assert.True(error / screen.Length < 3, $"average difference {error / screen.Length:0.00}");
    }

    private static ScreenTileUpdate Roundtrip(ScreenTileUpdate u)
    {
        var read = ScreenTileCodec.Read(ScreenTileCodec.Write(u));
        Assert.NotNull(read);
        return read;
    }

    [Fact]
    public void DamagedOrHostileUpdates_AreRefused()
    {
        var f = Frame(128, 128);
        var good = ScreenTileCodec.Write(new ScreenTileEncoder().Next(f, 80, 80, 1_000_000, DateTime.UtcNow)!);
        Assert.NotNull(ScreenTileCodec.Read(good));

        byte[] With(int offset, ushort value) { var c = (byte[])good.Clone(); BinaryPrimitives.WriteUInt16BigEndian(c.AsSpan(offset), value); return c; }
        Assert.Null(ScreenTileCodec.Read(good.AsMemory(0, good.Length - 1)));      // cut off
        Assert.Null(ScreenTileCodec.Read(new byte[] { 1 }));
        Assert.Null(ScreenTileCodec.Read((byte[])[.. good, 0]));                   // extra data
        Assert.Null(ScreenTileCodec.Read(With(2, 60000)));                         // gigantic screen
        Assert.Null(ScreenTileCodec.Read(With(2, 0)));
        Assert.Null(ScreenTileCodec.Read(With(6, 5000)));                          // too many parts
        Assert.Null(ScreenTileCodec.Read(With(8, 1)));                             // part sticks out of the screen
        Assert.Null(ScreenTileCodec.Read(With(12, 64)));                           // picture larger than announced
        var length = (byte[])good.Clone();
        BinaryPrimitives.WriteInt32BigEndian(length.AsSpan(16), int.MaxValue);
        Assert.Null(ScreenTileCodec.Read(length));

        var random = new Random(3);
        for (int i = 0; i < 5000; i++)
        {
            var c = (byte[])good.Clone();
            for (int n = 0; n < 4; n++) c[random.Next(c.Length)] = (byte)random.Next(256);
            ScreenTileCodec.Read(c); // must never throw
        }
    }

    [Fact]
    public void RealScreen_CanBeGrabbed_FullAndReduced()
    {
        var monitor = new Win32ScreenCaptureService().GetMonitors().FirstOrDefault();
        if (monitor is null) return;
        using var grabber = new ScreenGrabber();
        var f = new RawFrame();
        if (!grabber.Grab(monitor, 1.0, f)) return; // locked screen
        Assert.Equal((monitor.Width, monitor.Height), (f.Width, f.Height));
        Assert.True(grabber.Grab(monitor, 0.5, f));
        Assert.Equal((int)Math.Round(monitor.Width * 0.5), f.Width);
        Assert.True(Enum.IsDefined(ScreenGrabber.CurrentCursor()));
    }
}

public class LinkSpeedTests
{
    [Theory]
    [InlineData(100 * 1024)]
    [InlineData(800 * 1024)]
    public void QueueHoldsAboutATenthOfASecond(int realSpeed)
    {
        var s = new LinkSpeed();
        double sent = 0, queued = 0;
        for (long ms = 0; ms < 10_000; ms += 5)
        {
            if (queued <= s.QueueLimit) queued += 15_000;
            double moved = Math.Min(queued, realSpeed * 0.005);
            sent += moved;
            queued -= moved;
            s.Update((long)sent, (long)queued, ms);
        }
        double seconds = s.QueueLimit / (double)realSpeed;
        Assert.InRange(seconds, 0.05, 0.17);
    }

    [Fact]
    public void FastLink_GrowsToTheMaximum_EvenWhenTheQueueKeepsRunningEmpty()
    {
        var s = new LinkSpeed();
        long sent = 0;
        for (long ms = 0; ms < 10_000; ms += 16)
        {
            s.Update(sent, 0, ms);
            s.Update(sent, s.QueueLimit, ms);
            sent += s.QueueLimit; // all gone before the next look
        }
        Assert.Equal(LinkSpeed.MaxQueue, s.QueueLimit);
    }
}

public sealed class FileBundleTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"myremote-bundle-{Guid.NewGuid():N}")).FullName;
    private string P(params string[] parts) => Path.Combine([_dir, .. parts]);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void FilesAndFolders_ComeOutTheSame_AndAreMarkedAsReceived()
    {
        Directory.CreateDirectory(P("src", "app", "empty"));
        File.WriteAllText(P("src", "app", "main.cs"), "class A {}");
        File.WriteAllText(P("src", ".gitignore"), "bin/");
        File.WriteAllText(P("note.txt"), "grüße");
        var old = new DateTime(2024, 5, 6, 7, 8, 10);
        File.SetLastWriteTime(P("note.txt"), old);

        var packed = FileBundle.Pack([P("src"), P("note.txt"), P("missing.txt")], P("b.zip"));
        Assert.Equal(3, packed.Files);
        Assert.Single(packed.Skipped);
        var items = FileBundle.Unpack(P("b.zip"), P("out"));
        Assert.Equal(["note.txt", "src"], items.Select(Path.GetFileName).Order());
        Assert.Equal("class A {}", File.ReadAllText(P("out", "src", "app", "main.cs")));
        Assert.Equal("bin/", File.ReadAllText(P("out", "src", ".gitignore")));
        Assert.True(Directory.Exists(P("out", "src", "app", "empty")));
        Assert.Equal(old, File.GetLastWriteTime(P("out", "note.txt")));
        Assert.Contains("ZoneId=3", File.ReadAllText(P("out", "note.txt") + ":Zone.Identifier"));
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("a/../../evil.txt")]
    [InlineData("/evil.txt")]
    [InlineData("C:/evil.txt")]
    [InlineData("..\\..\\evil.txt")]
    [InlineData("\\\\server\\share\\evil.txt")]
    [InlineData("a.txt:stream")]
    [InlineData("NUL")]
    [InlineData("con.txt")]
    public void HostileNames_NeverLeaveTheFolder(string name)
    {
        using (var zip = ZipFile.Open(P("bad.zip"), ZipArchiveMode.Create))
        {
            using var w = new StreamWriter(zip.CreateEntry(name).Open());
            w.Write("x");
        }
        FileBundle.Unpack(P("bad.zip"), P("in", "out"));
        Assert.Equal(["bad.zip", "in"], Directory.GetFileSystemEntries(_dir).Select(Path.GetFileName).Order());
        Assert.Equal(["out"], Directory.GetFileSystemEntries(P("in")).Select(Path.GetFileName));
        Assert.Single(Directory.GetFiles(P("in", "out"), "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void TooManyFiles_AreRefused_AndNothingIsLeft()
    {
        using (var zip = ZipFile.Open(P("many.zip"), ZipArchiveMode.Create))
            for (int i = 0; i <= FileBundle.MaxEntries; i++) zip.CreateEntry("d" + i + "/");
        Assert.Throws<InvalidDataException>(() => FileBundle.Unpack(P("many.zip"), P("out")));
        Assert.False(Directory.Exists(P("out")));
    }

    [Fact]
    public void SameNameTwice_IsRefused_AndNothingIsLeft()
    {
        using (var zip = ZipFile.Open(P("twice.zip"), ZipArchiveMode.Create))
        {
            zip.CreateEntry("a.txt");
            zip.CreateEntry("A.TXT");
        }
        Assert.ThrowsAny<IOException>(() => FileBundle.Unpack(P("twice.zip"), P("out")));
        Assert.False(Directory.Exists(P("out")));
    }

    [Fact]
    public void NamesForTheScreen_CannotBeDisguised()
    {
        Assert.Equal("a_txt.exe", FileBundle.SafePart("a\u202Etxt.exe"));
        Assert.Equal("_", FileBundle.SafePart(".."));
        Assert.Equal("a.txt, b.txt, c.txt and 4 more", FileBundle.Describe(["a.txt", "b.txt", "c.txt", "d.txt"], 7));
        Assert.Equal("files", FileBundle.Describe(null, 3));
    }
}

/// <summary>Both paste directions over a real encrypted session, wired the way the app does it.</summary>
public sealed class FilePasteTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"myremote-paste-{Guid.NewGuid():N}")).FullName;
    private readonly TestNode _hostNode = new("H"), _ctrlNode = new("C");
    private RemotePeerTransport _host = null!, _ctrl = null!;
    private FilePasteService _hostPaste = null!, _ctrlPaste = null!;
    private FileTransferService _hostFiles = null!, _ctrlFiles = null!;
    private IReadOnlyList<string> _hostClipboard = [], _ctrlClipboard = [];
    private string _answer = "once";
    private readonly ConcurrentQueue<(bool Leaving, string What)> _questions = new();

    public async Task InitializeAsync()
    {
        int port = TestNode.FreeTcpPort();
        _host = _hostNode.CreateLan();
        _ctrl = _ctrlNode.CreateLan();
        _hostFiles = new FileTransferService(_hostNode.Sessions);
        _ctrlFiles = new FileTransferService(_ctrlNode.Sessions);
        _hostPaste = new FilePasteService(_hostFiles, _hostNode.Sessions, _hostNode.Security, NullLogger.Instance)
        {
            TestAnswer = (leaving, what) => { _questions.Enqueue((leaving, what)); return _answer; },
            TestClipboard = f => { _hostClipboard = f; return true; }
        };
        _ctrlPaste = new FilePasteService(_ctrlFiles, _ctrlNode.Sessions, _ctrlNode.Security, NullLogger.Instance)
        {
            TestAnswer = (_, _) => throw new InvalidOperationException("The technician is never asked."),
            TestClipboard = f => { _ctrlClipboard = f; return true; }
        };
        Wire(_host, _hostPaste, _hostFiles);
        Wire(_ctrl, _ctrlPaste, _ctrlFiles);
        _host.FileOfferPayloadReceived += (_, p) =>
            _ = _hostPaste.ReceivePasteAsync(_host, JsonSerializer.Deserialize<TokenEnvelope<FileOfferMetadata>>(p)!.Data);
        _ctrl.FileOfferPayloadReceived += (_, p) => _ctrlPaste.OnOfferFromHost(p);

        _host.IncomingApprovalHandler = (_, _) => Task.FromResult(new SessionApprovalResult(true, SessionPermissions.AllControl, _hostNode.Security.GenerateSessionToken(), null));
        _host.StartListening(_hostNode.Identity, port);
        var r = await _ctrl.ConnectAsync(_ctrlNode.Identity, "C", "127.0.0.1", port, SessionPermissions.AllControl);
        Assert.True(r.Approved, r.Reason);
        for (int i = 0; i < 80 && _hostNode.Sessions.State != ConnectionState.Connected; i++) await Task.Delay(25);
    }

    private static void Wire(IPeerTransport t, FilePasteService paste, FileTransferService files)
    {
        paste.Attach(t);
        t.FileChunkReceived += (_, c) => { if (files.AppendChunk(c.TransferId, c.Data) is { } p) paste.OnProgress(p); };
        t.FileCompleteReceived += (_, id) => _ = paste.CompleteAsync(t, id);
    }

    public Task DisposeAsync()
    {
        _ctrl.Dispose();
        _host.Dispose();
        _hostNode.Dispose();
        _ctrlNode.Dispose();
        foreach (var item in _hostClipboard.Concat(_ctrlClipboard))
            try { Directory.Delete(Path.GetDirectoryName(item)!, true); } catch (IOException) { }
        try { Directory.Delete(_dir, true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    private string MakeProject()
    {
        var root = Path.Combine(_dir, "project");
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        File.WriteAllText(Path.Combine(root, "a.cs"), "hello");
        var big = new byte[700_000];
        new Random(1).NextBytes(big);
        File.WriteAllBytes(Path.Combine(root, "sub", "big.bin"), big);
        return root;
    }

    private static void AssertSameProject(string expected, string actual)
    {
        Assert.Equal("hello", File.ReadAllText(Path.Combine(actual, "a.cs")));
        Assert.Equal(File.ReadAllBytes(Path.Combine(expected, "sub", "big.bin")), File.ReadAllBytes(Path.Combine(actual, "sub", "big.bin")));
    }

    [Fact]
    public async Task TechnicianToHelpedPc()
    {
        var project = MakeProject();
        var r = await _ctrlPaste.SendToRemoteAsync(_ctrl, [project], null, default).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(r.Ok, r.Note);
        AssertSameProject(project, Assert.Single(_hostClipboard));
        var (leaving, what) = Assert.Single(_questions);
        Assert.False(leaving);
        Assert.StartsWith("project", what);
    }

    [Fact]
    public async Task HelpedPcToTechnician_AsksOnTheHelpedPc_AndOnlyOncePerSessionWhenAllowed()
    {
        var project = MakeProject();
        var announced = new TaskCompletionSource<CopiedFilesPayload>();
        _ctrl.CopiedFilesReceived += (_, c) => announced.TrySetResult(c);
        _hostPaste.OnCopiedHere(_host, [project]);
        var copied = await announced.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["project"], copied.Names); // the name only, not where it is stored

        _answer = "session";
        for (int i = 0; i < 2; i++)
        {
            var r = await _ctrlPaste.FetchCopiedAsync(_ctrl, null, default).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(r.Ok, r.Note);
            AssertSameProject(project, Assert.Single(_ctrlClipboard));
            Assert.False(_ctrl.ExpectsFiles);
        }
        Assert.True(Assert.Single(_questions).Leaving);

        // Taking files was allowed for the session; that is no permission to put files there.
        _answer = "no";
        var put = await _ctrlPaste.SendToRemoteAsync(_ctrl, [project], null, default).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.False(put.Ok);
        Assert.Equal(2, _questions.Count);
    }

    [Fact]
    public async Task Declined_NothingIsCopied()
    {
        _answer = "no";
        var project = MakeProject();
        _hostPaste.OnCopiedHere(_host, [project]);
        Assert.False((await _ctrlPaste.FetchCopiedAsync(_ctrl, null, default).WaitAsync(TimeSpan.FromSeconds(20))).Ok);
        Assert.False((await _ctrlPaste.SendToRemoteAsync(_ctrl, [project], null, default).WaitAsync(TimeSpan.FromSeconds(20))).Ok);
        Assert.Empty(_ctrlClipboard);
        Assert.Empty(_hostClipboard);
    }

    [Fact]
    public async Task WithoutFilesPermission_TheHelpedPcIsNotEvenAsked()
    {
        _hostPaste.OnCopiedHere(_host, [MakeProject()]);
        _hostNode.Sessions.UpdatePermissions(SessionPermissions.ViewScreen | SessionPermissions.MouseInput);
        await _ctrl.SendTokenJsonAsync(WireMessageType.CopiedFilesRequest, true); // a modified program would ignore its own check
        await _ctrl.SendTokenJsonAsync(WireMessageType.FileOffer, new FileOfferMetadata("x", "x", 1, new string('0', 64), ["x"], 1));
        await Task.Delay(400);
        Assert.Empty(_questions);
    }

    [Fact]
    public async Task FilesNobodyAskedFor_NeverReachTheTechnicianPc()
    {
        int offers = 0, chunks = 0, completes = 0;
        _ctrl.FileOfferPayloadReceived += (_, _) => Interlocked.Increment(ref offers);
        _ctrl.FileChunkReceived += (_, _) => Interlocked.Increment(ref chunks);
        _ctrl.FileCompleteReceived += (_, _) => Interlocked.Increment(ref completes);
        await _host.SendTokenJsonAsync(WireMessageType.FileOffer, new FileOfferMetadata("x", "x.exe", 1, new string('0', 64), ["x.exe"], 1));
        await _host.SendTokenBinaryAsync(_hostNode.Sessions, WireMessageType.FileChunk, "x", Encoding.UTF8.GetBytes("evil"));
        await _host.SendTokenJsonAsync(WireMessageType.FileComplete, "x");
        await Task.Delay(400);
        Assert.Equal((0, 0, 0), (offers, chunks, completes));
        Assert.Empty(_ctrlClipboard);
    }

    [Fact]
    public async Task Cancel_LeavesNothingBehind()
    {
        var big = Path.Combine(_dir, "big.bin");
        var data = new byte[60_000_000];
        new Random(5).NextBytes(data);
        File.WriteAllBytes(big, data);
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(p => { if (p.Text.StartsWith("Sending", StringComparison.Ordinal)) cts.Cancel(); });
        var r = await _ctrlPaste.SendToRemoteAsync(_ctrl, [big], progress, cts.Token).WaitAsync(TimeSpan.FromSeconds(40));
        Assert.Equal(new FilePasteResult(false, "Stopped."), r);
        await Task.Delay(500);
        Assert.Empty(_hostClipboard);

        // The next copy works.
        var project = MakeProject();
        Assert.True((await _ctrlPaste.SendToRemoteAsync(_ctrl, [project], null, default).WaitAsync(TimeSpan.FromSeconds(20))).Ok);
    }

    [Fact]
    public async Task SessionEnd_StopsWaiting()
    {
        _hostPaste.OnCopiedHere(_host, [MakeProject()]);
        _ctrl.SessionDisconnected += (_, _) => _ctrlPaste.OnSessionEnded();
        _answer = "no";
        var waiting = _ctrlPaste.FetchCopiedAsync(_ctrl, null, default);
        await _ctrl.DisconnectAsync("bye");
        Assert.False((await waiting.WaitAsync(TimeSpan.FromSeconds(10))).Ok);
        Assert.False(_ctrl.ExpectsFiles);
    }

    [Fact]
    public async Task NewScreenMessages_OnlyTravelFromHelpedPcToTechnician()
    {
        int wrong = 0, tiles = 0, cursors = 0;
        PeerFeature features = PeerFeature.None, announced = PeerFeature.None;
        _host.ScreenTilesReceived += (_, _) => Interlocked.Increment(ref wrong);
        _host.CursorShapeReceived += (_, _) => Interlocked.Increment(ref wrong);
        _host.PeerFeaturesReceived += (_, _) => Interlocked.Increment(ref wrong);
        _host.CopiedFilesReceived += (_, _) => Interlocked.Increment(ref wrong);
        _ctrl.CopiedFilesRequested += (_, _) => Interlocked.Increment(ref wrong);
        _ctrl.ScreenTilesReceived += (_, _) => Interlocked.Increment(ref tiles);
        _ctrl.CursorShapeReceived += (_, _) => Interlocked.Increment(ref cursors);
        _ctrl.PeerFeaturesReceived += (_, f) => features = f;
        _host.QualitySettingsReceived += (_, q) => announced = q.Features;

        await _ctrl.SendRawAsync(WireMessageType.ScreenTiles, new byte[] { 1 });
        await _ctrl.SendRawAsync(WireMessageType.CursorShape, new byte[] { 1 });
        await _ctrl.SendTokenJsonAsync(WireMessageType.PeerFeatures, PeerFeature.All);
        await _ctrl.SendTokenJsonAsync(WireMessageType.CopiedFiles, new CopiedFilesPayload(["a"], 1));
        await _host.SendTokenJsonAsync(WireMessageType.CopiedFilesRequest, true);
        await _host.SendRawAsync(WireMessageType.ScreenTiles, new byte[] { 1 });
        await _host.SendRawAsync(WireMessageType.CursorShape, new byte[] { 1 });
        await _host.SendRawAsync(WireMessageType.CursorShape, new byte[] { 1, 2 }); // wrong size
        await _host.SendTokenJsonAsync(WireMessageType.PeerFeatures, PeerFeature.All);
        await _ctrl.SendTokenJsonAsync(WireMessageType.QualitySettings, new QualityPayload(30, 70, 1, PeerFeature.All));
        await Task.Delay(400);
        Assert.Equal((0, 1, 1), (wrong, tiles, cursors));
        Assert.Equal((PeerFeature.All, PeerFeature.All), (features, announced));
    }

    /// <summary>Version 1.0 has no Features field: both programs must keep understanding each other.</summary>
    [Fact]
    public void OldAndNewVersions_UnderstandTheSettingsMessage()
    {
        Assert.Equal(PeerFeature.None, JsonSerializer.Deserialize<QualityPayload>("""{"TargetFps":30,"JpegQuality":70,"Scale":0.85}""")!.Features);
        var old = JsonSerializer.Deserialize<OldQuality>(JsonSerializer.Serialize(new QualityPayload(30, 70, 0.85, PeerFeature.All)))!;
        Assert.Equal(new OldQuality(30, 70, 0.85), old);
    }

    private sealed record OldQuality(int TargetFps, int JpegQuality, double Scale);

    private sealed class SyncProgress(Action<(string Text, double Percent)> report) : IProgress<(string Text, double Percent)>
    {
        public void Report((string Text, double Percent) value) => report(value);
    }
}
