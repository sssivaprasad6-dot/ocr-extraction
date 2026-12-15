using System.IO.Compression;
using LocalDocumentOcr.Core;
using LocalDocumentOcr.Layout;
using LocalDocumentOcr.Ocr;
using LocalDocumentOcr.Output;

namespace LocalDocumentOcr.UnitTests;

public class FormatDetectorTests
{
    [Theory]
    [InlineData(new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D, 0x31 }, "Pdf")]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A }, "Png")]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0 }, "Jpeg")]
    [InlineData(new byte[] { 0x49, 0x49, 0x2A, 0x00, 8, 0 }, "Tiff")]
    [InlineData(new byte[] { 0x4D, 0x4D, 0x00, 0x2A, 0, 8 }, "Tiff")]
    [InlineData(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }, "Doc")]
    public void Detects_by_magic_bytes_even_with_wrong_name(byte[] header, string expectedName)
    {
        var expected = Enum.Parse<DocFormat>(expectedName);
        var bytes = header.Concat(new byte[64]).ToArray();
        var d = FormatDetector.Detect(bytes, "misnamed.txt");
        Assert.Equal(expected, d.Format);
        Assert.Equal("magic-bytes", d.DetectedBy);
    }

    [Fact]
    public void Pdf_header_after_leading_junk_is_found()
    {
        var bytes = new byte[300].Concat("%PDF-1.7\n"u8.ToArray()).ToArray();
        Assert.Equal(DocFormat.Pdf, FormatDetector.Detect(bytes, null).Format);
    }

    [Fact]
    public void Webp_needs_riff_and_webp_markers()
    {
        var bytes = "RIFF\0\0\0\0WEBPVP8 "u8.ToArray();
        Assert.Equal(DocFormat.Webp, FormatDetector.Detect(bytes, null).Format);
    }

    [Fact]
    public void Zip_is_classified_by_its_contents()
    {
        var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            z.CreateEntry("[Content_Types].xml");
            z.CreateEntry("word/document.xml");
        }
        var d = FormatDetector.Detect(ms.ToArray(), "upload.bin");
        Assert.Equal(DocFormat.Docx, d.Format);
        Assert.Equal("container-inspection", d.DetectedBy);
    }

    [Fact]
    public void Mismatch_between_name_and_content_is_reported()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        var d = FormatDetector.Detect(png, "scan.pdf");
        Assert.Equal(DocFormat.Png, d.Format);
        Assert.NotNull(d.Warning);
    }

    [Theory]
    [InlineData("application/pdf", "Pdf")]
    [InlineData(".JPG", "Jpeg")]
    [InlineData("tif", "Tiff")]
    [InlineData("My Deed.final.docx", "Docx")]
    [InlineData("image/heic", "Heic")]
    public void Hints_map_extensions_and_mime_types(string hint, string expected) =>
        Assert.Equal(Enum.Parse<DocFormat>(expected), FormatDetector.FromHint(hint));

    [Fact]
    public void Utf8_text_is_detected_and_binary_is_not()
    {
        Assert.Equal(DocFormat.Txt, FormatDetector.Detect("नमस्ते duniya\nline 2"u8.ToArray(), null).Format);
        Assert.Equal(DocFormat.Unknown, FormatDetector.Detect(new byte[] { 1, 2, 0, 4, 5, 0, 7, 8 }, null).Format);
    }
}

public class LanguagePlanTests
{
    [Fact]
    public void Auto_runs_latin_and_devanagari_first_and_others_as_fallback()
    {
        var p = LanguagePlan.Parse("auto", _ => true);
        Assert.True(p.IsAuto);
        Assert.Equal(new[] { "latin", "devanagari" }, p.Primary);
        Assert.Contains("tamil", p.Fallback);
        Assert.Contains("bengali", p.Fallback);
    }

    [Fact]
    public void Hints_map_languages_to_scripts_and_always_keep_latin()
    {
        var p = LanguagePlan.Parse("mr, ta ;HI", _ => true);
        Assert.False(p.IsAuto);
        Assert.Equal(new[] { "devanagari", "tamil", "latin" }, p.Primary);
        Assert.Empty(p.Fallback);
    }

