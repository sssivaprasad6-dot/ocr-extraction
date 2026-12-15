namespace LocalDocumentOcr.Core;

/// <summary>
/// Turns user language hints into an ordered list of recognizer ids.
/// Primary recognizers run on every text line; fallback recognizers only run on lines
/// whose best primary confidence is low (keeps CPU time within the ODC 95 s limit).
/// </summary>
internal sealed class LanguagePlan
{
    public IReadOnlyList<string> RequestedHints { get; }
    public IReadOnlyList<string> Primary { get; }
    public IReadOnlyList<string> Fallback { get; }
    public IReadOnlyList<string> UnknownHints { get; }
    public bool IsAuto { get; }

    private LanguagePlan(IReadOnlyList<string> hints, IReadOnlyList<string> primary, IReadOnlyList<string> fallback,
        IReadOnlyList<string> unknown, bool auto)
    {
        RequestedHints = hints; Primary = primary; Fallback = fallback; UnknownHints = unknown; IsAuto = auto;
    }

    /// <summary>language code -> recognizer id (see models/manifest.json)</summary>
    public static readonly IReadOnlyDictionary<string, string> LanguageToRecognizer =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["en"] = "latin", ["eng"] = "latin", ["english"] = "latin",
            ["hi"] = "devanagari", ["hin"] = "devanagari", ["hindi"] = "devanagari",
            ["mr"] = "devanagari", ["mar"] = "devanagari", ["marathi"] = "devanagari",
            ["ne"] = "devanagari", ["sa"] = "devanagari", ["kok"] = "devanagari", ["mai"] = "devanagari",
            ["bho"] = "devanagari", ["devanagari"] = "devanagari",
            ["ta"] = "tamil", ["tam"] = "tamil", ["tamil"] = "tamil",
            ["te"] = "telugu", ["tel"] = "telugu", ["telugu"] = "telugu",
            ["kn"] = "kannada", ["kan"] = "kannada", ["kannada"] = "kannada",
            ["ml"] = "malayalam", ["mal"] = "malayalam", ["malayalam"] = "malayalam",
            ["bn"] = "bengali", ["ben"] = "bengali", ["bengali"] = "bengali", ["bangla"] = "bengali",
            ["as"] = "assamese", ["asm"] = "assamese", ["assamese"] = "assamese",
            ["gu"] = "gujarati", ["guj"] = "gujarati", ["gujarati"] = "gujarati",
            ["pa"] = "gurmukhi", ["pan"] = "gurmukhi", ["punjabi"] = "gurmukhi", ["gurmukhi"] = "gurmukhi",
            ["or"] = "odia", ["ori"] = "odia", ["od"] = "odia", ["odia"] = "odia", ["oriya"] = "odia",
        };

    /// <summary>Order used for "auto": cheapest/most common first.</summary>
    private static readonly string[] AutoPrimary = { "latin", "devanagari" };
    private static readonly string[] AutoFallback =
        { "tamil", "telugu", "kannada", "bengali", "gujarati", "gurmukhi", "odia", "malayalam", "assamese" };

    /// <summary>Recognizer used for Latin/English text: "latin" (accurate) or "latin-fast".</summary>
    public string LatinId { get; private init; } = "latin";

    public static LanguagePlan Parse(string? hints, Func<string, bool> isAvailable, bool fast = false)
    {
        // Fast mode uses the tiny model; a package built without the accurate model falls back to it as well.
        string latinId = (fast || !isAvailable("latin")) && isAvailable("latin-fast") ? "latin-fast" : "latin";
        var tokens = (hints ?? "")
            .Split(new[] { ',', ';', ' ', '|', '+' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => t.ToLowerInvariant())
            .Distinct()
            .ToList();

        bool auto = tokens.Count == 0 || tokens.Contains("auto");
        var unknown = new List<string>();
        var primary = new List<string>();

        foreach (var t in tokens.Where(t => t != "auto"))
        {
            if (LanguageToRecognizer.TryGetValue(t, out var rec))
            {
                if (rec == "latin") rec = latinId;
                if (!primary.Contains(rec)) primary.Add(rec);
            }
            else unknown.Add(t);
        }

        // Indian documents virtually always mix English (numbers, names, labels) with the regional script,
        // so Latin is always kept as a candidate even when only e.g. "ta" was requested.
        if (!primary.Contains(latinId)) primary.Add(latinId);

        var fallback = new List<string>();
        if (auto)
        {
            foreach (var r in AutoPrimary)
            {
                var id = r == "latin" ? latinId : r;
                if (!primary.Contains(id)) primary.Add(id);
            }
            foreach (var r in AutoFallback) if (!primary.Contains(r)) fallback.Add(r);
        }

        return new LanguagePlan(
            tokens,
            primary.Where(isAvailable).ToList(),
            fallback.Where(isAvailable).ToList(),
            unknown,
            auto)
        {
            Unavailable = primary.Where(r => !isAvailable(r)).ToList(),
            LatinId = latinId,
        };
    }

    /// <summary>Requested recognizers whose models/native libraries are not installed.</summary>
    public IReadOnlyList<string> Unavailable { get; private init; } = Array.Empty<string>();
}
