using System.Runtime.InteropServices;
using LocalDocumentOcr.Ocr;
using SkiaSharp;
using N = LocalDocumentOcr.Ocr.TesseractRecognizer.Native;

namespace LocalTestRunner;

/// <summary>`dotnet run -- tessprobe image.png lang`: raw Tesseract output under several settings (diagnostics).</summary>
internal static unsafe class TessProbe
{
    public static int Run(string[] a)
    {
        if (!N.EnsureLoaded(out var err)) { Console.WriteLine(err); return 1; }
        var tessdata = ModelRegistry.Default.Resolve("tessdata");
        using var src = SKBitmap.Decode(a[1]);
        foreach (var psm in new[] { 7, 6, 13 })
        foreach (var h in new[] { 32, 48, 64, 96 })
        {
            var api = N.TessBaseAPICreate();
            N.TessBaseAPIInit2(api, tessdata, a[2], 1);
            N.TessBaseAPISetPageSegMode(api, psm);
            int w = src.Width * h / src.Height, pad = 12, gw = w + 2 * pad, gh = h + 2 * pad;
            using var s = src.Resize(new SKImageInfo(w, h), new SKSamplingOptions(SKFilterMode.Linear));
            var g = new byte[gw * gh]; Array.Fill(g, (byte)255);
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) { var c = s.GetPixel(x, y); g[(y + pad) * gw + x + pad] = (byte)((c.Red * 77 + c.Green * 150 + c.Blue * 29) >> 8); }
            fixed (byte* p = g) N.TessBaseAPISetImage(api, p, gw, gh, 1, gw);
            N.TessBaseAPISetSourceResolution(api, 300);
            var t = N.TessBaseAPIGetUTF8Text(api);
            var text = Marshal.PtrToStringUTF8(t)?.Trim(); N.TessDeleteText(t);
            Console.WriteLine($"psm {psm,2} h {h,3}: conf {N.TessBaseAPIMeanTextConf(api),3}  {text}");
            N.TessBaseAPIEnd(api); N.TessBaseAPIDelete(api);
        }
        return 0;
    }
}
