using System.Windows;
using MyRemote.Core.Models;
using MyRemote.Desktop.Dialogs;
using MyRemote.Network;
using MyRemote.Network.Protocol;

namespace MyRemote.Desktop;

/// <summary>Keeps the window open when the connection is lost and continues in it once the PCs found each other again.</summary>
public partial class SessionViewerWindow
{
    private volatile bool _remoteSupportsResume;
    private CancellationTokenSource? _reconnectCts;
    private bool _closed;
    private int _restoreMonitor = -1;

    private void AttachTransport(IPeerTransport t)
    {
        t.ScreenFrameReceived += OnScreenFrameReceived;
        t.ScreenTilesReceived += OnScreenTilesReceived;
        t.CursorShapeReceived += OnCursorShape;
        t.PeerFeaturesReceived += OnPeerFeatures;
        t.CopiedFilesReceived += OnCopiedFilesOnRemote;
        t.MonitorListPayloadReceived += OnMonitorListReceived;
        t.ChatReceived += OnChatReceived;
        t.VoiceAudioReceived += OnVoiceAudioReceived;
        t.FileDecisionReceived += OnFileDecisionReceived;
        t.PermissionsUpdated += OnPermissionsUpdated;
        t.SessionDisconnected += OnSessionDisconnected;
        // The list is sent the moment the session starts, usually before this window exists.
        if (_coordinator?.RemoteMonitorList is { } list) OnMonitorListReceived(t, list);
    }

    private void DetachTransport(IPeerTransport t)
    {
        t.ScreenFrameReceived -= OnScreenFrameReceived;
        t.ScreenTilesReceived -= OnScreenTilesReceived;
        t.CursorShapeReceived -= OnCursorShape;
        t.PeerFeaturesReceived -= OnPeerFeatures;
        t.CopiedFilesReceived -= OnCopiedFilesOnRemote;
        t.MonitorListPayloadReceived -= OnMonitorListReceived;
        t.ChatReceived -= OnChatReceived;
        t.VoiceAudioReceived -= OnVoiceAudioReceived;
        t.FileDecisionReceived -= OnFileDecisionReceived;
        t.PermissionsUpdated -= OnPermissionsUpdated;
        t.SessionDisconnected -= OnSessionDisconnected;
    }

    private void OnSessionDisconnected(object? sender, string reason)
    {
        bool lost = sender is IPeerTransport { ConnectionLost: true };
        Dispatcher.BeginInvoke(() => _ = AfterDisconnectAsync(lost, reason));
    }

    private async Task AfterDisconnectAsync(bool lost, string reason)
    {
        if (_closed || _reconnectCts is not null) return;
        if (_endedByMe)
        {
            Close();
            return;
        }

        if (lost && _remoteSupportsResume && _coordinator is { } coordinator && _remoteDeviceId is { } deviceId)
        {
            var error = await ReconnectAsync(coordinator, deviceId);
            if (error is null || _closed) return;
            reason = error;
        }

        Hide();
        var choice = MrDialog.Show("Session ended", reason, DialogKind.Info,
            buttons: [new DialogButton("close", "Close", IsCancel: true), new DialogButton("reconnect", "Reconnect", IsPrimary: true)]);
        Close();
        if (choice == "reconnect" && _remoteDeviceId is { } id) ReconnectRequested?.Invoke(id);
    }

    /// <summary>Returns null when the session goes on, otherwise why it does not.</summary>
    private async Task<string?> ReconnectAsync(Services.RemoteSessionCoordinator coordinator, string deviceId)
    {
        // Nothing is held on the other side any more: it lets go of everything when the connection is lost.
        _buttonsDown.Clear();
        _keysDownRemotely.Clear();
        _pendingMove = null;
        RemoteScreenImage.ReleaseMouseCapture();
        _restoreMonitor = _selectedMonitorIndex;
        HideBar();
        ReconnectText.Text = "Trying to reach the other PC…";
        ReconnectBar.Visibility = Visibility.Visible;

        var cts = new CancellationTokenSource();
        _reconnectCts = cts;
        Services.ReconnectResult result;
        try
        {
            result = await Task.Run(() => coordinator.ReconnectAsync(deviceId, cts.Token));
        }
        catch (Exception ex)
        {
            result = new Services.ReconnectResult(null, "", ex.Message);
        }
        finally
        {
            _reconnectCts = null;
        }

        if (result.Transport is not { } transport) return result.Error ?? "The connection was lost.";
        if (_closed)
        {
            await transport.DisconnectAsync("Viewer window closed");
            return null;
        }

        DetachTransport(_transport);
        _transport = transport;
        _remoteSupportsPaste = _remoteSupportsResume = false; // announced again for the new connection
        _controlRequestPending = false;
        _askPending = SessionPermissions.None;
        _sentClipboard = 0;
        AttachTransport(transport);
        PathRun.Text = result.Path;
        AskControlBtn.IsEnabled = true;
        ControlPausedBar.Visibility = HasInputControl ? Visibility.Collapsed : Visibility.Visible;
        if (!_sessionManager.HasPermission(SessionPermissions.VoiceChat) && !_voiceAudio.IsMuted) StopVoiceLocally();
        SendQuality(); // starts the picture again, completely
        ReconnectBar.Visibility = Visibility.Collapsed;
        ShowBar("Connected again.", BarAction.None, autoHide: true);

        // It may have been lost again before this window was listening.
        if (!transport.IsSessionActive) OnSessionDisconnected(transport, "The connection was lost.");
        return null;
    }

    private void StopReconnect_Click(object sender, RoutedEventArgs e) => _reconnectCts?.Cancel();

    /// <summary>After a reconnect: back to the screen that was shown before.</summary>
    private void RestoreMonitor(int count)
    {
        int wanted = _restoreMonitor;
        _restoreMonitor = -1;
        if (wanted <= 0 || wanted >= count) return;
        _selectedMonitorIndex = wanted;
        _ = _transport.SendTokenJsonAsync(WireMessageType.SelectMonitor, wanted);
    }
}
