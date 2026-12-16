using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Extensions.Logging;
using MyRemote.Core.Interfaces;
using MyRemote.Core.Models;
using MyRemote.Desktop.Dialogs;
using MyRemote.FileTransfer;
using MyRemote.Network;
using MyRemote.Network.Protocol;

namespace MyRemote.Desktop.Services;

/// <summary>Outcome of a copy between the PCs. <see cref="Note"/> is shown to the user.</summary>
public sealed record FilePasteResult(bool Ok, string Note);

/// <summary>
/// Copy and paste of files and folders between the two PCs, in both directions.
/// The person being helped is asked before anything leaves or enters their PC (once, or for the whole session), and their
/// "Files" permission must be on. The technician's PC only takes files it asked for a moment ago.
/// </summary>
public sealed class FilePasteService
{
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan SilenceTimeout = TimeSpan.FromMinutes(3);

    private readonly FileTransferService _files;
    private readonly ISessionManager _sessions;
    private readonly ISecurityService _security;
    private readonly ILogger _logger;

    private readonly ConcurrentDictionary<string, TaskCompletionSource<FileDecisionPayload>> _decisions = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<FileDecisionPayload>> _ready = new();
    private readonly ConcurrentDictionary<string, byte> _incomingBundles = new(); // transfer IDs this service unpacks
    private Fetch? _fetch;

    // Person being helped: answers given for the rest of this session.
    private string? _allowInSession, _allowOutSession;
    private int _promptOpen, _hostSending;
    private IReadOnlyList<string> _copiedHere = [];
    private CancellationTokenSource? _hostSendCts;

    public FilePasteService(FileTransferService files, ISessionManager sessions, ISecurityService security, ILogger logger)
    {
        _files = files;
        _sessions = sessions;
        _security = security;
        _logger = logger;
    }

    /// <summary>Automatic tests answer the question and take the files here; null in the app.</summary>
    internal Func<bool, string, string>? TestAnswer { get; init; }
    internal Func<IReadOnlyList<string>, bool>? TestClipboard { get; init; }

    /// <summary>Set on the UI thread when the app starts.</summary>
    public ClipboardMonitor? Clipboard { get; set; }

    /// <summary>Received files wait here until they are pasted; removed after a day.</summary>
    public static string PasteFolder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyRemote", "Paste");

    public void Attach(IPeerTransport t)
    {
        t.FileDecisionReceived += (_, d) => { if (d.TransferId is { } id && _decisions.TryRemove(id, out var tcs)) tcs.TrySetResult(d); };
        t.FilesReadyReceived += (_, d) => OnFilesReady(d);
        t.CopiedFilesRequested += (_, start) =>
        {
            if (start) _ = HostSendCopiedAsync(t);
            else _hostSendCts?.Cancel();
        };
    }

