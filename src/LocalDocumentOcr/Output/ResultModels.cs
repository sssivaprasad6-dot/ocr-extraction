using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalDocumentOcr.Output;

// JSON contract (schemaVersion 1.0). Field order here is the order in the JSON.
// Bounding boxes are normalised to the page: [x0, y0, x1, y1] in 0..1, origin top-left,
// so they mean the same thing for PDF points, image pixels and rendered scans.

public sealed class ExtractionResult
{
    public string SchemaVersion { get; set; } = "1.0";
    /// <summary>success | partial | failed</summary>
    public string Status { get; set; } = "success";
    public DocumentInfo Document { get; set; } = new();
    public ProcessingInfo Processing { get; set; } = new();
    public List<PageResult> Pages { get; set; } = new();
    public List<Issue> Warnings { get; set; } = new();
    public List<Issue> Errors { get; set; } = new();
}

public sealed class DocumentInfo
{
    public string? FileName { get; set; }
    /// <summary>pdf | png | jpeg | webp | tiff | bmp | gif | docx | doc | txt | unknown</summary>
    public string DetectedFormat { get; set; } = "unknown";
    public string? MimeType { get; set; }
    /// <summary>How the format was decided: magic-bytes | container-inspection | extension | none</summary>
    public string? FormatDetectedBy { get; set; }
    public long SizeBytes { get; set; }
    public string? Sha256 { get; set; }
    public int? PageCount { get; set; }
}

public sealed class ProcessingInfo
{
    public string Library { get; set; } = "LocalDocumentOcr";
    public string LibraryVersion { get; set; } = typeof(ProcessingInfo).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    public List<string> LanguageHints { get; set; } = new();
    public List<string> RecognizersUsed { get; set; } = new();
    public int? StartPage { get; set; }
    public int? EndPage { get; set; }
    public int PagesProcessed { get; set; }
    /// <summary>When not null, call again with startPage = this value to continue.</summary>
    public int? NextStartPage { get; set; }
    public bool Truncated { get; set; }
    public long DurationMs { get; set; }
    public long TimeBudgetMs { get; set; }
    public bool ExternalCallsMade { get; set; } // always false: documented guarantee
}

public sealed class PageResult
{
    public int PageNumber { get; set; }
    /// <summary>ok | partial | empty | skipped | error</summary>
    public string Status { get; set; } = "ok";
    /// <summary>pdf-text | pdf-ocr-layer | ocr | pdf-text+ocr | docx | doc | txt</summary>
    public string Source { get; set; } = "ocr";
    public double? Width { get; set; }
    public double? Height { get; set; }
    /// <summary>pt (PDF points) | px (image pixels) | none (flow documents)</summary>
    public string Unit { get; set; } = "px";
    /// <summary>Clockwise rotation in degrees applied before OCR (page orientation correction).</summary>
    public int? RotationApplied { get; set; }
    /// <summary>Reading-order text. Detected tables are rendered inline as Markdown pipe tables.</summary>
    public string Text { get; set; } = "";
    public List<LineResult>? Lines { get; set; }
    public List<TableResult> Tables { get; set; } = new();
    public PageStats Stats { get; set; } = new();
    public List<Issue> Warnings { get; set; } = new();
}

public sealed class LineResult
{
    public string Text { get; set; } = "";
    public double[]? Bbox { get; set; }
    public double? Confidence { get; set; }
    /// <summary>Dominant Unicode script of the line, e.g. Latin, Devanagari, Tamil.</summary>
    public string? Script { get; set; }
    /// <summary>Index of the table this line belongs to, if any.</summary>
    public int? TableIndex { get; set; }
    public List<SegmentResult>? Segments { get; set; }
}

public sealed class SegmentResult
{
    public string Text { get; set; } = "";
    public double[]? Bbox { get; set; }
    public double? Confidence { get; set; }
    public string? Recognizer { get; set; }
}

public sealed class TableResult
{
    public int Index { get; set; }
    public double[]? Bbox { get; set; }
    public int RowCount { get; set; }
    public int ColumnCount { get; set; }
    /// <summary>docx-structure | layout-alignment</summary>
    public string DetectionMethod { get; set; } = "layout-alignment";
    public double? Confidence { get; set; }
    /// <summary>cells[row][col]; merged/empty cells are "".</summary>
    public List<List<string>> Cells { get; set; } = new();
}

public sealed class PageStats
{
    public int LineCount { get; set; }
    public int CharCount { get; set; }
    public double? MeanConfidence { get; set; }
    /// <summary>Lines whose OCR confidence is under 0.6: likely handwriting, stamps, poor scans or an uncovered script.</summary>
    public int LowConfidenceLineCount { get; set; }
    public Dictionary<string, int> Scripts { get; set; } = new();
    public long DurationMs { get; set; }
}

public sealed class Issue
{
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";
    public int? Page { get; set; }

    public Issue() { }
    public Issue(string code, string message, int? page = null) { Code = code; Message = message; Page = page; }
}

public static class ResultJson
{
    /// <summary>
    /// Indic text is written as UTF-8, not \uXXXX escapes: that roughly halves the size of
    /// Devanagari/Tamil output, which matters under the ODC 5.5 MB payload limit.
    /// The consumer is a JSON parser, not HTML, so relaxed escaping is safe here.
    /// </summary>
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
}
