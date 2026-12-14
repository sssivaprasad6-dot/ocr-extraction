using BitMiracle.LibTiff.Classic;
using LocalDocumentOcr.Core;
using SkiaSharp;

namespace LocalDocumentOcr.Imaging;

/// <summary>
/// Decodes images into upright Bgra8888 bitmaps. PNG/JPEG/WEBP/BMP/GIF go through SkiaSharp
/// (with EXIF orientation applied, which matters for phone photos of documents); TIFF goes through
/// LibTiff.NET, which also handles multi-page and CCITT G3/G4 fax-compressed scans that Skia cannot.
/// Very large images are decoded at a reduced size to protect the 1 GB ODC memory limit.
/// </summary>
internal static class ImageLoader
{
    /// <summary>Longest side kept for OCR. A4 at 300 dpi is 3508 px.</summary>
    public const int MaxSide = 4000;
    /// <summary>Refuse to decode anything claiming more pixels than this (decompression-bomb guard).</summary>
    public const long MaxPixels = 120_000_000;

    public static int CountFrames(byte[] data, DocFormat format)
    {
        if (format != DocFormat.Tiff) return 1;
        using var tiff = OpenTiff(data);
        return tiff?.NumberOfDirectories() ?? 0;
    }

    /// <summary>Decodes frame <paramref name="index"/> (0-based). Only TIFF has more than one frame.</summary>
    public static SKBitmap DecodeFrame(byte[] data, DocFormat format, int index)
    {
        if (format == DocFormat.Tiff) return DecodeTiffFrame(data, index);
        return DecodeWithSkia(data);
    }

    private static SKBitmap DecodeWithSkia(byte[] data)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(data))
            ?? throw new InvalidDataException("The image could not be decoded (corrupt or unsupported encoding).");
        var info = codec.Info;
        if ((long)info.Width * info.Height > MaxPixels)
            throw new InvalidDataException($"Image is {info.Width}x{info.Height}; larger than the {MaxPixels / 1_000_000} MP safety limit.");

        // Decode directly at a smaller size when the codec supports it (JPEG/WEBP), to save memory.
        var target = info;
        int longest = Math.Max(info.Width, info.Height);
        if (longest > MaxSide)
        {
            var scaled = codec.GetScaledDimensions((float)MaxSide / longest);
            target = new SKImageInfo(scaled.Width, scaled.Height);
        }
        var decodeInfo = new SKImageInfo(target.Width, target.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var bmp = new SKBitmap(decodeInfo);
        var result = codec.GetPixels(decodeInfo, bmp.GetPixels());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            // Fallback: decode at native size then scale.
            bmp.Dispose();
            bmp = SKBitmap.Decode(data) ?? throw new InvalidDataException($"The image could not be decoded ({result}).");
        }

        var upright = ApplyExifOrientation(bmp, codec.EncodedOrigin);
        if (!ReferenceEquals(upright, bmp)) bmp.Dispose();
        var normalized = BitmapOps.Normalize(upright);
        if (!ReferenceEquals(normalized, upright)) upright.Dispose();
        var limited = BitmapOps.LimitSize(normalized, MaxSide, out _);
        if (!ReferenceEquals(limited, normalized)) normalized.Dispose();
        return limited;
    }

    private static SKBitmap ApplyExifOrientation(SKBitmap bmp, SKEncodedOrigin origin)
    {
        switch (origin)
        {
            case SKEncodedOrigin.TopLeft: return bmp;
            case SKEncodedOrigin.BottomRight: return BitmapOps.RotateClockwise(bmp, 180);
            case SKEncodedOrigin.RightTop: return BitmapOps.RotateClockwise(bmp, 90);
            case SKEncodedOrigin.LeftBottom: return BitmapOps.RotateClockwise(bmp, 270);
            default:
                // Mirrored variants are rare for documents: draw through the generic matrix.
                bool swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightBottom;
                var dst = new SKBitmap(swap ? bmp.Height : bmp.Width, swap ? bmp.Width : bmp.Height);
                using (var c = new SKCanvas(dst))
                {
                    c.SetMatrix(GetOriginMatrix(origin, bmp.Width, bmp.Height));
                    using var bi = SKImage.FromBitmap(bmp); c.DrawImage(bi, 0, 0, SKSamplingOptions.Default);
                }
                return dst;
        }
    }

    private static SKMatrix GetOriginMatrix(SKEncodedOrigin o, int w, int h) => o switch
    {
        SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
        SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
        SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
        _ => SKMatrix.Identity,
    };

    private static Tiff? OpenTiff(byte[] data)
    {
        Tiff.SetErrorHandler(new QuietTiffErrors());
        return Tiff.ClientOpen("in-memory", "r", new MemoryStream(data, writable: false), new TiffStream());
    }

    private static SKBitmap DecodeTiffFrame(byte[] data, int index)
    {
        using var tiff = OpenTiff(data) ?? throw new InvalidDataException("The TIFF could not be opened.");
        if (!tiff.SetDirectory((short)index)) throw new InvalidDataException($"TIFF page {index + 1} not found.");
        int w = tiff.GetField(TiffTag.IMAGEWIDTH)[0].ToInt();
        int h = tiff.GetField(TiffTag.IMAGELENGTH)[0].ToInt();
        if ((long)w * h > MaxPixels)
            throw new InvalidDataException($"TIFF page is {w}x{h}; larger than the {MaxPixels / 1_000_000} MP safety limit.");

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
                    int px = raster[y * w + x]; // ABGR packed: R in low byte
                    byte r = (byte)Tiff.GetR(px), g = (byte)Tiff.GetG(px), b = (byte)Tiff.GetB(px), a = (byte)Tiff.GetA(px);
                    if (a < 255) { r = Blend(r, a); g = Blend(g, a); b = Blend(b, a); }
                    row[x * 4] = b; row[x * 4 + 1] = g; row[x * 4 + 2] = r; row[x * 4 + 3] = 255;
                }
            }
        }
        var limited = BitmapOps.LimitSize(bmp, MaxSide, out _);
        if (!ReferenceEquals(limited, bmp)) bmp.Dispose();
        return limited;
    }

    private static byte Blend(byte c, byte a) => (byte)((c * a + 255 * (255 - a)) / 255);

    private sealed class QuietTiffErrors : TiffErrorHandler
    {
        public override void WarningHandler(Tiff tif, string method, string format, params object[] args) { }
        public override void WarningHandlerExt(Tiff tif, object clientData, string method, string format, params object[] args) { }
    }
}
