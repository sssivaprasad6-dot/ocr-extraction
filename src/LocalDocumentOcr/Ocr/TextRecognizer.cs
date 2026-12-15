using System.Numerics.Tensors;
using System.Text;
using LocalDocumentOcr.Imaging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace LocalDocumentOcr.Ocr;

/// <summary>One recognised line.</summary>
/// <param name="Text">Recognised text.</param>
/// <param name="Confidence">Mean per-character probability, 0..1.</param>
/// <param name="ForeignRatio">Share of emitted characters for which the model's unrestricted first choice was a
/// masked class (a script it was told not to output). High values mean "this line is in another script".</param>
internal readonly record struct Recognition(string Text, float Confidence, float ForeignRatio = 0);

/// <summary>Recognizes the text of single-line crops.</summary>
internal interface ITextRecognizer
{
    string Id { get; }
    string Model { get; }
    IReadOnlyList<string> Scripts { get; }
    Recognition[] Recognize(IReadOnlyList<SKBitmap> lineCrops, Func<bool>? shouldStop = null);
}

/// <summary>
/// PP-OCR CTC recognizer (SVTR/LCNet family). Crops are resized to the model height (48), batched by
/// similar aspect ratio, normalised to [-1, 1] in BGR order, and greedy CTC-decoded.
/// </summary>
internal sealed class OnnxCtcRecognizer : ITextRecognizer
{
    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly string[] _classes;      // index 0 = CTC blank
    private readonly bool[] _allowed;        // per class: may be emitted
    private readonly int _height;
    // Batch size 1 by default: measured on a 2-core laptop CPU, batching is slower per line, and
    // single crops need no padding. Override with LOCALOCR_REC_BATCH on bigger machines.
    private static readonly int BatchSize =
        int.TryParse(Environment.GetEnvironmentVariable("LOCALOCR_REC_BATCH"), out var b) && b > 0 ? b : 1;
    private const int MaxWidth = 3200;

    public string Id { get; }
    public string Model { get; }
    public IReadOnlyList<string> Scripts { get; }

    public OnnxCtcRecognizer(string id, string model, IReadOnlyList<string> scripts, InferenceSession session,
        List<string> dict, IReadOnlyCollection<string>? allowedScripts)
    {
        Id = id; Model = model; Scripts = scripts;
        _session = session;
        _inputName = session.InputMetadata.Keys.First();
        var dims = session.InputMetadata[_inputName].Dimensions;
        _height = dims.Length == 4 && dims[2] > 0 ? dims[2] : 48;

        int numClasses = session.OutputMetadata.First().Value.Dimensions[^1];
        // PaddleOCR CTCLabelDecode = ["blank"] + dict + [" "] (use_space_char). Some exports already
        // contain the space, so derive the layout from the model's real class count.
        var classes = new List<string> { "" };
        classes.AddRange(dict);
        if (numClasses <= 0 || numClasses == dict.Count + 2) classes.Add(" ");
        else if (numClasses != dict.Count + 1)
            throw new InvalidDataException(
                $"Recognizer '{id}': model has {numClasses} classes but the dictionary has {dict.Count} entries.");
        _classes = classes.ToArray();

        _allowed = new bool[_classes.Length];
        for (int i = 0; i < _classes.Length; i++)
        {
            if (allowedScripts == null || allowedScripts.Count == 0 || i == 0) { _allowed[i] = true; continue; }
            var s = _classes[i];
            _allowed[i] = s.Length == 0 || s.EnumerateRunes().All(r => allowedScripts.Contains(Ocr.Scripts.Of(r.Value)));
        }
    }

