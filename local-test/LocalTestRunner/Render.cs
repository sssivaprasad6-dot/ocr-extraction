using PDFtoImage;
using SkiaSharp;

namespace LocalTestRunner;

/// <summary>`dotnet run -- render file.pdf PAGE out.png [dpi]`: renders one PDF page as the OCR sees it.</summary>
internal static class Render
{
    public static int Run(string[] a)
    {
        if (a.Length < 4) { Console.WriteLine("usage: render <file.pdf> <page> <out.png> [dpi]"); return 1; }
        int dpi = a.Length > 4 && int.TryParse(a[4], out var d) ? d : 100;
        var bytes = File.ReadAllBytes(a[1]);
        using var bmp = Conversion.ToImage(bytes, int.Parse(a[2]) - 1, null, new RenderOptions(Dpi: dpi, BackgroundColor: SKColors.White));
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 90);
        File.WriteAllBytes(a[3], data.ToArray());
        Console.WriteLine($"{a[3]} ({bmp.Width}x{bmp.Height})");
        return 0;
    }
}
