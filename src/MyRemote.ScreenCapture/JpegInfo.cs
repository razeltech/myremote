namespace MyRemote.ScreenCapture;

/// <summary>
/// Reads a JPEG's dimensions from its header without decoding it, so the viewer can refuse "decompression bombs"
/// (a tiny file that claims a gigantic size) sent by a malicious host.
/// </summary>
public static class JpegInfo
{
    public const int MaxWidth = 8192;
    public const int MaxHeight = 8192;

    public static bool TryGetSize(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = height = 0;
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) return false; // SOI

        int i = 2;
        while (i + 4 <= data.Length)
        {
            if (data[i] != 0xFF) return false;
            byte marker = data[i + 1];
            if (marker == 0xFF) { i++; continue; }          // fill byte
            if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7)) { i += 2; continue; } // markers without length
            if (marker == 0xD9 || marker == 0xDA) return false; // EOI / SOS before a frame header

            int len = (data[i + 2] << 8) | data[i + 3];
            if (len < 2 || i + 2 + len > data.Length) return false;

            bool isSof = marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC;
            if (isSof)
            {
                if (len < 7) return false;
                height = (data[i + 5] << 8) | data[i + 6];
                width = (data[i + 7] << 8) | data[i + 8];
                return width > 0 && height > 0;
            }

            i += 2 + len;
        }

        return false;
    }

    public static bool IsAcceptableFrame(ReadOnlySpan<byte> data) =>
        TryGetSize(data, out int w, out int h) && w <= MaxWidth && h <= MaxHeight;
}