    public Recognition[] Recognize(IReadOnlyList<SKBitmap> crops, Func<bool>? shouldStop = null)
    {
        var results = new Recognition[crops.Count];
        if (crops.Count == 0) return results;

        // Split wide single-line crops at inter-word whitespace gaps so SVTR attention stays inside
        // its ~320-640 px fast regime instead of scaling super-linearly on 1500+ px lines.
        var work = new List<(int LineIdx, SKBitmap Bmp, bool Owned)>(crops.Count * 2);
        try
        {
            for (int i = 0; i < crops.Count; i++)
            {
                var subs = SplitWideCrop(crops[i]);
                if (subs == null)
                {
                    work.Add((i, crops[i], false));
                }
                else
                {
                    foreach (var sub in subs) work.Add((i, sub, true));
                }
            }

            var workResults = new Recognition[work.Count];
            int workers = BatchSize == 1 && Environment.GetEnvironmentVariable("LOCALOCR_THREADS") == null
                ? OnnxSessions.Threads
                : 1;

            if (workers > 1 && work.Count > 1)
            {
                Parallel.For(0, work.Count, new ParallelOptions { MaxDegreeOfParallelism = workers }, (k, state) =>
                {
                    if (shouldStop?.Invoke() == true) { state.Stop(); return; }
                    workResults[k] = RecognizeSingle(work[k].Bmp);
                });
            }
            else
            {
                // Sort by aspect ratio so each batch pads as little as possible.
                var order = Enumerable.Range(0, work.Count)
                    .OrderBy(i => (float)work[i].Bmp.Width / Math.Max(1, work[i].Bmp.Height)).ToArray();

                for (int b = 0; b < order.Length; b += BatchSize)
                {
                    if (shouldStop?.Invoke() == true) break;
                    int take = Math.Min(BatchSize, order.Length - b);
                    if (take == 1)
                    {
                        workResults[order[b]] = RecognizeSingle(work[order[b]].Bmp);
                        continue;
                    }
                    var idx = order.AsSpan(b, take);
                    float maxRatio = 320f / 48f;
                    foreach (var i in idx) maxRatio = Math.Max(maxRatio, (float)work[i].Bmp.Width / Math.Max(1, work[i].Bmp.Height));
                    int width = Math.Min(MaxWidth, (int)Math.Ceiling(_height * maxRatio));

                    var tensor = new DenseTensor<float>(new[] { idx.Length, 3, _height, width });
                    for (int n = 0; n < idx.Length; n++) Fill(work[idx[n]].Bmp, tensor, n, width);

                    using var output = _session.Run(new[] { NamedOnnxValue.CreateFromTensor(_inputName, tensor) });
                    var probs = output.First().AsTensor<float>();
                    int steps = probs.Dimensions[1], classes = probs.Dimensions[2];
                    var data = probs is DenseTensor<float> d ? d.Buffer : probs.ToArray();
                    for (int n = 0; n < idx.Length; n++)
                        workResults[idx[n]] = Decode(data.Span.Slice(n * steps * classes, steps * classes), steps, classes);
                }
            }

            // Reassemble sub-crop recognitions back into per-line results.
            int pos = 0;
            for (int line = 0; line < crops.Count; line++)
            {
                int start = pos;
                while (pos < work.Count && work[pos].LineIdx == line) pos++;
                int count = pos - start;
                if (count == 1)
                {
                    results[line] = workResults[start];
                    continue;
                }
                var sb = new StringBuilder();
                double confWeighted = 0, fgnWeighted = 0;
                int totalWeight = 0;
                for (int k = start; k < pos; k++)
                {
                    var r = workResults[k];
                    if (string.IsNullOrWhiteSpace(r.Text)) continue;
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append(r.Text);
                    int wgt = Math.Max(1, r.Text.Length);
                    confWeighted += r.Confidence * wgt;
                    fgnWeighted += r.ForeignRatio * wgt;
                    totalWeight += wgt;
                }
                results[line] = totalWeight == 0
                    ? new Recognition("", 0f, 0f)
                    : new Recognition(sb.ToString(), (float)(confWeighted / totalWeight), (float)(fgnWeighted / totalWeight));
            }
            return results;
        }
        finally
        {
            foreach (var (_, bmp, owned) in work)
                if (owned) bmp.Dispose();
        }
    }

    private Recognition RecognizeSingle(SKBitmap crop)
    {
        float ratio = Math.Max(0.25f, (float)crop.Width / Math.Max(1, crop.Height));
        int width = Math.Min(MaxWidth, (int)Math.Ceiling(_height * ratio));
        var tensor = new DenseTensor<float>(new[] { 1, 3, _height, width });
        Fill(crop, tensor, 0, width);
        using var output = _session.Run(new[] { NamedOnnxValue.CreateFromTensor(_inputName, tensor) });
        var probs = output.First().AsTensor<float>();
        int steps = probs.Dimensions[1], classes = probs.Dimensions[2];
        var data = probs is DenseTensor<float> d ? d.Buffer : probs.ToArray();
        return Decode(data.Span, steps, classes);
    }

