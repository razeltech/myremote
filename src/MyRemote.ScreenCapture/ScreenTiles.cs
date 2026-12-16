using System.Buffers.Binary;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MyRemote.ScreenCapture;

/// <summary>An uncompressed screen picture (32-bit BGR, top-down). The buffer is reused between captures.</summary>
public sealed class RawFrame
{
    public int Width { get; private set; }
    public int Height { get; private set; }
    public byte[] Pixels { get; private set; } = [];

    public void Resize(int width, int height)
    {
        if (width == Width && height == Height) return;
        Width = width;
        Height = height;
        Pixels = new byte[width * 4 * height];
    }
}

public readonly record struct TileRect(int X, int Y, int Width, int Height);

/// <summary>One changed part of the screen, still compressed.</summary>
public sealed record ScreenTile(TileRect Area, ReadOnlyMemory<byte> Jpeg);

public sealed record ScreenTileUpdate(int FrameWidth, int FrameHeight, bool StartsFresh, IReadOnlyList<ScreenTile> Tiles);

/// <summary>
/// Binary layout of a ScreenTiles message:
/// [u8 version][u8 flags: 1 = starts fresh][u16 width][u16 height][u16 count], then per tile
/// [u16 x][u16 y][u16 w][u16 h][i32 length][JPEG]. The JPEG has the size of the area, or half of it (rounded up) for a quick first view.
/// </summary>
public static class ScreenTileCodec
{
    private const byte Version = 1;
    private const int HeaderBytes = 8;
    private const int TileHeaderBytes = 12;
    public const int MaxTiles = 4096;

    public static byte[] Write(ScreenTileUpdate update)
    {
        var buffer = new byte[HeaderBytes + update.Tiles.Sum(t => TileHeaderBytes + t.Jpeg.Length)];
        buffer[0] = Version;
        buffer[1] = (byte)(update.StartsFresh ? 1 : 0);
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(2), (ushort)update.FrameWidth);
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(4), (ushort)update.FrameHeight);
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(6), (ushort)update.Tiles.Count);
        int o = HeaderBytes;
        foreach (var t in update.Tiles)
        {
            BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(o), (ushort)t.Area.X);
            BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(o + 2), (ushort)t.Area.Y);
            BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(o + 4), (ushort)t.Area.Width);
            BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(o + 6), (ushort)t.Area.Height);
            BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(o + 8), t.Jpeg.Length);
            t.Jpeg.Span.CopyTo(buffer.AsSpan(o + TileHeaderBytes));
            o += TileHeaderBytes + t.Jpeg.Length;
        }
        return buffer;
    }

    /// <summary>
    /// Reads a message from the other PC. Returns null unless every size is sane, every tile lies inside the frame and
    /// every JPEG has exactly the expected size (checked from its header, before any decoding).
    /// </summary>
    public static ScreenTileUpdate? Read(ReadOnlyMemory<byte> data)
    {
        var s = data.Span;
        if (s.Length < HeaderBytes || s[0] != Version) return null;
        int width = BinaryPrimitives.ReadUInt16BigEndian(s[2..]);
        int height = BinaryPrimitives.ReadUInt16BigEndian(s[4..]);
        int count = BinaryPrimitives.ReadUInt16BigEndian(s[6..]);
        if (width is 0 or > JpegInfo.MaxWidth || height is 0 or > JpegInfo.MaxHeight || count > MaxTiles) return null;

        var tiles = new List<ScreenTile>(count);
        long totalPixels = 0;
        int o = HeaderBytes;
        for (int i = 0; i < count; i++)
        {
            if (s.Length - o < TileHeaderBytes) return null;
            var area = new TileRect(
                BinaryPrimitives.ReadUInt16BigEndian(s[o..]), BinaryPrimitives.ReadUInt16BigEndian(s[(o + 2)..]),
                BinaryPrimitives.ReadUInt16BigEndian(s[(o + 4)..]), BinaryPrimitives.ReadUInt16BigEndian(s[(o + 6)..]));
            int length = BinaryPrimitives.ReadInt32BigEndian(s[(o + 8)..]);
            o += TileHeaderBytes;
            if (length <= 0 || length > s.Length - o) return null;
            if (area.Width == 0 || area.Height == 0 || area.X + area.Width > width || area.Y + area.Height > height) return null;
            totalPixels += (long)area.Width * area.Height;
            if (totalPixels > 2L * width * height) return null; // no honest update repaints the screen twice
            var jpeg = data.Slice(o, length);
            if (!JpegInfo.TryGetSize(jpeg.Span, out int jw, out int jh) || !(FullSize(area, jw, jh) || HalfSize(area, jw, jh))) return null;
            tiles.Add(new ScreenTile(area, jpeg));
            o += length;
        }
        return o == s.Length ? new ScreenTileUpdate(width, height, (s[1] & 1) != 0, tiles) : null;
    }

    private static bool FullSize(TileRect a, int w, int h) => w == a.Width && h == a.Height;
    private static bool HalfSize(TileRect a, int w, int h) => w == (a.Width + 1) / 2 && h == (a.Height + 1) / 2;

    /// <summary>Decodes one tile to 32-bit BGR pixels in the size of its area (any thread).</summary>
    public static byte[] Decode(ScreenTile tile)
    {
        using var ms = new MemoryStream(tile.Jpeg.ToArray());
        var frame = new JpegBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        int w = frame.PixelWidth, h = frame.PixelHeight;
        bool full = FullSize(tile.Area, w, h);
        if (!full && !HalfSize(tile.Area, w, h)) throw new InvalidDataException("Tile size mismatch.");
        BitmapSource source = frame.Format == PixelFormats.Bgr32 ? frame : new FormatConvertedBitmap(frame, PixelFormats.Bgr32, null, 0);
        var pixels = new byte[w * 4 * h];
        source.CopyPixels(pixels, w * 4, 0);
        return full ? pixels : Enlarge(pixels, w, h, tile.Area.Width, tile.Area.Height);
    }

    /// <summary>Doubles the size; every new pixel mixes its neighbours 9:3:3:1, so that text stays smooth.</summary>
    private static byte[] Enlarge(byte[] s, int sw, int sh, int w, int h)
    {
        var d = new byte[w * 4 * h];
        for (int y = 0; y < h; y++)
        {
            int y0 = y / 2, y1 = Math.Clamp((y & 1) == 0 ? y0 - 1 : y0 + 1, 0, sh - 1);
            for (int x = 0; x < w; x++)
            {
                int x0 = x / 2, x1 = Math.Clamp((x & 1) == 0 ? x0 - 1 : x0 + 1, 0, sw - 1);
                int a = (y0 * sw + x0) * 4, b = (y0 * sw + x1) * 4, c = (y1 * sw + x0) * 4, e = (y1 * sw + x1) * 4, o = (y * w + x) * 4;
                for (int i = 0; i < 3; i++) d[o + i] = (byte)((s[a + i] * 9 + s[b + i] * 3 + s[c + i] * 3 + s[e + i] + 8) >> 4);
            }
        }
        return d;
    }
}