    public static void CleanOldPastes()
    {
        try
        {
            if (!Directory.Exists(PasteFolder)) return;
            foreach (var entry in new DirectoryInfo(PasteFolder).EnumerateFileSystemInfos())
            {
                if (DateTime.UtcNow - entry.CreationTimeUtc < TimeSpan.FromDays(1)) continue;
                try
                {
                    if (entry is DirectoryInfo dir) dir.Delete(recursive: true);
                    else entry.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* in use; next time */ }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* next time */ }
    }

    /// <summary>The session is over: stop everything and forget the answers given for it.</summary>
    public void OnSessionEnded()
    {
        _allowInSession = _allowOutSession = null;
        _copiedHere = [];
        _hostSendCts?.Cancel();
        var gone = new FileDecisionPayload("", false, "The session ended.");
        foreach (var id in _decisions.Keys) if (_decisions.TryRemove(id, out var d)) d.TrySetResult(gone);
        foreach (var id in _ready.Keys) if (_ready.TryRemove(id, out var r)) r.TrySetResult(gone);
        Volatile.Read(ref _fetch)?.Done.TrySetResult(new FilePasteResult(false, "The session ended."));
        _incomingBundles.Clear();
        _files.CancelAll();
    }

    // ───────────────────────────── Consent (person being helped) ─────────────────────────────

    /// <summary>Asks on this PC's screen. The technician cannot click this dialog (MyRemote's windows are protected).</summary>
    public async Task<bool> AskAsync(bool leavingThisPc, string what)
    {
        var session = _sessions.CurrentSession;
        if (session is not { IsHost: true }) return false;
        if ((leavingThisPc ? _allowOutSession : _allowInSession) == session.SessionId) return true;
        if (Interlocked.Exchange(ref _promptOpen, 1) == 1) return false; // one question at a time
        try
        {
            var answer = TestAnswer is { } test ? test(leavingThisPc, what) : Application.Current?.Dispatcher is not { } ui ? "no" : await ui.InvokeAsync(() => MrDialog.Show(
                leavingThisPc ? "Copy files from this PC?" : "Files from the other PC",
                leavingThisPc
                    ? $"{session.RemoteDisplayName} wants to copy these files FROM your PC to theirs:\n\n{what}\n\nOnly allow this if you want them to have these files."
                    : $"{session.RemoteDisplayName} wants to put files on your PC:\n\n{what}",
                DialogKind.Question, topmost: true,
                buttons:
                [
                    new DialogButton("no", "Decline", IsCancel: true),
                    new DialogButton("session", "Allow for this session"),
                    new DialogButton("once", "Allow once", IsPrimary: true, NeedsClick: true)
                ])).Task.ConfigureAwait(false);

            // The answer only counts for the session it was asked in, and only while "Files" is still allowed.
            if (_sessions.CurrentSession?.SessionId != session.SessionId || !_sessions.HasPermission(SessionPermissions.FileTransfer)) return false;
            if (answer == "session")
            {
                if (leavingThisPc) _allowOutSession = session.SessionId;
                else _allowInSession = session.SessionId;
            }
            _logger.LogInformation("Files {Direction}: {Answer}", leavingThisPc ? "to the technician" : "from the technician", answer is "once" or "session" ? "allowed" : "declined");
            return answer is "once" or "session";
        }
        finally
        {
            Interlocked.Exchange(ref _promptOpen, 0);
        }
    }

    public bool AllowedIncomingForSession => _sessions.CurrentSession is { } s && _allowInSession == s.SessionId;

    // ───────────────────────────── Person being helped ─────────────────────────────

    /// <summary>Something was copied on this PC: tell the technician the names, so that they can ask for the files.</summary>
    public void OnCopiedHere(IPeerTransport t, IReadOnlyList<string> paths)
    {
        _copiedHere = paths;
        var names = paths.Take(5).Select(Path.GetFileName).OfType<string>().ToArray();
        _ = t.SendTokenJsonAsync(WireMessageType.CopiedFiles, new CopiedFilesPayload(names, paths.Count));
    }

    private async Task HostSendCopiedAsync(IPeerTransport t)
    {
        var paths = _copiedHere; // exactly what was announced, and what the question below shows
        if (Interlocked.Exchange(ref _hostSending, 1) == 1)
        {
            await Answer(false, "The remote PC is still busy with the previous files. Please try again in a moment.").ConfigureAwait(false);
            return;
        }
        var cts = new CancellationTokenSource();
        _hostSendCts = cts;
        string? bundle = null;
        try
        {
            if (paths.Count == 0) { await Answer(false, "There are no copied files on the remote PC any more.").ConfigureAwait(false); return; }
            var names = paths.Select(p => (string?)Path.GetFileName(p)).ToList();
            if (!await AskAsync(leavingThisPc: true, FileBundle.Describe(names, names.Count)).ConfigureAwait(false))
            {
                await Answer(false, "The remote user did not allow copying these files.").ConfigureAwait(false);
                return;
            }

            bundle = NewBundlePath();
            var packed = await Task.Run(() => FileBundle.Pack(paths, bundle, null, cts.Token), cts.Token).ConfigureAwait(false);
            if (packed.Files == 0 && packed.Skipped.Count > 0) { await Answer(false, "The files could not be read on the remote PC.").ConfigureAwait(false); return; }
            var offer = await _files.PrepareOfferAsync(bundle, cts.Token).ConfigureAwait(false) with
            {
                PastedNames = [.. names.Take(5).OfType<string>()], PastedCount = names.Count
            };
            await t.SendTokenJsonAsync(WireMessageType.FileOffer, offer, cts.Token).ConfigureAwait(false);
            await SendChunksAsync(t, _sessions, offer, bundle, null, cts.Token).ConfigureAwait(false);
            await Answer(true, packed.Skipped.Count == 0 ? null : $"{packed.Skipped.Count:N0} could not be read and were left out.").ConfigureAwait(false);
            await t.SendTokenJsonAsync(WireMessageType.FileComplete, offer.TransferId, cts.Token).ConfigureAwait(false);
            _logger.LogInformation("Sent {Files} copied file(s), {Bytes:N0} bytes", packed.Files, offer.TotalBytes);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Sending copied files stopped");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Sending copied files failed");
            try { await Answer(false, ex is InvalidOperationException ? ex.Message : "The files could not be read on the remote PC.").ConfigureAwait(false); }
            catch { /* the connection is gone */ }
        }
        finally
        {
            DeleteQuietly(bundle);
            Interlocked.Exchange(ref _hostSending, 0);
        }

        Task Answer(bool ok, string? note) => t.SendTokenJsonAsync(WireMessageType.FilesReady, new FileDecisionPayload("", ok, note));
    }

