using System.Text.Json;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using LocalDocumentOcr.Core;
using SkiaSharp;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using static LocalDocumentOcr.UnitTests.TestHelpers;

namespace LocalDocumentOcr.UnitTests;

public class RobustnessTests
{
    [Theory]
    [InlineData(new byte[0], "EMPTY_INPUT")]
    [InlineData(new byte[] { 1, 2, 0, 4, 5, 0, 7, 8, 9, 0 }, "UNSUPPORTED_FORMAT")]
    [InlineData(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0 }, "LEGACY_OFFICE_FORMAT")]
    public void Bad_input_returns_failed_json_instead_of_throwing(byte[] bytes, string code)
    {
        var r = Run(bytes, "x.bin");
        Assert.Equal("failed", r.GetProperty("status").GetString());
        Assert.Equal(code, r.GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.False(r.GetProperty("processing").GetProperty("externalCallsMade").GetBoolean());
    }

    [Fact]
    public void Null_input_through_the_odc_interface_is_handled()
    {
        IDocumentOcr ocr = Engine;
        var json = ocr.ExtractDocumentTextAsJson(null!, null);
        Assert.Equal("failed", JsonDocument.Parse(json).RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public void Truncated_pdf_is_reported_not_thrown()
    {
        var r = Run("%PDF-1.7\n1 0 obj << /Type /Catalog >>\n"u8.ToArray(), "broken.pdf");
        Assert.Equal("failed", r.GetProperty("status").GetString());
        Assert.Equal("PDF_CORRUPT", r.GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Fact]
    public void Corrupt_image_is_reported_not_thrown()
    {
        var bytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 1, 2, 3 };
        var r = Run(bytes, "x.png");
        Assert.NotEqual("success", r.GetProperty("status").GetString());
    }

    [Fact]
    public void Engine_info_is_valid_json_and_lists_recognizers()
    {
        var info = JsonDocument.Parse(Engine.GetEngineInfo()).RootElement;
        Assert.Equal("none", info.GetProperty("externalCalls").GetString());
        Assert.True(info.GetProperty("recognizers").GetArrayLength() >= 5);
    }

    [Fact]
    public void Plain_text_splits_pages_on_form_feed()
    {
        var r = Run("Page one\nline two\fPage two"u8.ToArray(), "notes.txt");
        Assert.Equal(2, r.GetProperty("pages").GetArrayLength());
        Assert.Equal("Page two", r.GetProperty("pages")[1].GetProperty("text").GetString());
    }
}

public class DocxTests
{
    private static byte[] MakeDocx()
    {
        var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            var body = new Body();
            body.Append(new Paragraph(new Run(new Text("SALE DEED"))));
            body.Append(new Paragraph(new Run(new Text("विक्रेता: राम कुमार"))));
            body.Append(new Paragraph(new Run(new Break { Type = BreakValues.Page })));
            body.Append(new Paragraph(new Run(new Text("Schedule of Property"))));

            var table = new Table();
            TableRow Row(params string[] cells)
            {
                var tr = new TableRow();
                foreach (var c in cells) tr.Append(new TableCell(new Paragraph(new Run(new Text(c)))));
                return tr;
            }
            table.Append(Row("Survey No", "Area", "Village"));
            table.Append(Row("123/4", "2.5 acres", "Walgaon"));
            var merged = new TableRow();
            merged.Append(new TableCell(new TableCellProperties(new GridSpan { Val = 2 }), new Paragraph(new Run(new Text("Total")))));
            merged.Append(new TableCell(new Paragraph(new Run(new Text("2.5")))));
            table.Append(merged);
            body.Append(table);

            // Textbox stored twice (Choice + Fallback) must be read once.
            body.Append(new Paragraph(new Run(new AlternateContent(
                new AlternateContentChoice(new Paragraph(new Run(new Text("Boxed note")))) { Requires = "wps" },
                new AlternateContentFallback(new Paragraph(new Run(new Text("Boxed note"))))))));
            main.Document = new Document(body);
        }
        return ms.ToArray();
    }

    [Fact]
    public void Docx_pages_tables_and_unicode_are_preserved()
    {
        var r = Run(MakeDocx(), "deed.docx");
        Assert.Equal("success", r.GetProperty("status").GetString());
        var pages = r.GetProperty("pages");
        Assert.Equal(2, pages.GetArrayLength());
        Assert.Contains("विक्रेता: राम कुमार", pages[0].GetProperty("text").GetString());

        var table = pages[1].GetProperty("tables")[0];
        Assert.Equal("docx-structure", table.GetProperty("detectionMethod").GetString());
        Assert.Equal("Walgaon", table.GetProperty("cells")[1][2].GetString());
        Assert.Equal("", table.GetProperty("cells")[2][1].GetString()); // gridSpan filler
        Assert.Contains("| Survey No | Area | Village |", pages[1].GetProperty("text").GetString());

        var text = pages[1].GetProperty("text").GetString()!;
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, "Boxed note"));
    }
}

