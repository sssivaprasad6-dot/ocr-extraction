using System.Text.RegularExpressions;

namespace LocalDocumentOcr.Ocr;

/// <summary>
/// Deterministic corrections for systematic, verified recognizer quirks (measured on rendered test lines,
/// see local-test "synth"). Each rule is narrow so it cannot damage correct text.
/// </summary>
internal static class ScriptFixes
{
    // Kannada: the PP-OCRv4 model writes the repha (ರ್ before a consonant) as the look-alike digit ೯
    // after the syllable: "ಕನಾ೯ಟಕ" for "ಕರ್ನಾಟಕ". A real ೯ follows digits, never a consonant/vowel sign.
    private static readonly Regex KannadaRepha = new(@"([ಕ-ಹ])([ಾ-ೌ]?)೯", RegexOptions.Compiled);

    // Telugu: the PP-OCRv5 model reads the subscript ra-vattu (్ర), drawn left of its consonant, as "(" or "["
    // before it: "ఆం(ధ" for "ఆంధ్ర". Only rewritten when the bracket sits between Telugu letters.
    private static readonly Regex TeluguVattu = new(@"(?<=[ఀ-౿]|^|\s)[\(\[]([క-హ])(?![^\(\[]*[\)\]])", RegexOptions.Compiled);

    public static string Apply(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        // Malayalam: old-style chillu (consonant + virama + ZWJ) → atomic chillu letters (Unicode 5.1+),
        // so text from Tesseract and from other sources compares/searches equal.
        if (text.Contains('‍'))
        {
            text = text.Replace("ണ്‍", "ൺ").Replace("ന്‍", "ൻ")
                       .Replace("ര്‍", "ർ").Replace("ല്‍", "ൽ")
                       .Replace("ള്‍", "ൾ").Replace("ക്‍", "ൿ");
        }
        // Stray ZWNJ/ZWJ at the end of a word carry no meaning.
        text = Regex.Replace(text, "[‌‍]+(?=\\s|$)", "");

        if (text.AsSpan().IndexOfAnyInRange('ಀ', '೿') >= 0)
            text = KannadaRepha.Replace(text, "ರ್$1$2");
        if (text.AsSpan().IndexOfAnyInRange('ఀ', '౿') >= 0)
            text = TeluguVattu.Replace(text, "$1్ర");
        return text;
    }
}
