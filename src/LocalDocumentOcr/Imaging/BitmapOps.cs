using LocalDocumentOcr.Ocr;
using SkiaSharp;

namespace LocalDocumentOcr.Imaging;

internal static class BitmapOps
{
    private static readonly SKSamplingOptions Linear = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    /// <summary>Converts any decoded bitmap to opaque BGRA8888 on white (alpha flattened), the only layout the OCR code reads.</summary>
    public static SKBitmap Normalize(SKBitmap src)
    {
        if (src.ColorType == SKColorType.Bgra8888 && src.AlphaType == SKAlphaType.Opaque) return src;
        var dst = new SKBitmap(new SKImageInfo(src.Width, src.Height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(dst))
        {
            canvas.Clear(SKColors.White);
            using var img = SKImage.FromBitmap(src);
            canvas.DrawImage(img, 0, 0, new SKSamplingOptions(SKFilterMode.Linear));
        }
        return dst;
    }

    public static SKBitmap Resize(SKBitmap src, int width, int height)
    {
        var dst = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using var canvas = new SKCanvas(dst);
        using var img = SKImage.FromBitmap(src);
        canvas.DrawImage(img, new SKRect(0, 0, width, height), Linear);
        return dst;
    }

    /// <summary>Scales down so the longest side is at most <paramref name="maxSide"/>. Returns the input when already small enough.</summary>
    public static SKBitmap LimitSize(SKBitmap src, int maxSide, out float scale)
    {
        int longest = Math.Max(src.Width, src.Height);
        if (longest <= maxSide) { scale = 1; return src; }
        scale = (float)maxSide / longest;
        return Resize(src, Math.Max(1, (int)(src.Width * scale)), Math.Max(1, (int)(src.Height * scale)));
    }

    /// <summary>Rotates clockwise by 90/180/270 degrees.</summary>
    public static SKBitmap RotateClockwise(SKBitmap src, int degrees)
    {
        degrees = ((degrees % 360) + 360) % 360;
        if (degrees == 0) return src;
        bool swap = degrees is 90 or 270;
        var dst = new SKBitmap(new SKImageInfo(swap ? src.Height : src.Width, swap ? src.Width : src.Height,
            SKColorType.Bgra8888, SKAlphaType.Opaque));
        using var canvas = new SKCanvas(dst);
        canvas.Clear(SKColors.White);
        switch (degrees)
        {
            case 90: canvas.Translate(src.Height, 0); break;
            case 180: canvas.Translate(src.Width, src.Height); break;
            case 270: canvas.Translate(0, src.Width); break;
        }
        canvas.RotateDegrees(degrees);
        using (var si = SKImage.FromBitmap(src)) canvas.DrawImage(si, 0, 0, SKSamplingOptions.Default);
        return dst;
    }

    /// <summary>
    /// Crops a (possibly rotated) quad into an upright bitmap of its own width/height, like PaddleOCR's
    /// get_rotate_crop_image. Tall crops (vertical text) are rotated to horizontal.
    /// </summary>
    public static SKBitmap CropQuad(SKBitmap src, Quad q)
    {
        int w = Math.Max(1, (int)MathF.Round(q.Width));
        int h = Math.Max(1, (int)MathF.Round(q.Height));

        // Affine map from destination (0,0),(w,0),(0,h) to the quad's TL, TR, BL; invert it to draw.
        float a = (q.TR.X - q.TL.X) / w, b = (q.BL.X - q.TL.X) / h;
        float c = (q.TR.Y - q.TL.Y) / w, d = (q.BL.Y - q.TL.Y) / h;
        var toSrc = new SKMatrix(a, b, q.TL.X, c, d, q.TL.Y, 0, 0, 1);
        if (!toSrc.TryInvert(out var toDst)) toDst = SKMatrix.CreateTranslation(-q.TL.X, -q.TL.Y);

        var dst = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(dst))
        {
            canvas.Clear(SKColors.White);
            canvas.SetMatrix(toDst);
            using var img = SKImage.FromBitmap(src);
            canvas.DrawImage(img, 0, 0, Linear);
        }

        if (h >= 1.5f * w)
        {
            // PaddleOCR rotates vertical crops 90° counter-clockwise.
            var rot = RotateClockwise(dst, 270);
            dst.Dispose();
            return rot;
        }
        return dst;
    }

    /// <summary>Per-pixel BGR access. Bitmaps here are always Bgra8888 (see Normalize).</summary>
    public static unsafe void ForEachRow(SKBitmap bmp, Action<int, ReadOnlySpan<byte>> rowAction)
    {
        var ptr = (byte*)bmp.GetPixels().ToPointer();
        int stride = bmp.RowBytes;
        for (int y = 0; y < bmp.Height; y++)
            rowAction(y, new ReadOnlySpan<byte>(ptr + (long)y * stride, bmp.Width * 4));
    }
}