public class DigitalPdfTests
{
    internal static byte[] MakePdf()
    {
        var b = new PdfDocumentBuilder();
        var font = b.AddStandard14Font(Standard14Font.Helvetica);
        var p = b.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
        p.AddText("AGREEMENT FOR SALE", 16, new PdfPoint(60, 780), font);
        p.AddText("This agreement is made at Pune on 12 March 2024.", 11, new PdfPoint(60, 750), font);
        string[][] rows = { new[] { "Item", "Qty", "Amount" }, new[] { "Stamp duty", "1", "25000" }, new[] { "Registration", "1", "30000" }, new[] { "Total", "", "55000" } };
        for (int r = 0; r < rows.Length; r++)
            for (int c = 0; c < 3; c++)
                if (rows[r][c].Length > 0) p.AddText(rows[r][c], 11, new PdfPoint(60 + c * 180, 680 - r * 22), font);
        var p2 = b.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
        p2.AddText("Second page text", 11, new PdfPoint(60, 780), font);
        return b.Build();
    }

    [Fact]
    public void Digital_pdf_uses_text_layer_with_layout_and_tables()
    {
        var r = Run(MakePdf(), "agreement.pdf");
        var pages = r.GetProperty("pages");
        Assert.Equal(2, pages.GetArrayLength());
        var p1 = pages[0];
        Assert.Equal("pdf-text", p1.GetProperty("source").GetString());
        Assert.Equal("pt", p1.GetProperty("unit").GetString());
        Assert.StartsWith("AGREEMENT FOR SALE\nThis agreement is made at Pune on 12 March 2024.", p1.GetProperty("text").GetString());
        var t = p1.GetProperty("tables")[0];
        Assert.Equal(4, t.GetProperty("rowCount").GetInt32());
        Assert.Equal("25000", t.GetProperty("cells")[1][2].GetString());
        var bbox = p1.GetProperty("lines")[0].GetProperty("bbox");
        Assert.InRange(bbox[1].GetDouble(), 0.0, 0.1); // first line near the top (origin top-left)
    }

    [Fact]
    public void Page_window_and_resume_point_work()
    {
        var r = Run(MakePdf(), "agreement.pdf", options: new ExtractionOptions { StartPage = 1, MaxPages = 1 });
        Assert.Equal(1, r.GetProperty("pages").GetArrayLength());
        Assert.Equal(2, r.GetProperty("processing").GetProperty("nextStartPage").GetInt32());

        var r2 = Run(MakePdf(), "agreement.pdf", options: new ExtractionOptions { StartPage = 2 });
        Assert.Equal(2, r2.GetProperty("pages")[0].GetProperty("pageNumber").GetInt32());
    }

    [Fact]
    public void Pdf_with_embedded_image_ocrs_both_text_layer_and_image()
    {
        RequireModels();
        var b = new PdfDocumentBuilder();
        var font = b.AddStandard14Font(Standard14Font.Helvetica);
        var p = b.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
        p.AddText("DIGITAL COVER HEADER", 16, new PdfPoint(50, 780), font);
        // >1500 chars of digital text + a compact (~10% area) embedded image must still trigger image OCR.
        for (int i = 0; i < 28; i++)
            p.AddText($"Digital body line {i + 1}: standard text layer content preserved verbatim.", 10, new PdfPoint(50, 750 - i * 13), font);

        using var imgBmp = RenderLines(new[] { "EMBEDDED CODE ABC98765", "INR 55000 PAID" }, width: 650);
        p.AddPng(Png(imgBmp), new PdfRectangle(50, 120, 440, 222));
        var pdfBytes = b.Build();

        var plan = JsonDocument.Parse(Engine.GetDocumentPlan(pdfBytes, "mixed.pdf", "en", "fast")).RootElement;
        Assert.Equal("ocr", plan.GetProperty("pageKinds")[0].GetString());

        var r = Run(pdfBytes, "mixed.pdf", "en", new ExtractionOptions { Fast = true, PdfRenderDpi = 150 });
        var page = r.GetProperty("pages")[0];
        Assert.Equal("pdf-text+ocr", page.GetProperty("source").GetString());
        var text = page.GetProperty("text").GetString()!;
        Assert.Contains("DIGITAL COVER HEADER", text);
        Assert.Contains("ABC98765", text);
        Assert.Contains("55000", text);
    }

