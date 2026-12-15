using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using BitMiracle.LibTiff.Classic;
using LocalDocumentOcr;
using Microsoft.AspNetCore.Http.Features;
using PDFtoImage;
using SkiaSharp;

const long MaxUploadBytes = 50 * 1024 * 1024;

// Desktop optimization: enable ONNX CPU memory arena on all sessions (including detector)
// unless overridden, avoiding per-page buffer reallocations.
if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LOCALOCR_ORT_MEM")))
    Environment.SetEnvironmentVariable("LOCALOCR_ORT_MEM", "arena");
// Local web studio has no 5.5 MB ODC payload cap: keep full line boxes and multi-page output in one call.
if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LOCALOCR_NO_PAYLOAD_LIMIT")))
    Environment.SetEnvironmentVariable("LOCALOCR_NO_PAYLOAD_LIMIT", "1");

var webRoot = ResolveWebRoot();
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = webRoot != null ? Path.GetDirectoryName(webRoot) : null,
    WebRootPath = webRoot,
});
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = MaxUploadBytes);
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = MaxUploadBytes);

static string? ResolveWebRoot()
{
    foreach (var candidate in new[]
    {
        Path.Combine(Directory.GetCurrentDirectory(), "wwwroot"),
        Path.Combine(AppContext.BaseDirectory, "wwwroot"),
    })
        if (File.Exists(Path.Combine(candidate, "index.html"))) return candidate;

    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    for (int up = 0; up <= 5 && dir != null; up++, dir = dir.Parent)
    {
        var direct = Path.Combine(dir.FullName, "wwwroot");
        if (File.Exists(Path.Combine(direct, "index.html"))) return direct;
        var nested = Path.Combine(dir.FullName, "local-test", "LocalOcrWeb", "wwwroot");
        if (File.Exists(Path.Combine(nested, "index.html"))) return nested;
    }
    return null;
}

builder.Services.AddSingleton<IDocumentOcr>(sp =>
    new DocumentOcr(sp.GetRequiredService<ILoggerFactory>().CreateLogger("LocalDocumentOcr")));
builder.Services.AddSingleton<DocumentStore>();
builder.Services.AddSingleton<ExtractionCache>();
builder.Services.AddSingleton<PreviewCache>();
builder.Services.AddSingleton(new SemaphoreSlim(1, 1));
builder.Services.AddHostedService<ModelWarmupService>();

var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();

