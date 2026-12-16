using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace MyRemote.Desktop.Services;

/// <summary>
/// Reports whenever the local user copies something, using a message-only window and AddClipboardFormatListener
/// (no polling). Must be created and used on the UI thread.
/// </summary>
public sealed class ClipboardMonitor : IDisposable
{
    private const int WmClipboardUpdate = 0x031D;
    private const uint CfHdrop = 15;
    private static readonly IntPtr HwndMessage = new(-3);

    private readonly HwndSource _source;
    private uint _remoteSequence; // clipboard state that came from the other PC; never sent back
    private string? _remoteText;
    private long _remoteTextAt;

    public ClipboardMonitor()
    {
        _source = new HwndSource(new HwndSourceParameters("MyRemoteClipboardMonitor")
        {
            ParentWindow = HwndMessage,
            WindowStyle = 0
        });
        _source.AddHook(WndProc);
        AddClipboardFormatListener(_source.Handle);
    }

    public event Action<string>? TextCopied;

    /// <summary>The local user copied something: the files and folders, or an empty list for anything else.</summary>
    public event Action<IReadOnlyList<string>>? FilesChanged;

    /// <summary>When (tick count) the local user last copied something.</summary>
    public long LocalCopyAt { get; private set; } = Environment.TickCount64;

    /// <summary>Changes with every clipboard change on this PC.</summary>
    public static uint Sequence => GetClipboardSequenceNumber();

    /// <summary>Files copied by the local user are on the clipboard (instant check, does not open the clipboard).</summary>
    public bool HasLocalFiles => IsClipboardFormatAvailable(CfHdrop) && Sequence != _remoteSequence;

    public static IReadOnlyList<string> GetFiles()
    {
        try { return Clipboard.ContainsFileDropList() ? [.. Clipboard.GetFileDropList().Cast<string>()] : []; }
        catch (ExternalException) { return []; } // another program holds the clipboard
    }

    /// <summary>Sets the local clipboard from the remote side without echoing it back.</summary>
    public void SetTextFromRemote(string text)
    {
        _remoteText = text;
        _remoteTextAt = Environment.TickCount64;
        Set(() => Clipboard.SetDataObject(text, true));
    }

    /// <summary>Puts received files on the clipboard, so they can be pasted anywhere. False when the clipboard is busy.</summary>
    public bool SetFilesFromRemote(IEnumerable<string> paths)
    {
        var list = new StringCollection();
        list.AddRange([.. paths]);
        return list.Count > 0 && Set(() => Clipboard.SetFileDropList(list));
    }

    private bool Set(Action set)
    {
        try { set(); }
        catch (ExternalException) { return false; } // busy
        _remoteSequence = Sequence; // setting raises more than one update; all of them are handled after this line
        return true;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmClipboardUpdate || Sequence == _remoteSequence) return IntPtr.Zero;

        string? text = null;
        IReadOnlyList<string> files = [];
        try
        {
            if (IsClipboardFormatAvailable(CfHdrop)) files = GetFiles();
            else if (Clipboard.ContainsText()) text = Clipboard.GetText();
        }
        catch (ExternalException)
        {
            return IntPtr.Zero; // another process holds the clipboard; skip this update
        }

        // A clipboard manager may put the same text back; that must not bounce between the PCs.
        if (text is not null && text == _remoteText && Environment.TickCount64 - _remoteTextAt < 3000) return IntPtr.Zero;

        LocalCopyAt = Environment.TickCount64;
        FilesChanged?.Invoke(files);
        if (!string.IsNullOrEmpty(text)) TextCopied?.Invoke(text);
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        RemoveClipboardFormatListener(_source.Handle);
        _source.RemoveHook(WndProc);
        _source.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);
}
