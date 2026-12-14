namespace LocalDocumentOcr.Ocr;

/// <summary>Unicode script classification for the scripts this library cares about.</summary>
internal static class Scripts
{
    public static string Of(int cp) => cp switch
    {
        >= 0x0900 and <= 0x097F => "Devanagari",
        >= 0xA8E0 and <= 0xA8FF => "Devanagari",
        >= 0x0980 and <= 0x09FF => "Bengali",
        >= 0x0A00 and <= 0x0A7F => "Gurmukhi",
        >= 0x0A80 and <= 0x0AFF => "Gujarati",
        >= 0x0B00 and <= 0x0B7F => "Odia",
        >= 0x0B80 and <= 0x0BFF => "Tamil",
        >= 0x0C00 and <= 0x0C7F => "Telugu",
        >= 0x0C80 and <= 0x0CFF => "Kannada",
        >= 0x0D00 and <= 0x0D7F => "Malayalam",
        >= 'A' and <= 'Z' or >= 'a' and <= 'z' => "Latin",
        >= 0x00C0 and <= 0x024F => "Latin",
        >= 0x2E80 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or >= 0xFF00 and <= 0xFFEF => "CJK",
        >= 0xAC00 and <= 0xD7AF or >= 0x1100 and <= 0x11FF => "Hangul",
        >= 0x0600 and <= 0x06FF => "Arabic",
        >= 0x0E00 and <= 0x0E7F => "Thai",
        >= 0x0370 and <= 0x03FF => "Greek",
        >= 0x0400 and <= 0x04FF => "Cyrillic",
        // Digits, punctuation, symbols, ZWJ/ZWNJ, danda (U+0964/0965 are inside Devanagari above).
        _ => "Common",
    };

    /// <summary>Most frequent non-Common script, or "Common" for digits/punctuation-only text.</summary>
    public static string Dominant(string text)
    {
        if (string.IsNullOrEmpty(text)) return "Common";
        var counts = new Dictionary<string, int>();
        foreach (var r in text.EnumerateRunes())
        {
            var s = Of(r.Value);
            if (s == "Common") continue;
            counts[s] = counts.GetValueOrDefault(s) + 1;
        }
        return counts.Count == 0 ? "Common" : counts.MaxBy(kv => kv.Value).Key;
    }

    public static bool IsIndic(string script) => script is "Devanagari" or "Bengali" or "Gurmukhi" or "Gujarati"
        or "Odia" or "Tamil" or "Telugu" or "Kannada" or "Malayalam";
}
