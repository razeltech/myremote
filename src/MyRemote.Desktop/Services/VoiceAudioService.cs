using System.Runtime.InteropServices;

namespace MyRemote.Desktop.Services;

/// <summary>
/// 16 kHz 16-bit mono voice capture and playback with the classic waveIn/waveOut API.
/// </summary>
/// <remarks>
/// Rules that the previous version broke (and that made the mic stop): no waveIn/waveOut function is ever called from a
/// driver callback. Capture uses CALLBACK_EVENT and a dedicated thread; playback polls the WHDR_DONE flag. All
/// buffers and headers live in unmanaged memory, so the GC can never move them while the driver uses them.
/// </remarks>
public sealed class VoiceAudioService : IDisposable
{
    private const int SampleRate = 16000;
    private const int BytesPerFrame = 2;
    private const int CaptureChunkBytes = SampleRate * BytesPerFrame / 25; // 40 ms
    private const int CaptureBufferCount = 8;
    private const int PlaybackSlotBytes = 8192;                            // up to 256 ms per received packet
    private const int PlaybackSlotCount = 16;

    private const int CallbackNull = 0x00000000;
    private const int CallbackEvent = 0x00050000;
    private const int WaveMapper = -1;
    private const int WhdrDone = 0x00000001;
    private const int WhdrPrepared = 0x00000002;

    private static readonly int HdrSize = Marshal.SizeOf<WaveHdr>();
    private static readonly int FlagsOffset = (int)Marshal.OffsetOf<WaveHdr>(nameof(WaveHdr.dwFlags));
    private static readonly int RecordedOffset = (int)Marshal.OffsetOf<WaveHdr>(nameof(WaveHdr.dwBytesRecorded));

    private readonly object _sync = new();

    // capture
    private IntPtr _hWaveIn;
    private AutoResetEvent? _captureEvent;
    private Thread? _captureThread;
    private volatile bool _capturing;
    private readonly List<IntPtr> _captureHeaders = [];
    private readonly List<IntPtr> _unmanaged = [];

    // playback
    private IntPtr _hWaveOut;
    private readonly List<IntPtr> _playHeaders = [];
    private readonly List<IntPtr> _playUnmanaged = [];

    public event Action<byte[]>? AudioCaptured;

    /// <summary>While muted, captured audio is discarded (the device stays open so unmuting is instant).</summary>
    public bool IsMuted { get; set; } = true;

    public bool IsCapturing => _capturing;

    /// <summary>Opens the default microphone. Returns an error message (for the user) or null on success.</summary>
    public string? StartCapture()
    {
        lock (_sync)
        {
            if (_capturing) return null;

            _captureEvent = new AutoResetEvent(false);
            var fmt = Format();
            int rc = waveInOpen(out _hWaveIn, WaveMapper, ref fmt, _captureEvent.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CallbackEvent);
            if (rc != 0)
            {
                _hWaveIn = IntPtr.Zero;
                _captureEvent.Dispose();
                _captureEvent = null;
                return rc switch
                {
                    2 or 6 => "No microphone found.",                 // MMSYSERR_BADDEVICEID / NODRIVER
                    4 => "The microphone is being used by another app.", // MMSYSERR_ALLOCATED
                    _ => $"Microphone unavailable (error {rc}). Check Windows Settings → Privacy & security → Microphone → allow desktop apps."
                };
            }

            for (int i = 0; i < CaptureBufferCount; i++)
            {
                var data = Marshal.AllocHGlobal(CaptureChunkBytes);
                var hdr = Marshal.AllocHGlobal(HdrSize);
                _unmanaged.Add(data);
                _unmanaged.Add(hdr);
                Marshal.StructureToPtr(new WaveHdr { lpData = data, dwBufferLength = CaptureChunkBytes }, hdr, false);
                waveInPrepareHeader(_hWaveIn, hdr, HdrSize);
                waveInAddBuffer(_hWaveIn, hdr, HdrSize);
                _captureHeaders.Add(hdr);
            }

            _capturing = true;
            _captureThread = new Thread(CaptureLoop) { IsBackground = true, Name = "MyRemote mic", Priority = ThreadPriority.AboveNormal };
            _captureThread.Start();
            waveInStart(_hWaveIn);
            return null;
        }
    }