    [Fact]
    public void Pdf_with_tiny_icon_keeps_fast_text_layer()
    {
        var b = new PdfDocumentBuilder();
        var font = b.AddStandard14Font(Standard14Font.Helvetica);
        var p = b.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
        p.AddText("Pure digital invoice with small logo icon.", 12, new PdfPoint(50, 780), font);
        using var icon = new SKBitmap(16, 16);
        icon.Erase(SKColors.DarkBlue);
        p.AddPng(Png(icon), new PdfRectangle(50, 740, 66, 756));

        var r = Run(b.Build(), "icon.pdf", "en");
        Assert.Equal("pdf-text", r.GetProperty("pages")[0].GetProperty("source").GetString());
    }
}

public class OcrTests
{
    private static readonly string[] English = { "GOVERNMENT OF INDIA", "Registration No. 1302/2015", "Date: 10/04/2015" };

    [Fact]
    public void Image_ocr_reads_printed_english()
    {
        RequireModels();
        using var bmp = RenderLines(English);
        var r = Run(Png(bmp), "scan.png", "en");
        var text = AllText(r);
        Assert.Contains("GOVERNMENT OF INDIA", text);
        Assert.Contains("1302/2015", text);
        Assert.Equal("ocr", r.GetProperty("pages")[0].GetProperty("source").GetString());
    }

    [Fact]
    public void Rotated_scan_is_straightened()
    {
        RequireModels();
        using var bmp = RenderLines(English.Concat(new[] { "Sub Registrar Office, Chennai", "Schedule of property follows" }).ToArray());
        using var rotated = Imaging.BitmapOps.RotateClockwise(bmp, 90);
        var r = Run(Png(rotated), "sideways.jpg", "en");
        Assert.Contains("GOVERNMENT OF INDIA", AllText(r));
        Assert.Equal(270, r.GetProperty("pages")[0].GetProperty("rotationApplied").GetInt32());
    }

    [Fact]
    public void Multi_page_tiff_gives_one_page_per_frame()
    {
        RequireModels();
        using var a = RenderLines(new[] { "PAGE ONE OF THE DEED" });
        using var b = RenderLines(new[] { "PAGE TWO OF THE DEED" });
        var r = Run(Tiff(a, b), "fax.tif", "en");
        var pages = r.GetProperty("pages");
        Assert.Equal(2, pages.GetArrayLength());
        Assert.Contains("TWO", pages[1].GetProperty("text").GetString());
    }

    [Theory]
    [InlineData("hi", "भारत सरकार आयकर विभाग")]
    [InlineData("ta", "தமிழ்நாடு அரசு பத்திரப் பதிவுத் துறை")]
    public void Indic_lines_are_read_with_the_hinted_script(string hint, string line)
    {
        RequireModels();
        var font = IndicFont() ?? throw SkipException();
        using var bmp = RenderLines(new[] { line, "Ref No. 2024/0042" }, font);
        var r = Run(Png(bmp), "x.png", hint + ",en");
        var text = AllText(r);
        Assert.Contains(line, text);
        Assert.Contains("2024/0042", text);
    }

    [Fact]
    public void Wide_line_and_mixed_indic_work_in_fast_auto_mode()
    {
        RequireModels();
        var font = IndicFont() ?? throw SkipException();
        var lines = new List<string>
        {
            "Paragraph line 12: This is an agreement registered at Sub-Registrar Office No. 45, Pune.",
            "जन्म तिथि / DOB : 22/08/1995",
        };
        for (int i = 0; i < 12; i++) lines.Add($"Additional English clause {i + 1}: Terms and conditions apply.");
        using var bmp = RenderLines(lines, font, size: 28, width: 1500);
        var r = Run(Png(bmp), "wide.png", "auto", new ExtractionOptions { Fast = true });
        var text = AllText(r);
        Assert.Contains("Sub-Registrar Office", text);
        Assert.Contains("45, Pune", text);
        Assert.Contains("जन्म तिथि", text);
        Assert.Contains("22/08/1995", text);
    }

    private static Exception SkipException() { Assert.Skip("No Indic font available on this machine."); return null!; }
}

/// <summary>Runs on the sample folder shipped with the repo, if present.</summary>
public class SampleDocumentTests
{
    private static string? Samples()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "samples"))) d = d.Parent;
        return d == null ? null : Path.Combine(d.FullName, "samples");
    }

    [Theory]
    [InlineData("Documents/VikramAadhar fornt.png", "VIKRAM SHARMA", "5080 0060 3333")]
    [InlineData("Documents/aarav pan.png", "TESTP0000X", "14/04/1997")]
    [InlineData("OCR_Test_Documents/Driving_Licence/Driving_Licence_Front.png", "TN01 2025 0045678", "AARAV MEHTA")]
    [InlineData("OCR_Test_Documents/Passport/Passport_Front.png", "N7425986", "MUMBAI")]
    public void Id_card_samples_have_their_key_fields(string file, string field1, string field2)
    {
        RequireModels();
        var root = Samples();
        if (root == null || !File.Exists(Path.Combine(root, file))) Assert.Skip("samples folder not present");
        var r = Run(File.ReadAllBytes(Path.Combine(root!, file)), Path.GetFileName(file), "hi,en");
        var text = AllText(r);
        Assert.Contains(field1, text);
        Assert.Contains(field2, text);
    }
}