    /// <summary>The technician pastes files here: ask, then receive. Called on the transport's thread.</summary>
    public async Task ReceivePasteAsync(IPeerTransport t, FileOfferMetadata offer)
    {
        bool accepted = false;
        try
        {
            if (await AskAsync(leavingThisPc: false, $"{FileBundle.Describe(offer.PastedNames, offer.PastedCount)}  ({FormatSize(offer.TotalBytes)} compressed)").ConfigureAwait(false))
            {
                accepted = BeginBundle(offer);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not prepare the incoming files");
        }
        await t.SendTokenJsonAsync(WireMessageType.FileAccept,
            new FileDecisionPayload(offer.TransferId, accepted, accepted ? null : "The remote user did not accept the files.")).ConfigureAwait(false);
    }

    // ───────────────────────────── Both sides: receiving ─────────────────────────────

    private bool BeginBundle(FileOfferMetadata offer)
    {
        // The name never comes from the other PC.
        if (!_files.BeginReceive(offer with { FileName = $"{Guid.NewGuid():N}.zip" }, PasteFolder)) return false;
        _incomingBundles[offer.TransferId] = 1;
        return true;
    }

    /// <summary>Technician's side: files arrive that were asked for with <see cref="FetchCopiedAsync"/>.</summary>
    public void OnOfferFromHost(byte[] payload)
    {
        TokenEnvelope<FileOfferMetadata>? env;
        try { env = JsonSerializer.Deserialize<TokenEnvelope<FileOfferMetadata>>(payload); }
        catch (JsonException) { return; }
        var session = _sessions.CurrentSession;
        if (env?.Data is not { IsBundle: true, TransferId.Length: > 0 and <= 64 } offer || session is null ||
            !_security.ValidateSessionToken(session.SessionToken, env.SessionToken)) return;
        if (Volatile.Read(ref _fetch) is not { TransferId: null } fetch) return; // not asked for, or already running
        try
        {
            if (!BeginBundle(offer)) { fetch.Done.TrySetResult(new FilePasteResult(false, "The files are too large (limit: 2 GB).")); return; }
            fetch.TransferId = offer.TransferId;
            fetch.Touch();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            fetch.Done.TrySetResult(new FilePasteResult(false, ex.Message));
        }
    }

    public void OnProgress(FileTransferProgress progress)
    {
        if (Volatile.Read(ref _fetch) is not { } fetch || fetch.TransferId != progress.TransferId) return;
        fetch.Touch();
        if (progress.IsCancelled) fetch.Done.TrySetResult(new FilePasteResult(false, progress.ErrorMessage ?? "The transfer failed."));
        else fetch.Progress?.Report(($"Copying to this PC… {progress.Percentage:0}% of {FormatSize(progress.TotalBytes)}", progress.Percentage));
    }

    public bool IsBundle(string transferId) => _incomingBundles.ContainsKey(transferId);

    /// <summary>All data arrived: verify, unpack and put the files on this PC's clipboard.</summary>
    public async Task CompleteAsync(IPeerTransport t, string transferId)
    {
        if (!_incomingBundles.TryRemove(transferId, out _)) return;
        bool isHost = _sessions.CurrentSession is { IsHost: true };
        FilePasteResult result;
        string? bundle = null;
        try
        {
            var received = await _files.CompleteReceiveAsync(transferId).ConfigureAwait(false);
            bundle = received.SavedPath;
            if (!received.IsCompleted || bundle is null)
            {
                result = new FilePasteResult(false, "The transfer was stopped or damaged on the way. Nothing was copied.");
            }
            else
            {
                var folder = Path.Combine(PasteFolder, Guid.NewGuid().ToString("N"));
                var items = await Task.Run(() => FileBundle.Unpack(bundle, folder)).ConfigureAwait(false);
                bool onClipboard = TestClipboard is { } test ? test(items) : Application.Current?.Dispatcher is { } ui &&
                                   await ui.InvokeAsync(() => TrySetClipboard(items)).Task.Unwrap().ConfigureAwait(false);
                result = onClipboard
                    ? new FilePasteResult(true, "Ready to paste.")
                    : new FilePasteResult(false, "Another program is using the clipboard. Please try again.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _logger.LogWarning(ex, "Received files could not be unpacked");
            result = new FilePasteResult(false, "The files could not be unpacked: " + ex.Message);
        }
        finally
        {
            DeleteQuietly(bundle);
        }

        _logger.LogInformation("Received copied files: {Result}", result.Ok ? "ready to paste" : result.Note);
        if (isHost) await t.SendTokenJsonAsync(WireMessageType.FilesReady, new FileDecisionPayload(transferId, result.Ok, result.Ok ? null : result.Note)).ConfigureAwait(false);
        else if (Volatile.Read(ref _fetch) is { } fetch && fetch.TransferId == transferId) fetch.Done.TrySetResult(result);
    }

    private async Task<bool> TrySetClipboard(IReadOnlyList<string> items)
    {
        for (int i = 0; i < 10; i++)
        {
            if (Clipboard is null) return false;
            if (Clipboard.SetFilesFromRemote(items)) return true;
            await Task.Delay(100);
        }
        return false;
    }

    // ───────────────────────────── Technician ─────────────────────────────

    /// <summary>Sends local files and folders and puts them on the remote PC's clipboard.</summary>
    public async Task<FilePasteResult> SendToRemoteAsync(IPeerTransport t, IReadOnlyList<string> paths, IProgress<(string Text, double Percent)>? progress, CancellationToken ct)
    {
        if (paths.Count == 0) return new FilePasteResult(false, "There are no files to send.");
        var names = paths.Select(p => (string?)Path.GetFileName(Path.TrimEndingDirectorySeparator(p))).ToList();
        var what = FileBundle.Describe(names, names.Count);
        string? bundle = null, id = null;
        try
        {
            progress?.Report(($"Preparing {what}…", 0));
            bundle = NewBundlePath();
            var packed = await Task.Run(() => FileBundle.Pack(paths, bundle, null, ct), ct).ConfigureAwait(false);
            if (packed.Files == 0 && packed.Skipped.Count > 0) return new FilePasteResult(false, "The files could not be read.");
            var offer = await _files.PrepareOfferAsync(bundle, ct).ConfigureAwait(false) with
            {
                PastedNames = [.. names.Take(5).OfType<string>()], PastedCount = names.Count
            };
            id = offer.TransferId;

            var decision = _decisions[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var ready = _ready[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            progress?.Report(("Waiting for the remote user to allow it…", 0));
            await t.SendTokenJsonAsync(WireMessageType.FileOffer, offer, ct).ConfigureAwait(false);
            var answer = await decision.Task.WaitAsync(AnswerTimeout, ct).ConfigureAwait(false);
            if (!answer.Accepted) return new FilePasteResult(false, answer.Reason ?? "The remote user did not accept the files.");

            try
            {
                await SendChunksAsync(t, _sessions, offer, bundle,
                    p => progress?.Report(($"Sending {what}… {p:0}% of {FormatSize(offer.TotalBytes)}", p)), ct).ConfigureAwait(false);
            }
            finally
            {
                // Also after Cancel: the other PC then sees incomplete data and deletes it.
                if (t.IsSessionActive) await t.SendTokenJsonAsync(WireMessageType.FileComplete, id, CancellationToken.None).ConfigureAwait(false);
            }
            progress?.Report(("Finishing on the remote PC…", 100));
            var done = await ready.Task.WaitAsync(SilenceTimeout, ct).ConfigureAwait(false);
            if (!done.Accepted) return new FilePasteResult(false, done.Reason ?? "The remote PC could not save the files.");
            return new FilePasteResult(true, packed.Skipped.Count == 0 ? what : $"{what} ({packed.Skipped.Count:N0} could not be read and were left out)");
        }
        catch (OperationCanceledException) { return new FilePasteResult(false, "Stopped."); }
        catch (TimeoutException) { return new FilePasteResult(false, "The remote user did not answer in time."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            return new FilePasteResult(false, ex.Message);
        }
        finally
        {
            if (id is not null) { _decisions.TryRemove(id, out _); _ready.TryRemove(id, out _); }
            DeleteQuietly(bundle);
        }
    }

    /// <summary>Gets the files copied on the remote PC and puts them on this PC's clipboard.</summary>
    public async Task<FilePasteResult> FetchCopiedAsync(IPeerTransport t, IProgress<(string Text, double Percent)>? progress, CancellationToken ct)
    {
        var fetch = new Fetch(progress);
        if (Interlocked.CompareExchange(ref _fetch, fetch, null) is not null) return new FilePasteResult(false, "Files are already being copied.");
        try
        {
            t.ExpectsFiles = true;
            progress?.Report(("Waiting for the remote user to allow it…", 0));
            await t.SendTokenJsonAsync(WireMessageType.CopiedFilesRequest, true, ct).ConfigureAwait(false);
            while (!fetch.Done.Task.IsCompleted)
            {
                await Task.WhenAny(fetch.Done.Task, Task.Delay(1000, ct)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (fetch.Silence > SilenceTimeout) return Stop("The remote PC did not answer in time.");
            }
            var result = await fetch.Done.Task.ConfigureAwait(false);
            return result.Ok && fetch.Note is { Length: > 0 } note ? result with { Note = note } : result;
        }
        catch (OperationCanceledException)
        {
            return Stop("Stopped.");
        }
        finally
        {
            t.ExpectsFiles = false;
            if (fetch.TransferId is { } id && _incomingBundles.TryRemove(id, out _)) _files.CancelReceive(id);
            Volatile.Write(ref _fetch, null);
        }

        FilePasteResult Stop(string note)
        {
            if (t.IsSessionActive) _ = t.SendTokenJsonAsync(WireMessageType.CopiedFilesRequest, false);
            return new FilePasteResult(false, note);
        }
    }

    private void OnFilesReady(FileDecisionPayload d)
    {
        if (!string.IsNullOrEmpty(d.TransferId))
        {
            if (_ready.TryRemove(d.TransferId, out var tcs)) tcs.TrySetResult(d with { Reason = Clean(d.Reason) });
            return;
        }
        if (Volatile.Read(ref _fetch) is not { } fetch) return;
        if (d.Accepted) fetch.Note = Clean(d.Reason); // the data is complete; CompleteAsync finishes the job
        else fetch.Done.TrySetResult(new FilePasteResult(false, Clean(d.Reason) ?? "The remote PC could not send the files."));
    }

    private static string? Clean(string? text)
    {
        var clean = MyRemote.Security.InputSanitizer.ChatText(text);
        return clean.Length == 0 ? null : clean[..Math.Min(clean.Length, 200)];
    }

    // ───────────────────────────── Helpers ─────────────────────────────

    /// <summary>Sends the data in small blocks; the transport waits whenever the link is busy.</summary>
    public static async Task SendChunksAsync(IPeerTransport t, ISessionManager sessions, FileOfferMetadata offer, string path, Action<double>? percent, CancellationToken ct)
    {
        var buffer = new byte[FileTransferService.ChunkSizeBytes];
        long sent = 0, reported = 0;
        await using var file = File.OpenRead(path);
        int read;
        while ((read = await file.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (!t.IsSessionActive) throw new IOException("The session ended during the transfer.");
            if (!sessions.HasPermission(SessionPermissions.FileTransfer)) throw new IOException("The remote user turned file transfer off.");
            await t.SendTokenBinaryAsync(sessions, WireMessageType.FileChunk, offer.TransferId, buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            sent += read;
            if (percent is not null && Environment.TickCount64 - reported > 150)
            {
                reported = Environment.TickCount64;
                percent(sent * 100.0 / Math.Max(1, offer.TotalBytes));
            }
        }
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} bytes",
        < 1024 * 1024 => $"{bytes / 1024.0:0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1048576.0:0.0} MB",
        _ => $"{bytes / 1073741824.0:0.00} GB"
    };

    private static string NewBundlePath()
    {
        Directory.CreateDirectory(PasteFolder);
        return Path.Combine(PasteFolder, $"{Guid.NewGuid():N}.zip");
    }

    private static void DeleteQuietly(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* removed by CleanOldPastes */ }
    }

    private sealed class Fetch(IProgress<(string, double)>? progress)
    {
        private long _lastSign = Environment.TickCount64;
        public IProgress<(string Text, double Percent)>? Progress { get; } = progress;
        public TaskCompletionSource<FilePasteResult> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? TransferId { get; set; }
        public string? Note { get; set; }
        public TimeSpan Silence => TimeSpan.FromMilliseconds(Environment.TickCount64 - Volatile.Read(ref _lastSign));
        public void Touch() => Volatile.Write(ref _lastSign, Environment.TickCount64);
    }
}