if (args.All(a => !a.StartsWith("--urls", StringComparison.OrdinalIgnoreCase))
    && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
{
    app.Urls.Add("http://127.0.0.1:5178");
}

app.MapGet("/api/info", (IDocumentOcr ocr) =>
    Results.Content(ocr.GetEngineInfo(), "application/json; charset=utf-8"));

app.MapGet("/api/sample", (DocumentStore store) =>
{
    var bytes = SampleGenerator.CreateSampleReceiptPng();
    var docId = store.Put(bytes, "sample-receipt.png");
    return Results.Ok(new
    {
        docId,
        fileName = "sample-receipt.png",
        sizeBytes = bytes.Length,
        mimeType = "image/png",
    });
});

app.MapPost("/api/plan", async (HttpRequest req, IDocumentOcr ocr, DocumentStore store, SemaphoreSlim gate) =>
{
    var input = await ReadDocumentInputAsync(req, store);
    if (input.Error is { } err) return err;

    if (input.Items.Count > 1)
    {
        bool fast = string.Equals(req.Form["mode"].FirstOrDefault()?.Trim(), "fast", StringComparison.OrdinalIgnoreCase);
        var plan = new
        {
            status = "success",
            fileName = input.DisplayName,
            detectedFormat = "image-batch",
            sizeBytes = input.TotalBytes,
            pageCount = input.Items.Count,
            textPages = 0,
            ocrPages = input.Items.Count,
            pageKinds = Enumerable.Repeat("ocr", input.Items.Count).ToArray(),
            fitsOdcPayload = true,
            languageHints = NullIfBlank(req.Form["languageHints"].FirstOrDefault()) ?? "auto",
            mode = fast ? "fast" : "accurate",
            secondsPerOcrPage = fast ? 2.5 : 4.5,
            estimatedTotalSeconds = Math.Round(input.Items.Count * (fast ? 2.5 : 4.5), 1),
            estimatedParallelSeconds = fast ? 2.5 : 4.5,
            callCount = 1,
            suggestedCalls = new[] { new { startPage = 1, endPage = input.Items.Count, maxPages = input.Items.Count, ocrPages = input.Items.Count, estimatedSeconds = Math.Round(input.Items.Count * (fast ? 2.5 : 4.5), 1) } },
            notes = input.Items.Select((f, i) => $"Page {i + 1}: {f.FileName}").ToArray(),
            warnings = Array.Empty<string>(),
            errors = Array.Empty<string>(),
        };
        return Results.Ok(new
        {
            docId = input.DocId,
            fileName = input.DisplayName,
            sizeBytes = input.TotalBytes,
            planningMs = 1L,
            plan,
        });
    }

    string? hints = req.Form["languageHints"].FirstOrDefault();
    string? mode = req.Form["mode"].FirstOrDefault();
    decimal? spp = decimal.TryParse(req.Form["secondsPerOcrPage"].FirstOrDefault(),
        System.Globalization.CultureInfo.InvariantCulture, out var parsedSpp) ? parsedSpp : null;

    await gate.WaitAsync(req.HttpContext.RequestAborted);
    try
    {
        var sw = Stopwatch.StartNew();
        var primary = input.Items[0];
        var planJson = ocr.GetDocumentPlan(primary.Bytes, primary.FileName, hints, mode, spp);
        sw.Stop();
        var planNode = JsonNode.Parse(planJson);
        return Results.Ok(new
        {
            docId = input.DocId,
            fileName = input.DisplayName,
            sizeBytes = input.TotalBytes,
            planningMs = sw.ElapsedMilliseconds,
            plan = planNode,
        });
    }
    finally
    {
        gate.Release();
    }
});

app.MapPost("/api/extract", async (
    HttpRequest req,
    IDocumentOcr ocr,
    DocumentStore store,
    ExtractionCache extractionCache,
    SemaphoreSlim gate) =>
{
    var input = await ReadDocumentInputAsync(req, store);
    if (input.Error is { } err) return err;

    string? hints = NullIfBlank(req.Form["languageHints"].FirstOrDefault());
    string? pageRangesRaw = NullIfBlank(req.Form["pageRanges"].FirstOrDefault());
    int? startPage = int.TryParse(req.Form["startPage"].FirstOrDefault(), out var sp) && sp > 0 ? sp : null;
    int? maxPages = int.TryParse(req.Form["maxPages"].FirstOrDefault(), out var mp) && mp > 0 ? mp : null;
    bool? includeLineDetails = bool.TryParse(req.Form["includeLineDetails"].FirstOrDefault(), out var ild) ? ild : null;
    string mode = NullIfBlank(req.Form["mode"].FirstOrDefault()) ?? "fast";
    string? outputFormat = NullIfBlank(req.Form["outputFormat"].FirstOrDefault());
    bool runAllPages = bool.TryParse(req.Form["runAllPages"].FirstOrDefault(), out var all) && all;
    int budgetSeconds = int.TryParse(req.Form["budgetSeconds"].FirstOrDefault(), out var bs) && bs is >= 5 and <= 1800 ? bs : 180;
    bool bypassCache = bool.TryParse(req.Form["bypassCache"].FirstOrDefault(), out var bc) && bc;

    if (!PageRangeParser.TryParse(pageRangesRaw, out var ranges, out var rangeError))
        return Results.BadRequest(new { error = rangeError });

    string normalizedRanges = ranges == null
        ? ""
        : string.Join(",", ranges.Select(r => r.Count == 1 ? r.Start.ToString() : $"{r.Start}-{r.Start + r.Count - 1}"));

    string cacheKey = string.Join('|',
        input.DocId,
        hints ?? "auto",
        normalizedRanges,
        startPage?.ToString() ?? "",
        maxPages?.ToString() ?? "",
        includeLineDetails?.ToString() ?? "True",
        mode,
        outputFormat ?? "json",
        runAllPages.ToString(),
        budgetSeconds.ToString());

    if (!bypassCache && extractionCache.TryGet(cacheKey, out var cachedEntry))
    {
        return Results.Ok(new
        {
            docId = input.DocId,
            fileName = input.DisplayName,
            sizeBytes = input.TotalBytes,
            calls = cachedEntry.Calls,
            wallMs = 1L,
            cached = true,
            outputFormat = outputFormat ?? "json",
            result = JsonNode.Parse(cachedEntry.ResultJson),
        });
    }

    await gate.WaitAsync(req.HttpContext.RequestAborted);
    string? previousBudget = Environment.GetEnvironmentVariable("LOCALOCR_TIME_BUDGET_SECONDS");
    try
    {
        Environment.SetEnvironmentVariable("LOCALOCR_TIME_BUDGET_SECONDS", budgetSeconds.ToString());

        var sw = Stopwatch.StartNew();
        var wallBudget = TimeSpan.FromSeconds(budgetSeconds);
        (int calls, string mergedJson) = input.Items.Count > 1
            ? ExtractImageBatch(ocr, input, hints, ranges, startPage, maxPages, includeLineDetails, mode, outputFormat, wallBudget)
            : ranges is { Count: > 0 }
                ? ExtractSelectedRanges(ocr, input.Items[0].Bytes, input.Items[0].FileName, hints, ranges, includeLineDetails, mode, outputFormat, wallBudget)
                : ExtractAllIfRequested(ocr, input.Items[0].Bytes, input.Items[0].FileName, hints, startPage, maxPages, includeLineDetails, mode, outputFormat, runAllPages, wallBudget);
        sw.Stop();

        extractionCache.Put(cacheKey, new CachedExtraction(calls, mergedJson));

        var resultNode = JsonNode.Parse(mergedJson);
        return Results.Ok(new
        {
            docId = input.DocId,
            fileName = input.DisplayName,
            sizeBytes = input.TotalBytes,
            calls,
            wallMs = sw.ElapsedMilliseconds,
            cached = false,
            outputFormat = outputFormat ?? "json",
            result = resultNode,
        });
    }
    finally
    {
        Environment.SetEnvironmentVariable("LOCALOCR_TIME_BUDGET_SECONDS", previousBudget);
        gate.Release();
    }
});

app.MapGet("/api/preview/{docId}/{page:int}", (string docId, int page, int? rotation, DocumentStore store, PreviewCache previewCache) =>
{
    if (!store.TryGet(docId, out var doc)) return Results.NotFound(new { error = "Document session expired or not found." });
    if (page < 1) return Results.BadRequest(new { error = "Page must be >= 1." });

    int rot = rotation ?? 0;
    string key = $"{docId}|{page}|{rot}";
    if (previewCache.TryGet(key, out var cachedPng))
        return Results.File(cachedPng, "image/png");

    try
    {
        byte[]? png;
        if (doc.Items.Count > 1)
        {
            if (page > doc.Items.Count) return BadRequest($"Page {page} exceeds batch count ({doc.Items.Count}).");
            var item = doc.Items[page - 1];
            png = PreviewRenderer.RenderPagePng(item.Bytes, item.FileName, 1, rot);
        }
        else
        {
            var single = doc.Items[0];
            png = PreviewRenderer.RenderPagePng(single.Bytes, single.FileName, page, rot);
        }
        if (png == null)
            return Results.NotFound(new { error = "Preview is only available for PDF, TIFF, and image documents." });

        previewCache.Put(key, png);
        return Results.File(png, "image/png");
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.Run();

static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

static IResult BadRequest(string msg) => Results.BadRequest(new { error = msg });

static async Task<(IReadOnlyList<CachedFileItem> Items, string DisplayName, long TotalBytes, string DocId, IResult? Error)> ReadDocumentInputAsync(
    HttpRequest req, DocumentStore store)
{
    if (!req.HasFormContentType)
        return (Array.Empty<CachedFileItem>(), "", 0, "", BadRequest("Expected multipart/form-data."));

    var form = await req.ReadFormAsync(req.HttpContext.RequestAborted);
    var uploaded = form.Files.Where(f => f.Length > 0).ToList();
    if (uploaded.Count > 0)
    {
        var items = new List<CachedFileItem>(uploaded.Count);
        foreach (var file in uploaded)
        {
            using var ms = new MemoryStream((int)Math.Min(file.Length, 50 * 1024 * 1024));
            await file.CopyToAsync(ms, req.HttpContext.RequestAborted);
            items.Add(new CachedFileItem(ms.ToArray(), Path.GetFileName(file.FileName)));
        }
        var docId = store.Put(items);
        var display = items.Count == 1 ? items[0].FileName : $"{items.Count} images ({items[0].FileName}…)";
        long total = items.Sum(x => (long)x.Bytes.Length);
        return (items, display, total, docId, null);
    }

    var docIdParam = form["docId"].FirstOrDefault();
    if (!string.IsNullOrWhiteSpace(docIdParam) && store.TryGet(docIdParam, out var cached))
        return (cached.Items, cached.DisplayName, cached.TotalBytes, docIdParam, null);

    return (Array.Empty<CachedFileItem>(), "", 0, "", BadRequest("Provide a file upload or a valid docId."));
}

static (int Calls, string MergedJson) ExtractImageBatch(
    IDocumentOcr ocr,
    (IReadOnlyList<CachedFileItem> Items, string DisplayName, long TotalBytes, string DocId, IResult? Error) input,
    string? hints, List<PageRange>? ranges, int? startPage, int? maxPages,
    bool? includeLineDetails, string? mode, string? outputFormat, TimeSpan wallBudget)
{
    var sw = Stopwatch.StartNew();
    bool agent = string.Equals(outputFormat, "agent", StringComparison.OrdinalIgnoreCase);
    var selectedIndices = new List<int>();
    if (ranges is { Count: > 0 })
    {
        foreach (var r in ranges)
            for (int p = r.Start; p < r.Start + r.Count && p <= input.Items.Count; p++)
                selectedIndices.Add(p);
    }
    else
    {
        int first = Math.Max(1, startPage ?? 1);
        int last = maxPages is int m && m > 0 ? Math.Min(input.Items.Count, first + m - 1) : input.Items.Count;
        for (int p = first; p <= last; p++) selectedIndices.Add(p);
    }

    int calls = 0;
    string? currentHints = hints;
    JsonObject? merged = null;
    var agentText = new StringBuilder();
    bool timedOut = false;

    foreach (int pageNum in selectedIndices)
    {
        if (calls > 0 && sw.Elapsed >= wallBudget - TimeSpan.FromSeconds(2))
        {
            timedOut = true;
            break;
        }
        var item = input.Items[pageNum - 1];
        string json = ocr.ExtractDocumentTextAsJson(item.Bytes, item.FileName, currentHints, 1, 1, includeLineDetails, mode, outputFormat);
        calls++;

        var node = JsonNode.Parse(json)?.AsObject();
        if (node == null) continue;
        currentHints ??= DeriveDetectedHints(node);

        if (agent)
        {
            var rawText = node["text"]?.GetValue<string>() ?? "";
            var renumbered = rawText.Replace("--- Page 1", $"--- Page {pageNum} ({item.FileName})", StringComparison.Ordinal);
            if (agentText.Length > 0 && !string.IsNullOrEmpty(renumbered)) agentText.Append("\n\n");
            agentText.Append(renumbered);
            if (merged == null) merged = node;
            else
            {
                AppendArrayItems(merged["warnings"]?.AsArray(), node["warnings"]?.AsArray());
                AppendArrayItems(merged["errors"]?.AsArray(), node["errors"]?.AsArray());
            }
            continue;
        }

        if (node["pages"] is JsonArray np)
            foreach (var p in np)
                if (p is JsonObject po) po["pageNumber"] = pageNum;

        if (merged == null)
        {
            merged = node;
            if (merged["document"] is JsonObject doc)
            {
                doc["fileName"] = input.DisplayName;
                doc["detectedFormat"] = "image-batch";
                doc["sizeBytes"] = input.TotalBytes;
                doc["pageCount"] = input.Items.Count;
            }
        }
        else
        {
            AppendArrayItems(merged["pages"]?.AsArray(), node["pages"]?.AsArray());
            AppendArrayItems(merged["warnings"]?.AsArray(), node["warnings"]?.AsArray());
            AppendArrayItems(merged["errors"]?.AsArray(), node["errors"]?.AsArray());
            if (merged["processing"] is JsonObject fp && node["processing"] is JsonObject mp)
            {
                fp["pagesProcessed"] = (fp["pagesProcessed"]?.GetValue<int>() ?? 0) + (mp["pagesProcessed"]?.GetValue<int>() ?? 0);
                fp["durationMs"] = (fp["durationMs"]?.GetValue<long>() ?? 0) + (mp["durationMs"]?.GetValue<long>() ?? 0);
                MergeRecognizers(fp, mp);
            }
        }
    }

    if (merged == null) return (calls, "{}");

    if (agent)
    {
        merged["pageCount"] = input.Items.Count;
        merged["fileName"] = input.DisplayName;
        merged["startPage"] = selectedIndices.FirstOrDefault();
        merged["endPage"] = selectedIndices.Take(calls).LastOrDefault();
        merged["text"] = agentText.ToString();
        if (timedOut) merged["nextStartPage"] = selectedIndices[calls];
        else merged.Remove("nextStartPage");
        merged["status"] = timedOut ? "partial" : FinalAgentStatus(merged);
    }
    else
    {
        if (merged["processing"] is JsonObject fp)
        {
            fp["startPage"] = selectedIndices.FirstOrDefault();
            fp["endPage"] = selectedIndices.Take(calls).LastOrDefault();
            fp["truncated"] = timedOut;
            if (timedOut)
            {
                fp["nextStartPage"] = selectedIndices[calls];
                merged["warnings"]?.AsArray().Add(new JsonObject { ["code"] = "TIME_BUDGET_REACHED", ["message"] = $"Stopped before image {selectedIndices[calls]} to stay within the {wallBudget.TotalSeconds:0}s budget." });
            }
            else fp.Remove("nextStartPage");
        }
        merged["status"] = FinalJsonStatus(merged);
    }

    return (calls, merged.ToJsonString());
}

static (int Calls, string MergedJson) ExtractSelectedRanges(
    IDocumentOcr ocr, byte[] bytes, string fileName, string? hints,
    List<PageRange> ranges, bool? includeLineDetails, string? mode, string? outputFormat, TimeSpan wallBudget)
{
    var sw = Stopwatch.StartNew();
    const int MaxSafetyCalls = 60;
    bool agent = string.Equals(outputFormat, "agent", StringComparison.OrdinalIgnoreCase);
    int calls = 0;
    string? currentHints = hints;
    JsonObject? merged = null;
    var agentText = new StringBuilder();
    bool budgetReached = false;
    int? resumePage = null;

    foreach (var range in ranges)
    {
        int curStart = range.Start;
        int rangeEnd = range.Start + range.Count - 1;
        while (curStart <= rangeEnd && calls < MaxSafetyCalls)
        {
            if (calls > 0 && sw.Elapsed >= wallBudget - TimeSpan.FromSeconds(3))
            {
                budgetReached = true;
                resumePage = curStart;
                break;
            }
            int remaining = rangeEnd - curStart + 1;
            string json = ocr.ExtractDocumentTextAsJson(
                bytes, fileName, currentHints, curStart, remaining, includeLineDetails, mode, outputFormat);
            calls++;

            var node = JsonNode.Parse(json)?.AsObject();
            if (node == null)
                return (calls, merged?.ToJsonString() ?? json);

            currentHints ??= DeriveDetectedHints(node);

            if (merged == null)
            {
                merged = node;
                if (agent)
                    agentText.Append(node["text"]?.GetValue<string>() ?? "");
            }
            else if (agent)
            {
                var chunkText = node["text"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(chunkText))
                {
                    if (agentText.Length > 0) agentText.Append("\n\n");
                    agentText.Append(chunkText);
                }
                AppendArrayItems(merged["warnings"]?.AsArray(), node["warnings"]?.AsArray());
                AppendArrayItems(merged["errors"]?.AsArray(), node["errors"]?.AsArray());
                merged["endPage"] = node["endPage"]?.DeepClone();
            }
            else
            {
                AppendArrayItems(merged["pages"]?.AsArray(), node["pages"]?.AsArray());
                AppendArrayItems(merged["warnings"]?.AsArray(), node["warnings"]?.AsArray());
                AppendArrayItems(merged["errors"]?.AsArray(), node["errors"]?.AsArray());
                if (merged["processing"] is JsonObject fp && node["processing"] is JsonObject mp)
                {
                    fp["pagesProcessed"] = (fp["pagesProcessed"]?.GetValue<int>() ?? 0) + (mp["pagesProcessed"]?.GetValue<int>() ?? 0);
                    fp["endPage"] = mp["endPage"]?.DeepClone();
                    fp["durationMs"] = (fp["durationMs"]?.GetValue<long>() ?? 0) + (mp["durationMs"]?.GetValue<long>() ?? 0);
                    MergeRecognizers(fp, mp);
                }
            }

            // Only continue inside this range if the budget interrupted before rangeEnd.
            int? next = agent
                ? node["nextStartPage"]?.GetValue<int?>()
                : node["processing"]?["nextStartPage"]?.GetValue<int?>();
            bool truncated = !agent && (node["processing"]?["truncated"]?.GetValue<bool>() ?? false);
            if (next is int nextPage && nextPage > curStart && nextPage <= rangeEnd && (truncated || agent))
            {
                if (node["errors"]?.AsArray().Count > 0) break;
                if (sw.Elapsed >= wallBudget - TimeSpan.FromSeconds(3))
                {
                    budgetReached = true;
                    resumePage = nextPage;
                    break;
                }
                curStart = nextPage;
            }
            else
            {
                break;
            }
        }
        if (budgetReached) break;
    }

    if (merged == null)
        return (calls, "{}");

    if (agent)
    {
        merged["text"] = agentText.ToString();
        if (resumePage.HasValue) merged["nextStartPage"] = resumePage.Value;
        else merged.Remove("nextStartPage");
        merged["status"] = budgetReached ? "partial" : FinalAgentStatus(merged);
    }
    else
    {
        if (merged["processing"] is JsonObject fp)
        {
            if (resumePage.HasValue) fp["nextStartPage"] = resumePage.Value;
            else fp.Remove("nextStartPage");
            fp["truncated"] = budgetReached;
            fp["startPage"] = ranges[0].Start;
            int? lastExtracted = merged["pages"]?.AsArray().LastOrDefault()?["pageNumber"]?.GetValue<int?>();
            if (lastExtracted.HasValue) fp["endPage"] = lastExtracted.Value;
        }
        merged["status"] = FinalJsonStatus(merged);
    }

    return (calls, merged.ToJsonString());
}

static string FinalAgentStatus(JsonObject merged)
{
    bool hasErrors = merged["errors"]?.AsArray().Count > 0;
    bool hasText = !string.IsNullOrWhiteSpace(merged["text"]?.GetValue<string>());
    return hasErrors && !hasText ? "failed" : hasErrors ? "partial" : "success";
}

static string FinalJsonStatus(JsonObject merged)
{
    int pageCount = merged["pages"]?.AsArray().Count ?? 0;
    bool hasErrors = merged["errors"]?.AsArray().Count > 0;
    bool anyPartial = merged["pages"]?.AsArray().Any(p =>
        p?["status"]?.GetValue<string>() is "partial" or "error" or "skipped") ?? false;
    bool truncated = merged["processing"]?["truncated"]?.GetValue<bool>() ?? false;
    if (hasErrors && pageCount == 0) return "failed";
    if (hasErrors || truncated || anyPartial) return "partial";
    return "success";
}

static (int Calls, string MergedJson) ExtractAllIfRequested(
    IDocumentOcr ocr, byte[] bytes, string fileName, string? hints,
    int? startPage, int? maxPages, bool? includeLineDetails, string? mode, string? outputFormat, bool runAllPages, TimeSpan wallBudget)
{
    var sw = Stopwatch.StartNew();
    const int MaxSafetyCalls = 50;
    bool agent = string.Equals(outputFormat, "agent", StringComparison.OrdinalIgnoreCase);

    string firstJson = ocr.ExtractDocumentTextAsJson(bytes, fileName, hints, startPage, maxPages, includeLineDetails, mode, outputFormat);
    if (!runAllPages) return (1, firstJson);

    var first = JsonNode.Parse(firstJson)?.AsObject();
    if (first == null) return (1, firstJson);

    int calls = 1;
    string? carriedHints = hints ?? DeriveDetectedHints(first);

    if (agent)
    {
        var text = new StringBuilder(first["text"]?.GetValue<string>() ?? "");
        int? next = first["nextStartPage"]?.GetValue<int?>();
        while (next is int nextPage && calls < MaxSafetyCalls && sw.Elapsed < wallBudget - TimeSpan.FromSeconds(3))
        {
            var moreJson = ocr.ExtractDocumentTextAsJson(bytes, fileName, carriedHints, nextPage, maxPages, includeLineDetails, mode, outputFormat);
            calls++;
            var more = JsonNode.Parse(moreJson)?.AsObject();
            if (more == null) break;
            carriedHints ??= DeriveDetectedHints(more);

            var chunkText = more["text"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(chunkText))
            {
                if (text.Length > 0) text.Append("\n\n");
                text.Append(chunkText);
            }
            AppendArrayItems(first["warnings"]?.AsArray(), more["warnings"]?.AsArray());
            AppendArrayItems(first["errors"]?.AsArray(), more["errors"]?.AsArray());
            first["endPage"] = more["endPage"]?.DeepClone();
            first["nextStartPage"] = more["nextStartPage"]?.DeepClone();
            first["status"] = CombineStatus(first["status"]?.GetValue<string>(), more["status"]?.GetValue<string>(), first["errors"]?.AsArray());
            next = more["nextStartPage"]?.GetValue<int?>();
        }
        first["text"] = text.ToString();
        return (calls, first.ToJsonString());
    }

    int? nextJsonPage = first["processing"]?["nextStartPage"]?.GetValue<int?>();
    while (nextJsonPage is int nextPage && calls < MaxSafetyCalls && sw.Elapsed < wallBudget - TimeSpan.FromSeconds(3))
    {
        var moreJson = ocr.ExtractDocumentTextAsJson(bytes, fileName, carriedHints, nextPage, maxPages, includeLineDetails, mode, outputFormat);
        calls++;
        var more = JsonNode.Parse(moreJson)?.AsObject();
        if (more == null) break;
        carriedHints ??= DeriveDetectedHints(more);

        AppendArrayItems(first["pages"]?.AsArray(), more["pages"]?.AsArray());
        AppendArrayItems(first["warnings"]?.AsArray(), more["warnings"]?.AsArray());
        AppendArrayItems(first["errors"]?.AsArray(), more["errors"]?.AsArray());

        if (first["processing"] is JsonObject fp && more["processing"] is JsonObject mp)
        {
            fp["pagesProcessed"] = (fp["pagesProcessed"]?.GetValue<int>() ?? 0) + (mp["pagesProcessed"]?.GetValue<int>() ?? 0);
            fp["endPage"] = mp["endPage"]?.DeepClone();
            fp["nextStartPage"] = mp["nextStartPage"]?.DeepClone();
            fp["truncated"] = mp["truncated"]?.DeepClone();
            fp["durationMs"] = (fp["durationMs"]?.GetValue<long>() ?? 0) + (mp["durationMs"]?.GetValue<long>() ?? 0);
            MergeRecognizers(fp, mp);
        }

        first["status"] = CombineStatus(first["status"]?.GetValue<string>(), more["status"]?.GetValue<string>(), first["errors"]?.AsArray());
        nextJsonPage = more["processing"]?["nextStartPage"]?.GetValue<int?>();
    }

    return (calls, first.ToJsonString());
}

static void MergeRecognizers(JsonObject targetProc, JsonObject sourceProc)
{
    if (sourceProc["recognizersUsed"] is not JsonArray mr || targetProc["recognizersUsed"] is not JsonArray fr) return;
    var existing = fr.Select(x => x?.GetValue<string>()).Where(x => x != null).ToHashSet();
    foreach (var r in mr)
    {
        var val = r?.GetValue<string>();
        if (val != null && existing.Add(val)) fr.Add(val);
    }
}

static string? DeriveDetectedHints(JsonObject result)
{
    var scriptToCode = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Devanagari"] = "hi", ["Tamil"] = "ta", ["Telugu"] = "te", ["Kannada"] = "kn",
        ["Bengali"] = "bn", ["Gujarati"] = "gu", ["Gurmukhi"] = "pa",
        ["Odia"] = "or", ["Malayalam"] = "ml",
    };

    var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    if (result["pages"] is JsonArray pages)
    {
        foreach (var p in pages)
        {
            if (p?["stats"]?["scripts"] is not JsonObject scripts) continue;
            foreach (var kv in scripts)
            {
                if (scriptToCode.TryGetValue(kv.Key, out var code) && kv.Value?.GetValue<int>() is int n && n > 0)
                    counts[code] = counts.GetValueOrDefault(code) + n;
            }
        }
    }

    var codes = counts.Where(kv => kv.Value >= 2).OrderByDescending(kv => kv.Value).Select(kv => kv.Key).ToList();
    if (codes.Count == 0 && result["warnings"] is JsonArray warns)
    {
        var recToCode = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["devanagari"] = "hi", ["tamil"] = "ta", ["telugu"] = "te", ["kannada"] = "kn",
            ["bengali"] = "bn", ["assamese"] = "as", ["gujarati"] = "gu", ["gurmukhi"] = "pa",
            ["odia"] = "or", ["malayalam"] = "ml",
        };
        foreach (var w in warns)
        {
            string? msg = w?.GetValue<string>();
            if (msg == null || !msg.Contains("SCRIPT_AUTO_DETECTED", StringComparison.Ordinal)) continue;
            foreach (var kv in recToCode)
                if (msg.Contains(kv.Key, StringComparison.OrdinalIgnoreCase) && !codes.Contains(kv.Value))
                    codes.Add(kv.Value);
        }
    }
    if (codes.Count == 0) return null;
    codes.Add("en");
    return string.Join(',', codes);
}

static void AppendArrayItems(JsonArray? target, JsonArray? source)
{
    if (target == null || source == null) return;
    foreach (var item in source.ToList())
    {
        source.Remove(item);
        target.Add(item);
    }
}

static string CombineStatus(string? firstStatus, string? latestStatus, JsonArray? errors)
{
    if (latestStatus == "success" && (errors == null || errors.Count == 0) && firstStatus == "success")
        return "success";
    return latestStatus ?? firstStatus ?? "partial";
}

/// <summary>Pre-warms detector, orientation, and fast Latin ONNX sessions right after startup so the first UI upload has no cold-start hit.</summary>
internal sealed class ModelWarmupService(
    IDocumentOcr ocr,
    SemaphoreSlim gate,
    ILogger<ModelWarmupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        try
        {
            await gate.WaitAsync(stoppingToken);
            try
            {
                var sw = Stopwatch.StartNew();
                var tinyPng = SampleGenerator.CreateWarmupPng();
                ocr.ExtractDocumentTextAsJson(tinyPng, "warmup.png", "en", 1, 1, false, "fast", "agent");
                sw.Stop();
                logger.LogInformation("ONNX models pre-warmed in {Ms} ms (arena enabled)", sw.ElapsedMilliseconds);
            }
            finally
            {
                gate.Release();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Model pre-warmup skipped");
        }
    }
}

internal sealed record PageRange(int Start, int Count);

internal static class PageRangeParser
{
    public static bool TryParse(string? raw, out List<PageRange>? ranges, out string? error)
    {
        ranges = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw) || string.Equals(raw.Trim(), "all", StringComparison.OrdinalIgnoreCase))
            return true;

        var intervals = new List<(int Start, int End)>();
        var tokens = raw.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var rawToken in tokens)
        {
            var token = rawToken.Replace("..", "-", StringComparison.Ordinal).Replace("–", "-", StringComparison.Ordinal).Trim();
            if (token.Length == 0) continue;

            int dash = token.IndexOf('-');
            if (dash < 0)
            {
                if (!int.TryParse(token, out int page) || page < 1)
                {
                    error = $"Invalid page number '{rawToken}'. Use page numbers or ranges like 1-4, 28-30.";
                    return false;
                }
                intervals.Add((page, page));
            }
            else
            {
                var left = token[..dash].Trim();
                var right = token[(dash + 1)..].Trim();
                if (!int.TryParse(left, out int start) || !int.TryParse(right, out int end) || start < 1 || end < start)
                {
                    error = $"Invalid page range '{rawToken}'. Use ascending ranges like 1-4, 28-30.";
                    return false;
                }
                intervals.Add((start, end));
            }
        }

        if (intervals.Count == 0) return true;
        intervals.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.End.CompareTo(b.End));

        var merged = new List<PageRange>();
        var cur = intervals[0];
        for (int i = 1; i < intervals.Count; i++)
        {
            var next = intervals[i];
            if (next.Start <= cur.End + 1)
                cur = (cur.Start, Math.Max(cur.End, next.End));
            else
            {
                merged.Add(new PageRange(cur.Start, cur.End - cur.Start + 1));
                cur = next;
            }
        }
        merged.Add(new PageRange(cur.Start, cur.End - cur.Start + 1));
        ranges = merged;
        return true;
    }
}

