using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using LocalDocumentOcr.Core;
using LocalDocumentOcr.Extractors;
using LocalDocumentOcr.Ocr;
using LocalDocumentOcr.Output;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LocalDocumentOcr;

/// <summary>ODC implementation of <see cref="IDocumentOcr"/>. ODC creates it and passes in the logger.</summary>
public class DocumentOcr : IDocumentOcr
{
    private readonly ILogger _logger;
    private readonly ModelRegistry _registry;

    /// <summary>Default time budget. ODC stops an action at 95 s; leave room to serialise and return.</summary>
    public static readonly TimeSpan DefaultTimeBudget = TimeSpan.FromSeconds(80);

    public DocumentOcr(ILogger logger) : this(logger, ModelRegistry.Default) { }

    internal DocumentOcr(ILogger? logger, ModelRegistry registry)
    {
        _logger = logger ?? NullLogger.Instance;
        _registry = registry;
    }

    public string ExtractDocumentTextAsJson(byte[] fileBytes, string? fileNameOrMimeType = null, string? languageHints = null,
        int? startPage = null, int? maxPages = null, bool? includeLineDetails = null, string? mode = null,
        string? outputFormat = null)
    {
        bool fast = string.Equals(mode?.Trim(), "fast", StringComparison.OrdinalIgnoreCase);
        bool agent = string.Equals(outputFormat?.Trim(), "agent", StringComparison.OrdinalIgnoreCase);
        return Extract(fileBytes, fileNameOrMimeType, languageHints, new ExtractionOptions
        {
            StartPage = startPage is > 0 ? startPage.Value : 1,
            MaxPages = maxPages is > 0 ? maxPages : null,
            IncludeLineDetails = !agent && (includeLineDetails ?? true),
            AgentText = agent,
            TimeBudget = TimeBudgetFromEnvironment() ?? DefaultTimeBudget,
            Fast = fast,
            PdfRenderDpi = fast ? 150 : 200,
        });
    }

    /// <summary>Full-control entry point used by tests and the local runner.</summary>
    internal string Extract(byte[]? fileBytes, string? nameOrMime, string? languageHints, ExtractionOptions options)
    {
        var sw = Stopwatch.StartNew();
        var result = new ExtractionResult();
        result.Processing.TimeBudgetMs = (long)options.TimeBudget.TotalMilliseconds;
        result.Document.FileName = string.IsNullOrWhiteSpace(nameOrMime) || nameOrMime.Contains('/') && !nameOrMime.Contains('.')
            ? null : Path.GetFileName(nameOrMime.Trim());
        long inputSize = fileBytes?.LongLength ?? 0;

        try
        {
            if (fileBytes == null || fileBytes.Length == 0)
                throw new ExtractionException("EMPTY_INPUT", "No file content was provided.");

            result.Document.SizeBytes = fileBytes.LongLength;
            result.Document.Sha256 = Convert.ToHexString(SHA256.HashData(fileBytes)).ToLowerInvariant();

            var det = FormatDetector.Detect(fileBytes, nameOrMime);
            result.Document.DetectedFormat = FormatDetector.Name(det.Format);
            result.Document.MimeType = FormatDetector.Mime(det.Format);
            result.Document.FormatDetectedBy = det.DetectedBy;
            if (det.Warning != null) result.Warnings.Add(new Issue("FORMAT_MISMATCH", det.Warning));
            if (PayloadGuard.OutputBudget(inputSize) <= 64 * 1024)
                result.Warnings.Add(new Issue("INPUT_EXCEEDS_ODC_PAYLOAD",
                    $"The file is {inputSize / 1024} KB; with base64 encoding it leaves no room in ODC's 5.5 MB call payload " +
                    $"(practical input limit ~{(PayloadGuard.OdcPayloadLimitBytes - 256 * 1024) * 3 / 4 / 1024} KB). " +
                    "In ODC split or compress the file before calling; processing continues here."));

            if (_registry.LoadError != null) result.Warnings.Add(new Issue("MODELS_MISSING", _registry.LoadError));
            var engine = OcrEngine.For(_registry);
            var plan = LanguagePlan.Parse(languageHints, engine.IsAvailable, options.Fast);
            if (options.Fast && plan.LatinId != "latin-fast")
                result.Warnings.Add(new Issue("FAST_MODEL_MISSING", "mode='fast' requested but the fast Latin model is not installed; used the accurate one."));
            result.Processing.LanguageHints = plan.IsAuto ? new() { "auto" } : plan.RequestedHints.ToList();
            foreach (var u in plan.UnknownHints)
                result.Warnings.Add(new Issue("UNKNOWN_LANGUAGE_HINT", $"Language hint '{u}' is not recognised and was ignored."));
            foreach (var u in plan.Unavailable)
                result.Warnings.Add(new Issue("RECOGNIZER_UNAVAILABLE",
                    $"No installed recognizer for '{u}': text in that script will be missing or unreliable. " +
                    (u is "bengali" or "assamese" or "gujarati" or "gurmukhi" or "odia" or "malayalam"
                        ? "This script needs the bundled libtesseract native library (see README)." : "Check the models folder.")));

            var ctx = new ExtractionContext
            {
                Bytes = fileBytes,
                Format = det.Format,
                Options = options,
                Plan = plan,
                Deadline = new Deadline(options.TimeBudget),
                Registry = _registry,
                Logger = _logger,
                Result = result,
            };

            _logger.LogInformation("LocalDocumentOcr: {Format} ({Size} bytes, by {By}), hints '{Hints}', start {Start}, max {Max}",
                result.Document.DetectedFormat, fileBytes.Length, det.DetectedBy, languageHints ?? "auto", options.StartPage, options.MaxPages);

            switch (det.Format)
            {
                case DocFormat.Pdf: PdfExtractor.Extract(ctx); break;
                case DocFormat.Png or DocFormat.Jpeg or DocFormat.Webp or DocFormat.Tiff or DocFormat.Bmp or DocFormat.Gif:
                    if (!engine.DetectorAvailable)
                        throw new ExtractionException("MODELS_MISSING",
                            $"OCR models not found in '{_registry.ModelsDir}'. Run tools/fetch-models before packaging.");
                    ImageExtractor.Extract(ctx);
                    break;
                case DocFormat.Docx: DocxExtractor.Extract(ctx); break;
                case DocFormat.Txt: TextExtractor.Extract(ctx); break;
                default: throw Unsupported.For(det.Format);
            }

            if (ctx.OcrUsed)
            {
                result.Processing.RecognizersUsed = ctx.OcrSession.Used
                    .Select(id => engine.GetRecognizer(id).Rec is { } r ? $"{id}:{r.Model}" : id).OrderBy(x => x).ToList();
                if (ctx.OcrSession.Promoted.Count > 0)
                    result.Warnings.Add(new Issue("SCRIPT_AUTO_DETECTED",
                        $"Detected script(s) not in the hints: {string.Join(", ", ctx.OcrSession.Promoted)}. " +
                        "Pass them in languageHints next time for faster, more accurate results."));
            }
        }
        catch (ExtractionException ex)
        {
            result.Errors.Add(new Issue(ex.Code, ex.Message));
        }
        catch (OutOfMemoryException)
        {
            result.Errors.Add(new Issue("OUT_OF_MEMORY",
                "The document needed more memory than the runtime allows. Send fewer pages per call (maxPages) or a smaller file."));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "LocalDocumentOcr: unexpected failure");
            result.Errors.Add(new Issue(ex is InvalidDataException ? "INVALID_FILE" : "INTERNAL_ERROR", ex.Message));
        }

