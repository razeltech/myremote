using System.Runtime.InteropServices;

namespace MyRemote.ScreenCapture;

/// <summary>The pointer shapes the technician's PC can show itself, so the pointer moves without any delay.</summary>
public enum RemoteCursorShape : byte
{
    Arrow = 0, Text = 1, Hand = 2, Wait = 3, Busy = 4, Cross = 5, SizeAll = 6,
    SizeWE = 7, SizeNS = 8, SizeNWSE = 9, SizeNESW = 10, No = 11
}

/// <summary>Fast screen copies into a reusable buffer. One instance per streaming loop; dispose when done.</summary>
public sealed class ScreenGrabber : IDisposable
{
    private const int Srccopy = 0x00CC0020;
    private const int Captureblt = 0x40000000;
    private const int Halftone = 4;

    private IntPtr _memDc, _bitmap, _oldBitmap, _bits;
    private int _width, _height;

    /// <summary>Copies one monitor into <paramref name="frame"/>. False when the screen is not available right now.</summary>
    /// <param name="injected">Where the technician last put the pointer. There it is not drawn: their own pointer shows it without delay.</param>
    public bool Grab(MonitorDescriptor monitor, double scale, RawFrame frame, Func<(int X, int Y)?>? injected = null)
    {
        if (monitor.Width <= 0 || monitor.Height <= 0) return false;
        scale = scale >= 0.99 ? 1.0 : Math.Clamp(scale, 0.25, 1.0);
        int width = Math.Max(1, (int)Math.Round(monitor.Width * scale)), height = Math.Max(1, (int)Math.Round(monitor.Height * scale));

        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return false;
        try
        {
            if (!EnsureBitmap(screenDc, width, height)) return false;
            bool ok;
            if (scale == 1.0)
            {
                ok = BitBlt(_memDc, 0, 0, width, height, screenDc, monitor.Left, monitor.Top, Srccopy | Captureblt);
            }
            else
            {
                SetStretchBltMode(_memDc, Halftone);
                SetBrushOrgEx(_memDc, 0, 0, IntPtr.Zero);
                ok = StretchBlt(_memDc, 0, 0, width, height, screenDc, monitor.Left, monitor.Top, monitor.Width, monitor.Height, Srccopy | Captureblt);
            }
            if (!ok) return false; // for example while Windows shows a UAC prompt or the lock screen
            // Asked before and after reading the pointer, because it keeps moving while the screen is copied.
            var before = injected?.Invoke();
            bool known = Win32ScreenCaptureService.TryGetCursorPosition(out var at);
            if (known && !Near(at, before) && !Near(at, injected?.Invoke())) Win32ScreenCaptureService.DrawCursor(_memDc, monitor, null, scale);
            GdiFlush();
            frame.Resize(width, height);
            Marshal.Copy(_bits, frame.Pixels, 0, frame.Pixels.Length);
            return true;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static bool Near((int X, int Y) a, (int X, int Y)? b) => b is { } p && Math.Abs(a.X - p.X) <= 3 && Math.Abs(a.Y - p.Y) <= 3;

    private bool EnsureBitmap(IntPtr screenDc, int width, int height)
    {
        if (_bitmap != IntPtr.Zero && width == _width && height == _height) return true;
        Free();
        _memDc = CreateCompatibleDC(screenDc);
        if (_memDc == IntPtr.Zero) return false;
        var info = new BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, BitCount = 32 };
        _bitmap = CreateDIBSection(_memDc, ref info, 0, out _bits, IntPtr.Zero, 0);
        if (_bitmap == IntPtr.Zero || _bits == IntPtr.Zero) { Free(); return false; }
        _oldBitmap = SelectObject(_memDc, _bitmap);
        _width = width;
        _height = height;
        return true;
    }

    private void Free()
    {
        if (_memDc != IntPtr.Zero && _oldBitmap != IntPtr.Zero) SelectObject(_memDc, _oldBitmap);
        if (_bitmap != IntPtr.Zero) DeleteObject(_bitmap);
        if (_memDc != IntPtr.Zero) DeleteDC(_memDc);
        _memDc = _bitmap = _oldBitmap = _bits = IntPtr.Zero;
    }

    public void Dispose() => Free();

    private static readonly Dictionary<IntPtr, RemoteCursorShape> SystemCursors = LoadSystemCursors();

    private static Dictionary<IntPtr, RemoteCursorShape> LoadSystemCursors()
    {
        var map = new Dictionary<IntPtr, RemoteCursorShape>();
        foreach (var (id, shape) in new[]
                 {
                     (32512, RemoteCursorShape.Arrow), (32513, RemoteCursorShape.Text), (32514, RemoteCursorShape.Wait), (32515, RemoteCursorShape.Cross),
                     (32642, RemoteCursorShape.SizeNWSE), (32643, RemoteCursorShape.SizeNESW), (32644, RemoteCursorShape.SizeWE), (32645, RemoteCursorShape.SizeNS),
                     (32646, RemoteCursorShape.SizeAll), (32648, RemoteCursorShape.No), (32649, RemoteCursorShape.Hand), (32650, RemoteCursorShape.Busy)
                 })
        {
            var handle = LoadCursor(IntPtr.Zero, id);
            if (handle != IntPtr.Zero) map[handle] = shape;
        }
        return map;
    }

    /// <summary>Shape of this PC's pointer now; application-specific pointers count as an arrow.</summary>
    public static RemoteCursorShape CurrentCursor() =>
        Win32ScreenCaptureService.TryGetCursor(out var handle) && SystemCursors.TryGetValue(handle, out var shape) ? shape : RemoteCursorShape.Arrow;

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
        public uint Colors;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("user32.dll", EntryPoint = "LoadCursorW")] private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr id);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr hdc, int mode);
    [DllImport("gdi32.dll")] private static extern bool SetBrushOrgEx(IntPtr hdc, int x, int y, IntPtr old);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
    [DllImport("gdi32.dll")] private static extern bool StretchBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, int rop);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);
}