internal sealed record CachedFileItem(byte[] Bytes, string FileName);
internal sealed record CachedDocument(IReadOnlyList<CachedFileItem> Items, string DisplayName, long TotalBytes, DateTimeOffset LastAccessUtc);
internal sealed record CachedExtraction(int Calls, string ResultJson);

internal class LruCache<TValue>(int maxEntries)
{
    private readonly object _lock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, TValue Value)>> _map = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, TValue Value)> _order = new();

    public bool TryGet(string key, out TValue value)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _order.Remove(node);
                _order.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
        }
        value = default!;
        return false;
    }

    public void Put(string key, TValue value)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                _order.Remove(existing);
                existing.Value = (key, value);
                _order.AddFirst(existing);
                return;
            }
            var node = _order.AddFirst((key, value));
            _map[key] = node;
            while (_map.Count > maxEntries && _order.Last is { } last)
            {
                _order.RemoveLast();
                _map.Remove(last.Value.Key);
            }
        }
    }
}

internal sealed class ExtractionCache() : LruCache<CachedExtraction>(24);
internal sealed class PreviewCache() : LruCache<byte[]>(24);

internal sealed class DocumentStore
{
    private const int MaxEntries = 8;
    private readonly ConcurrentDictionary<string, CachedDocument> _docs = new();

