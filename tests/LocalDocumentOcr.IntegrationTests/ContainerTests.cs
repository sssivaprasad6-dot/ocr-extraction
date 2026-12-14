using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PDFtoImage;
using SkiaSharp;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace LocalDocumentOcr.IntegrationTests;

/// <summary>
/// Calls the library exactly as ODC does (public <see cref="IDocumentOcr"/> surface, synchronous, one call at a time)
/// and checks the platform limits that Docker cannot enforce: 95 s per call, the 5.5 MB payload and /tmp usage.
/// The 1 GB memory limit is enforced by `docker run --memory=1g`; the peak working set is also asserted.
/// </summary>
public class ContainerTests(ITestOutputHelper output)
{
    private const double OdcTimeoutSeconds = 95;
    private const long OdcPayloadBytes = 5_500_000;
    private const long OdcMemoryBytes = 1024L * 1024 * 1024;

    private static readonly IDocumentOcr Sut = new DocumentOcr(NullLogger.Instance);

    private static string Sample(string name) => Path.Combine(AppContext.BaseDirectory, "samples", name);

    /// <summary>One ODC-style call with every limit checked.</summary>
    private JsonElement Call(byte[] bytes, string name, string? hints = null, int? startPage = null, int? maxPages = null)
    {
        long tmpBefore = TempBytes();
        var sw = Stopwatch.StartNew();
        string json = Sut.ExtractDocumentTextAsJson(bytes, name, hints, startPage, maxPages);
        sw.Stop();

        long payload = (bytes.LongLength + 2) / 3 * 4 + Encoding.UTF8.GetByteCount(json);
        long peak = Process.GetCurrentProcess().PeakWorkingSet64;
        output.WriteLine($"{name} start={startPage ?? 1}: {sw.Elapsed.TotalSeconds:F1} s, payload {payload / 1024} KB, peak RSS {peak / 1048576} MB");

        Assert.True(sw.Elapsed.TotalSeconds < OdcTimeoutSeconds, $"call took {sw.Elapsed.TotalSeconds:F1} s");
        Assert.True(peak < OdcMemoryBytes, $"peak working set {peak / 1048576} MB");
        if (bytes.Length < 4_000_000) Assert.True(payload < OdcPayloadBytes, $"payload {payload} bytes");
        Assert.True(TempBytes() - tmpBefore < 64L * 1024 * 1024, "the library should not write large temp files");

        var doc = JsonDocument.Parse(json).RootElement;
        foreach (var e in doc.GetProperty("errors").EnumerateArray()) output.WriteLine("  error: " + e);
        foreach (var w in doc.GetProperty("warnings").EnumerateArray()) output.WriteLine("  warning: " + w);
        return doc;
    }

    private static long TempBytes()
    {
        try
        {
            return new DirectoryInfo(Path.GetTempPath()).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        }
        catch { return 0; }
    }

    private static string AllText(JsonElement r) =>
        string.Join("\n", r.GetProperty("pages").EnumerateArray().Select(p => p.GetProperty("text").GetString()));

    private static byte[] AgreementPdf()
    {
        var b = new PdfDocumentBuilder();
        var font = b.AddStandard14Font(Standard14Font.Helvetica);
        var p = b.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
        p.AddText("AGREEMENT FOR SALE", 18, new PdfPoint(60, 780), font);
        p.AddText("Registration number 2024/PUNE/88213", 12, new PdfPoint(60, 750), font);
        return b.Build();
    }

    [Fact]
    public void Engine_info_reports_models_and_no_external_calls()
    {
        var info = JsonDocument.Parse(Sut.GetEngineInfo()).RootElement;
        output.WriteLine(info.ToString());
        Assert.Equal("none", info.GetProperty("externalCalls").GetString());
        Assert.True(info.GetProperty("detector").GetProperty("available").GetBoolean(), "models folder missing from the package");
    }

    [Fact]
    public void Digital_pdf_is_read_from_its_text_layer()
    {
        var r = Call(AgreementPdf(), "agreement.pdf");
        Assert.Equal("success", r.GetProperty("status").GetString());
        Assert.Equal("pdf-text", r.GetProperty("pages")[0].GetProperty("source").GetString());
        Assert.Contains("2024/PUNE/88213", AllText(r));
    }

