using System.Diagnostics;
using System.Text.RegularExpressions;
using LocalDocumentOcr.Core;
using LocalDocumentOcr.Imaging;
using LocalDocumentOcr.Layout;
using LocalDocumentOcr.Ocr;
using LocalDocumentOcr.Output;
using PDFtoImage;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Exceptions;

namespace LocalDocumentOcr.Extractors;

/// <summary>
/// PDF pages are classified one by one, so mixed documents (digital pages + scanned annexures) work:
///  • pdf-text       – good Unicode text layer: words + positions from PdfPig, no OCR (fast, exact).
///  • ocr            – no text, a garbled layer, or a legacy non-Unicode Indic font (Kruti Dev, Shivaji…):
///                     page is rendered with PDFium and OCR'd.
///  • pdf-text+ocr   – a real text layer over a large scanned image (e.g. e-stamp text on a scanned deed):
///                     both are kept, OCR lines that duplicate text-layer words are dropped.
/// </summary>
internal static class PdfExtractor
{
    // Legacy 8-bit Indic fonts map Devanagari/Tamil glyphs onto Latin code points, so their "text" is junk
    // like "Hkkjr ljdkj". Very common in Indian government and registration documents.
    // Anchored at the start of the (subset-stripped) font name to avoid matching ordinary fonts.
    private static readonly Regex LegacyIndicFont = new(
        @"^(kruti|devlys|shivaji|shree[-_ ]?(dev|lipi|ptm|tam|tel)|walkman|chanakya|akruti|dv[-_ ]?tt|aps[-_ ]?dv|" +
        @"agra\b|baraha|nudi\b|amudham|bamini|tscii|tab[-_]|tam[-_]|vanavil|eenadu|ism[-_ ]?(dev|tam|tel|kan|mal|guj|ben))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private sealed record PageAnalysis(List<Fragment> Words, int Chars, float Garbled, bool LegacyFont,
        float Invisible, float ImageCoverage, float Width, float Height, int Rotation);

    /// <summary>How a page will be read. Shared by extraction and <see cref="Survey"/> so plans match what happens.</summary>
    internal readonly record struct PageKind(bool GoodText, bool ScannerLayer, bool Mixed)
    {
        /// <summary>True when the page goes through OCR (scan, scanner layer replaced, or mixed text + images).</summary>
        public bool NeedsOcr => !GoodText || ScannerLayer || Mixed;
    }

    private static PageKind Classify(PageAnalysis? a)
    {
        bool goodText = a != null && a.Chars >= 10 && a.Garbled < 0.2f && !a.LegacyFont;
        // Searchable scans carry an invisible OCR layer from the scanner. It is usually English-only and
        // drops Indic text, so it is re-OCR'd when time allows.
        bool scannerLayer = goodText && a!.Invisible >= 0.8f && a.ImageCoverage >= 0.5f;
        bool mixed = goodText && !scannerLayer && a!.ImageCoverage >= 0.3f && a.Chars < 1500;
        return new PageKind(goodText, scannerLayer, mixed);
    }

