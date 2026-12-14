using System.Text;
using LocalDocumentOcr.Ocr;

namespace LocalDocumentOcr.Layout;

internal enum FragmentKind { Word, Line }

/// <summary>A positioned piece of text: a PDF word or an OCR text line, in page units (origin top-left).</summary>
internal sealed record Fragment(string Text, RectF Bounds, float? Confidence, string Source, FragmentKind Kind);

internal sealed class Segment
{
    public List<Fragment> Parts { get; } = new();
    public RectF Bounds { get; set; }
    public string Text => string.Join(" ", Parts.Select(p => p.Text));
    public float? Confidence => Parts.Any(p => p.Confidence.HasValue)
        ? Parts.Where(p => p.Confidence.HasValue).Average(p => p.Confidence!.Value) : null;
    public string Source => Parts.Select(p => p.Source).GroupBy(s => s).MaxBy(g => g.Count())?.Key ?? "";
}

internal sealed class Row
{
    public List<Segment> Segments { get; } = new();
    public RectF Bounds { get; set; }
    public int? TableIndex { get; set; }
    public string Text => string.Join("\t", Segments.Select(s => s.Text));
}

internal sealed class LayoutTable
{
    public int Index { get; set; }
    public RectF Bounds { get; set; }
    public List<List<string>> Cells { get; } = new();
    public int FirstRow { get; set; }
    public int LastRow { get; set; }
    public float Alignment { get; set; }
    public int ColumnCount => Cells.Count == 0 ? 0 : Cells.Max(r => r.Count);
}

internal sealed class PageLayout
{
    public List<Row> Rows { get; } = new();
    public List<LayoutTable> Tables { get; } = new();
    public string Text { get; set; } = "";
}

/// <summary>
/// Rebuilds rows, tables and reading order from positioned fragments. The same code serves digital
/// PDFs (word boxes from the text layer) and OCR (line boxes from the detector), so tables come out the
/// same way whether a page is born-digital or scanned.
/// </summary>
internal static class LayoutBuilder
{
    public static PageLayout Build(IReadOnlyList<Fragment> fragments, float pageWidth, float pageHeight)
    {
        var layout = new PageLayout();
        var frags = fragments.Where(f => !string.IsNullOrWhiteSpace(f.Text) && f.Bounds.Height > 0).ToList();
        if (frags.Count == 0) return layout;

        float medianH = Median(frags.Select(f => f.Bounds.Height));
        var rows = GroupRows(frags, medianH);
        layout.Rows.AddRange(rows);

        DetectTables(layout, pageWidth, medianH);
        layout.Text = Render(layout);
        return layout;
    }

    // ---------------------------------------------------------------- rows

    private static List<Row> GroupRows(List<Fragment> frags, float medianH)
    {
        var sorted = frags.OrderBy(f => f.Bounds.CenterY).ThenBy(f => f.Bounds.X0).ToList();
        var rows = new List<(List<Fragment> Items, float Top, float Bottom)>();

        foreach (var f in sorted)
        {
            int bestRow = -1;
            float bestOverlap = 0;
            // Vertical text, stamps and signatures span several text rows: keep them on their own row
            // so they do not glue unrelated lines together.
            if (f.Bounds.Height > 2.5f * medianH)
            {
                rows.Add((new List<Fragment> { f }, f.Bounds.Y0, f.Bounds.Y1));
                continue;
            }
            // Only the last few rows can overlap a fragment that comes later in Y order.
            for (int r = Math.Max(0, rows.Count - 4); r < rows.Count; r++)
            {
                var (items, top, bottom) = rows[r];
                if (bottom - top > 2.5f * medianH) continue; // an isolated tall item
                float overlap = Math.Max(0, Math.Min(bottom, f.Bounds.Y1) - Math.Max(top, f.Bounds.Y0));
                float denom = Math.Min(bottom - top, f.Bounds.Height);
                float ratio = denom > 0 ? overlap / denom : 0;
                // Do not let a fragment join a row it would horizontally collide with (stacked text).
                bool collides = items.Any(i => i.Bounds.IntersectionArea(f.Bounds) > 0.3f * Math.Min(i.Bounds.Area, f.Bounds.Area));
                if (ratio >= 0.5f && ratio > bestOverlap && !collides) { bestOverlap = ratio; bestRow = r; }
            }

            if (bestRow < 0) rows.Add((new List<Fragment> { f }, f.Bounds.Y0, f.Bounds.Y1));
            else
            {
                var (items, _, _) = rows[bestRow];
                items.Add(f);
                // Row band = mean extent, so one tall item (seal, signature) cannot swallow neighbours.
                rows[bestRow] = (items, items.Average(i => i.Bounds.Y0), items.Average(i => i.Bounds.Y1));
            }
        }

        var result = new List<Row>();
        foreach (var (items, _, _) in rows.OrderBy(r => r.Top))
        {
            var row = new Row();
            Segment? current = null;
            float rowH = Median(items.Select(i => i.Bounds.Height));
            foreach (var f in items.OrderBy(i => i.Bounds.X0))
            {
                float gap = current == null ? float.MaxValue : f.Bounds.X0 - current.Bounds.X1;
                // Words: a normal word space is ~0.25-0.5 em; a column gap is much wider.
                // OCR lines: the detector already splits at column gaps; only re-join near-touching boxes.
                float joinGap = f.Kind == FragmentKind.Word ? 0.9f * rowH : 0.35f * rowH;
                if (current != null && gap <= joinGap)
                {
                    current.Parts.Add(f);
                    current.Bounds = current.Bounds.Union(f.Bounds);
                }
                else
                {
                    current = new Segment { Bounds = f.Bounds };
                    current.Parts.Add(f);
                    row.Segments.Add(current);
                }
            }
            MergeColons(row);
            row.Bounds = row.Segments.Select(s => s.Bounds).Aggregate((a, b) => a.Union(b));
            result.Add(row);
        }
        return result;
    }

