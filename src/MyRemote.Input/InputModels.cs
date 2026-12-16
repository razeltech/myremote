namespace MyRemote.Input;

public enum InputEventType
{
    MouseMove = 0,
    MouseDown = 1,
    MouseUp = 2,
    MouseWheel = 3,
    KeyDown = 4,
    KeyUp = 5
}

public enum RemoteMouseButton
{
    None = 0,
    Left = 1,
    Right = 2,
    Middle = 3
}

public sealed record RemoteInputEvent(
    InputEventType Type,
    double NormalizedX = 0,
    double NormalizedY = 0,
    RemoteMouseButton Button = RemoteMouseButton.None,
    int WheelDelta = 0,
    ushort VirtualKey = 0,
    int MonitorLeft = 0,
    int MonitorTop = 0,
    int MonitorWidth = 0,
    int MonitorHeight = 0);

public interface IInputInjector
{
    bool TryInject(RemoteInputEvent inputEvent, string? sessionToken);

    /// <summary>Lets go of every key and button the technician still holds (session ended or control was taken away).</summary>
    void ReleaseAll();

    /// <summary>Screen position of the last injected mouse event (null before any). Used to tell whether the
    /// pointer was last moved by the technician or by the local user.</summary>
    (int X, int Y)? LastInjectedPosition { get; }

    /// <summary>Also block clicks/keys aimed at command prompts, PowerShell, Task Manager, Registry Editor, Windows Security.
    /// (MyRemote's own windows are ALWAYS protected.)</summary>
    bool ProtectSystemTools { get; set; }

    /// <summary>Raised when remote input was dropped because it targeted a protected window (process name).</summary>
    event Action<string>? InputBlocked;
}