    [Fact]
    public void Unknown_and_unavailable_hints_are_reported()
    {
        var p = LanguagePlan.Parse("xx,bn", id => id != "bengali");
        Assert.Contains("xx", p.UnknownHints);
        Assert.Contains("bengali", p.Unavailable);
        Assert.DoesNotContain("bengali", p.Primary);
    }

    [Fact]
    public void Fast_mode_swaps_the_latin_recognizer()
    {
        Assert.Equal("latin-fast", LanguagePlan.Parse("en", _ => true, fast: true).LatinId);
        Assert.Equal("latin", LanguagePlan.Parse("en", id => id != "latin-fast", fast: true).LatinId);
        Assert.Equal(new[] { "latin-fast", "devanagari" }, LanguagePlan.Parse("auto", _ => true, fast: true).Primary);
    }
}

public class CharDictionaryTests
{
    [Fact]
    public void Reads_paddlex_yaml_character_list_with_quoting()
    {
        var yml = new[]
        {
            "PostProcess:", "  name: CTCLabelDecode", "  character_dict:",
            "  - a", "  - ''''", "  - '#'", "  - \"\\u0915\"", "  - क", "  - ' '", "Other: 1",
        };
        var d = CharDictionary.FromYaml(yml);
        Assert.Equal(new[] { "a", "'", "#", "क", "क", " " }, d);
    }

    [Fact]
    public void Every_installed_recognizer_dictionary_matches_its_model()
    {
        TestHelpers.RequireModels();
        var engine = OcrEngine.For(ModelRegistry.Default);
        foreach (var r in ModelRegistry.Default.Manifest.Recognizers.Where(r => r.Engine == "onnx-ctc" && engine.IsAvailable(r.Id)))
        {
            var (rec, err) = engine.GetRecognizer(r.Id);
            Assert.True(rec != null, $"{r.Id}: {err}");
        }
    }
}

public class GeometryTests
{
    [Fact]
    public void MinAreaRect_recovers_a_rotated_rectangle()
    {
        // 100x20 rectangle rotated by 10 degrees around (200,200).
        var a = 10 * MathF.PI / 180;
        var pts = new List<PointF>();
        for (float u = -50; u <= 50; u += 2)
        for (float v = -10; v <= 10; v += 2)
            pts.Add(new PointF(200 + u * MathF.Cos(a) - v * MathF.Sin(a), 200 + u * MathF.Sin(a) + v * MathF.Cos(a)));
        var q = Geometry.MinAreaRect(Geometry.ConvexHull(pts));
        Assert.InRange(q.Width, 98, 102);
        Assert.InRange(q.Height, 18, 22);
        Assert.True(q.TL.X < q.TR.X && q.TL.Y < q.BL.Y);
    }

    [Fact]
    public void Expansion_grows_every_side()
    {
        var pts = new List<PointF> { new(0, 0), new(10, 0), new(10, 4), new(0, 4) };
        var q = Geometry.MinAreaRect(Geometry.ConvexHull(pts), 2);
        Assert.InRange(q.Width, 13.9f, 14.1f);
        Assert.InRange(q.Height, 7.9f, 8.1f);
    }
}

public class LayoutBuilderTests
{
    private static Fragment W(string t, float x, float y, float w = 40, float h = 10) =>
        new(t, new RectF(x, y, x + w, y + h), null, "test", FragmentKind.Word);

    private static Fragment L(string t, float x, float y, float w, float h = 12) =>
        new(t, new RectF(x, y, x + w, y + h), 0.95f, "test", FragmentKind.Line);

    [Fact]
    public void Words_on_a_line_join_with_spaces_in_reading_order()
    {
        var layout = LayoutBuilder.Build(new[] { W("World", 55, 100), W("Hello", 10, 101), W("Next", 10, 130) }, 600, 800);
        Assert.Equal("Hello World\nNext", layout.Text);
    }