    /// <summary>"Name" ":" "AARAV" → "Name :" "AARAV": a lone colon is a separator, not a column.</summary>
    private static void MergeColons(Row row)
    {
        for (int i = row.Segments.Count - 1; i >= 1; i--)
        {
            var s = row.Segments[i];
            if (s.Text.Trim() is ":" or "-" or "–" or ":-")
            {
                var prev = row.Segments[i - 1];
                prev.Parts.AddRange(s.Parts);
                prev.Bounds = prev.Bounds.Union(s.Bounds);
                row.Segments.RemoveAt(i);
            }
        }
    }

    // ---------------------------------------------------------------- tables

    private static void DetectTables(PageLayout layout, float pageWidth, float medianH)
    {
        var rows = layout.Rows;
        float tol = Math.Max(1.2f * medianH, 0.012f * pageWidth);
        int i = 0;
        while (i < rows.Count)
        {
            if (rows[i].Segments.Count < 2) { i++; continue; }

            // Grow a block of rows: multi-segment rows, plus single-segment "continuation" rows
            // (wrapped cell text) that sit inside the block's column structure.
            int start = i, end = i, lastMulti = i, singles = 0;
            float maxGap = 2.2f * medianH;
            float firstColX = rows[start].Segments[0].Bounds.X0;
            float secondColX = rows[start].Segments[1].Bounds.X0;
            for (int j = i + 1; j < rows.Count; j++)
            {
                float vgap = rows[j].Bounds.Y0 - rows[j - 1].Bounds.Y1;
                if (vgap > maxGap) break;
                if (rows[j].Segments.Count >= 2) { end = lastMulti = j; singles = 0; continue; }
                // A single segment that starts at a non-first column (within tolerance of one) is wrapped
                // cell text. At most two in a row; a centred title or paragraph line ends the block.
                var seg = rows[j].Segments[0].Bounds;
                bool atColumn = Math.Abs(seg.X0 - secondColX) <= tol || seg.X0 > secondColX;
                if (seg.X0 > firstColX + tol && atColumn && ++singles <= 2) { end = j; continue; }
                break;
            }
            // A block may end with wrapped text, but not with lines that never met another table row.
            if (end > lastMulti && singles > 2) end = lastMulti;

            int blockRows = end - start + 1;
            int multiRows = Enumerable.Range(start, blockRows).Count(r => rows[r].Segments.Count >= 2);
            // Two aligned rows are too weak a signal (headers, ID-card layouts): demand three, and a block
            // that is mostly multi-cell rows.
            bool prose = false;
            if (multiRows >= 3 && multiRows * 2 >= blockRows && TryBuildTable(layout, start, end, tol, pageWidth, out var table, out prose))
            {
                table.Index = layout.Tables.Count;
                layout.Tables.Add(table);
                for (int r = start; r <= end; r++) rows[r].TableIndex = table.Index;
                i = end + 1;
            }
            else i = prose ? end + 1 : i + 1; // a block rejected as prose is skipped whole
        }
    }

