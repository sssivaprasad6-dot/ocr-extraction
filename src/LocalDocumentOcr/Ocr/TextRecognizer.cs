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
        // Sort by aspect ratio so each batch pads as little as possible.
        var order = Enumerable.Range(0, crops.Count)
            .OrderBy(i => (float)crops[i].Width / Math.Max(1, crops[i].Height)).ToArray();

        for (int b = 0; b < order.Length; b += BatchSize)
        {
            if (shouldStop?.Invoke() == true) break;
            var idx = order.Skip(b).Take(BatchSize).ToArray();
            float maxRatio = BatchSize == 1 ? 0.25f : 320f / 48f;
            foreach (var i in idx) maxRatio = Math.Max(maxRatio, (float)crops[i].Width / Math.Max(1, crops[i].Height));
            int width = Math.Min(MaxWidth, (int)Math.Ceiling(_height * maxRatio));

            var tensor = new DenseTensor<float>(new[] { idx.Length, 3, _height, width });
            for (int n = 0; n < idx.Length; n++) Fill(crops[idx[n]], tensor, n, width);

            using var output = _session.Run(new[] { NamedOnnxValue.CreateFromTensor(_inputName, tensor) });
            var probs = output.First().AsTensor<float>();
            int steps = probs.Dimensions[1], classes = probs.Dimensions[2];
            var data = probs is DenseTensor<float> d ? d.Buffer : probs.ToArray();
            for (int n = 0; n < idx.Length; n++)
                results[idx[n]] = Decode(data.Span.Slice(n * steps * classes, steps * classes), steps, classes);
        }
        return results;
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

        var sb = new System.Text.StringBuilder();
        double confSum = 0;
        int confN = 0, prev = 0, rawEmit = 0, foreign = 0, rawPrev = 0;
        for (int t = 0; t < steps; t++)
        {
            var row = p.Slice(t * classes, classes);
            int best = 0, raw = 0;
            float bestV = float.MinValue, rawV = float.MinValue;
            for (int c = 0; c < classes && c < _allowed.Length; c++)
            {
                float v = row[c];
                if (v > rawV) { rawV = v; raw = c; }
                if (_allowed[c] && v > bestV) { bestV = v; best = c; }
            }
            if (raw != 0 && raw != rawPrev) { rawEmit++; if (!_allowed[raw]) foreign++; }
            rawPrev = raw;
            float prob = bestV;
            if (needSoftmax)
            {
                double sum = 0;
                for (int c = 0; c < classes; c++) sum += Math.Exp(row[c] - bestV);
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