    [Fact]
    public void Aligned_columns_become_a_table_with_header()
    {
        var frags = new List<Fragment>();
        string[][] rows = { new[] { "Desc", "Amount", "Total" }, new[] { "SD", "2300", "2400" }, new[] { "RF", "1000", "1000" }, new[] { "UC", "200", "200" } };
        for (int r = 0; r < rows.Length; r++)
            for (int c = 0; c < 3; c++) frags.Add(L(rows[r][c], 50 + c * 200, 100 + r * 25, 60));

        var layout = LayoutBuilder.Build(frags, 800, 1000);
        var t = Assert.Single(layout.Tables);
        Assert.Equal(4, t.Cells.Count);
        Assert.Equal(new[] { "SD", "2300", "2400" }, t.Cells[1]);
        Assert.Contains("| Desc | Amount | Total |", layout.Text);
        Assert.Contains("| --- | --- | --- |", layout.Text);
    }

    [Fact]
    public void Wrapped_cell_text_is_folded_into_the_cell_above()
    {
        var frags = new List<Fragment>
        {
            L("Name", 50, 100, 60), L(": AARAV", 250, 100, 80),
            L("S/o", 50, 125, 60), L(": RAHUL", 250, 125, 80),
            L("Address", 50, 150, 60), L(": 12, Green Park Avenue,", 250, 150, 200),
            L("Velachery, Chennai", 262, 175, 180),
        };
        var layout = LayoutBuilder.Build(frags, 800, 1000);
        var t = Assert.Single(layout.Tables);
        Assert.Equal(3, t.Cells.Count);
        Assert.Equal(": 12, Green Park Avenue, Velachery, Chennai", t.Cells[2][1]);
    }

    [Fact]
    public void Two_aligned_rows_are_not_a_table()
    {
        var layout = LayoutBuilder.Build(new[]
        {
            L("आयकर विभाग", 50, 100, 120), L("भारत सरकार", 500, 100, 120),
            L("INCOME TAX", 50, 125, 120), L("GOVT. OF INDIA", 500, 125, 120),
            L("Permanent Account Number Card", 200, 160, 300),
        }, 800, 1000);
        Assert.Empty(layout.Tables);
    }

    [Fact]
    public void Two_column_prose_is_not_mistaken_for_a_table()
    {
        var frags = new List<Fragment>();
        for (int r = 0; r < 10; r++)
        {
            frags.Add(L($"Left column sentence number {r} keeps going on", 40, 100 + r * 20, 330));
            frags.Add(L($"Right column sentence number {r} keeps going", 420, 100 + r * 20, 330));
        }
        Assert.Empty(LayoutBuilder.Build(frags, 800, 1000).Tables);
    }

    [Fact]
    public void Lone_colons_merge_into_the_label()
    {
        var layout = LayoutBuilder.Build(new[] { L("Name", 50, 100, 40), L(":", 100, 100, 5), L("AARAV", 200, 100, 60) }, 800, 1000);
        Assert.Equal("Name :\tAARAV", layout.Text);
    }
}

public class ScriptFixesTests
{
    [Theory]
    [InlineData("ಕನಾ೯ಟಕ ಸಕಾ೯ರ", "ಕರ್ನಾಟಕ ಸರ್ಕಾರ")]
    [InlineData("೧೯೯೫", "೧೯೯೫")] // real Kannada digits are untouched
    [InlineData("ఆం(ధ [పభుత్వం", "ఆంధ్ర ప్రభుత్వం")]
    [InlineData("రూ.80,000 (అక్షరాల యనబై)", "రూ.80,000 (అక్షరాల యనబై)")] // real parentheses kept
    [InlineData("സര്‍ക്കാര്‍", "സർക്കാർ")]
    [InlineData("Plain English (with brackets)", "Plain English (with brackets)")]
    public void Fixes_only_the_known_systematic_errors(string input, string expected) =>
        Assert.Equal(expected, ScriptFixes.Apply(input));
}

public class ChooseTests
{
    private sealed class FakeRec(string id, params string[] scripts) : ITextRecognizer
    {
        public string Id => id;
        public string Model => id;
        public IReadOnlyList<string> Scripts => scripts;
        public Recognition[] Recognize(IReadOnlyList<SkiaSharp.SKBitmap> c, Func<bool>? s = null) => throw new NotSupportedException();
    }

    private static readonly FakeRec Latin = new("latin", "Latin");
    private static readonly FakeRec Deva = new("devanagari", "Devanagari", "Latin");

