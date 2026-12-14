using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using LocalDocumentOcr.Core;
using LocalDocumentOcr.Imaging;
using LocalDocumentOcr.Layout;
using LocalDocumentOcr.Ocr;
using LocalDocumentOcr.Output;
using A = DocumentFormat.OpenXml.Drawing;
using V = DocumentFormat.OpenXml.Vml;

namespace LocalDocumentOcr.Extractors;

/// <summary>
/// DOCX is a flow format: it has no fixed pages until Word lays it out. Page boundaries are taken from
/// explicit page breaks, "page break before", next-page section breaks, and the w:lastRenderedPageBreak
/// markers Word stores when it saves (so documents saved by Word split where Word showed them).
/// Tables keep their real row/cell structure (merged cells become ""). Images pasted into the document
/// (very common for scanned annexures) are OCR'd in place.
/// </summary>
internal static class DocxExtractor
{
    private const string WordNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const long MaxUncompressedBytes = 300L * 1024 * 1024; // zip-bomb guard

    private sealed class PageBuf
    {
        public StringBuilder Text { get; } = new();
        public List<LineResult> Lines { get; } = new();
        public List<TableResult> Tables { get; } = new();
        public List<Issue> Warnings { get; } = new();
        public bool HasContent => Lines.Count > 0 || Tables.Count > 0;
    }

    public static void Extract(ExtractionContext ctx)
    {
        GuardZip(ctx.Bytes);
        using var ms = new MemoryStream(ctx.Bytes, writable: false);
        using var wd = WordprocessingDocument.Open(ms, false);
        var main = wd.MainDocumentPart ?? throw new ExtractionException("DOCX_INVALID", "The DOCX has no main document part.");
        var body = main.Document?.Body ?? throw new ExtractionException("DOCX_INVALID", "The DOCX has no body.");

        var pages = new List<PageBuf> { new() };
        bool sawRenderedBreaks = body.Descendants<LastRenderedPageBreak>().Any();
        bool sawExplicitBreaks = false;
        int imagesOcrd = 0, imagesSkipped = 0;

        void NewPage() { if (pages[^1].HasContent) pages.Add(new PageBuf()); }

        foreach (var el in body.ChildElements)
        {
            switch (el)
            {
                case Paragraph p:
                    if (p.ParagraphProperties?.PageBreakBefore is { } pbb && (pbb.Val == null || pbb.Val.Value)) { NewPage(); sawExplicitBreaks = true; }
                    ReadParagraph(ctx, main, p, pages, ref sawExplicitBreaks, ref imagesOcrd, ref imagesSkipped);
                    if (p.ParagraphProperties?.SectionProperties is { } sp && IsNewPageSection(sp)) { NewPage(); sawExplicitBreaks = true; }
                    break;
                case Table t:
                    AddTable(pages[^1], t);
                    break;
                case SdtBlock sdt:
                    foreach (var inner in sdt.Descendants<Paragraph>())
                        ReadParagraph(ctx, main, inner, pages, ref sawExplicitBreaks, ref imagesOcrd, ref imagesSkipped);
                    break;
            }
        }

        if (pages.Count > 1 && !pages[^1].HasContent) pages.RemoveAt(pages.Count - 1);
        ctx.Result.Document.PageCount = pages.Count;
        if (!sawRenderedBreaks && !sawExplicitBreaks && pages.Count == 1)
            ctx.Warn("DOCX_NO_PAGE_INFO", "The document has no page-break information (not saved by Word); it is returned as one page.");
        if (imagesSkipped > 0)
            ctx.Warn("DOCX_IMAGES_NOT_OCRD", $"{imagesSkipped} embedded image(s) were not OCR'd (time budget or OCR models unavailable).");

        foreach (var p in PageWindow.Pages(ctx, pages.Count, TimeSpan.FromSeconds(1)))
        {
            var buf = pages[p - 1];
            var page = new PageResult
            {
                PageNumber = p,
                Source = "docx",
                Unit = "none",
                Text = buf.Text.ToString().TrimEnd('\n'),
                Lines = buf.Lines,
                Tables = buf.Tables,
                Warnings = buf.Warnings,
            };
            PageAssembler.FillStats(page);
            if (page.Lines!.Count == 0 && page.Tables.Count == 0) page.Status = "empty";
            ctx.Result.Pages.Add(page);
        }
    }

    private static void ReadParagraph(ExtractionContext ctx, MainDocumentPart main, Paragraph p, List<PageBuf> pages,
        ref bool sawExplicitBreaks, ref int imagesOcrd, ref int imagesSkipped)
    {
        var sb = new StringBuilder();
        void Flush()
        {
            var text = sb.ToString().TrimEnd();
            sb.Clear();
            if (text.Length == 0) return;
            var page = pages[^1];
            page.Text.Append(text).Append('\n');
            page.Lines.Add(new LineResult { Text = text, Script = Scripts.Dominant(text) });
        }

        foreach (var node in p.Descendants())
        {
            // Word stores textboxes/shapes twice (mc:Choice + VML mc:Fallback); read only the Choice copy.
            if (node is Text or A.Blip or V.ImageData or OpenXmlUnknownElement && node.Ancestors<AlternateContentFallback>().Any()) continue;
            switch (node)
            {
                case Text t: sb.Append(t.Text); break;
                // Content the SDK could not type (e.g. a w:p placed directly in mc:Choice) still carries w:t.
                case OpenXmlUnknownElement u when u.LocalName == "t" && u.NamespaceUri == WordNs: sb.Append(u.InnerText); break;
                case TabChar: sb.Append('\t'); break;
                case CarriageReturn: sb.Append('\n'); break;
                case Break br when br.Type?.Value == BreakValues.Page:
                    Flush();
                    if (pages[^1].HasContent) pages.Add(new PageBuf());
                    sawExplicitBreaks = true;
                    break;
                case Break: sb.Append('\n'); break;
                case LastRenderedPageBreak:
                    if (sb.Length > 0 || pages[^1].HasContent)
                    {
                        Flush();
                        if (pages[^1].HasContent) pages.Add(new PageBuf());
                    }
                    break;
                case A.Blip blip when blip.Embed?.Value is string rid:
                    OcrImage(ctx, main, rid, pages[^1], ref imagesOcrd, ref imagesSkipped);
                    break;
                case V.ImageData vimg when vimg.RelationshipId?.Value is string vrid:
                    OcrImage(ctx, main, vrid, pages[^1], ref imagesOcrd, ref imagesSkipped);
                    break;
            }
        }
        Flush();
    }