    private void CaptureLoop()
    {
        var evt = _captureEvent;
        while (_capturing && evt is not null)
        {
            evt.WaitOne(200);
            foreach (var hdr in _captureHeaders.ToArray())
            {
                if (!_capturing) break;
                if ((Marshal.ReadInt32(hdr, FlagsOffset) & WhdrDone) == 0) continue;

                int recorded = Marshal.ReadInt32(hdr, RecordedOffset);
                if (recorded > 0 && !IsMuted)
                {
                    var bytes = new byte[recorded];
                    Marshal.Copy(Marshal.ReadIntPtr(hdr), bytes, 0, recorded);
                    try { AudioCaptured?.Invoke(bytes); } catch { /* a send failure must not kill the mic thread */ }
                }

                // Give the buffer back to the driver (we are on our own thread, not in a driver callback).
                Marshal.WriteInt32(hdr, FlagsOffset, Marshal.ReadInt32(hdr, FlagsOffset) & ~WhdrDone);
                Marshal.WriteInt32(hdr, RecordedOffset, 0);
                lock (_sync)
                {
                    if (_capturing && _hWaveIn != IntPtr.Zero) waveInAddBuffer(_hWaveIn, hdr, HdrSize);
                }
            }
        }
    }

    public void StopCapture()
    {
        Thread? thread;
        lock (_sync)
        {
            if (!_capturing) return;
            _capturing = false;
            thread = _captureThread;
            _captureThread = null;
        }

        _captureEvent?.Set();
        thread?.Join(1000);

        lock (_sync)
        {
            if (_hWaveIn != IntPtr.Zero)
            {
                waveInStop(_hWaveIn);
                waveInReset(_hWaveIn);
                foreach (var hdr in _captureHeaders) waveInUnprepareHeader(_hWaveIn, hdr, HdrSize);
                waveInClose(_hWaveIn);
                _hWaveIn = IntPtr.Zero;
            }
            _captureHeaders.Clear();
            foreach (var p in _unmanaged) Marshal.FreeHGlobal(p);
            _unmanaged.Clear();
            _captureEvent?.Dispose();
            _captureEvent = null;
        }
    }

    /// <summary>Opens the default speakers (idempotent).</summary>
    public void StartPlayback()
    {
        lock (_sync)
        {
            if (_hWaveOut != IntPtr.Zero) return;
            var fmt = Format();
            if (waveOutOpen(out _hWaveOut, WaveMapper, ref fmt, IntPtr.Zero, IntPtr.Zero, CallbackNull) != 0)
            {
                _hWaveOut = IntPtr.Zero;
                return;
            }

            for (int i = 0; i < PlaybackSlotCount; i++)
            {
                var data = Marshal.AllocHGlobal(PlaybackSlotBytes);
                var hdr = Marshal.AllocHGlobal(HdrSize);
                _playUnmanaged.Add(data);
                _playUnmanaged.Add(hdr);
                Marshal.StructureToPtr(new WaveHdr { lpData = data, dwBufferLength = PlaybackSlotBytes, dwFlags = WhdrDone }, hdr, false);
                _playHeaders.Add(hdr);
            }
        }
    }

