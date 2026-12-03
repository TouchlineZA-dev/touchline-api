using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Touchline.Social.Core.Moderation;

/// <summary>Cleans up what people type and checks it before it is signed and stored.</summary>
public static partial class TextRules
{
    /// <summary>
    /// Normalises to Unicode NFC (so the same text always hashes the same), unifies line breaks, removes
    /// control and invisible formatting characters, trims, and collapses runs of blank lines to one.
    /// </summary>
    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var normalized = text.Normalize(NormalizationForm.FormC).Replace("\r\n", "\n").Replace('\r', '\n');
        var sb = new StringBuilder(normalized.Length);
        foreach (var ch in normalized)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (ch is '\n' or '\t' or '\u2028' or '\u2029')
            {
                // Unicode line and paragraph separators are line breaks too (so CleanLine turns them into spaces).
                sb.Append(ch == '\t' ? ' ' : '\n');
            }
            else if (category is UnicodeCategory.Control or UnicodeCategory.Format)
            {
                // Dropped: control characters and zero-width/bidi formatting (used to hide or spoof text).
            }
            else
            {
                sb.Append(ch);
            }
        }
        var cleaned = BlankLines().Replace(sb.ToString(), "\n\n");
        // Normalise again: dropping a format character can bring a base letter and a combining mark together
        // ("e" + ZWJ + U+0301), which must compose to the same NFC text an outside verifier would produce.
        return cleaned.Trim().Normalize(NormalizationForm.FormC);
    }

    /// <summary>A single line (titles, room names): any line break becomes a space.</summary>
    public static string CleanLine(string? text) => Spaces().Replace(Clean(text).Replace('\n', ' '), " ");

    /// <summary>
    /// Cuts text to at most <paramref name="maxLength"/> UTF-16 units without splitting a surrogate pair (half an emoji
    /// is invalid text that the database driver refuses).
    /// </summary>
    public static string Truncate(string text, int maxLength)
    {
        if (text.Length <= maxLength) return text;
        var cut = maxLength;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut];
    }

    /// <summary>Null when the cleaned text is acceptable, otherwise why not.</summary>
    public static string? Check(string cleaned, string field, int maxLength)
    {
        if (cleaned.Length == 0) return $"{field} can't be empty.";
        if (cleaned.Length > maxLength) return $"{field} can be at most {maxLength} characters (this is {cleaned.Length}).";
        return null;
    }

    [GeneratedRegex("\n{3,}")]
    private static partial Regex BlankLines();

    [GeneratedRegex(" {2,}")]
    private static partial Regex Spaces();
}
