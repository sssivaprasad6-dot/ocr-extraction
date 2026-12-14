using OutSystems.ExternalLibraries.SDK;

namespace LocalDocumentOcr;

/// <summary>
/// ODC contract. Every method here becomes a server action in ODC.
/// All work is done in-process with bundled models: no network calls are made.
/// </summary>
[OSInterface(
    Name = "LocalDocumentOcr",
    Description = "Extracts text page by page from PDFs (digital and scanned), images (PNG, JPEG, WEBP, TIFF, BMP, GIF) " +
                  "and Word documents, with OCR for English and Indian scripts, and returns page-wise JSON. " +
                  "Runs fully locally with bundled ONNX/Tesseract models; no external APIs.")]
public interface IDocumentOcr
{
    [OSAction(
        Description = "Extracts text from a document page by page and returns a JSON string (schemaVersion 1.0). " +
                      "Never throws for bad input: problems are reported in the JSON 'status' and 'errors' fields.",
        ReturnName = "ResultJson",
        ReturnDescription = "Page-wise JSON (or compact agent JSON when outputFormat='agent').")]
    string ExtractDocumentTextAsJson(
        [OSParameter(Description = "The file content. ODC limits inputs+outputs of one call to about 5.5 MB.",
                     DataType = OSDataType.BinaryData)]
        byte[] fileBytes,
        [OSParameter(Description = "File name (e.g. 'deed.pdf'), extension ('.pdf' or 'pdf') or MIME type " +
                                   "('application/pdf'). Optional: the format is detected from the bytes first.")]
        string? fileNameOrMimeType = null,
        [OSParameter(Description = "Comma-separated language hints, e.g. 'hi,en' or 'ta,en'. Codes: en, hi, mr, ne, sa, " +
                                   "ta, te, kn, ml, bn, as, gu, pa, or. Empty or 'auto' = English + Devanagari first, " +
                                   "then the other installed scripts for low-confidence lines.")]
        string? languageHints = null,
        [OSParameter(Description = "1-based first page to process (default 1). Use with nextStartPage from a previous " +
                                   "result to process long documents across several calls.")]
        int? startPage = null,
        [OSParameter(Description = "Maximum number of pages to process in this call (default: as many as fit in the time budget).")]
        int? maxPages = null,
        [OSParameter(Description = "Include per-line bounding boxes and per-segment details (default true). " +
                                   "Set false to keep the JSON small.")]
        bool? includeLineDetails = null,
        [OSParameter(Description = "'accurate' (default) or 'fast'. Fast uses a much smaller English recognizer " +
                                   "(~7x faster on Latin text, weaker on handwriting/small print) and renders scans at 150 dpi.")]
        string? mode = null,
        [OSParameter(Description = "'json' (default): full page-wise JSON. 'agent': compact JSON for an AI agent - " +
                                   "{status, pageCount, startPage, endPage, nextStartPage, text, warnings, errors} where text is " +
                                   "the clean page text with '--- Page N ---' markers; seal/signature/artwork noise is removed.")]
        string? outputFormat = null);

    [OSAction(
        Description = "Plans the extraction of a document before calling ExtractDocumentTextAsJson: counts pages, finds " +
                      "which pages need OCR (no OCR is run, so it is quick) and splits the document into page ranges that " +
                      "each fit in one call. Returns JSON with pageCount, pageKinds, suggestedCalls[{startPage, endPage, " +
                      "maxPages, estimatedSeconds}], estimatedTotalSeconds, estimatedParallelSeconds and notes.",
        ReturnName = "PlanJson")]
    string GetDocumentPlan(
        [OSParameter(Description = "The file content (same as for ExtractDocumentTextAsJson).", DataType = OSDataType.BinaryData)]
        byte[] fileBytes,
        [OSParameter(Description = "File name, extension or MIME type (optional hint).")]
        string? fileNameOrMimeType = null,
        [OSParameter(Description = "The language hints you will pass to ExtractDocumentTextAsJson (auto-detect is slower).")]
        string? languageHints = null,
        [OSParameter(Description = "The mode you will use: 'accurate' (default) or 'fast'.")]
        string? mode = null,
        [OSParameter(Description = "Optional calibration: measured seconds per OCR page on your ODC tenant " +
                                   "(durationMs / pagesProcessed / 1000 from a previous call). Default: built-in estimate.")]
        decimal? secondsPerOcrPage = null);

    [OSAction(
        Description = "Returns JSON describing the installed models, supported scripts and runtime limits. " +
                      "Use it to verify the deployment.",
        ReturnName = "EngineInfoJson")]
    string GetEngineInfo();
}
