using System.Text;

namespace LocalDocumentOcr.Output;

/// <summary>
/// ODC limits one external-action call to ~5.5 MB of inputs + outputs together. A 4 MB scan leaves
/// little room for the answer, so the JSON is shrunk in steps until it fits:
/// segments → line boxes → lines → table cell arrays (Markdown stays in page text) → trailing pages.
/// Every step is recorded in warnings so the consumer knows what was dropped.
/// </summary>
internal static class PayloadGuard
{
    public const long OdcPayloadLimitBytes = 5_500_000;
    /// <summary>Headroom for the platform envelope, parameter names, the file name, etc.</summary>
    private const long EnvelopeBytes = 96 * 1024;

    /// <summary>
    /// Output budget left after the input. ODC transports Binary Data as base64 (4/3 of the size), and the
    /// returned Text is JSON-escaped once more; both are assumed so the limit holds in the worst case.
    /// </summary>
    public static long OutputBudget(long inputBytes)
    {
        long inputWire = (inputBytes + 2) / 3 * 4;
        return Math.Max(64 * 1024, OdcPayloadLimitBytes - inputWire - EnvelopeBytes);
    }

    private static long WireSize(string json)
    {
        long n = Encoding.UTF8.GetByteCount(json);
        foreach (var c in json) if (c is '"' or '\\') n++; // escaping inside the outer JSON envelope
        return n;
    }

    public static string Fit(ExtractionResult r, long budget)
    {
        var json = ResultJson.Serialize(r);
        if (WireSize(json) <= budget) return json;

        var steps = new (string Name, Action Apply)[]
        {
            ("segments", () => r.Pages.ForEach(p => p.Lines?.ForEach(l => l.Segments = null))),
            ("line bounding boxes", () => r.Pages.ForEach(p => p.Lines?.ForEach(l => l.Bbox = null))),
            ("lines", () => r.Pages.ForEach(p => p.Lines = null)),
            ("table cell arrays", () => r.Pages.ForEach(p => p.Tables.ForEach(t => t.Cells = new()))),
        };
        var dropped = new List<string>();
        foreach (var (name, apply) in steps)
        {
            apply();
            dropped.Add(name);
            json = ResultJson.Serialize(r);
            if (WireSize(json) <= budget)
            {
                r.Warnings.Add(new Issue("PAYLOAD_REDUCED",
                    $"Output trimmed to fit the ODC 5.5 MB call limit; removed: {string.Join(", ", dropped)}. " +
                    "Page text (with tables as Markdown) is complete."));
                return ResultJson.Serialize(r);
            }
        }

        // Still too big: drop pages from the end and tell the caller where to resume.
        while (r.Pages.Count > 1 && WireSize(json) > budget)
        {
            var last = r.Pages[^1];
            r.Pages.RemoveAt(r.Pages.Count - 1);
            r.Processing.Truncated = true;
            r.Processing.NextStartPage = last.PageNumber;
            r.Processing.EndPage = last.PageNumber - 1;
            r.Processing.PagesProcessed = r.Pages.Count;
            json = ResultJson.Serialize(r);
        }
        r.Status = r.Status == "failed" ? "failed" : "partial";
        r.Warnings.Add(new Issue("PAYLOAD_TRUNCATED",
            $"Output exceeded the ODC call limit; returned pages up to {r.Processing.EndPage}. " +
            $"Call again with startPage={r.Processing.NextStartPage}."));
        json = ResultJson.Serialize(r);

        if (WireSize(json) > budget && r.Pages.Count == 1)
        {
            var p = r.Pages[0];
            int keep = (int)Math.Max(1000, p.Text.Length * (double)budget / WireSize(json) * 0.9);
            if (keep < p.Text.Length)
            {
                p.Text = p.Text[..keep];
                p.Status = "partial";
                p.Warnings.Add(new Issue("PAGE_TEXT_TRUNCATED", "Page text was cut to fit the ODC payload limit.", p.PageNumber));
                json = ResultJson.Serialize(r);
            }
        }
        return json;
    }
}