/// <summary>
/// Finds the parts of the screen that changed and compresses only those. Parts that do not fit the byte budget stay
/// pending and are sent next time with their newest content. Once the screen is quiet, parts that were sent in lower
/// quality are repeated in high quality. Not thread-safe: one instance per streaming loop.
/// </summary>
public sealed class ScreenTileEncoder
{
    public const int Cell = 64;
    private const int MaxCellsWide = 8;
    private const int MaxCellsHigh = 4;
    /// <summary>Typical JPEG bytes per pixel of desktop content, to pick the quality before compressing.</summary>
    private const double TypicalBytesPerPixel = 0.14;
    private static readonly TimeSpan QuietBeforeSharpening = TimeSpan.FromMilliseconds(350);

    private byte[] _last = [];
    private int _width, _height, _cols, _rows, _scanFrom, _sharpenFrom;
    private bool[] _pending = [];
    private byte[] _sentQuality = [];
    private DateTime[] _changedAt = [];
    private bool _startFresh = true;

    /// <summary>Send everything again (other screen, or a new viewer).</summary>
    public void Reset() => _startFresh = true;

    /// <summary>Returns the next update, or null when nothing needs sending.</summary>
    public ScreenTileUpdate? Next(RawFrame frame, int quality, int sharpQuality, int budgetBytes, DateTime now)
    {
        bool fresh = _startFresh || frame.Width != _width || frame.Height != _height;
        if (fresh) Start(frame);
        int dirtyCells = Compare(frame, fresh, now);

        var tiles = new List<ScreenTile>();
        int used = 0;
        if (dirtyCells > 0)
        {
            double estimate = (double)dirtyCells * Cell * Cell * TypicalBytesPerPixel;
            bool half = estimate > budgetBytes * 4.0; // a large change on a slow link: first readable, then sharp
            int q = half ? Math.Min(quality, 45) : estimate > budgetBytes * 1.5 ? Math.Min(quality, 50) : quality;
            used = Send(_pending, ref _scanFrom, q, half, budgetBytes, tiles);
        }

        // Spare room goes to parts that were sent in lower quality and are quiet now, also while something else keeps moving.
        if (used < budgetBytes / 2)
        {
            var rough = new bool[_pending.Length];
            bool any = false;
            for (int i = 0; i < rough.Length; i++)
            {
                if (!_pending[i] && _sentQuality[i] < sharpQuality && now - _changedAt[i] >= QuietBeforeSharpening) rough[i] = any = true;
            }
            if (any) Send(rough, ref _sharpenFrom, sharpQuality, false, budgetBytes / 2 - used, tiles);
        }
        return tiles.Count == 0 ? null : new ScreenTileUpdate(_width, _height, fresh, tiles);
    }

