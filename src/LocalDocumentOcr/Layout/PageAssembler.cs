using LocalDocumentOcr.Ocr;
using LocalDocumentOcr.Output;

namespace LocalDocumentOcr.Layout;

/// <summary>Converts a <see cref="PageLayout"/> into the JSON page shape.</summary>
internal static class PageAssembler
{
    public static PageResult Assemble(int pageNumber, PageLayout layout, float width, float height, string unit,
        string source, bool includeDetails, string tableMethod = "layout-alignment")
    {
        var page = new PageResult
        {
            PageNumber = pageNumber,
            Source = source,
            Width = Math.Round(width, 2),
            Height = Math.Round(height, 2),
            Unit = unit,
            Text = layout.Text,
        };

        page.Lines = layout.Rows.Select(r => new LineResult
        {
            Text = r.Text,
            Bbox = includeDetails ? Norm(r.Bounds, width, height) : null,
            Confidence = Round(Mean(r.Segments.Select(s => s.Confidence))),
            Script = Scripts.Dominant(r.Text),
            TableIndex = r.TableIndex,
            Segments = includeDetails && r.Segments.Count > 1
                ? r.Segments.Select(s => new SegmentResult
                {
                    Text = s.Text,
                    Bbox = Norm(s.Bounds, width, height),
                    Confidence = Round(s.Confidence),
                    Recognizer = string.IsNullOrEmpty(s.Source) ? null : s.Source,
                }).ToList()
                : null,
        }).ToList();

        foreach (var t in layout.Tables)
        {
            page.Tables.Add(new TableResult
            {
                Index = t.Index,
                Bbox = includeDetails ? Norm(t.Bounds, width, height) : null,
                RowCount = t.Cells.Count,
                ColumnCount = t.ColumnCount,
                DetectionMethod = tableMethod,
                Confidence = Math.Round(t.Alignment, 2),
                Cells = t.Cells,
            });
        }

        FillStats(page);
        if (page.Lines.Count == 0) page.Status = "empty";
        return page;
    }

    public static void FillStats(PageResult page)
    {
        var lines = page.Lines ?? new List<LineResult>();
        page.Stats.LineCount = lines.Count;
        page.Stats.CharCount = page.Text.Length;
        var confs = lines.Where(l => l.Confidence.HasValue).Select(l => l.Confidence!.Value).ToList();
        page.Stats.MeanConfidence = confs.Count > 0 ? Math.Round(confs.Average(), 3) : null;
        page.Stats.LowConfidenceLineCount = confs.Count(c => c < OcrEngine.LowConfidence);
        page.Stats.Scripts = lines.Select(l => l.Script ?? "Common").Where(s => s != "Common")
            .GroupBy(s => s).ToDictionary(g => g.Key, g => g.Count());
    }

    public static double[] Norm(RectF r, float w, float h) => new[]
    {
        Math.Round(Math.Clamp(r.X0 / w, 0, 1), 4), Math.Round(Math.Clamp(r.Y0 / h, 0, 1), 4),
        Math.Round(Math.Clamp(r.X1 / w, 0, 1), 4), Math.Round(Math.Clamp(r.Y1 / h, 0, 1), 4),
    };

    private static float? Mean(IEnumerable<float?> values)
    {
        var v = values.Where(x => x.HasValue).Select(x => x!.Value).ToList();
        return v.Count == 0 ? null : v.Average();
    }

    private static double? Round(float? v) => v.HasValue ? Math.Round(v.Value, 3) : null;
}
