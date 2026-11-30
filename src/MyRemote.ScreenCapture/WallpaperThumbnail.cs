using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MyRemote.ScreenCapture;

/// <summary>
/// Small JPEG of this PC's desktop wallpaper (or its solid desktop colour), used as the device's picture in the
/// technician's lists. Deliberately the wallpaper, not a screenshot, so no open documents are ever included.
/// </summary>
public static class WallpaperThumbnail
{
    public const int Width = 320;
    public const int Height = 180;
    public const int MaxBytes = 128 * 1024;

    private const uint SpiGetDeskWallpaper = 0x0073;
    private const int ColorDesktop = 1;

    public static byte[]? CreateJpeg()
    {
        try
        {
            var source = LoadWallpaper() ?? SolidDesktopColour();
            var jpeg = Encode(source, 75);
            return jpeg.Length <= MaxBytes ? jpeg : Encode(source, 45);
        }
        catch
        {
            return null; // a picture is nice-to-have, never a reason to fail a session
        }
    }

    private static BitmapSource? LoadWallpaper()
    {
        var sb = new StringBuilder(520);
        if (!SystemParametersInfoW(SpiGetDeskWallpaper, (uint)sb.Capacity, sb, 0)) return null;
        var path = sb.ToString();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;

        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.IgnoreImageCache;
        bmp.DecodePixelWidth = Width * 2;
        bmp.UriSource = new Uri(path, UriKind.Absolute);
        bmp.EndInit();
        bmp.Freeze();
        return CropToFill(bmp);
    }

    /// <summary>Scales and centre-crops to 16:9 like a desktop "Fill" wallpaper.</summary>
    private static BitmapSource CropToFill(BitmapSource src)
    {
        double scale = Math.Max((double)Width / src.PixelWidth, (double)Height / src.PixelHeight);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            double w = src.PixelWidth * scale, h = src.PixelHeight * scale;
            dc.DrawImage(src, new Rect((Width - w) / 2, (Height - h) / 2, w, h));
        }
        var target = new RenderTargetBitmap(Width, Height, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        target.Freeze();
        return target;
    }

    private static BitmapSource SolidDesktopColour()
    {
        uint c = GetSysColor(ColorDesktop);
        var colour = Color.FromRgb((byte)(c & 0xFF), (byte)((c >> 8) & 0xFF), (byte)((c >> 16) & 0xFF));
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(colour), null, new Rect(0, 0, Width, Height));
        }
        var target = new RenderTargetBitmap(Width, Height, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        target.Freeze();
        return target;
    }

    private static byte[] Encode(BitmapSource source, int quality)
    {
        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, StringBuilder pvParam, uint fWinIni);

    [DllImport("user32.dll")]
    private static extern uint GetSysColor(int nIndex);
}
