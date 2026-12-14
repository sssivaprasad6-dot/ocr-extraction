using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using DocumentFormat.OpenXml.Packaging;
using LocalDocumentOcr.Extractors;
using LocalDocumentOcr.Imaging;
using LocalDocumentOcr.Ocr;
using LocalDocumentOcr.Output;

namespace LocalDocumentOcr.Core;

/// <summary>
/// GetDocumentPlan: counts pages, finds which ones need OCR (no rendering, no OCR, so it is quick) and splits the
/// document into page ranges that each fit in one ExtractDocumentTextAsJson call.
///
/// Time estimates come from measurements on scanned Indian deeds on a 4-thread laptop (accurate ~8.5-12 s per
/// scanned page with language hints (dense Telugu pages ~13 s), fast ~5-7 s, auto-detect ~40 % slower). ODC hardware differs: pass the
/// measured value back as secondsPerOcrPage (durationMs / pagesProcessed of a real call) to calibrate.
/// The plan is advice; every call still stops safely on time and returns nextStartPage.
/// </summary>
internal static class DocumentPlanner
{
    private const double AccurateOcrSeconds = 12.0;
    private const double FastOcrSeconds = 7.0;
    private const double AutoDetectFactor = 1.4;
    private const double TextPageSeconds = 0.3;
    /// <summary>Model loading on the first call of a fresh instance.</summary>
    private const double ColdStartSeconds = 6.0;
    /// <summary>Plan each call to this share of the time budget, leaving room for slow pages.</summary>
    private const double BudgetUse = 0.75;

    internal sealed class Plan
    {
        public string Status { get; set; } = "success";
        public string? FileName { get; set; }
        public string? DetectedFormat { get; set; }
        public long SizeBytes { get; set; }
        public string? Sha256 { get; set; }
        public int? PageCount { get; set; }
        public int TextPages { get; set; }
        public int OcrPages { get; set; }
        /// <summary>Per page: "text" (read from the PDF text layer, fast) or "ocr".</summary>
        public List<string>? PageKinds { get; set; }
        public bool FitsOdcPayload { get; set; }
        public string? LanguageHints { get; set; }
        public string Mode { get; set; } = "accurate";
        public double SecondsPerOcrPage { get; set; }
        public double CallTimeBudgetSeconds { get; set; }
        public double EstimatedTotalSeconds { get; set; }
        public double EstimatedParallelSeconds { get; set; }
        public int CallCount { get; set; }
        public List<Call> SuggestedCalls { get; set; } = new();
        public List<string> Notes { get; set; } = new();
        public List<string> Warnings { get; set; } = new();
        public List<string> Errors { get; set; } = new();
    }

    internal sealed class Call
    {
        public int StartPage { get; set; }
        public int EndPage { get; set; }
        public int MaxPages { get; set; }
        public int OcrPages { get; set; }
        public double EstimatedSeconds { get; set; }
    }

    public static string Build(byte[]? bytes, string? nameOrMime, string? hints, string? mode, double? secondsPerOcrPage,
        TimeSpan budget, Func<string, bool> isAvailable)
    {
        var plan = new Plan { CallTimeBudgetSeconds = budget.TotalSeconds };
        try
        {
            if (bytes == null || bytes.Length == 0) throw new ExtractionException("EMPTY_INPUT", "No file content was provided.");
            plan.FileName = string.IsNullOrWhiteSpace(nameOrMime) || nameOrMime.Contains('/') && !nameOrMime.Contains('.')
                ? null : Path.GetFileName(nameOrMime.Trim());
            plan.SizeBytes = bytes.LongLength;
            plan.Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            plan.FitsOdcPayload = PayloadGuard.OutputBudget(bytes.LongLength) > 256 * 1024;
            if (!plan.FitsOdcPayload)
                plan.Warnings.Add($"INPUT_EXCEEDS_ODC_PAYLOAD: the file is {bytes.LongLength / 1024} KB; ODC can pass about " +
                                  $"{(PayloadGuard.OdcPayloadLimitBytes - 256 * 1024) * 3 / 4 / 1024} KB per call. Split or recompress it first.");

            var det = FormatDetector.Detect(bytes, nameOrMime);
            plan.DetectedFormat = FormatDetector.Name(det.Format);

            bool fast = string.Equals(mode?.Trim(), "fast", StringComparison.OrdinalIgnoreCase);
            plan.Mode = fast ? "fast" : "accurate";
            var lang = LanguagePlan.Parse(hints, isAvailable, fast);
            plan.LanguageHints = lang.IsAuto ? "auto" : string.Join(",", lang.RequestedHints);
            foreach (var u in lang.Unavailable) plan.Warnings.Add($"RECOGNIZER_UNAVAILABLE: no installed recognizer for '{u}'.");

            double ocr = secondsPerOcrPage is > 0 ? secondsPerOcrPage.Value
                : (fast ? FastOcrSeconds : AccurateOcrSeconds) * (lang.IsAuto ? AutoDetectFactor : 1.0);
            plan.SecondsPerOcrPage = Math.Round(ocr, 1);

            // Cost per page, in page order.
            List<bool> needsOcr;
            switch (det.Format)
            {
                case DocFormat.Pdf:
                    var warnings = new List<Issue>();
                    needsOcr = PdfExtractor.Survey(bytes, warnings).Select(k => k.NeedsOcr).ToList();
                    plan.Warnings.AddRange(warnings.Select(w => $"{w.Code}: {w.Message}"));
                    break;
                case DocFormat.Png or DocFormat.Jpeg or DocFormat.Webp or DocFormat.Tiff or DocFormat.Bmp or DocFormat.Gif:
                    needsOcr = Enumerable.Repeat(true, ImageLoader.CountFrames(bytes, det.Format)).ToList();
                    break;
                case DocFormat.Docx:
                    PlanDocx(plan, bytes, ocr);
                    return ResultJson.Serialize(plan);
                case DocFormat.Txt:
                    int pages = Encoding.UTF8.GetString(bytes).Count(c => c == '\f') + 1;
                    needsOcr = Enumerable.Repeat(false, pages).ToList();
                    break;
                default:
                    throw Unsupported.For(det.Format);
            }

            plan.PageCount = needsOcr.Count;
            plan.OcrPages = needsOcr.Count(x => x);
            plan.TextPages = needsOcr.Count - plan.OcrPages;
            plan.PageKinds = needsOcr.Select(x => x ? "ocr" : "text").ToList();
            Chunk(plan, needsOcr.Select(x => x ? ocr : TextPageSeconds).ToList(), needsOcr, budget.TotalSeconds * BudgetUse);
            AddNotes(plan, lang.IsAuto, fast);
        }
        catch (ExtractionException ex) { plan.Errors.Add($"{ex.Code}: {ex.Message}"); }
        catch (Exception ex) { plan.Errors.Add($"INVALID_FILE: {ex.Message}"); }

        if (plan.Errors.Count > 0) { plan.Status = "failed"; plan.SuggestedCalls.Clear(); plan.CallCount = 0; }
        return ResultJson.Serialize(plan);
    }

