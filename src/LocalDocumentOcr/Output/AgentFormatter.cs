using System.Text;

namespace LocalDocumentOcr.Output;

/// <summary>
/// outputFormat='agent': compact JSON whose <c>text</c> is ready to hand to an LLM agent.
/// <code>
/// { "status": "partial", "fileName": "deed.pdf", "pageCount": 10, "startPage": 1, "endPage": 6,
///   "nextStartPage": 7, "text": "--- Page 1 ---\n...\n\n--- Page 2 ---\n...", "warnings": [], "errors": [] }
/// </code>
/// No boxes, confidences or per-line data: those cost agent tokens without helping it read.
/// Pages with weak OCR are marked "(low OCR quality)" so the agent can treat values from them with care.
/// </summary>
internal static class AgentFormatter
{
    /// <summary>Below this mean confidence a page is flagged for the agent (handwriting, faint or damaged scans).</summary>
    private const double LowQuality = 0.75;

    /// <summary>Warnings the app or the agent can act on; the rest are diagnostics for the full JSON.</summary>
    private static readonly HashSet<string> RelevantWarnings = new(StringComparer.Ordinal)
    {
        "RECOGNIZER_UNAVAILABLE", "SCRIPT_AUTO_DETECTED", "INPUT_EXCEEDS_ODC_PAYLOAD", "UNKNOWN_LANGUAGE_HINT",
        "START_PAGE_OUT_OF_RANGE", "DOCX_NO_PAGE_INFO", "FORMAT_MISMATCH", "MODELS_MISSING", "PAGE_TEXT_TRUNCATED",
    };

    public static string Render(ExtractionResult r, long budgetBytes)
    {
        var pages = r.Pages.Select(p => (p.PageNumber, Block: Block(p))).ToList();
        int? next = r.Processing.NextStartPage;

        // Payload: drop trailing pages (they come back via nextStartPage) until the result fits.
        string json;
        while (true)
        {
            json = Serialize(r, pages, next);
            if (Encoding.UTF8.GetByteCount(json) * 1.05 <= budgetBytes || pages.Count <= 1) break;
            next = pages[^1].PageNumber;
            pages.RemoveAt(pages.Count - 1);
        }
        return json;
    }

    private static string Block(PageResult p)
    {
        var head = new StringBuilder($"--- Page {p.PageNumber}");
        if (p.Status is "skipped" or "error") head.Append(" (not read)");
        else if (string.IsNullOrWhiteSpace(p.Text)) head.Append(" (no text)");
        else if (p.Source != "pdf-text" && p.Stats.MeanConfidence is < LowQuality) head.Append(" (low OCR quality)");
        head.Append(" ---");
        return string.IsNullOrWhiteSpace(p.Text) ? head.ToString() : head + "\n" + p.Text.Trim();
    }

    private static string Serialize(ExtractionResult r, List<(int PageNumber, string Block)> pages, int? next)
    {
        bool cut = next != r.Processing.NextStartPage;
        var o = new
        {
            status = cut && r.Status == "success" ? "partial" : r.Status,
            fileName = r.Document.FileName,
            pageCount = r.Document.PageCount,
            startPage = pages.Count > 0 ? pages[0].PageNumber : r.Processing.StartPage,
            endPage = pages.Count > 0 ? pages[^1].PageNumber : r.Processing.EndPage,
            nextStartPage = next,
            text = string.Join("\n\n", pages.Select(p => p.Block)),
            warnings = r.Warnings.Where(w => RelevantWarnings.Contains(w.Code)).Select(w => $"{w.Code}: {w.Message}").ToList(),
            errors = r.Errors.Select(e => $"{e.Code}: {e.Message}").ToList(),
        };
        return ResultJson.Serialize(o);
    }
}