    public string Put(byte[] bytes, string fileName) => Put(new[] { new CachedFileItem(bytes, fileName) });

    public string Put(IReadOnlyList<CachedFileItem> items)
    {
        using var inc = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var item in items) inc.AppendData(item.Bytes);
        var hash = Convert.ToHexString(inc.GetHashAndReset()).ToLowerInvariant()[..16];
        var display = items.Count == 1 ? items[0].FileName : $"{items.Count}-images";
        var id = $"{hash}-{Sanitize(display)}";
        long total = items.Sum(x => (long)x.Bytes.Length);
        _docs[id] = new CachedDocument(items, items.Count == 1 ? items[0].FileName : $"{items.Count} images ({items[0].FileName}…)", total, DateTimeOffset.UtcNow);
        Trim();
        return id;
    }

    public bool TryGet(string docId, out CachedDocument doc)
    {
        if (_docs.TryGetValue(docId, out var found))
        {
            doc = found with { LastAccessUtc = DateTimeOffset.UtcNow };
            _docs[docId] = doc;
            return true;
        }
        doc = default!;
        return false;
    }

    private void Trim()
    {
        if (_docs.Count <= MaxEntries) return;
        foreach (var old in _docs.OrderBy(kv => kv.Value.LastAccessUtc).Take(_docs.Count - MaxEntries))
            _docs.TryRemove(old.Key, out _);
    }

    private static string Sanitize(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
            if (char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_') sb.Append(ch);
        return sb.Length > 40 ? sb.ToString()[..40] : sb.ToString();
    }
}

