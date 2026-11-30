namespace MyRemote.ScreenCapture;

public sealed record MonitorDescriptor(
    int Index,
    string DeviceName,
    int Left,
    int Top,
    int Width,
    int Height,
    bool IsPrimary);

public sealed record CapturedFrame(
    int MonitorIndex,
    int Width,
    int Height,
    byte[] JpegBytes,
    DateTimeOffset CapturedAtUtc);

public interface IScreenCaptureService
{
    IReadOnlyList<MonitorDescriptor> GetMonitors();
    /// <param name="hideCursorAt">If the pointer is within 3 px of this screen point it is not drawn: the technician
    /// already sees their own pointer there. When the local user moves it elsewhere, it is drawn again.</param>
    CapturedFrame? CaptureMonitor(int monitorIndex, int jpegQuality = 75, double scale = 1.0, (int X, int Y)? hideCursorAt = null);
}
