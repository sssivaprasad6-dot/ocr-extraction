using LocalDocumentOcr.Imaging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace LocalDocumentOcr.Ocr;

/// <summary>
/// PP-LCNet document orientation classifier: tells whether a page image is rotated 0/90/180/270
/// degrees. Scanned deeds are often fed sideways or upside down; without this the detector
/// finds vertical boxes and the recognizers read garbage.
/// </summary>
internal sealed class OrientationClassifier
{
    private readonly InferenceSession _session;
    private readonly OrientationConfig _cfg;
    private readonly string _inputName;
    private static readonly float[] Mean = { 0.485f, 0.456f, 0.406f };
    private static readonly float[] Std = { 0.229f, 0.224f, 0.225f };

    public OrientationClassifier(InferenceSession session, OrientationConfig cfg)
    {
        _session = session; _cfg = cfg;
        _inputName = session.InputMetadata.Keys.First();
    }

    /// <summary>Returns the page's current rotation (degrees clockwise) and its confidence.</summary>
    public (int Degrees, float Confidence) Classify(SKBitmap image)
    {
        // Resize short side to 256, centre-crop 224.
        float s = 256f / Math.Min(image.Width, image.Height);
        int rw = Math.Max(224, (int)Math.Round(image.Width * s)), rh = Math.Max(224, (int)Math.Round(image.Height * s));
        using var resized = BitmapOps.Resize(image, rw, rh);
        int ox = (rw - 224) / 2, oy = (rh - 224) / 2;

        var t = new DenseTensor<float>(new[] { 1, 3, 224, 224 });
        var buf = t.Buffer.Span;
        const int plane = 224 * 224;
        unsafe
        {
            var ptr = (byte*)resized.GetPixels().ToPointer();
            for (int y = 0; y < 224; y++)
            {
                var row = ptr + (long)(y + oy) * resized.RowBytes;
                for (int x = 0; x < 224; x++)
                {
                    var px = row + (x + ox) * 4;
                    int i = y * 224 + x;
                    buf[i] = (px[0] / 255f - Mean[0]) / Std[0];
                    buf[plane + i] = (px[1] / 255f - Mean[1]) / Std[1];
                    buf[2 * plane + i] = (px[2] / 255f - Mean[2]) / Std[2];
                }
            }
        }

        using var res = _session.Run(new[] { NamedOnnxValue.CreateFromTensor(_inputName, t) });
        var scores = res.First().AsTensor<float>().ToArray();
        int best = 0;
        for (int i = 1; i < scores.Length; i++) if (scores[i] > scores[best]) best = i;
        int deg = best < _cfg.Labels.Length ? _cfg.Labels[best] : 0;
        return (deg, scores[best]);
    }
}