    /// <summary>
    /// Trims excess horizontal margin and splits wide line crops (> 13:1 aspect) at clean
    /// inter-word background columns so each piece runs in PP-OCR's fast ~320-640 px regime.
    /// Returns null when the crop does not benefit from splitting.
    /// </summary>
    private static unsafe List<SKBitmap>? SplitWideCrop(SKBitmap src)
    {
        int w = src.Width, h = src.Height;
        if (h < 10 || (float)w / h <= 13f) return null;

        var ptr = (byte*)src.GetPixels().ToPointer();
        int stride = src.RowBytes;

        // Estimate background brightness from top/bottom border rows; bail on dark/inverted banners.
        long bgSum = 0; int bgN = 0;
        int stepX = Math.Max(1, w / 32);
        foreach (int y in new[] { 0, Math.Max(0, h - 1) })
        {
            var row = ptr + (long)y * stride;
            for (int x = 0; x < w; x += stepX)
            {
                bgSum += (row[x * 4] * 29 + row[x * 4 + 1] * 150 + row[x * 4 + 2] * 77) >> 8;
                bgN++;
            }
        }
        int bgLum = (int)(bgSum / Math.Max(1, bgN));
        if (bgLum < 140) return null;
        int darkThresh = Math.Clamp(bgLum - 35, 65, 225);

        var colDark = new int[w];
        int yStart = Math.Max(0, h / 8), yEnd = Math.Min(h, h - h / 8);
        int firstInk = w, lastInk = -1;
        for (int y = yStart; y < yEnd; y++)
        {
            var row = ptr + (long)y * stride;
            for (int x = 0; x < w; x++)
            {
                int lum = (row[x * 4] * 29 + row[x * 4 + 1] * 150 + row[x * 4 + 2] * 77) >> 8;
                if (lum < darkThresh)
                {
                    colDark[x]++;
                    if (x < firstInk) firstInk = x;
                    if (x > lastInk) lastInk = x;
                }
            }
        }
        if (lastInk <= firstInk) return null;

        int pad = Math.Max(4, h / 6);
        int trimStart = Math.Max(0, firstInk - pad);
        int trimEnd = Math.Min(w, lastInk + 1 + pad);
        if (trimEnd - trimStart >= w - pad && (float)(trimEnd - trimStart) / h <= 13f) return null;

        int targetChunkW = Math.Max(h * 6, (int)(h * 11.5f));
        if (trimEnd - trimStart <= targetChunkW)
        {
            var trimmed = CopyCropSlice(src, trimStart, trimEnd, pad: 0);
            return new List<SKBitmap> { trimmed };
        }

        int minChunkW = Math.Max(h * 3, targetChunkW / 3);
        int minGapCols = Math.Max(3, (int)MathF.Round(h * 0.14f));
        var cuts = new List<int> { trimStart };
        int cur = trimStart;
        while (trimEnd - cur > targetChunkW)
        {
            int searchStart = cur + minChunkW;
            int searchEnd = Math.Min(trimEnd - minChunkW / 2, cur + targetChunkW);
            if (searchEnd <= searchStart) break;
            int bestX = -1, runStart = -1, bestScore = int.MinValue;
            for (int x = searchStart; x <= searchEnd; x++)
            {
                if (colDark[x] == 0)
                {
                    if (runStart < 0) runStart = x;
                }
                else if (runStart >= 0)
                {
                    int runLen = x - runStart;
                    if (runLen >= minGapCols)
                    {
                        int mid = (runStart + x) / 2;
                        int score = mid + runLen * 4;
                        if (score > bestScore) { bestScore = score; bestX = mid; }
                    }
                    runStart = -1;
                }
            }
            if (runStart >= 0)
            {
                int runLen = searchEnd + 1 - runStart;
                if (runLen >= minGapCols)
                {
                    int mid = (runStart + searchEnd + 1) / 2;
                    int score = mid + runLen * 4;
                    if (score > bestScore) bestX = mid;
                }
            }
            if (bestX < 0) { cur += targetChunkW / 2; continue; }
            cuts.Add(bestX);
            cur = bestX;
        }
        cuts.Add(trimEnd);

        if (cuts.Count <= 2 && trimStart == 0 && trimEnd == w) return null;

        var pieces = new List<SKBitmap>(cuts.Count - 1);
        for (int i = 0; i < cuts.Count - 1; i++)
        {
            int x0 = cuts[i], x1 = cuts[i + 1];
            if (x1 <= x0) continue;
            pieces.Add(CopyCropSlice(src, x0, x1, cuts.Count > 2 ? pad : 0));
        }
        return pieces.Count > 0 ? pieces : null;
    }

