using LocalDocumentOcr.Ocr;
using LocalDocumentOcr.Output;
using Microsoft.Extensions.Logging;

namespace LocalDocumentOcr.Core;

internal sealed class ExtractionOptions
{
    public int StartPage { get; init; } = 1;
    public int? MaxPages { get; init; }
    public bool IncludeLineDetails { get; init; } = true;
    public TimeSpan TimeBudget { get; init; } = TimeSpan.FromSeconds(80);
    /// <summary>Render DPI for scanned PDF pages. 200 dpi is the usual OCR sweet spot for A4 on small CPUs.</summary>
    public int PdfRenderDpi { get; init; } = 200;
    /// <summary>OCR images embedded in Word documents (photos/scans pasted into .docx).</summary>
    public bool OcrEmbeddedImages { get; init; } = true;
    /// <summary>mode='fast': small Latin recognizer and lower render DPI.</summary>
    public bool Fast { get; init; }
    /// <summary>outputFormat='agent': drop seal/signature/artwork noise and return compact text for an AI agent.</summary>
    public bool AgentText { get; init; }
}

internal sealed class ExtractionContext
{
    public required byte[] Bytes { get; init; }
    public required DocFormat Format { get; init; }
    public required ExtractionOptions Options { get; init; }
    public required LanguagePlan Plan { get; init; }
    public required Deadline Deadline { get; init; }
    public required ModelRegistry Registry { get; init; }
    public required ILogger Logger { get; init; }
    public required ExtractionResult Result { get; init; }

    private OcrSession? _ocr;
    public OcrSession OcrSession => _ocr ??= new OcrSession(Plan, Deadline) { StrictNoise = Options.AgentText, Fast = Options.Fast };
    public OcrEngine Engine => OcrEngine.For(Registry);
    public bool OcrUsed => _ocr != null && _ocr.Used.Count > 0;

    /// <summary>Floor for the time an OCR page needs before we start it.</summary>
    public static readonly TimeSpan MinTimePerOcrPage = TimeSpan.FromSeconds(5);

    private double _ocrPageMsTotal;
    private int _ocrPages;

    /// <summary>Records how long an OCR page actually took, to plan the remaining pages.</summary>
    public void RecordOcrPage(TimeSpan took) { _ocrPageMsTotal += took.TotalMilliseconds; _ocrPages++; }

    /// <summary>
    /// Time to reserve before starting another OCR page: the slowest of the floor and the observed average
    /// (+20 %), so a call stops cleanly with nextStartPage instead of being killed by ODC at 95 s.
    /// </summary>
    public TimeSpan OcrPageReserve
    {
        get
        {
            var floor = Options.Fast ? TimeSpan.FromSeconds(3) : MinTimePerOcrPage;
            return _ocrPages == 0 ? floor
                : TimeSpan.FromMilliseconds(Math.Max(floor.TotalMilliseconds, 1.2 * _ocrPageMsTotal / _ocrPages));
        }
    }

    public void Warn(string code, string message, int? page = null) => Result.Warnings.Add(new Issue(code, message, page));
}
