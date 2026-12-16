using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using MyRemote.Core.Models;
using MyRemote.Desktop.Dialogs;
using MyRemote.Desktop.Services;
using MyRemote.FileTransfer;
using MyRemote.Input;
using MyRemote.Network;
using MyRemote.Network.Protocol;

namespace MyRemote.Desktop;

/// <summary>Copy and paste of files between the PCs, as seen by the technician.</summary>
public partial class SessionViewerWindow
{
    private const ushort VkC = 0x43, VkV = 0x56, VkX = 0x58, VkLeftCtrl = 0xA2, VkRightCtrl = 0xA3, VkCtrl = 0x11;
    /// <summary>After a longer transfer something else may be open on the remote PC, so nothing is pasted automatically.</summary>
    private static readonly TimeSpan AutoPasteLimit = TimeSpan.FromSeconds(20);

    private enum BarAction { None, Fetch, Cancel, AskFiles }

    private volatile bool _remoteSupportsPaste;
    private long _remoteCopyAt;        // when something was last copied on the remote PC
    private uint _sentClipboard;       // clipboard state whose files are already on the remote PC's clipboard
    private bool _pasteBusy;
    private BarAction _barAction;
    private CancellationTokenSource? _pasteCts;
    private readonly DispatcherTimer _barTimer = new() { Interval = TimeSpan.FromSeconds(8) };

    private void OnPeerFeatures(object? sender, PeerFeature features)
    {
        _remoteSupportsPaste = features.HasFlag(PeerFeature.FilePaste);
        _remoteSupportsResume = features.HasFlag(PeerFeature.Resume);
    }

    /// <summary>
    /// Ctrl+V while files copied on THIS PC are the newest copy: send them, then paste there. Returns true when the key was
    /// used for that. Runs inside the keyboard hook, so it only does instant checks.
    /// </summary>
    private bool TryPasteLocalFiles(ushort vk, bool ctrl, bool otherModifier)
    {
        if (!ctrl || otherModifier) return false;
        if (vk is VkC or VkX) { _remoteCopyAt = Environment.TickCount64; return false; } // the next paste means the remote copy
        if (vk != VkV || _filePaste?.Clipboard is not { } clipboard || !_remoteSupportsPaste) return false;
        if (!clipboard.HasLocalFiles || clipboard.LocalCopyAt <= _remoteCopyAt) return false;
        if (ClipboardMonitor.Sequence == _sentClipboard) return false; // already there: an ordinary paste is enough
        if (!_pasteBusy) Dispatcher.BeginInvoke(() => _ = SendFilesAsync(ClipboardMonitor.GetFiles(), ClipboardMonitor.Sequence, pasteThere: true));
        return true;
    }

    private async Task SendFilesAsync(IReadOnlyList<string> paths, uint clipboardState, bool pasteThere)
    {
        if (_filePaste is null || _pasteBusy || paths.Count == 0) return;
        if (!_sessionManager.HasPermission(SessionPermissions.FileTransfer))
        {
            ShowBar("The remote user has not allowed files yet.", BarAction.AskFiles, "Ask them");
            return;
        }

        var started = DateTime.UtcNow;
        long remoteCopyBefore = _remoteCopyAt;
        var result = await RunTransferAsync((progress, ct) => _filePaste.SendToRemoteAsync(_transport, paths, progress, ct));
        if (result is null) return;
        if (!result.Ok) { ShowBar(result.Note, BarAction.None, autoHide: true); return; }

        bool stillNewest = remoteCopyBefore == _remoteCopyAt;
        if (clipboardState != 0 && stillNewest) _sentClipboard = clipboardState;
        if (pasteThere && IsActive && stillNewest && DateTime.UtcNow - started < AutoPasteLimit)
        {
            SendCtrlV();
            ShowBar($"Pasted on the remote PC: {result.Note}", BarAction.None, autoHide: true);
        }
        else
        {
            ShowBar($"Ready on the remote PC: {result.Note}. Open the folder there and press Ctrl+V.", BarAction.None);
        }
    }

    private void SendCtrlV()
    {
        bool held = _keysDownRemotely.Contains(VkLeftCtrl) || _keysDownRemotely.Contains(VkRightCtrl) || _keysDownRemotely.Contains(VkCtrl);
        if (!held) SendInput(new RemoteInputEvent(InputEventType.KeyDown, VirtualKey: VkLeftCtrl));
        SendInput(new RemoteInputEvent(InputEventType.KeyDown, VirtualKey: VkV));
        SendInput(new RemoteInputEvent(InputEventType.KeyUp, VirtualKey: VkV));
        if (!held) SendInput(new RemoteInputEvent(InputEventType.KeyUp, VirtualKey: VkLeftCtrl));
    }

