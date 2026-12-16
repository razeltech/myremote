using System.Runtime.InteropServices;
using MyRemote.Core.Interfaces;
using MyRemote.Core.Models;

namespace MyRemote.Input;

/// <summary>
/// Enforces session authorization and injects validated mouse/keyboard events via Win32 SendInput.
/// </summary>
public sealed class Win32InputInjector(ISessionManager sessionManager, ISecurityService securityService) : IInputInjector
{
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;

    private const uint MouseeventfMove = 0x0001;
    private const uint MouseeventfLeftdown = 0x0002;
    private const uint MouseeventfLeftup = 0x0004;
    private const uint MouseeventfRightdown = 0x0008;
    private const uint MouseeventfRightup = 0x0010;
    private const uint MouseeventfMiddledown = 0x0020;
    private const uint MouseeventfMiddleup = 0x0040;
    private const uint MouseeventfWheel = 0x0800;
    private const uint MouseeventfVirtualdesk = 0x4000;
    private const uint MouseeventfAbsolute = 0x8000;

    private const uint KeyeventfExtendedkey = 0x0001;
    private const uint KeyeventfKeyup = 0x0002;
    private const uint MapvkVkToVsc = 0;

    /// <summary>Keys that live on the "extended" part of the keyboard; without the flag some apps see numpad keys instead.</summary>
    private static readonly HashSet<ushort> ExtendedKeys =
    [
        0x21, 0x22, 0x23, 0x24,       // PageUp, PageDown, End, Home
        0x25, 0x26, 0x27, 0x28,       // arrows
        0x2C, 0x2D, 0x2E,             // PrintScreen, Insert, Delete
        0x5B, 0x5C, 0x5D,             // left/right Windows, Apps
        0x6F, 0x90,                   // numpad Divide, NumLock
        0xA3, 0xA5                    // right Ctrl, right Alt
    ];

    private const int SmXvirtualscreen = 76;
    private const int SmYvirtualscreen = 77;
    private const int SmCxvirtualscreen = 78;
    private const int SmCyvirtualscreen = 79;

    public (int X, int Y)? LastInjectedPosition { get; private set; }

    public bool ProtectSystemTools { get; set; } = true;

    public event Action<string>? InputBlocked;