    private static bool TryBuildTable(PageLayout layout, int start, int end, float tol, float pageWidth, out LayoutTable table, out bool prose)
    {
        prose = false;
        table = new LayoutTable { FirstRow = start, LastRow = end };
        var rows = layout.Rows.GetRange(start, end - start + 1);
        var segs = rows.SelectMany((r, ri) => r.Segments.Select(s => (Row: ri, Seg: s))).ToList();

        // Column anchors = clusters of left edges used by at least two rows.
        var anchors = Cluster(segs.Select(s => (s.Seg.Bounds.X0, s.Row)).ToList(), tol)
            .Where(c => c.Rows.Count >= 2).Select(c => c.Center).OrderBy(x => x).ToList();
        // Right-aligned columns (amounts, areas) cluster on the right edge instead.
        var rightAnchors = Cluster(segs.Select(s => (s.Seg.Bounds.X1, s.Row)).ToList(), tol)
            .Where(c => c.Rows.Count >= 2).Select(c => c.Center).ToList();
        if (anchors.Count < 2) return false;

        int aligned = segs.Count(s => anchors.Any(a => Math.Abs(a - s.Seg.Bounds.X0) <= tol)
                                   || rightAnchors.Any(a => Math.Abs(a - s.Seg.Bounds.X1) <= tol));
        float alignment = (float)aligned / segs.Count;
        if (alignment < 0.7f) return false;

        // Column boundaries halfway between anchors; each segment goes to the column holding its start.
        var bounds = new List<float>();
        for (int k = 1; k < anchors.Count; k++) bounds.Add(anchors[k] - tol);
        int Col(Segment s) { int c = 0; while (c < bounds.Count && s.Bounds.X0 >= bounds[c]) c++; return c; }

        int nCols = anchors.Count;
        var grid = new List<string[]>();
        foreach (var r in rows)
        {
            var cells = new string[nCols];
            foreach (var s in r.Segments)
            {
                int c = Col(s);
                cells[c] = cells[c] == null ? s.Text : cells[c] + " " + s.Text;
            }
            bool continuation = r.Segments.Count == 1 && grid.Count > 0 && Col(r.Segments[0]) > 0;
            if (continuation)
            {
                var prev = grid[^1];
                int c = Col(r.Segments[0]);
                prev[c] = string.IsNullOrEmpty(prev[c]) ? cells[c] : prev[c] + " " + cells[c];
            }
            else grid.Add(cells);
        }

        // Drop columns that are empty everywhere.
        var keep = Enumerable.Range(0, nCols).Where(c => grid.Any(g => !string.IsNullOrWhiteSpace(g[c]))).ToList();
        if (keep.Count < 2 || grid.Count < 2) return false;

        // Two or three long-text columns over many rows is multi-column prose, not a table.
        double avgLen = grid.SelectMany(g => keep.Select(c => g[c] ?? "")).Where(t => t.Length > 0).Average(t => t.Length);
        if (keep.Count <= 3 && grid.Count >= 6 && avgLen >= 28)
        {
            prose = true;
            return false;
        }

        foreach (var g in grid) table.Cells.Add(keep.Select(c => (g[c] ?? "").Trim()).ToList());
        table.Bounds = rows.Select(r => r.Bounds).Aggregate((a, b) => a.Union(b));
        table.Alignment = alignment;
        return true;
    }

    private static List<(float Center, HashSet<int> Rows)> Cluster(List<(float X, int Row)> xs, float tol)
    {
        var clusters = new List<(float Sum, int N, HashSet<int> Rows)>();
        foreach (var (x, row) in xs.OrderBy(v => v.X))
        {
            int idx = clusters.FindIndex(c => Math.Abs(c.Sum / c.N - x) <= tol);
            if (idx < 0) clusters.Add((x, 1, new HashSet<int> { row }));
            else { var c = clusters[idx]; c.Rows.Add(row); clusters[idx] = (c.Sum + x, c.N + 1, c.Rows); }
        }
        return clusters.Select(c => (c.Sum / c.N, c.Rows)).ToList();
    }

    // ---------------------------------------------------------------- text

    private static string Render(PageLayout layout)
    {
        var sb = new StringBuilder();
        int r = 0;
        while (r < layout.Rows.Count)
        {
            var row = layout.Rows[r];
            if (row.TableIndex is int ti)
            {
                var t = layout.Tables[ti];
                AppendMarkdownTable(sb, t);
                r = t.LastRow + 1;
                continue;
            }
            sb.Append(row.Text).Append('\n');
            r++;
        }
        return sb.ToString().TrimEnd('\n');
    }

    internal static void AppendMarkdownTable(StringBuilder sb, LayoutTable t) => AppendMarkdownTable(sb, t.Cells);

    internal static void AppendMarkdownTable(StringBuilder sb, List<List<string>> cells)
    {
        if (cells.Count == 0) return;
        int cols = cells.Max(c => c.Count);
        string Esc(string s) => s.Replace("|", "\\|").Replace("\n", " ").Trim();
        if (sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
        for (int i = 0; i < cells.Count; i++)
        {
            sb.Append("| ");
            for (int c = 0; c < cols; c++) sb.Append(Esc(c < cells[i].Count ? cells[i][c] : "")).Append(" | ");
            sb.Length -= 1;
            sb.Append('\n');
            if (i == 0)
            {
                sb.Append('|');
                for (int c = 0; c < cols; c++) sb.Append(" --- |");
                sb.Append('\n');
            }
        }
    }

    internal static float Median(IEnumerable<float> values)
    {
        var v = values.OrderBy(x => x).ToList();
        if (v.Count == 0) return 1;
        return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2;
    }
}