    private void OnCopiedFilesOnRemote(object? sender, CopiedFilesPayload copied)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _remoteCopyAt = Environment.TickCount64;
            _sentClipboard = 0;
            if (_pasteBusy) return;
            if (copied.Count > 0) ShowBar($"Copied on the remote PC: {FileBundle.Describe(copied.Names, copied.Count)}", BarAction.Fetch, "Copy to this PC");
            else if (_barAction == BarAction.Fetch) HideBar();
        });
    }

    private async Task FetchFilesAsync()
    {
        if (_filePaste is null || _pasteBusy) return;
        var result = await RunTransferAsync((progress, ct) => _filePaste.FetchCopiedAsync(_transport, progress, ct));
        if (result is null) return;
        ShowBar(result switch
        {
            { Ok: true, Note: "Ready to paste." } => "Ready. Open a folder on THIS PC and press Ctrl+V.",
            { Ok: true } => $"Ready. Open a folder on THIS PC and press Ctrl+V. {result.Note}",
            _ => result.Note
        }, BarAction.None, autoHide: !result.Ok);
    }

    /// <summary>One transfer at a time, with progress and Cancel in the bar. Null when the window was closed meanwhile.</summary>
    private async Task<FilePasteResult?> RunTransferAsync(Func<IProgress<(string Text, double Percent)>, CancellationToken, Task<FilePasteResult>> run)
    {
        _pasteBusy = true;
        _pasteCts = new CancellationTokenSource();
        var progress = new Progress<(string Text, double Percent)>(p =>
        {
            if (!_pasteBusy) return;
            TransferText.Text = p.Text;
            TransferProgress.Value = p.Percent;
        });
        ShowBar("Preparing…", BarAction.Cancel, "Cancel");
        try
        {
            var result = await run(progress, _pasteCts.Token);
            return IsLoaded ? result : null;
        }
        catch (Exception ex)
        {
            return IsLoaded ? new FilePasteResult(false, "The files could not be copied: " + ex.Message) : null;
        }
        finally
        {
            _pasteBusy = false;
            _pasteCts.Dispose();
            _pasteCts = null;
        }
    }

    private void ShowBar(string text, BarAction action, string? button = null, bool autoHide = false)
    {
        _barTimer.Stop();
        _barAction = action;
        TransferText.Text = text;
        TransferProgress.Value = 0;
        TransferProgress.Visibility = action == BarAction.Cancel ? Visibility.Visible : Visibility.Collapsed;
        TransferBtn.Content = button;
        TransferBtn.Visibility = button is null ? Visibility.Collapsed : Visibility.Visible;
        TransferCloseBtn.Visibility = action == BarAction.Cancel ? Visibility.Collapsed : Visibility.Visible;
        TransferBar.Visibility = Visibility.Visible;
        if (autoHide) _barTimer.Start();
    }

    private void HideBar()
    {
        _barTimer.Stop();
        _barAction = BarAction.None;
        TransferBar.Visibility = Visibility.Collapsed;
    }

    private void TransferClose_Click(object sender, RoutedEventArgs e) => HideBar();

    private void TransferBtn_Click(object sender, RoutedEventArgs e)
    {
        switch (_barAction)
        {
            case BarAction.Fetch:
                _ = FetchFilesAsync();
                break;
            case BarAction.Cancel:
                _pasteCts?.Cancel();
                break;
            case BarAction.AskFiles:
                HideBar();
                AskFor(SessionPermissions.FileTransfer);
                break;
        }
    }

    private void ScreenHost_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = _remoteSupportsPaste && !_pasteBusy && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void ScreenHost_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!_remoteSupportsPaste || e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        _ = SendFilesAsync(paths, 0, pasteThere: false);
    }

    /// <summary>Toolbar: choose files; each one lands in Downloads\MyRemote on the remote PC.</summary>
    private async void SendFile_Click(object sender, RoutedEventArgs e)
    {
        if (!_sessionManager.HasPermission(SessionPermissions.FileTransfer))
        {
            ShowNotAllowed("File transfer not allowed", SessionPermissions.FileTransfer);
            return;
        }
        if (_isSendingFile)
        {
            MrDialog.Show("Please wait", "Files are already being sent.", DialogKind.Info, owner: this);
            return;
        }

        var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "Send files to the remote PC" };
        if (dlg.ShowDialog(this) != true) return;

        _isSendingFile = true;
        try
        {
            int sent = 0;
            foreach (var path in dlg.FileNames)
            {
                if (!await SendOneFileAsync(path)) break;
                sent++;
            }
            if (sent > 0)
            {
                MrDialog.Show(sent == 1 ? "File sent" : "Files sent",
                    $"{(sent == 1 ? Path.GetFileName(dlg.FileNames[0]) : $"{sent} files")} sent to Downloads\\MyRemote on the remote PC, which checks that nothing was damaged.",
                    DialogKind.Success, owner: this);
            }
        }
        catch (Exception ex)
        {
            MrDialog.Error("File transfer failed", ex.Message, owner: this);
        }
        finally
        {
            _isSendingFile = false;
            _fileStatus = string.Empty;
        }
    }

    private async Task<bool> SendOneFileAsync(string path)
    {
        _fileStatus = "Preparing file…";
        var offer = await _fileTransferService.PrepareOfferAsync(path);

        // 1. Offer, then wait for the remote user to accept before sending any data.
        var decisionTcs = new TaskCompletionSource<FileDecisionPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingFileDecisions[offer.TransferId] = decisionTcs;
        _fileStatus = $"Waiting for remote user to accept {offer.FileName}…";
        await _transport.SendTokenJsonAsync(WireMessageType.FileOffer, offer);
        var finished = await Task.WhenAny(decisionTcs.Task, Task.Delay(TimeSpan.FromMinutes(2)));
        _pendingFileDecisions.TryRemove(offer.TransferId, out _);
        if (finished != decisionTcs.Task)
        {
            MrDialog.Show("No answer", "The remote user did not answer the file offer.", DialogKind.Info, owner: this);
            return false;
        }
        var decision = await decisionTcs.Task;
        if (!decision.Accepted)
        {
            MrDialog.Show("File not sent", decision.Reason ?? "The remote user declined the file.", DialogKind.Info, owner: this);
            return false;
        }

        // 2. Send the data; the transport waits whenever the link is busy.
        await FilePasteService.SendChunksAsync(_transport, _sessionManager, offer, path,
            p => _fileStatus = $"Sending {offer.FileName}: {p:0}%", CancellationToken.None);
        await _transport.SendTokenJsonAsync(WireMessageType.FileComplete, offer.TransferId);
        return true;
    }
}