public class AgentFormatTests
{
    private static JsonElement Agent(byte[] bytes, string name, int? startPage = null, int? maxPages = null) =>
        JsonDocument.Parse(Engine.ExtractDocumentTextAsJson(bytes, name, null, startPage, maxPages, null, null, "agent")).RootElement;

    [Fact]
    public void Agent_output_is_page_marked_text_without_layout_details()
    {
        var r = Agent(DigitalPdfTests.MakePdf(), "agreement.pdf");
        Assert.Equal("success", r.GetProperty("status").GetString());
        Assert.Equal(2, r.GetProperty("pageCount").GetInt32());
        var text = r.GetProperty("text").GetString()!;
        Assert.StartsWith("--- Page 1 ---\nAGREEMENT FOR SALE", text);
        Assert.Contains("\n\n--- Page 2 ---\nSecond page text", text);
        Assert.Contains("| Stamp duty |", text); // tables stay as Markdown
        Assert.False(r.TryGetProperty("pages", out _));
        Assert.False(r.TryGetProperty("nextStartPage", out _));
    }

    [Fact]
    public void Agent_output_carries_next_start_page()
    {
        var r = Agent(DigitalPdfTests.MakePdf(), "agreement.pdf", maxPages: 1);
        Assert.Equal(2, r.GetProperty("nextStartPage").GetInt32());
        Assert.DoesNotContain("Page 2", r.GetProperty("text").GetString());
        var second = Agent(DigitalPdfTests.MakePdf(), "agreement.pdf", startPage: 2);
        Assert.StartsWith("--- Page 2 ---", second.GetProperty("text").GetString());
    }

    [Fact]
    public void Agent_output_reports_errors_as_strings()
    {
        var r = Agent(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, "x.bin");
        Assert.Equal("failed", r.GetProperty("status").GetString());
        Assert.Equal("", r.GetProperty("text").GetString());
        Assert.NotEmpty(r.GetProperty("errors").EnumerateArray());
    }
}

public class DocumentPlanTests
{
    private static JsonElement Plan(byte[] bytes, string name, string? hints = "en", decimal? spp = null) =>
        JsonDocument.Parse(Engine.GetDocumentPlan(bytes, name, hints, null, spp)).RootElement;

    [Fact]
    public void Digital_pdf_is_one_quick_call()
    {
        var p = Plan(DigitalPdfTests.MakePdf(), "agreement.pdf");
        Assert.Equal("success", p.GetProperty("status").GetString());
        Assert.Equal(2, p.GetProperty("pageCount").GetInt32());
        Assert.Equal(2, p.GetProperty("textPages").GetInt32());
        Assert.Equal(0, p.GetProperty("ocrPages").GetInt32());
        var call = Assert.Single(p.GetProperty("suggestedCalls").EnumerateArray());
        Assert.Equal(1, call.GetProperty("startPage").GetInt32());
        Assert.Equal(2, call.GetProperty("maxPages").GetInt32());
    }

    [Fact]
    public void Scanned_pages_are_split_into_contiguous_calls_within_the_budget()
    {
        using var blank = new SKBitmap(200, 100);
        blank.Erase(SKColors.White);
        var tiff = Tiff(Enumerable.Repeat(blank, 20).ToArray());
        var p = Plan(tiff, "scan.tif", "te,en", spp: 10m);

        Assert.Equal(20, p.GetProperty("ocrPages").GetInt32());
        var calls = p.GetProperty("suggestedCalls").EnumerateArray().ToList();
        Assert.True(calls.Count >= 3, $"{calls.Count} calls");
        int expectedStart = 1;
        foreach (var c in calls)
        {
            Assert.Equal(expectedStart, c.GetProperty("startPage").GetInt32());
            Assert.True(c.GetProperty("estimatedSeconds").GetDouble() <= 80 * 0.75 + 0.01);
            expectedStart = c.GetProperty("endPage").GetInt32() + 1;
        }
        Assert.Equal(21, expectedStart);
        Assert.True(p.GetProperty("estimatedParallelSeconds").GetDouble() < p.GetProperty("estimatedTotalSeconds").GetDouble());
    }

    [Fact]
    public void Auto_language_and_bad_input_are_reported()
    {
        var auto = Plan(DigitalPdfTests.MakePdf(), "a.pdf", hints: null);
        Assert.Equal("auto", auto.GetProperty("languageHints").GetString());

        var bad = Plan(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, "x.bin");
        Assert.Equal("failed", bad.GetProperty("status").GetString());
        Assert.Empty(bad.GetProperty("suggestedCalls").EnumerateArray());
    }
}
