using System.Text.Json;
using LocalDocumentOcr;
using SkiaSharp;
using SkiaSharp.HarfBuzz;

namespace LocalTestRunner;

/// <summary>
/// `dotnet run -- synth [outDir]`: renders known text in every supported script (with correct Indic
/// shaping via HarfBuzz), OCRs it with the matching language hint, and reports character accuracy.
/// Needs a font covering Indic scripts (Windows: Nirmala UI; Linux: Noto Sans *).
/// </summary>
internal static class Synth
{
    private static readonly (string Hint, string Text)[] Samples =
    {
        ("en", "Government of India Sale Deed No. 1302/2015"),
        ("hi", "भारत सरकार आयकर विभाग जन्म तिथि"),
        ("mr", "महाराष्ट्र शासन मालमत्ता पत्रक"),
        ("ta", "தமிழ்நாடு அரசு பத்திரப் பதிவுத் துறை"),
        ("te", "ఆంధ్రప్రదేశ్ ప్రభుత్వం రిజిస్ట్రేషన్ శాఖ"),
        ("kn", "ಕರ್ನಾಟಕ ಸರ್ಕಾರ ಕಂದಾಯ ಇಲಾಖೆ"),
        ("ml", "കേരള സർക്കാർ റവന്യൂ വകുപ്പ്"),
        ("bn", "পশ্চিমবঙ্গ সরকার ভূমি রেকর্ড"),
        ("gu", "ગુજરાત સરકાર મહેસૂલ વિભાગ"),
        ("pa", "ਪੰਜਾਬ ਸਰਕਾਰ ਮਾਲ ਵਿਭਾਗ"),
        ("or", "ଓଡ଼ିଶା ସରକାର ରାଜସ୍ୱ ବିଭାଗ"),
    };

    public static int Run(string[] a, IDocumentOcr ocr)
    {
        string outDir = a.Length > 1 ? a[1] : Path.Combine(AppContext.BaseDirectory, "synthetic");
        Directory.CreateDirectory(outDir);
        var fontPath = new[]
        {
            @"C:\Windows\Fonts\Nirmala.ttf", @"C:\Windows\Fonts\Nirmala.ttc",
            "/usr/share/fonts/truetype/noto/NotoSans-Regular.ttf",
        }.FirstOrDefault(File.Exists);
        if (fontPath == null) { Console.WriteLine("No Indic-capable font found (Nirmala UI / Noto)."); return 1; }
        using var typeface = SKTypeface.FromFile(fontPath);

        Console.WriteLine($"{"hint",-5} {"accuracy",8}  {"recognizers",-28} result");
        foreach (var (hint, text) in Samples)
        {
            var png = RenderLine(typeface, text, "Ref: " + hint.ToUpperInvariant() + "/2024/0042");
            File.WriteAllBytes(Path.Combine(outDir, $"synth_{hint}.png"), png);
            var json = ocr.ExtractDocumentTextAsJson(png, $"synth_{hint}.png", hint + ",en", null, null, false);
            using var doc = JsonDocument.Parse(json);
            var page = doc.RootElement.GetProperty("pages").EnumerateArray().FirstOrDefault();
            string got = page.ValueKind == JsonValueKind.Undefined ? "" : page.GetProperty("text").GetString() ?? "";
            string firstLine = got.Split('\n').FirstOrDefault() ?? "";
            var recs = string.Join(",", doc.RootElement.GetProperty("processing").GetProperty("recognizersUsed").EnumerateArray()
                .Select(x => x.GetString()!.Split(':')[0]));
            double acc = 1 - (double)Levenshtein(Norm(text), Norm(firstLine)) / Math.Max(1, Norm(text).Length);
            var warn = doc.RootElement.GetProperty("warnings").EnumerateArray()
                .Select(w => w.GetProperty("code").GetString()).Where(c => c == "RECOGNIZER_UNAVAILABLE").FirstOrDefault();
            Console.WriteLine($"{hint,-5} {acc,8:P0}  {recs,-28} {firstLine}{(warn != null ? "   [" + warn + "]" : "")}");
        }
        Console.WriteLine($"\nImages written to {outDir}");
        return 0;
    }

    private static byte[] RenderLine(SKTypeface tf, string line1, string line2)
    {
        using var font = new SKFont(tf, 34);
        using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
        using var shaper = new SKShaper(tf);
        int w = 1100, h = 170;
        using var bmp = new SKBitmap(w, h);
        using (var c = new SKCanvas(bmp))
        {
            c.Clear(SKColors.White);
            c.DrawShapedText(shaper, line1, 30, 65, SKTextAlign.Left, font, paint);
            c.DrawShapedText(shaper, line2, 30, 135, SKTextAlign.Left, font, paint);
        }
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static string Norm(string s) => new string(s.Where(ch => !char.IsWhiteSpace(ch)).ToArray()).Normalize();

    private static int Levenshtein(string a, string b)
    {
        var d = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) d[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            int prev = d[0]; d[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int tmp = d[j];
                d[j] = Math.Min(Math.Min(d[j] + 1, d[j - 1] + 1), prev + (a[i - 1] == b[j - 1] ? 0 : 1));
                prev = tmp;
            }
        }
        return d[b.Length];
    }
}
