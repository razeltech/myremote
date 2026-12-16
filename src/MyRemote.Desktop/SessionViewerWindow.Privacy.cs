using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace MyRemote.Desktop;

/// <summary>
/// While somebody is connected to this PC, the windows showing another PC are left out of what they see. That PC's user
/// agreed to be seen by the person here, not by a third person. (They cannot operate the windows either, see the input guard.)
/// </summary>
public partial class SessionViewerWindow
{
    private const uint WdaNone = 0, WdaMonitor = 1, WdaExcludeFromCapture = 0x11;
    private static volatile bool _hideFromCapture;

    private static readonly List<SessionViewerWindow> OpenViewers = [];

    /// <summary>Hiding takes effect before this returns, so no picture can be sent in between.</summary>
    internal static void HideFromCapture(bool hide)
    {
        _hideFromCapture = hide;
        SessionViewerWindow[] viewers;
        lock (OpenViewers) viewers = [.. OpenViewers];
        foreach (var viewer in viewers)
        {
            if (!viewer.Dispatcher.Thread.IsAlive) continue;
            if (hide) viewer.Dispatcher.Invoke(viewer.ApplyCaptureHiding);
            else viewer.Dispatcher.BeginInvoke(viewer.ApplyCaptureHiding);
        }
    }

    /// <summary>From the moment the window exists: listed first, then set, so a change at the same time is not missed.</summary>
    private void WatchCaptureHiding()
    {
        SourceInitialized += (_, _) =>
        {
            lock (OpenViewers) OpenViewers.Add(this);
            ApplyCaptureHiding();
        };
        Closed += (_, _) =>
        {
            lock (OpenViewers) OpenViewers.Remove(this);
        };
    }

    private void ApplyCaptureHiding()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        if (!_hideFromCapture) SetWindowDisplayAffinity(hwnd, WdaNone);
        else if (!SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture)) SetWindowDisplayAffinity(hwnd, WdaMonitor); // before Windows 10 2004: black
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
}
