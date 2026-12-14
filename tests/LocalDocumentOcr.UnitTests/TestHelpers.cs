using System.Text.Json;
using BitMiracle.LibTiff.Classic;
using LocalDocumentOcr.Core;
using LocalDocumentOcr.Ocr;
using SkiaSharp;
using SkiaSharp.HarfBuzz;

namespace LocalDocumentOcr.UnitTests;

internal static class TestHelpers
{
    public static readonly DocumentOcr Engine = new(null, ModelRegistry.Default);

    public static bool ModelsInstalled => OcrEngine.For(ModelRegistry.Default).DetectorAvailable;

    public static void RequireModels()
    {
        if (!ModelsInstalled) Assert.Skip("OCR models not installed (run tools/fetch-models.sh).");
    }

    public static JsonElement Run(byte[] bytes, string? name, string? hints = null, ExtractionOptions? options = null)
    {
        var json = Engine.Extract(bytes, name, hints, options ?? new ExtractionOptions { TimeBudget = TimeSpan.FromSeconds(120) });
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    public static string AllText(JsonElement result) =>
        string.Join("\n", result.GetProperty("pages").EnumerateArray().Select(p => p.GetProperty("text").GetString()));

    public static string? IndicFont() => new[]
    {
        @"C:\Windows\Fonts\Nirmala.ttf",
        "/usr/share/fonts/truetype/noto/NotoSansDevanagari-Regular.ttf",
    }.FirstOrDefault(File.Exists);

    /// <summary>Renders text lines on white, black text, with HarfBuzz shaping (needed for Indic scripts).</summary>
    public static SKBitmap RenderLines(IReadOnlyList<string> lines, string? fontFile = null, int size = 34, int width = 1200)
    {
        using var tf = fontFile != null ? SKTypeface.FromFile(fontFile) : SKTypeface.Default;
        using var font = new SKFont(tf, size);
        using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
        using var shaper = new SKShaper(tf);
        int lineH = (int)(size * 2);
        var bmp = new SKBitmap(width, lineH * lines.Count + size);
        using var c = new SKCanvas(bmp);
        c.Clear(SKColors.White);
        for (int i = 0; i < lines.Count; i++)
            c.DrawShapedText(shaper, lines[i], 30, size * 1.6f + i * lineH, SKTextAlign.Left, font, paint);
        return bmp;
    }

    public static byte[] Png(SKBitmap bmp)
    {
        using var d = bmp.Encode(SKEncodedImageFormat.Png, 100);
        return d.ToArray();
    }

    /// <summary>Multi-page 8-bit greyscale TIFF.</summary>
    public static byte[] Tiff(params SKBitmap[] pages)
    {
        var ms = new MemoryStream();
        using (var tif = BitMiracle.LibTiff.Classic.Tiff.ClientOpen("mem", "w", ms, new TiffStream()))
        {
            foreach (var p in pages)
            {
                tif.SetField(TiffTag.IMAGEWIDTH, p.Width);
                tif.SetField(TiffTag.IMAGELENGTH, p.Height);
                tif.SetField(TiffTag.BITSPERSAMPLE, 8);
                tif.SetField(TiffTag.SAMPLESPERPIXEL, 1);
                tif.SetField(TiffTag.PHOTOMETRIC, Photometric.MINISBLACK);
                tif.SetField(TiffTag.PLANARCONFIG, PlanarConfig.CONTIG);
                tif.SetField(TiffTag.COMPRESSION, Compression.LZW);
                tif.SetField(TiffTag.ROWSPERSTRIP, p.Height);
                tif.SetField(TiffTag.SUBFILETYPE, FileType.PAGE);
                var row = new byte[p.Width];
                for (int y = 0; y < p.Height; y++)
                {
                    for (int x = 0; x < p.Width; x++) row[x] = p.GetPixel(x, y).Red;
                    tif.WriteScanline(row, y);
                }
                tif.WriteDirectory();
            }
        }
        return ms.ToArray();
    }
}
