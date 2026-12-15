using System.Diagnostics;
using LocalDocumentOcr.Core;
using LocalDocumentOcr.Imaging;
using LocalDocumentOcr.Layout;
using LocalDocumentOcr.Output;
using SkiaSharp;

namespace LocalDocumentOcr.Extractors;

/// <summary>PNG / JPEG / WEBP / BMP / GIF (first frame) and multi-page TIFF: every frame is OCR'd as one page.</summary>
internal static class ImageExtractor
{
    public static void Extract(ExtractionContext ctx)
    {
        int frames = ImageLoader.CountFrames(ctx.Bytes, ctx.Format);
        ctx.Result.Document.PageCount = frames;
        if (frames == 0) throw new InvalidDataException("The image contains no pages.");

        foreach (var p in PageWindow.Pages(ctx, frames, () => ctx.OcrPageReserve))
        {
            var sw = Stopwatch.StartNew();
            PageResult page;
            try
            {
                using var decoded = ImageLoader.DecodeFrame(ctx.Bytes, ctx.Format, p - 1);
                var work = ctx.Options.Fast ? BitmapOps.LimitSize(decoded, 2200, out _) : decoded;
                try
                {
                    page = OcrBitmapPage(ctx, work, p, "ocr");
                }
                finally
                {
                    if (!ReferenceEquals(work, decoded)) work.Dispose();
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                page = new PageResult { PageNumber = p, Status = "error", Source = "ocr" };
                page.Warnings.Add(new Issue("PAGE_FAILED", ex.Message, p));
            }
            page.Stats.DurationMs = sw.ElapsedMilliseconds;
            ctx.RecordOcrPage(sw.Elapsed);
            ctx.Result.Pages.Add(page);
        }
    }

    /// <summary>OCR + layout for one page image. Coordinates are image pixels (after orientation fix).</summary>
    internal static PageResult OcrBitmapPage(ExtractionContext ctx, SKBitmap bmp, int pageNumber, string source)
    {
        var ocr = ctx.Engine.RecognizePage(bmp, ctx.OcrSession);
        var layout = LayoutBuilder.Build(ocr.Fragments, ocr.ImageWidth, ocr.ImageHeight);
        var page = PageAssembler.Assemble(pageNumber, layout, ocr.ImageWidth, ocr.ImageHeight, "px", source,
            ctx.Options.IncludeLineDetails);
        page.RotationApplied = ocr.RotationApplied;
        if (ocr.Partial)
        {
            page.Status = "partial";
            page.Warnings.Add(new Issue("TIME_BUDGET_REACHED", "OCR stopped part-way through this page.", pageNumber));
        }
        foreach (var w in ocr.Warnings.Distinct()) page.Warnings.Add(new Issue("RECOGNIZER_UNAVAILABLE", w, pageNumber));
        return page;
    }
}