internal static class PreviewRenderer
{
    public static byte[]? RenderPagePng(byte[] bytes, string fileName, int page, int rotationDegrees)
    {
        SKBitmap? bmp = null;
        try
        {
            if (IsPdf(bytes))
            {
                int count = Conversion.GetPageCount(bytes);
                if (page > count) throw new ArgumentOutOfRangeException(nameof(page), $"Page {page} exceeds PDF page count ({count}).");
                bmp = Conversion.ToImage(bytes, page - 1, null, new RenderOptions(Dpi: 150, BackgroundColor: SKColors.White));
            }
            else if (IsTiff(bytes))
            {
                bmp = DecodeTiffFrame(bytes, page - 1);
            }
            else if (IsSkiaImage(bytes))
            {
                if (page != 1) throw new ArgumentOutOfRangeException(nameof(page), "Single-frame images only have page 1.");
                bmp = DecodeRasterImageWithExif(bytes);
            }
            else
            {
                return null;
            }

            int normRot = ((rotationDegrees % 360) + 360) % 360;
            if (normRot is 90 or 180 or 270)
            {
                var rotated = RotateClockwise(bmp, normRot);
                bmp.Dispose();
                bmp = rotated;
            }

            int longest = Math.Max(bmp.Width, bmp.Height);
            if (longest > 2200)
            {
                float scale = 2200f / longest;
                var scaled = new SKBitmap(Math.Max(1, (int)(bmp.Width * scale)), Math.Max(1, (int)(bmp.Height * scale)));
                using (var c = new SKCanvas(scaled))
                {
                    c.Clear(SKColors.White);
                    using var img = SKImage.FromBitmap(bmp);
                    c.DrawImage(img, new SKRect(0, 0, scaled.Width, scaled.Height), new SKSamplingOptions(SKFilterMode.Linear));
                }
                bmp.Dispose();
                bmp = scaled;
            }

            using var outImg = SKImage.FromBitmap(bmp);
            using var encoded = outImg.Encode(SKEncodedImageFormat.Png, 90);
            return encoded.ToArray();
        }
        finally
        {
            bmp?.Dispose();
        }
    }