    /// <summary>Processes the technician may not click into or type into when <see cref="ProtectSystemTools"/> is on.</summary>
    private static readonly HashSet<string> SystemTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "pwsh", "powershell_ise", "WindowsTerminal", "OpenConsole",
        "taskmgr", "regedit", "mmc", "SecHealthUI", "msconfig", "gpedit"
    };

    private static readonly int OwnProcessId = Environment.ProcessId;
    private readonly object _guardLock = new();
    private readonly HashSet<RemoteMouseButton> _pressedButtons = [];
    private readonly HashSet<ushort> _pressedKeys = [];
    private readonly Dictionary<uint, (string Name, DateTime At)> _processNames = [];

    /// <summary>Returns the blocked process name, or null when the window may receive remote input.</summary>
    private string? ProtectedTarget(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return null;
        var root = GetAncestor(hwnd, GaRoot);
        GetWindowThreadProcessId(root == IntPtr.Zero ? hwnd : root, out uint pid);
        if (pid == 0) return null;
        if (pid == OwnProcessId) return "MyRemote";
        if (!ProtectSystemTools) return null;

        string name;
        lock (_guardLock)
        {
            if (!_processNames.TryGetValue(pid, out var cached) || DateTime.UtcNow - cached.At > TimeSpan.FromSeconds(5))
            {
                try { using var proc = System.Diagnostics.Process.GetProcessById((int)pid); name = proc.ProcessName; }
                catch (ArgumentException) { name = string.Empty; }
                catch (InvalidOperationException) { name = string.Empty; }
                _processNames[pid] = (name, DateTime.UtcNow);
                if (_processNames.Count > 256) _processNames.Clear();
            }
            else
            {
                name = cached.Name;
            }
        }

        return SystemTools.Contains(name) ? name : null;
    }

    private const uint WmNcHitTest = 0x0084;
    private const int HtCaption = 2;
    private const int HtMinButton = 8;

    /// <summary>
    /// Left click on the title bar (drag to move) or on the minimize button of one of MyRemote's own windows.
    /// Close, maximize, the system menu and everything inside the window stay blocked.
    /// </summary>
    internal static bool IsMoveOrMinimizeClick(RemoteInputEvent e, IntPtr hwnd, (int X, int Y)? point)
    {
        if (e.Type != InputEventType.MouseDown || e.Button != RemoteMouseButton.Left || point is not { } p || hwnd == IntPtr.Zero) return false;
        var root = GetAncestor(hwnd, GaRoot);
        if (root == IntPtr.Zero) root = hwnd;
        var lParam = (IntPtr)(((p.Y & 0xFFFF) << 16) | (p.X & 0xFFFF));
        if (SendMessageTimeout(root, WmNcHitTest, IntPtr.Zero, lParam, SmtoAbortIfHung, 200, out var hit) == IntPtr.Zero) return false;
        var code = (int)(long)hit;
        return code is HtCaption or HtMinButton;
    }

    private const uint SmtoAbortIfHung = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out IntPtr result);

    /// <summary>
    /// Guard for one event. Moves are always allowed. A release is allowed if its press was allowed (no stuck buttons/keys).
    /// </summary>
    private bool Allowed(RemoteInputEvent e, (int X, int Y)? point)
    {
        string? blocked = null;
        lock (_guardLock)
        {
            switch (e.Type)
            {
                case InputEventType.MouseMove:
                    return true;
                case InputEventType.MouseUp:
                    if (_pressedButtons.Remove(e.Button)) return true;
                    break;
                case InputEventType.KeyUp:
                    if (_pressedKeys.Remove(e.VirtualKey)) return true;
                    break;
            }
        }

        var hwnd = e.Type is InputEventType.KeyDown or InputEventType.KeyUp
            ? GetForegroundWindow()
            : point is { } p ? WindowFromPoint(new PointStruct { X = p.X, Y = p.Y }) : IntPtr.Zero;
        blocked = ProtectedTarget(hwnd);
        if (blocked == "MyRemote" && IsMoveOrMinimizeClick(e, hwnd, point))
        {
            blocked = null; // the technician may move MyRemote's windows aside or minimize them, nothing else
        }
        if (blocked is not null)
        {
            InputBlocked?.Invoke(blocked);
            return false;
        }

        lock (_guardLock)
        {
            if (e.Type == InputEventType.MouseDown) _pressedButtons.Add(e.Button);
            if (e.Type == InputEventType.KeyDown) _pressedKeys.Add(e.VirtualKey);
        }
        return true;
    }

    public void ReleaseAll()
    {
        RemoteMouseButton[] buttons;
        ushort[] keys;
        lock (_guardLock)
        {
            buttons = [.. _pressedButtons];
            keys = [.. _pressedKeys];
            _pressedButtons.Clear();
            _pressedKeys.Clear();
        }
        foreach (var key in keys) InjectKeyboard(new RemoteInputEvent(InputEventType.KeyUp, VirtualKey: key));
        foreach (var button in buttons)
        {
            uint flag = button switch
            {
                RemoteMouseButton.Left => MouseeventfLeftup,
                RemoteMouseButton.Right => MouseeventfRightup,
                RemoteMouseButton.Middle => MouseeventfMiddleup,
                _ => 0u
            };
            if (flag == 0) continue;
            var input = new InputStruct { type = InputMouse, u = new InputUnion { mi = new MouseInput { dwFlags = flag } } };
            _ = SendInput(1, [input], Marshal.SizeOf<InputStruct>()); // where the pointer is now
        }
    }

    public bool TryInject(RemoteInputEvent inputEvent, string? sessionToken)
    {
        var session = sessionManager.CurrentSession;
        if (session is null || !securityService.ValidateSessionToken(session.SessionToken, sessionToken))
        {
            return false;
        }

        return inputEvent.Type switch
        {
            InputEventType.MouseMove or InputEventType.MouseDown or InputEventType.MouseUp or InputEventType.MouseWheel
                => sessionManager.HasPermission(SessionPermissions.MouseInput) && InjectMouse(inputEvent, p => LastInjectedPosition = p, Allowed),
            InputEventType.KeyDown or InputEventType.KeyUp
                => sessionManager.HasPermission(SessionPermissions.KeyboardInput) && Allowed(inputEvent, null) && InjectKeyboard(inputEvent),
            _ => false
        };
    }

    private static bool InjectMouse(RemoteInputEvent e, Action<(int X, int Y)> remember, Func<RemoteInputEvent, (int X, int Y)?, bool> allowed)
    {
        if (double.IsNaN(e.NormalizedX) || double.IsNaN(e.NormalizedY)) return false;

        double nx = Math.Clamp(e.NormalizedX, 0.0, 1.0);
        double ny = Math.Clamp(e.NormalizedY, 0.0, 1.0);

        int vLeft = GetSystemMetrics(SmXvirtualscreen);
        int vTop = GetSystemMetrics(SmYvirtualscreen);
        int vWidth = Math.Max(1, GetSystemMetrics(SmCxvirtualscreen));
        int vHeight = Math.Max(1, GetSystemMetrics(SmCyvirtualscreen));

        int monLeft = e.MonitorWidth > 0 ? e.MonitorLeft : vLeft;
        int monTop = e.MonitorHeight > 0 ? e.MonitorTop : vTop;
        int monWidth = e.MonitorWidth > 0 ? e.MonitorWidth : vWidth;
        int monHeight = e.MonitorHeight > 0 ? e.MonitorHeight : vHeight;

        double absPixelX = monLeft + nx * monWidth;
        double absPixelY = monTop + ny * monHeight;
        var target = ((int)Math.Round(absPixelX), (int)Math.Round(absPixelY));
        if (!allowed(e, target)) return false;
        remember(target);

        int dx = (int)Math.Round(((absPixelX - vLeft) * 65535.0) / Math.Max(1, vWidth - 1));
        int dy = (int)Math.Round(((absPixelY - vTop) * 65535.0) / Math.Max(1, vHeight - 1));

        uint flags = MouseeventfAbsolute | MouseeventfVirtualdesk | MouseeventfMove;
        uint mouseData = 0;

        switch (e.Type)
        {
            case InputEventType.MouseDown:
                flags |= e.Button switch
                {
                    RemoteMouseButton.Left => MouseeventfLeftdown,
                    RemoteMouseButton.Right => MouseeventfRightdown,
                    RemoteMouseButton.Middle => MouseeventfMiddledown,
                    _ => 0u
                };
                break;
            case InputEventType.MouseUp:
                flags |= e.Button switch
                {
                    RemoteMouseButton.Left => MouseeventfLeftup,
                    RemoteMouseButton.Right => MouseeventfRightup,
                    RemoteMouseButton.Middle => MouseeventfMiddleup,
                    _ => 0u
                };
                break;
            case InputEventType.MouseWheel:
                flags |= MouseeventfWheel;
                mouseData = unchecked((uint)Math.Clamp(e.WheelDelta, -1200, 1200));
                break;
        }

        var input = new InputStruct
        {
            type = InputMouse,
            u = new InputUnion
            {
                mi = new MouseInput
                {
                    dx = Math.Clamp(dx, 0, 65535),
                    dy = Math.Clamp(dy, 0, 65535),
                    mouseData = mouseData,
                    dwFlags = flags
                }
            }
        };

        return SendInput(1, [input], Marshal.SizeOf<InputStruct>()) == 1;
    }

    private static bool InjectKeyboard(RemoteInputEvent e)
    {
        if (e.VirtualKey == 0 || e.VirtualKey > 0xFE) return false;

        uint flags = e.Type == InputEventType.KeyUp ? KeyeventfKeyup : 0u;
        if (ExtendedKeys.Contains(e.VirtualKey)) flags |= KeyeventfExtendedkey;

        var input = new InputStruct
        {
            type = InputKeyboard,
            u = new InputUnion
            {
                ki = new KeybdInput
                {
                    wVk = e.VirtualKey,
                    wScan = (ushort)MapVirtualKeyW(e.VirtualKey, MapvkVkToVsc),
                    dwFlags = flags
                }
            }
        };

        return SendInput(1, [input], Marshal.SizeOf<InputStruct>()) == 1;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    private const uint GaRoot = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct
    {
        public int X, Y;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(PointStruct point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, InputStruct[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct InputStruct
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput mi;
        [FieldOffset(0)] public KeybdInput ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeybdInput
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }
}