    [Fact]
    public void Indic_reading_wins_over_a_confident_latin_hallucination()
    {
        var c = OcrEngine.Choose(new[]
        {
            new OcrEngine.Candidate(new Recognition("faf / DOB:22/08/1995", 0.955f), Latin),
            new OcrEngine.Candidate(new Recognition("जन्म तिथि / DOB : 22/08/1995", 0.951f), Deva),
        });
        Assert.Same(Deva, c!.Rec);
    }

    [Fact]
    public void Latin_specialist_wins_latin_only_lines_when_close()
    {
        var c = OcrEngine.Choose(new[]
        {
            new OcrEngine.Candidate(new Recognition("For DCR Testing Only", 0.977f), Latin),
            new OcrEngine.Candidate(new Recognition("For OCR Testing Only", 0.997f), Deva),
        });
        Assert.Same(Latin, c!.Rec);
    }

    [Fact]
    public void Noise_is_dropped()
    {
        Assert.False(OcrEngine.Keep(new Recognition(",", 0.56f)));
        Assert.False(OcrEngine.Keep(new Recognition("wt", 0.40f)));
        Assert.True(OcrEngine.Keep(new Recognition("1947", 0.99f)));
    }
}

public class PayloadGuardTests
{
    private static ExtractionResult Big(int pages, int linesPerPage)
    {
        var r = new ExtractionResult();
        for (int p = 1; p <= pages; p++)
        {
            var page = new PageResult { PageNumber = p, Text = new string('x', linesPerPage * 60), Lines = new() };
            for (int i = 0; i < linesPerPage; i++)
                page.Lines.Add(new LineResult
                {
                    Text = new string('y', 60), Bbox = new[] { 0.1, 0.2, 0.3, 0.4 },
                    Segments = new() { new SegmentResult { Text = "a", Bbox = new[] { 0.1, 0.2, 0.3, 0.4 } } },
                });
            r.Pages.Add(page);
        }
        r.Processing.EndPage = pages;
        return r;
    }

    [Fact]
    public void Small_results_are_untouched()
    {
        var json = PayloadGuard.Fit(Big(1, 5), 1_000_000);
        Assert.DoesNotContain("PAYLOAD_", json);
    }

    [Fact]
    public void Details_are_dropped_before_pages()
    {
        var r = Big(3, 400);
        var json = PayloadGuard.Fit(r, 200_000);
        Assert.Contains("PAYLOAD_REDUCED", json);
        Assert.Equal(3, r.Pages.Count);
        Assert.True(json.Length < 200_000);
    }

    [Fact]
    public void Pages_are_dropped_with_a_resume_point_when_needed()
    {
        var r = Big(10, 400);
        var json = PayloadGuard.Fit(r, 100_000);
        Assert.Contains("PAYLOAD_TRUNCATED", json);
        Assert.True(r.Processing.Truncated);
        Assert.Equal(r.Pages.Count + 1, r.Processing.NextStartPage);
    }

    [Fact]
    public void Output_budget_accounts_for_base64_input()
    {
        Assert.True(PayloadGuard.OutputBudget(3_000_000) < 1_600_000);
        Assert.True(PayloadGuard.OutputBudget(0) > 5_000_000);
    }
}

public class NoiseFilterTests
{
    [Theory]
    // text, confidence, kept normally, kept for agent output
    [InlineData("INDIA NON JUDICIAL", 0.96f, true, true)]
    [InlineData("2", 1.0f, true, true)]
    [InlineData("SI No", 0.93f, true, true)]
    [InlineData("XXX", 0.75f, true, false)]       // seal in the margin
    [InlineData("A698", 0.77f, true, false)]      // signature
    [InlineData("BeLE SeLDI", 0.45f, true, false)] // handwriting
    [InlineData("TAXX.", 0.56f, true, false)]
    [InlineData("", 0.99f, false, false)]
    public void Strict_filter_drops_seal_and_signature_noise(string text, float conf, bool normal, bool strict)
    {
        var r = new Recognition(text, conf);
        Assert.Equal(normal, OcrEngine.Keep(r));
        Assert.Equal(strict, OcrEngine.Keep(r, strict: true));
    }
}
