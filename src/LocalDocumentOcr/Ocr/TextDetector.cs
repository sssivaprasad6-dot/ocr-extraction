using LocalDocumentOcr.Imaging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace LocalDocumentOcr.Ocr;

internal sealed record DetectedBox(Quad Quad, float Score);

/// <summary>
/// PP-OCR DB (differentiable binarization) text detector: image → probability map → connected
/// components → rotated min-area rectangles, expanded ("unclipped") like PaddleOCR's DBPostProcess.
/// </summary>
internal sealed class TextDetector
{
    private readonly InferenceSession _session;
    private readonly DetectorConfig _cfg;
    private readonly string _inputName;

    // ImageNet statistics, applied to BGR channel order exactly as PaddleOCR does.
    private static readonly float[] Mean = { 0.485f, 0.456f, 0.406f };
    private static readonly float[] Std = { 0.229f, 0.224f, 0.225f };

    public TextDetector(InferenceSession session, DetectorConfig cfg)
    {
        _session = session;
        _cfg = cfg;
        _inputName = session.InputMetadata.Keys.First();
    }

    public List<DetectedBox> Detect(SKBitmap image, int? maxSideOverride = null, int? minSideOverride = null)
    {
        // Pick the inference size: cap the long side (CPU/memory), lift tiny images (small print on ID
        // cards photographed at low resolution), and round to multiples of 32 as the network requires.
        int w = image.Width, h = image.Height;
        int maxSide = maxSideOverride ?? _cfg.MaxSideLen;
        int minSide = minSideOverride ?? _cfg.MinSideLen;
        float ratio = 1f;
        int longest = Math.Max(w, h);
        if (longest > maxSide) ratio = (float)maxSide / longest;
        else if (longest < minSide) ratio = Math.Min(2.5f, (float)minSide / longest);
        int rw = Math.Max(32, (int)MathF.Round(w * ratio / 32) * 32);
        int rh = Math.Max(32, (int)MathF.Round(h * ratio / 32) * 32);

        using var resized = BitmapOps.Resize(image, rw, rh);
        var input = new DenseTensor<float>(new[] { 1, 3, rh, rw });
        FillTensor(resized, input);

        using var results = _session.Run(new[] { NamedOnnxValue.CreateFromTensor(_inputName, input) });
        var output = results.First().AsTensor<float>();
        // Output is [1, 1, H, W] probabilities.
        var prob = output is DenseTensor<float> dt ? dt.Buffer.Span.ToArray() : output.ToArray();
        int oh = output.Dimensions[^2], ow = output.Dimensions[^1];

        float sx = (float)w / ow, sy = (float)h / oh;
        var boxes = PostProcess(prob, ow, oh);
        var result = new List<DetectedBox>(boxes.Count);
        foreach (var b in boxes)
        {
            var q = ClampQuad(b.Quad.Scale(sx, sy), w, h);
            if (q.Width < _cfg.MinBoxSize + 2 || q.Height < _cfg.MinBoxSize + 2) continue;
            result.Add(b with { Quad = q });
        }
        // Reading order: top-to-bottom, then left-to-right for boxes on the same line.
        result.Sort((a, b) =>
        {
            var ra = a.Quad.Bounds; var rb = b.Quad.Bounds;
            float tol = Math.Min(ra.Height, rb.Height) * 0.5f;
            if (Math.Abs(ra.CenterY - rb.CenterY) <= tol) return ra.X0.CompareTo(rb.X0);
            return ra.CenterY.CompareTo(rb.CenterY);
        });
        return result;
    }