        var proc = result.Processing;
        proc.PagesProcessed = result.Pages.Count(p => p.Status is not ("skipped" or "error"));
        proc.DurationMs = sw.ElapsedMilliseconds;
        proc.ExternalCallsMade = false;
        result.Status = result.Errors.Count > 0 && result.Pages.Count == 0 ? "failed"
            : result.Errors.Count > 0 || proc.Truncated || result.Pages.Any(p => p.Status is "partial" or "error" or "skipped") ? "partial"
            : "success";

        _logger.LogInformation("LocalDocumentOcr: {Status}, {Pages} page(s), {Ms} ms", result.Status, proc.PagesProcessed, proc.DurationMs);
        long budget = Environment.GetEnvironmentVariable("LOCALOCR_NO_PAYLOAD_LIMIT") == "1"
            ? long.MaxValue / 2
            : PayloadGuard.OutputBudget(inputSize);
        return options.AgentText ? AgentFormatter.Render(result, budget) : PayloadGuard.Fit(result, budget);
    }

    public string GetDocumentPlan(byte[] fileBytes, string? fileNameOrMimeType = null, string? languageHints = null,
        string? mode = null, decimal? secondsPerOcrPage = null)
    {
        try
        {
            var engine = OcrEngine.For(_registry);
            return DocumentPlanner.Build(fileBytes, fileNameOrMimeType, languageHints, mode, (double?)secondsPerOcrPage,
                TimeBudgetFromEnvironment() ?? DefaultTimeBudget, engine.IsAvailable);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "LocalDocumentOcr: planning failed");
            return ResultJson.Serialize(new { status = "failed", errors = new[] { $"INTERNAL_ERROR: {ex.Message}" } });
        }
    }

    public string GetEngineInfo()
    {
        var engine = OcrEngine.For(_registry);
        var m = _registry.Manifest;
        TesseractRecognizer.Native.EnsureLoaded(out var tessError);
        var info = new
        {
            library = "LocalDocumentOcr",
            version = typeof(DocumentOcr).Assembly.GetName().Version?.ToString(3),
            runtime = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.RuntimeIdentifier,
            processorCount = Environment.ProcessorCount,
            onnxThreads = OnnxSessions.Threads,
            modelsDir = _registry.ModelsDir,
            modelsError = _registry.LoadError,
            manifestError = _registry.LoadError,
            externalCalls = "none",
            detector = new { m.Detector.Id, available = engine.DetectorAvailable },
            orientation = m.Orientation == null ? null : new { m.Orientation.Id, available = _registry.FileExists(m.Orientation.Path) },
            recognizers = m.Recognizers.Select(r => new
            {
                r.Id, r.Engine, r.Model, r.Scripts,
                languages = LanguagePlan.LanguageToRecognizer.Where(kv => kv.Value == r.Id && kv.Key.Length <= 3).Select(kv => kv.Key),
                available = engine.IsAvailable(r.Id),
            }),
            tesseract = new { loaded = tessError == null, from = TesseractRecognizer.Native.LoadedFrom, error = tessError },
            limits = new
            {
                timeBudgetSeconds = (TimeBudgetFromEnvironment() ?? DefaultTimeBudget).TotalSeconds,
                odcPayloadLimitBytes = PayloadGuard.OdcPayloadLimitBytes,
                maxInputBytesApprox = (PayloadGuard.OdcPayloadLimitBytes - 256 * 1024) * 3 / 4,
            },
            supportedFormats = new[] { "pdf", "png", "jpeg", "webp", "tiff", "bmp", "gif", "docx", "txt" },
        };
        return System.Text.Json.JsonSerializer.Serialize(info, ResultJson.Options);
    }

    private static TimeSpan? TimeBudgetFromEnvironment() =>
        int.TryParse(Environment.GetEnvironmentVariable("LOCALOCR_TIME_BUDGET_SECONDS"), out var s) && s > 0
            ? TimeSpan.FromSeconds(s) : null;
}
