using System.Globalization;
using System.Text;

namespace MyRemote.Security;

/// <summary>
/// Cleans untrusted text from remote peers before it is shown in UI (consent dialog, chat, titles).
/// Blocks spoofing tricks such as right-to-left overrides, invisible characters and huge strings.
/// </summary>
public static class InputSanitizer
{
    public const int MaxDisplayNameChars = 48;
    public const int MaxChatChars = 4000;

    public static string DisplayName(string? raw, string fallback)
    {
        var cleaned = Clean(raw, MaxDisplayNameChars, allowNewLines: false);
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    public static string ChatText(string? raw) => Clean(raw, MaxChatChars, allowNewLines: true);

    private static string Clean(string? raw, int maxChars, bool allowNewLines)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;

        var sb = new StringBuilder(Math.Min(raw.Length, maxChars));
        foreach (var rune in raw.EnumerateRunes())
        {
            if (sb.Length >= maxChars) break;

            if (allowNewLines && rune.Value == '\n')
            {
                sb.Append('\n');
                continue;
            }

            var category = Rune.GetUnicodeCategory(rune);
            bool dangerous =
                category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
                    or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse
                    or UnicodeCategory.OtherNotAssigned;
            // Format covers bidi overrides (U+202A–U+202E, U+2066–U+2069), zero-width joiners, soft hyphen, BOM.
            if (dangerous)
            {
                continue;
            }

            sb.Append(rune.ToString());
        }

        return allowNewLines ? sb.ToString().Trim() : sb.ToString().Trim().Replace("  ", " ");
    }
}
