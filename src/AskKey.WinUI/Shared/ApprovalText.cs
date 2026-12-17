using System.Globalization;
using System.Text;

namespace AskKeyApp;

internal static class ApprovalText
{
    internal const int RequesterByteCap = 64;

    public static string? Declared(string? text, int cap = RequesterByteCap)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var escaped = Escape(text.Trim());
        if (Encoding.UTF8.GetByteCount(escaped) <= cap) return escaped;
        var fitted = new StringBuilder();
        var bytes = 0;
        foreach (var rune in escaped.EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > cap - 3) break;
            fitted.Append(rune.ToString());
            bytes += rune.Utf8SequenceLength;
        }
        return fitted.Append('…').ToString();
    }

    public static string Escape(string text, bool instructions = false)
    {
        var result = new StringBuilder();
        Span<byte> bytes = stackalloc byte[4];
        foreach (var rune in text.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            var escaped = category is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                || rune.Value is '"' or '“' or '”' or '„' or '‟' or '″' or '‶' or '❝' or '❞'
                    or '〝' or '〞' or '〟' or '＂' or '\\'
                    or 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or 0x3164 or 0xFFA0
                    or >= 0x180B and <= 0x180D or >= 0xFE00 and <= 0xFE0D
                    or >= 0xFFF0 and <= 0xFFF8 or >= 0xE0000 and <= 0xE0FFF
                || Rune.IsWhiteSpace(rune) && rune.Value != ' ';
            if (instructions && rune.Value is '\n' or '\t') escaped = false;
            if (!escaped) { result.Append(rune.ToString()); continue; }
            var length = rune.EncodeToUtf8(bytes);
            for (var index = 0; index < length; index++) result.Append($"\\x{bytes[index]:x2}");
        }
        return result.ToString();
    }
}