    private static bool IsPdf(byte[] b) => b.Length >= 5 && b[0] == '%' && b[1] == 'P' && b[2] == 'D' && b[3] == 'F' && b[4] == '-';
    private static bool IsTiff(byte[] b) => b.Length >= 4 && ((b[0] == 'I' && b[1] == 'I' && b[2] == 42 && b[3] == 0) || (b[0] == 'M' && b[1] == 'M' && b[2] == 0 && b[3] == 42));
    private static bool IsSkiaImage(byte[] b)
    {
        if (b.Length < 4) return false;
        if (b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G') return true;
        if (b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return true;
        if (b[0] == 'B' && b[1] == 'M') return true;
        if (b[0] == 'G' && b[1] == 'I' && b[2] == 'F') return true;
        return b.Length >= 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P';
    }

    private static SKBitmap DecodeRasterImageWithExif(byte[] bytes)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(bytes))
            ?? throw new InvalidDataException("Image could not be decoded.");
        var bmp = SKBitmap.Decode(codec) ?? throw new InvalidDataException("Image pixels could not be decoded.");
        var rot = codec.EncodedOrigin switch
        {
            SKEncodedOrigin.RightTop => 90,
            SKEncodedOrigin.BottomRight => 180,
            SKEncodedOrigin.LeftBottom => 270,
            _ => 0,
        };
        if (rot == 0) return bmp;
        var upright = RotateClockwise(bmp, rot);
        bmp.Dispose();
        return upright;
    }

