using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using MyRemote.ScreenCapture;

namespace MyRemote.Desktop.Services;

/// <summary>
/// Wallpaper pictures of remote PCs, stored locally per Device ID (%LOCALAPPDATA%\MyRemote\thumbnails\XXX-XXX-XXX.jpg).
/// </summary>
public static partial class ThumbnailStore
{
    public static string Directory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyRemote", "thumbnails");

    public static string? PathFor(string? deviceId) =>
        deviceId is not null && DeviceIdRegex().IsMatch(deviceId) ? Path.Combine(Directory, deviceId + ".jpg") : null;

    /// <summary>Validates (real JPEG, small, sane size) and stores the picture. The file name comes only from a verified Device ID.</summary>
    public static bool TrySave(string deviceId, byte[] jpeg)
    {
        var path = PathFor(deviceId);
        if (path is null || jpeg.Length > WallpaperThumbnail.MaxBytes) return false;
        if (!JpegInfo.TryGetSize(jpeg, out int w, out int h) || w > 1024 || h > 1024) return false;

        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, jpeg);
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"^\d{3}-\d{3}-\d{3}$")]
    private static partial Regex DeviceIdRegex();
}

/// <summary>Binds a Device ID to its stored wallpaper picture (null when there is none yet).</summary>
public sealed class DeviceThumbnailConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var path = ThumbnailStore.PathFor(value as string);
        if (path is null || !File.Exists(path)) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;            // don't keep the file locked
            bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache; // pick up a newer picture
            bmp.DecodePixelWidth = 160;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