    /// <summary>Greedy split: consecutive pages until the next one would exceed the per-call target.</summary>
    private static void Chunk(Plan plan, List<double> cost, List<bool> needsOcr, double target)
    {
        Call? cur = null;
        for (int i = 0; i < cost.Count; i++)
        {
            double extra = plan.SuggestedCalls.Count == 0 && cur == null ? ColdStartSeconds : 0;
            if (cur != null && cur.EstimatedSeconds + cost[i] > target)
            {
                plan.SuggestedCalls.Add(cur);
                cur = null;
            }
            cur ??= new Call { StartPage = i + 1, EstimatedSeconds = extra };
            cur.EndPage = i + 1;
            cur.EstimatedSeconds += cost[i];
            if (needsOcr[i]) cur.OcrPages++;
        }
        if (cur != null) plan.SuggestedCalls.Add(cur);
        foreach (var c in plan.SuggestedCalls)
        {
            c.MaxPages = c.EndPage - c.StartPage + 1;
            c.EstimatedSeconds = Math.Round(c.EstimatedSeconds, 1);
        }
        plan.CallCount = plan.SuggestedCalls.Count;
        plan.EstimatedTotalSeconds = Math.Round(plan.SuggestedCalls.Sum(c => c.EstimatedSeconds), 0);
        // In parallel every call may land on a fresh instance and pay the model load.
        plan.EstimatedParallelSeconds = Math.Round(plan.SuggestedCalls.Count == 0 ? 0
            : plan.SuggestedCalls.Max(c => c.EstimatedSeconds + (c.StartPage == 1 ? 0 : ColdStartSeconds)), 0);
    }

    /// <summary>Word files are read from their structure (no page rendering); only embedded images are OCR'd.</summary>
    private static void PlanDocx(Plan plan, byte[] bytes, double ocr)
    {
        int images;
        try
        {
            using var doc = WordprocessingDocument.Open(new MemoryStream(bytes), false);
            images = doc.MainDocumentPart?.ImageParts.Count() ?? 0;
        }
        catch (Exception ex) when (ex is InvalidDataException or OpenXmlPackageException or FileFormatException)
        {
            throw new ExtractionException("DOCX_INVALID", $"The Word document could not be opened: {ex.Message}");
        }
        plan.OcrPages = images;
        double seconds = ColdStartSeconds + 2 + images * ocr * 0.5;
        plan.SuggestedCalls.Add(new Call { StartPage = 1, EndPage = 0, MaxPages = 0, OcrPages = images, EstimatedSeconds = Math.Round(seconds, 1) });
        plan.CallCount = 1;
        plan.EstimatedTotalSeconds = plan.EstimatedParallelSeconds = Math.Round(seconds, 0);
        plan.Notes.Add("Word documents have no fixed pages until rendered: make one call with startPage 1 and no maxPages " +
                       "(endPage/maxPages 0 = until the end), then follow nextStartPage if it is returned.");
        if (images > 0) plan.Notes.Add($"{images} embedded image(s) will be OCR'd.");
    }

    private static void AddNotes(Plan plan, bool auto, bool fast)
    {
        if (plan.CallCount > 1)
            plan.Notes.Add($"Call ExtractDocumentTextAsJson once per suggestedCalls entry with its startPage and maxPages. " +
                           $"The calls are independent: run them in parallel to finish in about {plan.EstimatedParallelSeconds} s " +
                           $"instead of {plan.EstimatedTotalSeconds} s one after another.");
        plan.Notes.Add("Each call returns nextStartPage = endPage + 1 when its range is done: ignore it when running the " +
                       "suggested calls. Only if nextStartPage is inside the call's own range (machine slower than estimated) " +
                       "call again from that page up to the same endPage.");
        if (auto && plan.OcrPages > 0)
            plan.Notes.Add("No languageHints: auto-detection is ~40 % slower. Pass e.g. 'te,en', 'ta,en' or 'mr,en' if you know the language.");
        if (!fast && plan.OcrPages > 0)
            plan.Notes.Add("mode='fast' is ~40 % faster on scanned deeds with nearly the same text.");
        plan.Notes.Add("Estimates assume a measured laptop CPU. After a real call, pass durationMs / pagesProcessed / 1000 " +
                       "as secondsPerOcrPage to calibrate for ODC.");
    }
}