    [Fact]
    public void Onnx_runtime_and_skia_native_libraries_work_on_linux()
    {
        // Render the PDF with PDFium and OCR the bitmap: exercises PDFium, SkiaSharp and ONNX Runtime natives.
        using var bmp = Conversion.ToImage(AgreementPdf(), 0, null, new RenderOptions(Dpi: 150, BackgroundColor: SKColors.White));
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 100);
        var r = Call(data.ToArray(), "agreement.png", "en");
        Assert.Equal("success", r.GetProperty("status").GetString());
        var text = AllText(r);
        Assert.Contains("AGREEMENT FOR SALE", text);
        Assert.Contains("88213", text);
    }

    [Fact]
    public void Id_card_sample()
    {
        if (!File.Exists(Sample("PAN_Front.png"))) Assert.Skip("samples not copied");
        var r = Call(File.ReadAllBytes(Sample("PAN_Front.png")), "PAN_Front.png", "hi,en");
        Assert.Equal("success", r.GetProperty("status").GetString());
        Assert.Contains("INCOME TAX DEPARTMENT", AllText(r).ToUpperInvariant());
    }

    [Fact]
    public void Scanned_deed_is_processed_in_resumable_chunks_within_limits()
    {
        if (!File.Exists(Sample("ap-deed.pdf"))) Assert.Skip("samples not copied");
        var bytes = File.ReadAllBytes(Sample("ap-deed.pdf"));

        var first = Call(bytes, "ap-deed.pdf", "te,en");
        Assert.NotEqual("failed", first.GetProperty("status").GetString());
        var proc = first.GetProperty("processing");
        Assert.True(proc.GetProperty("pagesProcessed").GetInt32() >= 1);
        Assert.Contains("ప", AllText(first)); // Telugu actually recognised

        if (proc.TryGetProperty("nextStartPage", out var next) && next.ValueKind == JsonValueKind.Number)
        {
            var second = Call(bytes, "ap-deed.pdf", "te,en", startPage: next.GetInt32());
            Assert.Equal(next.GetInt32(), second.GetProperty("pages")[0].GetProperty("pageNumber").GetInt32());
        }
    }

    [Fact]
    public void Script_without_native_tesseract_degrades_gracefully()
    {
        var r = Call(AgreementPdf(), "agreement.pdf", "bn,en");
        Assert.Equal("success", r.GetProperty("status").GetString());
        var info = JsonDocument.Parse(Sut.GetEngineInfo()).RootElement;
        if (!info.GetProperty("tesseract").GetProperty("loaded").GetBoolean())
            Assert.Contains(r.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("code").GetString() == "RECOGNIZER_UNAVAILABLE");
    }

    [Fact]
    public void Oversized_and_garbage_inputs_return_json_not_exceptions()
    {
        var big = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("line of text\n", 450_000)));
        var r = Call(big, "big.txt");
        Assert.Contains(r.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("code").GetString() == "INPUT_EXCEEDS_ODC_PAYLOAD");

        var g = Call(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, "x.bin");
        Assert.Equal("failed", g.GetProperty("status").GetString());
    }
}

public class PlanAndAgentTests(ITestOutputHelper output)
{
    private static readonly IDocumentOcr Sut = new DocumentOcr(NullLogger.Instance);

    [Fact]
    public void Plan_then_run_one_suggested_call_in_agent_format()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "samples", "ap-deed.pdf");
        if (!File.Exists(path)) Assert.Skip("samples not copied");
        var bytes = File.ReadAllBytes(path);

        var sw = Stopwatch.StartNew();
        var plan = JsonDocument.Parse(Sut.GetDocumentPlan(bytes, "ap-deed.pdf", "te,en")).RootElement;
        output.WriteLine($"plan in {sw.ElapsedMilliseconds} ms: {plan}");
        Assert.True(sw.Elapsed.TotalSeconds < 15);
        Assert.Equal(10, plan.GetProperty("pageCount").GetInt32());

        var call = plan.GetProperty("suggestedCalls")[0];
        int start = call.GetProperty("startPage").GetInt32(), max = call.GetProperty("maxPages").GetInt32();
        sw.Restart();
        var r = JsonDocument.Parse(Sut.ExtractDocumentTextAsJson(bytes, "ap-deed.pdf", "te,en", start, max, null, null, "agent")).RootElement;
        output.WriteLine($"call 1 in {sw.Elapsed.TotalSeconds:F1} s (estimated {call.GetProperty("estimatedSeconds")})");
        Assert.True(sw.Elapsed.TotalSeconds < 95);
        Assert.Contains("--- Page 1 ---", r.GetProperty("text").GetString());
        Assert.Equal(start + max - 1, r.GetProperty("endPage").GetInt32()); // the whole suggested range fitted in one call
        Assert.Contains("సెటిల్మెంట్", r.GetProperty("text").GetString()); // Telugu body text
    }
}
