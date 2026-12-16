using System.IO;
using System.Threading.Channels;
using System.Windows;
using Image = System.Windows.Controls.Image;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyRemote.ScreenCapture;

namespace MyRemote.Desktop.Services;

/// <summary>
/// Shows the changed parts of the remote screen. Parts are decoded in the background and copied into one picture, in
/// order; none is ever dropped, because it would stay wrong until that part changes again. When this PC cannot keep up,
/// the bounded queue slows the sender down instead of filling the memory.
/// </summary>
internal sealed class RemoteScreenPainter : IDisposable
{
    private readonly Image _target;
    private readonly Dispatcher _ui;
    private readonly Channel<ScreenTileUpdate> _queue = Channel.CreateBounded<ScreenTileUpdate>(new BoundedChannelOptions(32) { SingleReader = true });
    private readonly CancellationTokenSource _cts = new();
    private WriteableBitmap? _picture;

    public RemoteScreenPainter(Image target)
    {
        _target = target;
        _ui = target.Dispatcher;
        _ = Task.Run(PaintLoopAsync);
    }

    /// <summary>Called on the transport's thread. False when the data is not valid.</summary>
    public bool Enqueue(byte[] payload)
    {
        if (ScreenTileCodec.Read(payload) is not { } update) return false;
        if (_queue.Writer.TryWrite(update)) return true;
        try { _queue.Writer.WriteAsync(update, _cts.Token).AsTask().GetAwaiter().GetResult(); }
        catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException) { /* window closed */ }
        return true;
    }

    private async Task PaintLoopAsync()
    {
        try
        {
            await foreach (var update in _queue.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                var pixels = new byte[]?[update.Tiles.Count];
                Parallel.For(0, pixels.Length, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, i =>
                {
                    try { pixels[i] = ScreenTileCodec.Decode(update.Tiles[i]); }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException or ArgumentException or
                                                   OverflowException or System.Runtime.InteropServices.COMException) { /* damaged part */ }
                });
                await _ui.InvokeAsync(() => Paint(update, pixels), DispatcherPriority.Render, _cts.Token).Task.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { /* window closed */ }
    }

    private void Paint(ScreenTileUpdate update, byte[]?[] pixels)
    {
        if (_picture is null || _picture.PixelWidth != update.FrameWidth || _picture.PixelHeight != update.FrameHeight)
        {
            _picture = new WriteableBitmap(update.FrameWidth, update.FrameHeight, 96, 96, PixelFormats.Bgr32, null);
        }
        for (int i = 0; i < pixels.Length; i++)
        {
            if (pixels[i] is not { } p) continue;
            var a = update.Tiles[i].Area;
            _picture.WritePixels(new Int32Rect(a.X, a.Y, a.Width, a.Height), p, a.Width * 4, 0);
        }
        if (!ReferenceEquals(_target.Source, _picture)) _target.Source = _picture;
    }

    public void Dispose()
    {
        _queue.Writer.TryComplete();
        _cts.Cancel();
    }
}