    private static SKBitmap CopyCropSlice(SKBitmap src, int x0, int x1, int pad)
    {
        int cw = x1 - x0, h = src.Height;
        var sub = new SKBitmap(new SKImageInfo(cw + 2 * pad, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using var c = new SKCanvas(sub);
        if (pad > 0) c.Clear(SKColors.White);
        using var img = SKImage.FromBitmap(src);
        c.DrawImage(img, new SKRect(x0, 0, x1, h), new SKRect(pad, 0, pad + cw, h), SKSamplingOptions.Default);
        return sub;
    }

    private unsafe void Fill(SKBitmap crop, DenseTensor<float> t, int n, int width)
    {
        int h = _height;
        int w = Math.Min(width, Math.Max(1, (int)Math.Ceiling(h * (float)crop.Width / Math.Max(1, crop.Height))));
        using var resized = BitmapOps.Resize(crop, w, h);
        var buf = t.Buffer.Span;
        int plane = h * width;
        int baseOff = n * 3 * plane;
        var ptr = (byte*)resized.GetPixels().ToPointer();
        int stride = resized.RowBytes;
        // Padding stays 0 (= mid-grey after normalisation), matching PaddleOCR.
        for (int y = 0; y < h; y++)
        {
            var row = ptr + (long)y * stride;
            for (int x = 0; x < w; x++)
            {
                int i = baseOff + y * width + x;
                buf[i] = row[x * 4] / 127.5f - 1f;                 // B
                buf[plane + i] = row[x * 4 + 1] / 127.5f - 1f;     // G
                buf[2 * plane + i] = row[x * 4 + 2] / 127.5f - 1f; // R
            }
        }
    }

    private Recognition Decode(ReadOnlySpan<float> p, int steps, int classes)
    {
        // Some exports return logits instead of softmax probabilities.
        bool needSoftmax = false;
        for (int c = 0; c < Math.Min(classes, 64); c++) if (p[c] < 0 || p[c] > 1.0001f) { needSoftmax = true; break; }

        var sb = new StringBuilder();
        double confSum = 0;
        int confN = 0, prev = 0, rawEmit = 0, foreign = 0, rawPrev = 0;
        int usable = Math.Min(classes, _allowed.Length);
        for (int t = 0; t < steps; t++)
        {
            var row = p.Slice(t * classes, usable);
            int raw = TensorPrimitives.IndexOfMax(row);
            if (raw < 0) raw = 0;
            float rawV = row[raw];
            int best = raw;
            float bestV = rawV;
            if (!_allowed[raw])
            {
                best = 0;
                bestV = float.MinValue;
                for (int c = 0; c < usable; c++)
                {
                    if (_allowed[c] && row[c] > bestV) { bestV = row[c]; best = c; }
                }
            }
            if (raw != 0 && raw != rawPrev) { rawEmit++; if (!_allowed[raw]) foreign++; }
            rawPrev = raw;
            float prob = bestV;
            if (needSoftmax)
            {
                double sum = 0;
                for (int c = 0; c < classes; c++) sum += Math.Exp(p[t * classes + c] - bestV);
                prob = (float)(1.0 / sum);
            }
            if (best != 0 && best != prev && best < _classes.Length)
            {
                sb.Append(_classes[best]);
                confSum += prob;
                confN++;
            }
            prev = best;
        }
        var text = sb.ToString().Trim();
        return new Recognition(text, confN == 0 ? 0f : (float)(confSum / confN), rawEmit == 0 ? 0f : (float)foreign / rawEmit);
    }
}
