using System.Text.Json;
using System.Windows;
using MyRemote.Core.Models;
using MyRemote.Desktop;
using MyRemote.Desktop.Dialogs;
using MyRemote.Desktop.Services;
using MyRemote.Input;

namespace MyRemote.Tests;

public class Release111Tests
{
    [Fact]
    public void UpdateCheckService_TryParseNewerVersion_HandlesSemVerAndPrereleases()
    {
        Assert.True(UpdateCheckService.TryParseNewerVersion("1.1.0", "v1.1.1", out var next));
        Assert.Equal("1.1.1", next);
        Assert.True(UpdateCheckService.TryParseNewerVersion("1.1.1", "1.2.0", out var majorNext));
        Assert.Equal("1.2.0", majorNext);

        Assert.False(UpdateCheckService.TryParseNewerVersion("1.1.1", "v1.1.1", out _));
        Assert.False(UpdateCheckService.TryParseNewerVersion("1.2.0", "v1.1.1", out _));
        Assert.False(UpdateCheckService.TryParseNewerVersion("1.1.1", "v1.2.0-beta1", out _));
        Assert.False(UpdateCheckService.TryParseNewerVersion("dev", "v1.1.1", out _));
    }

    [Fact]
    public void UpdateCheckService_ParseLatestReleaseJson_ValidatesUrlsAndFlags()
    {
        using var valid = JsonDocument.Parse("""
        {
          "tag_name": "v1.2.0",
          "name": "MyRemote 1.2.0",
          "draft": false,
          "prerelease": false,
          "html_url": "https://github.com/razeltech/myremote/releases/tag/v1.2.0",
          "assets": [
            {
              "name": "MyRemote-1.2.0.exe",
              "size": 82500000,
              "digest": "sha256:0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF",
              "browser_download_url": "https://github.com/razeltech/myremote/releases/download/v1.2.0/MyRemote-1.2.0.exe"
            }
          ]
        }
        """);
        var info = UpdateCheckService.ParseLatestReleaseJson(valid.RootElement, "1.1.1");
        Assert.NotNull(info);
        Assert.Equal("1.2.0", info!.Version);
        Assert.Equal("MyRemote-1.2.0.exe", info.AssetName);
        Assert.Equal(82500000, info.AssetSize);
        Assert.Equal("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", info.ExpectedSha256);
        Assert.Equal("https://github.com/razeltech/myremote/releases/download/v1.2.0/MyRemote-1.2.0.exe", info.DownloadUrl);

        using var untrusted = JsonDocument.Parse("""
        {
          "tag_name": "v1.2.0",
          "draft": false,
          "prerelease": false,
          "html_url": "https://evil.example.com/release",
          "assets": [
            { "name": "MyRemote.exe", "browser_download_url": "https://evil.example.com/MyRemote.exe" }
          ]
        }
        """);
        var safeFallback = UpdateCheckService.ParseLatestReleaseJson(untrusted.RootElement, "1.1.1");
        Assert.NotNull(safeFallback);
        Assert.Equal("https://github.com/razeltech/myremote/releases/latest", safeFallback!.DownloadUrl);
    }

    [Fact]
    public void UpdateCheckService_SanitizeVerifyAndResolveTarget_EnforceIntegrityAndSafety()
    {
        Assert.Equal("MyRemote-1.1.2.exe", UpdateCheckService.SanitizeExeFileName("../../evil\\MyRemote-1.1.2.exe", "1.1.2"));
        Assert.Equal("MyRemote-1.1.2.exe", UpdateCheckService.SanitizeExeFileName("bad name!.exe", "1.1.2"));

        var devTarget = UpdateCheckService.ResolveTarget(@"C:\Program Files\dotnet\dotnet.exe", "MyRemote-1.1.2.exe");
        Assert.False(devTarget.CanSwapInPlace);

        var portableTarget = UpdateCheckService.ResolveTarget(@"D:\Tools\MyRemote-1.1.1.exe", "MyRemote-1.1.2.exe");
        Assert.True(portableTarget.CanSwapInPlace);
        Assert.Equal(@"D:\Tools\MyRemote-1.1.2.exe", portableTarget.TargetPath);
        Assert.Equal(@"D:\Tools\MyRemote-1.1.1.exe", portableTarget.OldExeToDelete);

        var sameNameTarget = UpdateCheckService.ResolveTarget(@"D:\Tools\MyRemote-1.1.2.exe", "MyRemote-1.1.2.exe");
        Assert.True(sameNameTarget.CanSwapInPlace);
        Assert.Null(sameNameTarget.OldExeToDelete);

        var tempFile = Path.Combine(Path.GetTempPath(), $"myremote-verify-{Guid.NewGuid():N}.exe");
        try
        {
            var payload = new byte[2048];
            payload[0] = (byte)'M';
            payload[1] = (byte)'Z';
            File.WriteAllBytes(tempFile, payload);
            var hash = System.Security.Cryptography.SHA256.HashData(payload);

            Assert.True(UpdateCheckService.VerifyDownloadedBinary(tempFile, hash, Convert.ToHexString(hash)));
            Assert.False(UpdateCheckService.VerifyDownloadedBinary(tempFile, hash, new string('0', 64)));

            payload[0] = (byte)'X';
            File.WriteAllBytes(tempFile, payload);
            Assert.False(UpdateCheckService.VerifyDownloadedBinary(tempFile, System.Security.Cryptography.SHA256.HashData(payload), null));
        }
        finally
        {
            try { File.Delete(tempFile); } catch { }
        }
    }