    private static void OcrImage(ExtractionContext ctx, MainDocumentPart main, string relId, PageBuf page,
        ref int done, ref int skipped)
    {
        if (!ctx.Options.OcrEmbeddedImages) return;
        if (!ctx.Engine.DetectorAvailable || ctx.Deadline.LessThan(ExtractionContext.MinTimePerOcrPage)) { skipped++; return; }
        try
        {
            if (main.GetPartById(relId) is not ImagePart part) return;
            using var s = part.GetStream();
            using var buf = new MemoryStream();
            s.CopyTo(buf);
            var bytes = buf.ToArray();
            if (bytes.Length < 2048) return; // bullets, lines, logos
            var fmt = FormatDetector.Detect(bytes, part.Uri.ToString()).Format;
            if (fmt is not (DocFormat.Png or DocFormat.Jpeg or DocFormat.Bmp or DocFormat.Gif or DocFormat.Tiff or DocFormat.Webp)) return;

            using var bmp = ImageLoader.DecodeFrame(bytes, fmt, 0);
            if (bmp.Width < 200 || bmp.Height < 60) return;
            var sw = Stopwatch.StartNew();
            var ocr = ctx.Engine.RecognizePage(bmp, ctx.OcrSession);
            var layout = LayoutBuilder.Build(ocr.Fragments, ocr.ImageWidth, ocr.ImageHeight);
            if (layout.Rows.Count == 0) return;
            done++;
            page.Text.Append("[Image text]\n").Append(layout.Text).Append("\n[/Image text]\n");
            foreach (var r in layout.Rows)
            {
                page.Lines.Add(new LineResult
                {
                    Text = r.Text,
                    Confidence = r.Segments.Any(x => x.Confidence.HasValue)
                        ? Math.Round(r.Segments.Where(x => x.Confidence.HasValue).Average(x => x.Confidence!.Value), 3) : null,
                    Script = Scripts.Dominant(r.Text),
                });
            }
            foreach (var t in layout.Tables)
                page.Tables.Add(new TableResult
                {
                    Index = page.Tables.Count,
                    RowCount = t.Cells.Count,
                    ColumnCount = t.ColumnCount,
                    DetectionMethod = "layout-alignment",
                    Confidence = Math.Round(t.Alignment, 2),
                    Cells = t.Cells,
                });
            page.Warnings.Add(new Issue("EMBEDDED_IMAGE_OCR", $"Text from an embedded image was OCR'd ({sw.ElapsedMilliseconds} ms)."));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            page.Warnings.Add(new Issue("EMBEDDED_IMAGE_FAILED", $"An embedded image could not be read: {ex.Message}"));
        }
    }

    private static void AddTable(PageBuf page, Table t)
    {
        var cells = new List<List<string>>();
        foreach (var row in t.Elements<TableRow>())
        {
            var r = new List<string>();
            foreach (var cell in row.Elements<TableCell>())
            {
                var props = cell.TableCellProperties;
                bool vContinue = props?.VerticalMerge is { } vm && (vm.Val == null || vm.Val.Value == MergedCellValues.Continue);
                var text = vContinue ? "" : string.Join(" ",
                    cell.Descendants<Paragraph>().Select(p => string.Concat(p.Descendants<Text>().Select(x => x.Text)).Trim())
                        .Where(s => s.Length > 0));
                r.Add(text);
                int span = props?.GridSpan?.Val?.Value ?? 1;
                for (int k = 1; k < span; k++) r.Add("");
            }
            if (r.Count > 0) cells.Add(r);
        }
        if (cells.Count == 0) return;

        int index = page.Tables.Count;
        page.Tables.Add(new TableResult
        {
            Index = index,
            RowCount = cells.Count,
            ColumnCount = cells.Max(c => c.Count),
            DetectionMethod = "docx-structure",
            Confidence = 1,
            Cells = cells,
        });
        LayoutBuilder.AppendMarkdownTable(page.Text, cells);
        foreach (var r in cells)
        {
            var text = string.Join("\t", r);
            page.Lines.Add(new LineResult { Text = text, TableIndex = index, Script = Scripts.Dominant(text) });
        }
    }

    private static bool IsNewPageSection(SectionProperties sp)
    {
        var type = sp.GetFirstChild<SectionType>()?.Val?.Value;
        return type == null || type == SectionMarkValues.NextPage || type == SectionMarkValues.OddPage || type == SectionMarkValues.EvenPage;
    }

    private static void GuardZip(byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
        long total = 0;
        foreach (var e in zip.Entries)
        {
            total += e.Length;
            if (total > MaxUncompressedBytes)
                throw new ExtractionException("DOCX_TOO_LARGE", "The DOCX expands to more than 300 MB; refusing to open it.");
        }
    }
}