    private int Send(bool[] wanted, ref int startRow, int quality, bool half, int budgetBytes, List<ScreenTile> tiles)
    {
        int used = 0;
        foreach (var block in Blocks(wanted, startRow % _rows))
        {
            var area = new TileRect(block.X * Cell, block.Y * Cell,
                Math.Min(block.Width * Cell, _width - block.X * Cell), Math.Min(block.Height * Cell, _height - block.Y * Cell));
            var jpeg = Encode(area, quality, half);
            tiles.Add(new ScreenTile(area, jpeg));
            for (int y = block.Y; y < block.Y + block.Height; y++)
            {
                for (int x = block.X; x < block.X + block.Width; x++)
                {
                    _pending[y * _cols + x] = false;
                    _sentQuality[y * _cols + x] = (byte)(half ? 1 : quality);
                }
            }
            used += jpeg.Length;
            if (used >= budgetBytes || tiles.Count >= ScreenTileCodec.MaxTiles)
            {
                startRow = block.Y; // continue here next time, so the lower part of the screen is not starved
                return used;
            }
        }
        startRow = 0;
        return used;
    }

    private void Start(RawFrame frame)
    {
        _startFresh = false;
        _width = frame.Width;
        _height = frame.Height;
        _cols = (_width + Cell - 1) / Cell;
        _rows = (_height + Cell - 1) / Cell;
        _last = new byte[frame.Pixels.Length];
        _pending = new bool[_cols * _rows];
        _sentQuality = new byte[_cols * _rows];
        _changedAt = new DateTime[_cols * _rows];
        _scanFrom = _sharpenFrom = 0;
    }

    private int Compare(RawFrame frame, bool everything, DateTime now)
    {
        int dirty = 0, stride = _width * 4;
        for (int cy = 0; cy < _rows; cy++)
        {
            int y0 = cy * Cell, y1 = Math.Min(y0 + Cell, _height);
            // Whole rows first: on a quiet screen this is all the work there is.
            if (!everything && frame.Pixels.AsSpan(y0 * stride, (y1 - y0) * stride).SequenceEqual(_last.AsSpan(y0 * stride, (y1 - y0) * stride)))
            {
                for (int cx = 0; cx < _cols; cx++) if (_pending[cy * _cols + cx]) dirty++;
                continue;
            }
            for (int cx = 0; cx < _cols; cx++)
            {
                int i = cy * _cols + cx, x0 = cx * Cell * 4, bytes = Math.Min(Cell * 4, stride - x0);
                bool changed = everything;
                for (int y = y0; y < y1 && !changed; y++)
                {
                    int p = y * stride + x0;
                    changed = !frame.Pixels.AsSpan(p, bytes).SequenceEqual(_last.AsSpan(p, bytes));
                }
                if (changed)
                {
                    _pending[i] = true;
                    _changedAt[i] = now;
                    for (int y = y0; y < y1; y++) frame.Pixels.AsSpan(y * stride + x0, bytes).CopyTo(_last.AsSpan(y * stride + x0));
                }
                if (_pending[i]) dirty++;
            }
        }
        return dirty;
    }

    /// <summary>Joins neighbouring cells into larger blocks (fewer JPEG headers), starting at a given row.</summary>
    private IEnumerable<TileRect> Blocks(bool[] wanted, int firstRow)
    {
        var left = (bool[])wanted.Clone();
        for (int n = 0; n < _rows; n++)
        {
            int y = (firstRow + n) % _rows;
            for (int x = 0; x < _cols; x++)
            {
                if (!left[y * _cols + x]) continue;
                int w = 1;
                while (w < MaxCellsWide && x + w < _cols && left[y * _cols + x + w]) w++;
                int h = 1;
                while (h < MaxCellsHigh && y + h < _rows && AllSet(left, x, y + h, w)) h++;
                for (int yy = y; yy < y + h; yy++) Array.Clear(left, yy * _cols + x, w);
                yield return new TileRect(x, y, w, h);
            }
        }
    }

    private bool AllSet(bool[] cells, int x, int y, int w)
    {
        for (int i = 0; i < w; i++) if (!cells[y * _cols + x + i]) return false;
        return true;
    }

    private byte[] Encode(TileRect a, int quality, bool half)
    {
        int w = half ? (a.Width + 1) / 2 : a.Width, h = half ? (a.Height + 1) / 2 : a.Height, stride = _width * 4;
        var crop = new byte[w * 4 * h];
        for (int y = 0; y < h; y++)
        {
            if (!half)
            {
                Buffer.BlockCopy(_last, (a.Y + y) * stride + a.X * 4, crop, y * w * 4, w * 4);
                continue;
            }
            int row = (a.Y + y * 2) * stride, below = y * 2 + 1 < a.Height ? row + stride : row;
            for (int x = 0; x < w; x++)
            {
                int p = (a.X + x * 2) * 4, right = x * 2 + 1 < a.Width ? p + 4 : p, o = (y * w + x) * 4;
                for (int i = 0; i < 3; i++) crop[o + i] = (byte)((_last[row + p + i] + _last[row + right + i] + _last[below + p + i] + _last[below + right + i] + 2) >> 2);
            }
        }
        var source = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, crop, w * 4);
        source.Freeze();
        var encoder = new JpegBitmapEncoder { QualityLevel = Math.Clamp(quality, 20, 95) };
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }
}
