using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MyRemote.Desktop.Services;

/// <summary>
/// Low-level keyboard hook used while the session viewer is the active window, so shortcuts such as Alt+Tab,
/// the Windows key, Ctrl+Esc and Alt+F4 go to the REMOTE PC instead of this one.
/// Ctrl+Alt+Del can never be captured by an app (Windows reserves it).
/// </summary>
public sealed class KeyboardCapture : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100, WmKeyUp = 0x0101, WmSysKeyDown = 0x0104, WmSysKeyUp = 0x0105;
    private const uint LlkhfInjected = 0x10;

    private readonly Func<ushort, bool, bool> _onKey; // (vk, isDown) → true = swallow
    private readonly HookProc _proc;
    private IntPtr _hook;

    /// <param name="onKey">Called on the UI thread for every key; return true to keep the key away from this PC.</param>
    public KeyboardCapture(Func<ushort, bool, bool> onKey)
    {
        _onKey = onKey;
        _proc = Callback; // keep the delegate alive while the hook exists
    }

    public bool IsActive => _hook != IntPtr.Zero;

    public bool Start()
    {
        if (_hook != IntPtr.Zero) return true;
        using var module = Process.GetCurrentProcess().MainModule;
        _hook = SetWindowsHookEx(WhKeyboardLl, _proc, GetModuleHandle(module?.ModuleName), 0);
        return _hook != IntPtr.Zero;
    }

    public void Stop()
    {
        if (_hook == IntPtr.Zero) return;
        UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    private IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var info = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
            int msg = wParam.ToInt32();
            bool isDown = msg is WmKeyDown or WmSysKeyDown;
            bool isUp = msg is WmKeyUp or WmSysKeyUp;
            if ((info.flags & LlkhfInjected) == 0 && (isDown || isUp) && info.vkCode is > 0 and <= 0xFE)
            {
                try
                {
                    if (_onKey((ushort)info.vkCode, isDown)) return (IntPtr)1;
                }
                catch
                {
                    // never break the user's keyboard because of an exception here
                }
            }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose() => Stop();

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);
}