    private static SKBitmap DecodeTiffFrame(byte[] data, int index)
    {
        Tiff.SetErrorHandler(new QuietTiffErrors());
        using var tiff = Tiff.ClientOpen("in-memory", "r", new MemoryStream(data, writable: false), new TiffStream())
            ?? throw new InvalidDataException("The TIFF could not be opened.");
        if (!tiff.SetDirectory((short)index)) throw new InvalidDataException($"TIFF page {index + 1} not found.");
        int w = tiff.GetField(TiffTag.IMAGEWIDTH)[0].ToInt();
        int h = tiff.GetField(TiffTag.IMAGELENGTH)[0].ToInt();
        var raster = new int[w * h];
        if (!tiff.ReadRGBAImageOriented(w, h, raster, Orientation.TOPLEFT))
            throw new InvalidDataException($"TIFF page {index + 1} could not be decoded.");
        var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
        unsafe
        {
            var dst = (byte*)bmp.GetPixels().ToPointer();
            int stride = bmp.RowBytes;
            for (int y = 0; y < h; y++)
            {
                var row = dst + (long)y * stride;
                for (int x = 0; x < w; x++)
                {
                    int px = raster[y * w + x];
                    row[x * 4] = (byte)Tiff.GetB(px);
                    row[x * 4 + 1] = (byte)Tiff.GetG(px);
                    row[x * 4 + 2] = (byte)Tiff.GetR(px);
                    row[x * 4 + 3] = 255;
                }
            }
        }
        return bmp;
    }