    /// <summary>
    /// Classifies every page without rendering or OCR (text-layer analysis only, typically well under a second
    /// per page). Used by GetDocumentPlan.
    /// </summary>
    internal static List<PageKind> Survey(byte[] bytes, List<Issue> warnings)
    {
        PdfDocument doc;
        try { doc = PdfDocument.Open(bytes, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true }); }
        catch (PdfDocumentEncryptedException)
        {
            throw new ExtractionException("PDF_ENCRYPTED", "The PDF is password-protected. Remove the password before extraction.");
        }
        catch (Exception ex) when (ex is not ExtractionException)
        {
            int n;
            try { n = Conversion.GetPageCount(bytes); }
            catch (Exception ex2) { throw new ExtractionException("PDF_CORRUPT", $"The PDF could not be opened: {ex.Message} / {ex2.Message}"); }
            warnings.Add(new Issue("PDF_TEXT_LAYER_UNREADABLE", "Text layer could not be parsed; every page will be OCR'd."));
            return Enumerable.Repeat(new PageKind(false, false, false), n).ToList();
        }
        using (doc)
        {
            var kinds = new List<PageKind>(doc.NumberOfPages);
            for (int p = 1; p <= doc.NumberOfPages; p++)
            {
                PageAnalysis? a = null;
                try { a = Analyze(doc.GetPage(p)); } catch { /* unreadable page: OCR */ }
                kinds.Add(Classify(a));
            }
            return kinds;
        }
    }

    public static void Extract(ExtractionContext ctx)
    {
        PdfDocument? doc = null;
        int pageCount;
        try
        {
            doc = PdfDocument.Open(ctx.Bytes, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });
            pageCount = doc.NumberOfPages;
        }
        catch (PdfDocumentEncryptedException)
        {
            throw new ExtractionException("PDF_ENCRYPTED", "The PDF is password-protected. Remove the password before extraction.");
        }
        catch (Exception ex) when (ex is not ExtractionException)
        {
            // PdfPig could not parse it; PDFium is more tolerant of broken files: render + OCR every page.
            doc?.Dispose();
            doc = null;
            try { pageCount = Conversion.GetPageCount(ctx.Bytes); }
            catch (Exception ex2)
            {
                throw new ExtractionException("PDF_CORRUPT", $"The PDF could not be opened: {ex.Message} / {ex2.Message}");
            }
            ctx.Warn("PDF_TEXT_LAYER_UNREADABLE", $"Text layer could not be parsed ({ex.Message}); all pages were OCR'd.");
        }

        using (doc)
        {
            ctx.Result.Document.PageCount = pageCount;
            foreach (var p in PageWindow.Pages(ctx, pageCount, TimeSpan.FromSeconds(3)))
            {
                var sw = Stopwatch.StartNew();
                PageResult? page;
                try { page = ExtractPage(ctx, doc, p); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    page = new PageResult { PageNumber = p, Status = "error", Source = "pdf" };
                    page.Warnings.Add(new Issue("PAGE_FAILED", ex.Message, p));
                }
                if (page == null) { PageWindow.StopBefore(ctx, p); break; }
                page.Stats.DurationMs = sw.ElapsedMilliseconds;
                if (page.Source.Contains("ocr")) ctx.RecordOcrPage(sw.Elapsed);
                ctx.Result.Pages.Add(page);
            }
        }
    }

    /// <summary>Returns null when the page needs OCR but there is no time left for it (caller stops there).</summary>
    private static PageResult? ExtractPage(ExtractionContext ctx, PdfDocument? doc, int p)
    {
        PageAnalysis? a = null;
        if (doc != null)
        {
            try { a = Analyze(doc.GetPage(p)); }
            catch (Exception ex) { ctx.Warn("PDF_PAGE_TEXT_FAILED", $"Text layer unreadable: {ex.Message}", p); }
        }

        var kind = Classify(a);
        bool goodText = kind.GoodText;
        bool ocrAvailable = ctx.Engine.DetectorAvailable;
        var notes = new List<Issue>();

        if (a is { LegacyFont: true }) notes.Add(new Issue("LEGACY_FONT_TEXT_IGNORED",
            "Text layer uses a legacy non-Unicode Indic font; the page was OCR'd instead.", p));
        else if (a != null && a.Chars >= 10 && a.Garbled >= 0.2f) notes.Add(new Issue("GARBLED_TEXT_LAYER_IGNORED",
            "Text layer has no usable Unicode mapping; the page was OCR'd instead.", p));

        // Searchable scans carry an invisible OCR layer from the scanner. It is usually English-only and
        // drops Indic text, so re-OCR it when we can; keep it otherwise.
        bool scannerLayer = kind.ScannerLayer;
        bool mixed = kind.Mixed;

        if (goodText && !scannerLayer && !mixed) return TextPage(ctx, a!, p, "pdf-text", notes);
        bool firstPageOfCall = p == ctx.Result.Processing.StartPage;
        if (!ocrAvailable || (!firstPageOfCall && ctx.Deadline.LessThan(ctx.OcrPageReserve)))
        {
            if (goodText)
            {
                notes.Add(new Issue("OCR_SKIPPED", ocrAvailable ? "Not enough time left to OCR this page; used the text layer."
                    : "OCR models missing; used the text layer only.", p));
                return TextPage(ctx, a!, p, scannerLayer ? "pdf-ocr-layer" : "pdf-text", notes);
            }
            if (ocrAvailable) return null; // stop here; the caller resumes with startPage = p
            var missing = new PageResult { PageNumber = p, Status = "error", Source = "ocr" };
            missing.Warnings.Add(new Issue("MODELS_MISSING", "This page needs OCR but the OCR models are missing.", p));
            return missing;
        }

        using var bmp = Render(ctx, p, a);
        if (scannerLayer) notes.Add(new Issue("SCANNER_OCR_LAYER_REPLACED",
            "Page had an invisible scanner OCR layer; it was replaced by local OCR (better for Indic text).", p));

        if (!mixed)
        {
            var ocrPage = ImageExtractor.OcrBitmapPage(ctx, bmp, p, "ocr");
            ocrPage.Warnings.InsertRange(0, notes);
            return ocrPage;
        }

        // Mixed page: merge text-layer words with OCR lines that are not already covered by them.
        var ocr = ctx.Engine.RecognizePage(bmp, ctx.OcrSession, detectOrientation: false);
        float sx = a!.Width / ocr.ImageWidth, sy = a.Height / ocr.ImageHeight;
        var merged = new List<Fragment>(a.Words);
        foreach (var f in ocr.Fragments)
        {
            var r = new RectF(f.Bounds.X0 * sx, f.Bounds.Y0 * sy, f.Bounds.X1 * sx, f.Bounds.Y1 * sy);
            float covered = a.Words.Sum(w => w.Bounds.IntersectionArea(r));
            if (covered < 0.3f * r.Area) merged.Add(f with { Bounds = r });
        }
        var layout = LayoutBuilder.Build(merged, a.Width, a.Height);
        var page = PageAssembler.Assemble(p, layout, a.Width, a.Height, "pt", "pdf-text+ocr", ctx.Options.IncludeLineDetails);
        page.Warnings.AddRange(notes);
        if (ocr.Partial) page.Status = "partial";
        return page;
    }

    private static PageResult TextPage(ExtractionContext ctx, PageAnalysis a, int p, string source, List<Issue> notes)
    {
        var layout = LayoutBuilder.Build(a.Words, a.Width, a.Height);
        var page = PageAssembler.Assemble(p, layout, a.Width, a.Height, "pt", source, ctx.Options.IncludeLineDetails);
        page.Warnings.AddRange(notes);
        return page;
    }

    private static SKBitmap Render(ExtractionContext ctx, int p, PageAnalysis? a)
    {
        // Cap the bitmap at ~3000 px on the long side (memory) while aiming for the configured DPI.
        int dpi = ctx.Options.PdfRenderDpi;
        if (a != null)
        {
            float longestPt = Math.Max(a.Width, a.Height);
            dpi = Math.Max(72, Math.Min(dpi, (int)(3000 * 72 / Math.Max(1, longestPt))));
        }
        var raw = Conversion.ToImage(ctx.Bytes, p - 1, password: null,
            new RenderOptions(Dpi: dpi, WithAnnotations: true, WithFormFill: true, BackgroundColor: SKColors.White));
        var norm = BitmapOps.Normalize(raw);
        if (!ReferenceEquals(norm, raw)) raw.Dispose();
        return norm;
    }

    private static PageAnalysis Analyze(Page page)
    {
        var cb = page.CropBox.Bounds;
        float pw = (float)cb.Width, ph = (float)cb.Height;
        int rot = ((page.Rotation.Value % 360) + 360) % 360;

        int total = 0, bad = 0, invisible = 0;
        bool legacy = false;
        foreach (var l in page.Letters)
        {
            if (string.IsNullOrWhiteSpace(l.Value)) continue;
            total++;
            foreach (var ch in l.Value)
                if (ch is >= '' and <= '' || ch == '�' || (char.IsControl(ch) && ch != '\t')) { bad++; break; }
            if (l.RenderingMode == TextRenderingMode.Neither) invisible++;
            if (!legacy && l.FontName != null && LegacyIndicFont.IsMatch(StripSubset(l.FontName))) legacy = true;
        }
        // Legacy-font check only matters if the page has no real Indic Unicode text at all.
        if (legacy && page.Letters.Any(l => l.Value.Length > 0 && Scripts.IsIndic(Scripts.Of(l.Value[0])))) legacy = false;

        var words = new List<Fragment>();
        foreach (var w in page.GetWords())
        {
            if (string.IsNullOrWhiteSpace(w.Text)) continue;
            var r = ToTopLeft(w.BoundingBox, cb, rot);
            words.Add(new Fragment(w.Text, r, null, "pdf-text", FragmentKind.Word));
        }

        double imageArea = 0;
        try
        {
            foreach (var img in page.GetImages())
            {
                var b = img.BoundingBox;
                double w = Math.Max(0, Math.Min(b.Right, cb.Right) - Math.Max(b.Left, cb.Left));
                double h = Math.Max(0, Math.Min(b.Top, cb.Top) - Math.Max(b.Bottom, cb.Bottom));
                imageArea += w * h;
            }
        }
        catch { /* unreadable image dictionaries: treat as no images */ }

        bool swap = rot is 90 or 270;
        return new PageAnalysis(words, total, total == 0 ? 0 : (float)bad / total, legacy,
            total == 0 ? 0 : (float)invisible / total,
            (float)Math.Min(1, imageArea / Math.Max(1, pw * ph)),
            swap ? ph : pw, swap ? pw : ph, rot);
    }

    private static string StripSubset(string font) =>
        font.Length > 7 && font[6] == '+' ? font[7..] : font; // "ABCDEF+KrutiDev010" → "KrutiDev010"

    /// <summary>PDF user space (origin bottom-left, unrotated) → displayed page, origin top-left.</summary>
    private static RectF ToTopLeft(PdfRectangle b, PdfRectangle cb, int rot)
    {
        float W = (float)cb.Width, H = (float)cb.Height;
        float x0 = (float)(b.Left - cb.Left), x1 = (float)(b.Right - cb.Left);
        float y0 = (float)(cb.Top - b.Top), y1 = (float)(cb.Top - b.Bottom);
        return rot switch
        {
            90 => new RectF(H - y1, x0, H - y0, x1),
            180 => new RectF(W - x1, H - y1, W - x0, H - y0),
            270 => new RectF(y0, W - x1, y1, W - x0),
            _ => new RectF(x0, y0, x1, y1),
        };
    }
}