    [Fact]
    public void HostFloatingBarWindow_BlocksRemoteClicksAndSyncsState()
    {
        using var node = new TestNode("Host");
        node.Sessions.StartSession(new RemoteSession("s", "1", "2", "p", "ip", true, TransportMode.LanDirect,
            SessionPermissions.AllControl, DateTimeOffset.UtcNow, "tok"));
        var injector = new Win32InputInjector(node.Sessions, node.Security);
        string? blocked = null;
        injector.InputBlocked += name => blocked = name;
        bool injected = true;

        var error = UiSmokeTests.RunStaPublic(() =>
        {
            var bar = new HostFloatingBarWindow("Front-Desk") { Left = 200, Top = 200, ShowActivated = false };
            bar.Show();
            bar.UpdateLayout();
            bar.UpdateStatus(true, false, "00:05");
            bar.UpdatePermissions(SessionPermissions.ViewScreen | SessionPermissions.VoiceChat, true, true, true);
            bar.SetUnreadChat(true);

            var center = bar.PointToScreen(new Point(bar.ActualWidth / 2, bar.ActualHeight / 2));
            injected = injector.TryInject(new RemoteInputEvent(
                InputEventType.MouseDown, 0, 0, RemoteMouseButton.Left,
                MonitorLeft: (int)center.X, MonitorTop: (int)center.Y, MonitorWidth: 1, MonitorHeight: 1), "tok");

            bar.Close();
        });

        Assert.Null(error);
        Assert.False(injected);
        Assert.Equal("MyRemote", blocked);
    }

    [Fact]
    public void HostSessionWindow_MergesSequentialPermissionRequests_AndClearsWhenTileGranted()
    {
        int clearedCount = 0;
        var error = UiSmokeTests.RunStaPublic(() =>
        {
            var req = new SessionRequest("r", "123-456-789", "Tech", "Internet", SessionPermissions.ViewScreen,
                DateTimeOffset.UtcNow, "n", "AAAA-BBBB-CCCC-DDDD-EEEE", false);
            var w = new HostSessionWindow(req, new AppSettings { AllowInputByDefaultInPrompt = false }, TimeSpan.FromSeconds(60))
            {
                Left = -5000,
                Top = -5000,
                ShowActivated = false
            };
            w.PendingRequestCleared += () => clearedCount++;
            w.Show();
            w.SetConnected(new RemoteSession("s", "123-456-789", "999-999-999", "Tech", "Internet", true,
                TransportMode.LanDirect, SessionPermissions.ViewScreen, DateTimeOffset.UtcNow, "tok"));

            w.ShowPermissionRequest(SessionPermissions.ClipboardShare);
            w.ShowPermissionRequest(SessionPermissions.FileTransfer);
            Assert.Contains("clipboard", w.RequestText.Text);
            Assert.Contains("file transfer", w.RequestText.Text);

            w.ClipboardTile.IsChecked = true;
            w.ClipboardTile.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.Equal(0, clearedCount); // file transfer is still pending
            Assert.Contains("file transfer", w.RequestText.Text);

            w.FilesTile.IsChecked = true;
            w.FilesTile.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.Equal(1, clearedCount);
            Assert.Equal(Visibility.Collapsed, w.RequestBar.Visibility);

            w.SetEnded("test done");
            w.Close();
        });
        Assert.Null(error);
    }

    [Fact]
    public void ChatToastWindow_ShowsWithoutActivating_AndDismissesCleanly()
    {
        var error = UiSmokeTests.RunStaPublic(() =>
        {
            ChatToastWindow.ShowMessage("Front-Desk", "Checking the build logs now", null);
            ChatToastWindow.ShowMessage("Front-Desk", "Second message updates in place", null);
            ChatToastWindow.DismissActive();
        });
        Assert.Null(error);
    }
}