    private static SKBitmap RotateClockwise(SKBitmap src, int degrees)
    {
        bool swap = degrees is 90 or 270;
        var dst = new SKBitmap(new SKImageInfo(swap ? src.Height : src.Width, swap ? src.Width : src.Height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using var canvas = new SKCanvas(dst);
        canvas.Clear(SKColors.White);
        switch (degrees)
        {
            case 90: canvas.Translate(src.Height, 0); break;
            case 180: canvas.Translate(src.Width, src.Height); break;
            case 270: canvas.Translate(0, src.Width); break;
        }
        canvas.RotateDegrees(degrees);
        using var img = SKImage.FromBitmap(src);
        canvas.DrawImage(img, 0, 0, SKSamplingOptions.Default);
        return dst;
    }

    private sealed class QuietTiffErrors : TiffErrorHandler
    {
        public override void WarningHandler(Tiff tif, string method, string format, params object[] args) { }
        public override void WarningHandlerExt(Tiff tif, object clientData, string method, string format, params object[] args) { }
    }
}

internal static class SampleGenerator
{
    public static byte[] CreateWarmupPng()
    {
        using var bmp = new SKBitmap(320, 80);
        using var c = new SKCanvas(bmp);
        c.Clear(SKColors.White);
        using var tf = SKTypeface.FromFamilyName("Arial", SKFontStyle.Normal) ?? SKTypeface.Default;
        using var font = new SKFont(tf, 26);
        using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
        c.DrawText("WARMUP OK", 20, 50, SKTextAlign.Left, font, paint);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 85);
        return data.ToArray();
    }

    public static byte[] CreateSampleReceiptPng()
    {
        using var bmp = new SKBitmap(1240, 960);
        using var c = new SKCanvas(bmp);
        c.Clear(SKColors.White);

        using var typeface = SKTypeface.FromFamilyName("Arial", SKFontStyle.Normal) ?? SKTypeface.Default;
        using var boldTypeface = SKTypeface.FromFamilyName("Arial", SKFontStyle.Bold) ?? typeface;
        using var h1 = new SKFont(boldTypeface, 36);
        using var h2 = new SKFont(boldTypeface, 24);
        using var body = new SKFont(typeface, 22);
        using var darkPaint = new SKPaint { Color = new SKColor(18, 24, 38), IsAntialias = true };
        using var mutedPaint = new SKPaint { Color = new SKColor(80, 90, 108), IsAntialias = true };
        using var linePaint = new SKPaint { Color = new SKColor(200, 210, 224), StrokeWidth = 2 };

        c.DrawText("LAND REGISTRATION RECEIPT", 70, 90, SKTextAlign.Left, h1, darkPaint);
        c.DrawText("Sub-Registrar Office, Pune District", 70, 130, SKTextAlign.Left, body, mutedPaint);
        c.DrawLine(70, 160, 1170, 160, linePaint);

        c.DrawText("Document No: 2026/PUN/44190", 70, 220, SKTextAlign.Left, body, darkPaint);
        c.DrawText("Date: 14-12-2026", 760, 220, SKTextAlign.Left, body, darkPaint);
        c.DrawText("Applicant: Aarav Mehta", 70, 265, SKTextAlign.Left, body, darkPaint);
        c.DrawText("Village: Baner, Taluka Haveli", 760, 265, SKTextAlign.Left, body, darkPaint);

        c.DrawText("Schedule of Fees", 70, 355, SKTextAlign.Left, h2, darkPaint);
        c.DrawLine(70, 380, 1170, 380, linePaint);

        string[] headers = { "Particulars", "Survey No", "Area", "Amount (INR)" };
        int[] xs = { 80, 480, 740, 960 };
        for (int i = 0; i < headers.Length; i++)
            c.DrawText(headers[i], xs[i], 425, SKTextAlign.Left, h2, darkPaint);
        c.DrawLine(70, 445, 1170, 445, linePaint);

        string[][] rows =
        {
            new[] { "Stamp Duty", "142/B", "1,250 sq ft", "42,500.00" },
            new[] { "Registration Fee", "142/B", "1,250 sq ft", "30,000.00" },
            new[] { "Scanning Charges", "142/B", "12 pages", "360.00" },
            new[] { "Total Paid", "-", "-", "72,860.00" },
        };

        int y = 495;
        foreach (var r in rows)
        {
            for (int i = 0; i < r.Length; i++)
                c.DrawText(r[i], xs[i], y, SKTextAlign.Left, body, darkPaint);
            y += 58;
            c.DrawLine(70, y - 35, 1170, y - 35, linePaint);
        }

        c.DrawText("Verified locally with zero external API calls.", 70, 860, SKTextAlign.Left, body, mutedPaint);

        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 95);
        return data.ToArray();
    }
}