    /// <summary>Queues received PCM. If every slot is still playing (network burst), the packet is dropped.</summary>
    public void PlayAudio(byte[] pcm)
    {
        if (pcm.Length == 0) return;
        lock (_sync)
        {
            if (_hWaveOut == IntPtr.Zero) return;
            int length = Math.Min(pcm.Length, PlaybackSlotBytes) & ~1;
            foreach (var hdr in _playHeaders)
            {
                int flags = Marshal.ReadInt32(hdr, FlagsOffset);
                if ((flags & WhdrDone) == 0) continue; // still queued

                if ((flags & WhdrPrepared) != 0) waveOutUnprepareHeader(_hWaveOut, hdr, HdrSize);
                var data = Marshal.ReadIntPtr(hdr);
                Marshal.Copy(pcm, 0, data, length);
                Marshal.StructureToPtr(new WaveHdr { lpData = data, dwBufferLength = length }, hdr, false);
                waveOutPrepareHeader(_hWaveOut, hdr, HdrSize);
                waveOutWrite(_hWaveOut, hdr, HdrSize);
                return;
            }
        }
    }

    public void StopPlayback()
    {
        lock (_sync)
        {
            if (_hWaveOut != IntPtr.Zero)
            {
                waveOutReset(_hWaveOut);
                foreach (var hdr in _playHeaders)
                {
                    if ((Marshal.ReadInt32(hdr, FlagsOffset) & WhdrPrepared) != 0) waveOutUnprepareHeader(_hWaveOut, hdr, HdrSize);
                }
                waveOutClose(_hWaveOut);
                _hWaveOut = IntPtr.Zero;
            }
            _playHeaders.Clear();
            foreach (var p in _playUnmanaged) Marshal.FreeHGlobal(p);
            _playUnmanaged.Clear();
        }
    }

    public void Stop()
    {
        StopCapture();
        StopPlayback();
    }

    public void Dispose() => Stop();

    private static WaveFormatEx Format() => new()
    {
        wFormatTag = 1,
        nChannels = 1,
        nSamplesPerSec = SampleRate,
        nAvgBytesPerSec = SampleRate * BytesPerFrame,
        nBlockAlign = BytesPerFrame,
        wBitsPerSample = 16,
        cbSize = 0
    };

    [DllImport("winmm.dll")] private static extern int waveInOpen(out IntPtr phwi, int uDeviceID, ref WaveFormatEx pwfx, IntPtr dwCallback, IntPtr dwInstance, int fdwOpen);
    [DllImport("winmm.dll")] private static extern int waveInPrepareHeader(IntPtr hwi, IntPtr pwh, int cbwh);
    [DllImport("winmm.dll")] private static extern int waveInUnprepareHeader(IntPtr hwi, IntPtr pwh, int cbwh);
    [DllImport("winmm.dll")] private static extern int waveInAddBuffer(IntPtr hwi, IntPtr pwh, int cbwh);
    [DllImport("winmm.dll")] private static extern int waveInStart(IntPtr hwi);
    [DllImport("winmm.dll")] private static extern int waveInStop(IntPtr hwi);
    [DllImport("winmm.dll")] private static extern int waveInReset(IntPtr hwi);
    [DllImport("winmm.dll")] private static extern int waveInClose(IntPtr hwi);
    [DllImport("winmm.dll")] private static extern int waveOutOpen(out IntPtr phwo, int uDeviceID, ref WaveFormatEx pwfx, IntPtr dwCallback, IntPtr dwInstance, int fdwOpen);
    [DllImport("winmm.dll")] private static extern int waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, int cbwh);
    [DllImport("winmm.dll")] private static extern int waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, int cbwh);
    [DllImport("winmm.dll")] private static extern int waveOutWrite(IntPtr hwo, IntPtr pwh, int cbwh);
    [DllImport("winmm.dll")] private static extern int waveOutReset(IntPtr hwo);
    [DllImport("winmm.dll")] private static extern int waveOutClose(IntPtr hwo);

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormatEx
    {
        public short wFormatTag;
        public short nChannels;
        public int nSamplesPerSec;
        public int nAvgBytesPerSec;
        public short nBlockAlign;
        public short wBitsPerSample;
        public short cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public IntPtr lpData;
        public int dwBufferLength;
        public int dwBytesRecorded;
        public IntPtr dwUser;
        public int dwFlags;
        public int dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }
}