    private static unsafe void FillTensor(SKBitmap bmp, DenseTensor<float> t)
    {
        int w = bmp.Width, h = bmp.Height, plane = w * h;
        var buf = t.Buffer.Span;
        var ptr = (byte*)bmp.GetPixels().ToPointer();
        int stride = bmp.RowBytes;
        float inv0 = 1f / (255f * Std[0]), off0 = Mean[0] / Std[0];
        float inv1 = 1f / (255f * Std[1]), off1 = Mean[1] / Std[1];
        float inv2 = 1f / (255f * Std[2]), off2 = Mean[2] / Std[2];
        for (int y = 0; y < h; y++)
        {
            var row = ptr + (long)y * stride;
            int rowBase = y * w;
            for (int x = 0; x < w; x++)
            {
                int i = rowBase + x;
                int px = x * 4;
                // Bgra8888: byte0=B, byte1=G, byte2=R.
                buf[i] = row[px] * inv0 - off0;
                buf[plane + i] = row[px + 1] * inv1 - off1;
                buf[2 * plane + i] = row[px + 2] * inv2 - off2;
            }
        }
    }

    private List<DetectedBox> PostProcess(float[] prob, int w, int h)
    {
        var mask = new bool[prob.Length];
        for (int i = 0; i < prob.Length; i++) mask[i] = prob[i] > _cfg.BinaryThreshold;

        var labels = new int[prob.Length];
        var boxes = new List<DetectedBox>();
        var stack = new Stack<int>();
        var rowMin = new int[h];
        var rowMax = new int[h];
        Array.Fill(rowMin, w);
        Array.Fill(rowMax, -1);
        var pts = new List<PointF>(64);
        int label = 0;
        const int MaxCandidates = 3000;

        for (int start = 0; start < mask.Length && boxes.Count < MaxCandidates; start++)
        {
            if (!mask[start] || labels[start] != 0) continue;
            label++;

            // Flood fill (4-connected), tracking each row's leftmost/rightmost pixel: enough for the hull.
            int minY = h, maxY = -1;
            double scoreSum = 0;
            int count = 0;
            stack.Push(start);
            labels[start] = label;
            while (stack.Count > 0)
            {
                int p = stack.Pop();
                int x = p % w, y = p / w;
                scoreSum += prob[p];
                count++;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
                if (x < rowMin[y]) rowMin[y] = x;
                if (x > rowMax[y]) rowMax[y] = x;

                if (x > 0) Visit(p - 1);
                if (x < w - 1) Visit(p + 1);
                if (y > 0) Visit(p - w);
                if (y < h - 1) Visit(p + w);
            }

            if (count >= 4)
            {
                float score = (float)(scoreSum / count);
                if (score >= _cfg.BoxThreshold)
                {
                    pts.Clear();
                    for (int y = minY; y <= maxY; y++)
                    {
                        int x0 = rowMin[y], x1 = rowMax[y];
                        if (x0 > x1) continue;
                        // Use pixel corners so 1-pixel-high components still have area.
                        pts.Add(new PointF(x0, y)); pts.Add(new PointF(x0, y + 1));
                        pts.Add(new PointF(x1 + 1, y)); pts.Add(new PointF(x1 + 1, y + 1));
                    }
                    var hull = Geometry.ConvexHull(pts);
                    var tight = Geometry.MinAreaRect(hull);
                    if (Math.Min(tight.Width, tight.Height) >= _cfg.MinBoxSize)
                    {
                        // Unclip: grow the shrunk text kernel back to the full text extent.
                        float area = Geometry.PolygonArea(tight);
                        float perimeter = 2 * (tight.Width + tight.Height);
                        float distance = perimeter > 0 ? area * _cfg.UnclipRatio / perimeter : 0;
                        var expanded = Geometry.MinAreaRect(hull, distance);
                        boxes.Add(new DetectedBox(expanded, score));
                    }
                }
            }
            if (maxY >= minY)
            {
                Array.Fill(rowMin, w, minY, maxY - minY + 1);
                Array.Fill(rowMax, -1, minY, maxY - minY + 1);
            }
        }
        return boxes;

        void Visit(int q)
        {
            if (mask[q] && labels[q] == 0) { labels[q] = label; stack.Push(q); }
        }
    }

    private static Quad ClampQuad(Quad q, int w, int h)
    {
        PointF C(PointF p) => new(Math.Clamp(p.X, 0, w - 1), Math.Clamp(p.Y, 0, h - 1));
        return new Quad(C(q.TL), C(q.TR), C(q.BR), C(q.BL));
    }
}
