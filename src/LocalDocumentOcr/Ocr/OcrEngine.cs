using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using LocalDocumentOcr.Core;
using LocalDocumentOcr.Imaging;
using LocalDocumentOcr.Layout;
using SkiaSharp;

namespace LocalDocumentOcr.Ocr;

internal sealed class OcrPageOutput
{
    public List<Fragment> Fragments { get; } = new();
    public int RotationApplied { get; set; }
    public int ImageWidth { get; set; }
    public int ImageHeight { get; set; }
    public bool Partial { get; set; }
    public List<string> Warnings { get; } = new();
}

/// <summary>Per-document OCR state, so later pages benefit from what earlier pages revealed.</summary>
internal sealed class OcrSession
{
    public LanguagePlan Plan { get; }
    public Deadline Deadline { get; }
    public HashSet<string> Used { get; } = new();
    public Dictionary<string, int> FallbackWins { get; } = new();
    public List<string> Promoted { get; } = new();

    /// <summary>
    /// The Indic recognizers that actually produced text on the previous OCR page.
    /// Null until the first page has been seen (then every candidate script runs). An Indic model that
    /// found nothing is demoted to fallback-only, so an English deed stops paying for Devanagari and a
    /// Telugu deed stops paying for Devanagari once Telugu has been found.
    /// </summary>
    public HashSet<string>? ActiveIndic { get; set; }

    public OcrSession(LanguagePlan plan, Deadline deadline) { Plan = plan; Deadline = deadline; }

    /// <summary>Agent output: also drop uncertain and short low-confidence readings (seals, signatures, artwork).</summary>
    public bool StrictNoise { get; init; }
    public bool Fast { get; init; }
    public int FallbackProbedPages { get; set; }

    public string LatinId => Plan.LatinId;

    private IEnumerable<string> AllIndicPrimary => Plan.Primary.Concat(Promoted).Distinct().Where(id => id != LatinId);

    public IEnumerable<string> IndicPrimaryIds => ActiveIndic != null
        ? AllIndicPrimary.Concat(ActiveIndic).Distinct().Where(ActiveIndic.Contains)
        : AllIndicPrimary;

    /// <summary>How many lines each Indic recognizer has produced in this document (drives fallback order).</summary>
    public Dictionary<string, int> ScriptHistory { get; } = new();

    public IEnumerable<string> FallbackIds
    {
        get
        {
            var primary = IndicPrimaryIds.ToHashSet();
            // Scripts already seen in this document first: a Telugu deed's next Telugu page resolves on the
            // first fallback instead of trying Tamil and Kannada too.
            return AllIndicPrimary.Concat(Plan.Fallback).Distinct().Where(id => !primary.Contains(id))
                .OrderByDescending(id => ScriptHistory.GetValueOrDefault(id));
        }
    }
}

/// <summary>
/// Page OCR pipeline: orientation → DB detection → crop → script-aware recognition.
///
/// Recognition costs ~0.1-0.2 s per line per model on one CPU core, so models are routed, not all run:
///  • Indic-first (default when an Indic script is possible): the Indic model(s) read every line — they also
///    read Latin — and the Latin specialist only re-reads lines that turned out Latin-only.
///  • Latin-first (English-only hints, or auto mode after a page with no Indic text): the Latin model reads
///    every line and Indic models only re-read lines it is unsure about.
///  • Fallback: still-unsure lines are tried with the remaining scripts (auto mode); a fallback that keeps
///    winning is promoted to primary for the rest of the document.
/// </summary>
internal sealed class OcrEngine
{
    private readonly ModelRegistry _registry;
    private readonly ConcurrentDictionary<string, Lazy<(ITextRecognizer? Rec, string? Error)>> _recognizers = new();
    private readonly Lazy<TextDetector?> _detector;
    private readonly Lazy<OrientationClassifier?> _orientation;

    /// <summary>Lines below this confidence are retried with fallback recognizers.</summary>
    public const float FallbackThreshold = 0.85f;
    /// <summary>In Latin-first mode, Latin readings below this are double-checked by the Indic model(s).</summary>
    public const float LatinTrustThreshold = 0.90f;
    public const float LowConfidence = 0.6f;
    private const int MaxFallbackLinesPerPage = 150;
    private static readonly bool Debug = Environment.GetEnvironmentVariable("LOCALOCR_DEBUG") == "1";

    private static readonly ConcurrentDictionary<string, OcrEngine> Engines = new();
    public static OcrEngine For(ModelRegistry registry) => Engines.GetOrAdd(registry.ModelsDir, _ => new OcrEngine(registry));

    private OcrEngine(ModelRegistry registry)
    {
        _registry = registry;
        _detector = new Lazy<TextDetector?>(() =>
        {
            var c = registry.Manifest.Detector;
            return registry.FileExists(c.Path) ? new TextDetector(OnnxSessions.Get(registry.Resolve(c.Path), largeActivations: true), c) : null;
        });
        _orientation = new Lazy<OrientationClassifier?>(() =>
        {
            var c = registry.Manifest.Orientation;
            return c != null && registry.FileExists(c.Path)
                ? new OrientationClassifier(OnnxSessions.Get(registry.Resolve(c.Path)), c) : null;
        });
    }

    public bool DetectorAvailable => _registry.FileExists(_registry.Manifest.Detector.Path);

    /// <summary>Cheap check (files present / native library loadable) without loading ONNX models.</summary>
    public bool IsAvailable(string id)
    {
        var cfg = _registry.Manifest.Recognizers.FirstOrDefault(r => r.Id == id);
        if (cfg == null) return false;
        if (cfg.Engine == "tesseract")
        {
            return cfg.Traineddata != null
                && File.Exists(Path.Combine(_registry.Resolve("tessdata"), cfg.Traineddata + ".traineddata"))
                && TesseractRecognizer.Native.EnsureLoaded(out _);
        }
        return _registry.FileExists(cfg.Path) && _registry.FileExists(cfg.Dict);
    }

    public (ITextRecognizer? Rec, string? Error) GetRecognizer(string id) =>
        _recognizers.GetOrAdd(id, key => new Lazy<(ITextRecognizer?, string?)>(() => CreateRecognizer(key))).Value;

    private (ITextRecognizer?, string?) CreateRecognizer(string id)
    {
        var cfg = _registry.Manifest.Recognizers.FirstOrDefault(r => r.Id == id);
        if (cfg == null) return (null, $"No recognizer '{id}' in manifest.json.");
        try
        {
            if (cfg.Engine == "tesseract")
            {
                var t = TesseractRecognizer.TryCreate(id, cfg.Model ?? id, cfg.Scripts, _registry.Resolve("tessdata"),
                    cfg.Traineddata ?? id, out var err);
                return (t, err);
            }
            if (!_registry.FileExists(cfg.Path) || !_registry.FileExists(cfg.Dict))
                return (null, $"Model files for '{id}' are missing ({cfg.Path}, {cfg.Dict}).");
            var dict = CharDictionary.Load(_registry.Resolve(cfg.Dict!));
            int? recThreads = Environment.GetEnvironmentVariable("LOCALOCR_THREADS") == null
                && Environment.GetEnvironmentVariable("LOCALOCR_REC_BATCH") == null
                && Environment.ProcessorCount > 1
                ? 1
                : null;
            var session = OnnxSessions.Get(_registry.Resolve(cfg.Path!), intraOpThreads: recThreads);
            return (new OnnxCtcRecognizer(id, cfg.Model ?? id, cfg.Scripts, session, dict, cfg.AllowedScripts), null);
        }
        catch (Exception ex)
        {
            return (null, $"Recognizer '{id}' failed to load: {ex.Message}");
        }
    }

    public OcrPageOutput RecognizePage(SKBitmap page, OcrSession session, bool detectOrientation = true)
    {
        var output = new OcrPageOutput();
        var pageSw = Stopwatch.StartNew();
        var tsw = Stopwatch.StartNew();
        void Tm(string what) { if (Debug) Console.Error.WriteLine($"  [time] {what}: {tsw.ElapsedMilliseconds} ms"); tsw.Restart(); }
        var detector = _detector.Value ?? throw new InvalidOperationException("Text detection model is missing.");

        // 1. Orientation.
        SKBitmap work = page;
        if (detectOrientation && _orientation.Value is { } cls)
        {
            var (deg, conf) = cls.Classify(page);
            if (deg != 0 && conf >= (_registry.Manifest.Orientation?.MinConfidence ?? 0.85f))
            {
                // The page is rotated by `deg` clockwise; undo it.
                work = BitmapOps.RotateClockwise(page, 360 - deg);
                output.RotationApplied = (360 - deg) % 360;
            }
        }
        Tm("orientation");

        var crops = new List<SKBitmap>();
        try
        {
            output.ImageWidth = work.Width;
            output.ImageHeight = work.Height;

            // 2. Detection.
            var boxes = session.Fast
                ? detector.Detect(work, maxSideOverride: 960, minSideOverride: 480)
                : detector.Detect(work, maxSideOverride: 1280, minSideOverride: 640);
            Tm($"detection ({boxes.Count} boxes, {work.Width}x{work.Height})");
            if (boxes.Count == 0) return output;

            // 3. Crops.
            foreach (var b in boxes) crops.Add(BitmapOps.CropQuad(work, b.Quad));
            if (Environment.GetEnvironmentVariable("LOCALOCR_DEBUG_CROPS") is { Length: > 0 } cropDir)
            {
                Directory.CreateDirectory(cropDir);
                for (int i = 0; i < crops.Count; i++)
                {
                    using var png = crops[i].Encode(SKEncodedImageFormat.Png, 100);
                    File.WriteAllBytes(Path.Combine(cropDir, $"crop_{i:000}.png"), png.ToArray());
                }
            }
            var vertical = boxes.Select(b => b.Quad.Height >= 1.5f * b.Quad.Width).ToArray();

            // 4. Recognition.
            var cands = new List<Candidate>[crops.Count];
            for (int i = 0; i < crops.Count; i++) cands[i] = new List<Candidate>(2);
            bool stop() => session.Deadline.Expired;
            var all = Enumerable.Range(0, crops.Count).ToList();

            void Run(string id, IReadOnlyList<int> which)
            {
                if (which.Count == 0) return;
                if (stop()) { output.Partial = true; return; }
                var (rec, err) = GetRecognizer(id);
                if (rec == null) { if (err != null) output.Warnings.Add(err); return; }
                var res = Fix(rec.Recognize(which.Select(i => crops[i]).ToList(), stop));
                session.Used.Add(id);
                for (int k = 0; k < which.Count; k++)
                    if (res[k].Text != null) cands[which[k]].Add(new Candidate(res[k], rec));
                Tm($"recognize {id} on {which.Count}/{crops.Count} lines");
            }

            var indicIds = session.IndicPrimaryIds.ToList();
            if (indicIds.Count == 0)
            {
                Run(session.LatinId, all);
            }
            else if (session.Plan.IsAuto && session.ActiveIndic == null && all.Count > 12)
            {
                // Dense auto page 1: run Latin first, then probe up to 3-5 suspect/mixed lines with Devanagari
                // so English pages stay well under 3s while mixed "Hindi / English" lines are still caught.
                Run(session.LatinId, all);
                var suspect = all
                    .Where(i => IsIndicProbeCandidate(cands[i].FirstOrDefault(), crops[i]))
                    .ToList();
                var mixedOrModerate = all
                    .Where(i => !suspect.Contains(i) && cands[i].FirstOrDefault() is { } c
                        && (c.R.Confidence < 0.94f || HasLetterSlashMix(c.R.Text)))
                    .ToList();

                int targetProbe = suspect.Count > 0 ? 5 : 3;
                var probePool = new List<int>(targetProbe);
                foreach (var idx in SelectProbeLines(suspect, crops, targetProbe))
                    if (probePool.Count < targetProbe) probePool.Add(idx);
                if (probePool.Count < targetProbe && mixedOrModerate.Count > 0)
                {
                    foreach (var idx in SelectProbeLines(mixedOrModerate, crops, targetProbe - probePool.Count))
                        if (!probePool.Contains(idx)) probePool.Add(idx);
                }

                if (probePool.Count > 0)
                {
                    foreach (var id in indicIds)
                    {
                        Run(id, probePool);
                        if (probePool.Any(i => FindIndic(cands[i]) != null))
                        {
                            var probeSet = probePool.ToHashSet();
                            var rest = all.Where(i => !probeSet.Contains(i)
                                && (IsIndicProbeCandidate(cands[i].FirstOrDefault(), crops[i])
                                    || (cands[i].FirstOrDefault()?.R.Confidence ?? 0) < 0.97f
                                    || HasLetterSlashMix(cands[i].FirstOrDefault()?.R.Text ?? ""))).ToList();
                            Run(id, rest);
                        }
                    }
                }
            }
            else
            {
                foreach (var id in indicIds)
                {
                    if (session.Fast && session.Plan.IsAuto && id == "devanagari"
                        && session.ScriptHistory.GetValueOrDefault(id) == 0 && all.Count > 12)
                    {
                        var probe = SelectProbeLines(all, crops, 6);
                        Run(id, probe);
                        if (probe.Any(i => FindIndic(cands[i]) != null))
                        {
                            var probeSet = probe.ToHashSet();
                            Run(id, all.Where(i => !probeSet.Contains(i)).ToList());
                        }
                    }
                    else
                    {
                        Run(id, all);
                    }
                }
                var latinOnly = all.Where(i => FindIndic(cands[i]) == null).ToList();
                Run(session.LatinId, latinOnly);
            }

            var best = new Candidate?[crops.Count];
            for (int i = 0; i < crops.Count; i++) best[i] = Choose(cands[i], session.LatinId);

            // 5. Vertical text can run either way: try the opposite direction with the chosen model.
            for (int i = 0; i < crops.Count && !stop(); i++)
            {
                if (!vertical[i] || best[i] is not { } b) continue;
                using var flipped = BitmapOps.RotateClockwise(crops[i], 180);
                var r = Fix(b.Rec.Recognize(new[] { flipped }))[0];
                if (r.Confidence > b.R.Confidence + 0.05f) best[i] = new Candidate(r, b.Rec);
            }

            // 6. Fallback scripts for unsure lines.
            var unsureLines = all.Where(i => IsFallbackCandidate(best[i], crops[i]) && !vertical[i])
                .Take(MaxFallbackLinesPerPage).ToList();
            int cleanResolved = crops.Count - unsureLines.Count;
            bool docScriptLocked = session.ScriptHistory.Values.Any(c => c >= 5) && session.ActiveIndic is { Count: > 0 };
            int primaryIndicWins = Enumerable.Range(0, crops.Count)
                .Count(i => best[i] != null && best[i]!.Rec.Id != session.LatinId && IsIndicReading(best[i]!.R, 0.2f));
            bool pageFallbackLocked = primaryIndicWins >= 5;
            bool bengaliZero = false;
            bool probedAnyFallback = false;
            foreach (var id in unsureLines.Count > 0 ? session.FallbackIds.ToList() : new List<string>())
            {
                // Lines an earlier fallback already resolved with confidence are not re-read.
                unsureLines = unsureLines.Where(i => IsFallbackCandidate(best[i], crops[i])).ToList();
                if (unsureLines.Count == 0) break;

                bool seenBefore = session.ScriptHistory.GetValueOrDefault(id) > 0;
                bool isTesseract = id is "bengali" or "assamese" or "gujarati" or "gurmukhi" or "odia" or "malayalam";
                int veryLowWide = unsureLines.Count(i => (best[i]?.R.Confidence ?? 0) < 0.72f && crops[i].Width >= 60);
                if (!seenBefore)
                {
                    if (id == "assamese" && bengaliZero) continue;
                    // Once the document or current page already locked onto an Indic script, skip probing
                    // brand-new unseen scripts unless a real multi-line block (< 0.72 conf, wide crops) remains.
                    if ((docScriptLocked || pageFallbackLocked) && veryLowWide < 10) continue;
                    // On multi-line pages, 1-2 low-confidence lines are typically seals/signatures/noise, not another script.
                    if (crops.Count >= 8 && veryLowWide < 3) continue;
                    // If >80% of a dense page already read cleanly, avoid loading slow Tesseract models for a couple outliers.
                    if (isTesseract && cleanResolved >= 10 && veryLowWide * 5 < crops.Count) continue;
                    if (isTesseract && session.FallbackProbedPages >= 1 && session.ScriptHistory.Values.Sum() == 0 && veryLowWide < 8) continue;
                    if (isTesseract && session.Fast && session.ScriptHistory.Values.Sum() == 0 && veryLowWide < 4 && pageSw.ElapsedMilliseconds > 2200) continue;
                }

                if (stop()) { output.Partial = true; break; }
                var (rec, _) = GetRecognizer(id);
                if (rec == null) continue;
                probedAnyFallback = true;

                List<int> targetLines = unsureLines;
                int pageWins = 0;
                int probeLimit = isTesseract ? 2 : 4;
                if (!seenBefore && unsureLines.Count > probeLimit)
                {
                    // Probe a small spread of wide text lines first so wrong scripts fail fast.
                    var probe = SelectProbeLines(unsureLines, crops, probeLimit);
                    var probeSet = probe.ToHashSet();
                    var probeRes = Fix(rec.Recognize(probe.Select(i => crops[i]).ToList(), stop));
                    session.Used.Add(id);
                    for (int k = 0; k < probeRes.Length; k++)
                    {
                        int lineIdx = probe[k];
                        var cur = best[lineIdx]?.R.Confidence ?? 0;
                        if (IsIndicReading(probeRes[k], 0.5f) && rec.Scripts.Contains(Scripts.Dominant(probeRes[k].Text))
                            && probeRes[k].Confidence > cur + 0.05f && probeRes[k].Confidence >= 0.5f)
                        {
                            best[lineIdx] = new Candidate(probeRes[k], rec);
                            pageWins++;
                        }
                    }
                    Tm($"probe {id} on {probe.Count}/{unsureLines.Count} lines ({pageWins} wins)");
                    if (pageWins == 0)
                    {
                        if (id == "bengali") bengaliZero = true;
                        continue;
                    }
                    session.FallbackWins[id] = session.FallbackWins.GetValueOrDefault(id) + pageWins;
                    if (session.FallbackWins[id] >= 3 && !session.Promoted.Contains(id)) session.Promoted.Add(id);
                    targetLines = unsureLines.Where(i => !probeSet.Contains(i)).ToList();
                    if (targetLines.Count == 0)
                    {
                        if (pageWins >= 5) pageFallbackLocked = true;
                        continue;
                    }
                }

                var res = Fix(rec.Recognize(targetLines.Select(i => crops[i]).ToList(), stop));
                session.Used.Add(id);
                Tm($"fallback {id} on {targetLines.Count} lines");
                int wins = 0;
                for (int k = 0; k < res.Length; k++)
                {
                    int i = targetLines[k];
                    var cur = best[i]?.R.Confidence ?? 0;
                    // A fallback must read real text in its own Indic script and clearly beat the current reading.
                    if (!IsIndicReading(res[k], 0.5f) || !rec.Scripts.Contains(Scripts.Dominant(res[k].Text))) continue;
                    if (Debug) Console.Error.WriteLine($"  fallback [{id}] {res[k].Confidence:0.000} vs {cur:0.000}  {res[k].Text}");
                    if (res[k].Confidence > cur + 0.05f && res[k].Confidence >= 0.5f) { best[i] = new Candidate(res[k], rec); wins++; }
                }
                if (wins > 0)
                {
                    pageWins += wins;
                    session.FallbackWins[id] = session.FallbackWins.GetValueOrDefault(id) + wins;
                    if (session.FallbackWins[id] >= 3 && !session.Promoted.Contains(id)) session.Promoted.Add(id);
                }
                else if (id == "bengali" && pageWins == 0)
                {
                    bengaliZero = true;
                }
                if (pageWins >= 5) pageFallbackLocked = true;
            }
            if (probedAnyFallback && crops.Count >= 10) session.FallbackProbedPages++;

            if (Debug)
                for (int i = 0; i < crops.Count; i++)
                {
                    foreach (var k in cands[i])
                        Console.Error.WriteLine($"  {(best[i] != null && ReferenceEquals(k.R.Text, best[i]!.R.Text) && k.Rec == best[i]!.Rec ? "*" : " ")}[{k.Rec.Id,-10}] {k.R.Confidence:0.000} indic {IndicShare(k.R.Text):0.00}  {k.R.Text}");
                    if (best[i] is { } bb && !cands[i].Any(k => k.Rec == bb.Rec && k.R.Text == bb.R.Text))
                        Console.Error.WriteLine($"  *[{bb.Rec.Id,-10}] {bb.R.Confidence:0.000} (vertical/fallback)  {bb.R.Text}");
                    Console.Error.WriteLine();
                }

            // 7. Page-level script memory: the next page runs only the Indic models that found text here; the
            //    others stay available as fallbacks for unsure lines.
            foreach (var g in best.Where(b => b != null && b.Rec.Id != session.LatinId && IsIndicReading(b.R, 0.2f)).GroupBy(b => b!.Rec.Id))
                session.ScriptHistory[g.Key] = session.ScriptHistory.GetValueOrDefault(g.Key) + g.Count();
            if (crops.Count >= 4 && !output.Partial)
            {
                session.ActiveIndic = best
                    .Where(b => b != null && b.Rec.Id != session.LatinId && IsIndicReading(b.R, 0.2f))
                    .GroupBy(b => b!.Rec.Id).Where(g => g.Count() >= 2).Select(g => g.Key).ToHashSet();
                if (Debug) Console.Error.WriteLine($"  [scripts] active for next page: {string.Join(",", session.ActiveIndic)}");
            }

            // 8. Fragments.
            for (int i = 0; i < boxes.Count; i++)
            {
                if (best[i] is not { } b || !Keep(b.R, session.StrictNoise)) continue;
                output.Fragments.Add(new Fragment(b.R.Text, boxes[i].Quad.Bounds, b.R.Confidence, b.Rec.Id, FragmentKind.Line));
            }
        }
        finally
        {
            foreach (var c in crops) c.Dispose();
            if (!ReferenceEquals(work, page)) work.Dispose();
        }
        return output;
    }

    private static bool IsIndicProbeCandidate(Candidate? best, SKBitmap crop)
    {
        if (best == null || string.IsNullOrWhiteSpace(best.R.Text)) return true;
        if (best.R.ForeignRatio >= 0.05f) return true;
        if (HasSuspiciousLatinReading(best.R.Text, crop)) return true;
        if (best.R.Confidence >= 0.86f) return false;
        if (best.R.Confidence >= 0.78f && IsCleanLatinWords(best.R.Text)) return false;
        return true;
    }

    private static bool HasSuspiciousLatinReading(string text, SKBitmap crop)
    {
        foreach (char ch in text)
        {
            if (ch > 0x00FF) return true;
        }
        // Mixed Indic+Latin lines where the Latin recognizer dropped a leading Indic phrase often start
        // with "/" or ":" while having wide crop width relative to emitted characters.
        if (crop.Width >= 4 * Math.Max(1, crop.Height) && text.Length >= 2 && text[0] is '/' or ':')
            return true;
        return false;
    }

    private static bool HasLetterSlashMix(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '/') continue;
            bool leftLetter = i > 0 && char.IsLetter(text[i - 1]);
            bool rightLetter = i + 1 < text.Length && char.IsLetter(text[i + 1]);
            if (leftLetter || rightLetter) return true;
        }
        return false;
    }

    private static bool IsFallbackCandidate(Candidate? best, SKBitmap crop)
    {
        if (crop.Width < 40 && crop.Height < 24) return false;
        if (best == null) return true;
        if (best.R.Confidence >= FallbackThreshold) return false;
        // Clean English words at 0.78-0.84 confidence don't need 9 other Indic scripts tried on them,
        // while digit/punctuation hallucinations on Indic text (e.g. "0:530.410:550.43") still go to fallback.
        if (best.R.Confidence >= 0.78f && best.R.ForeignRatio < 0.1f && IsCleanLatinWords(best.R.Text))
            return false;
        return true;
    }

    private static bool IsCleanLatinWords(string text)
    {
        int asciiLetters = 0;
        foreach (char ch in text)
        {
            if (char.IsAsciiLetter(ch)) asciiLetters++;
            else if (ch > 0x024F) return false;
        }
        return asciiLetters >= 3;
    }

    private static List<int> SelectProbeLines(List<int> unsureLines, List<SKBitmap> crops, int count)
    {
        var wide = unsureLines.Where(i => crops[i].Width >= 60).ToList();
        var pool = wide.Count >= count ? wide : unsureLines;
        if (pool.Count <= count) return pool;
        var sample = new List<int>(count);
        for (int s = 0; s < count; s++)
            sample.Add(pool[(int)((long)s * (pool.Count - 1) / (count - 1))]);
        return sample;
    }

    private static Recognition[] Fix(Recognition[] rs)
    {
        for (int i = 0; i < rs.Length; i++) if (rs[i].Text != null) rs[i] = rs[i] with { Text = ScriptFixes.Apply(rs[i].Text) };
        return rs;
    }

    internal sealed record Candidate(Recognition R, ITextRecognizer Rec);

    /// <summary>
    /// Picks the reading of one line from several recognizers.
    ///
    /// Confidence alone is misleading: a Latin model shown Devanagari confidently invents Latin letters
    /// ("faf" for "तिथि", 0.95) or silently drops what it cannot represent. Each Indic model however also
    /// reads Latin, so: if an Indic model produced real Indic text, the line contains that script and its
    /// reading (which covers the Latin parts too) is used. Otherwise the line is Latin-only and the Latin
    /// specialist is preferred unless it is clearly less sure.
    /// </summary>
    internal static Candidate? Choose(IReadOnlyList<Candidate> cands, string latinId = "latin")
    {
        var valid = cands.Where(c => !string.IsNullOrWhiteSpace(c.R.Text)).ToList();
        if (valid.Count == 0) return null;
        if (FindIndic(valid) is { } indic) return indic;

        // Latin-only line: ignore readings containing stray Indic characters.
        var clean = valid.Where(c => IndicLetters(c.R.Text) == 0).ToList();
        if (clean.Count == 0) clean = valid;
        var latin = clean.FirstOrDefault(c => c.Rec.Id == latinId);
        var top = clean.MaxBy(c => c.R.Confidence)!;
        return latin != null && latin.R.Confidence >= top.R.Confidence - 0.05f ? latin : top;
    }

    private static Candidate? FindIndic(IEnumerable<Candidate> cands) => cands
        .Where(c => c.Rec.Scripts.Any(Scripts.IsIndic) && IsIndicReading(c.R, 0.2f))
        .MaxBy(c => c.R.Confidence);

    /// <summary>At least two Indic letters, a minimum share of the line's letters, and reasonable confidence.</summary>
    internal static bool IsIndicReading(Recognition r, float minShare) =>
        r.Confidence >= 0.6f && IndicLetters(r.Text) >= 2 && IndicShare(r.Text) >= minShare;

    private static int IndicLetters(string text) =>
        text.EnumerateRunes().Count(r => Scripts.IsIndic(Scripts.Of(r.Value)) && Rune.IsLetter(r));

    /// <summary>Share of letters (including Indic vowel signs) that belong to an Indic script.</summary>
    internal static float IndicShare(string text)
    {
        int letters = 0, indic = 0;
        foreach (var r in text.EnumerateRunes())
        {
            bool isIndic = Scripts.IsIndic(Scripts.Of(r.Value));
            if (!Rune.IsLetter(r) && !isIndic) continue;
            letters++;
            if (isIndic) indic++;
        }
        return letters == 0 ? 0 : (float)indic / letters;
    }

    /// <summary>Drops detector noise: QR codes, photo texture, seals and lines no recognizer could read.</summary>
    internal static bool Keep(Recognition r, bool strict = false)
    {
        if (string.IsNullOrWhiteSpace(r.Text)) return false;
        int alnum = r.Text.Count(char.IsLetterOrDigit);
        if (r.Confidence < 0.35f) return false;
        if (alnum == 0 && r.Confidence < 0.8f) return false;
        if (r.Confidence < 0.55f && alnum <= 2) return false;
        if (strict)
        {
            // Measured on scanned deeds: printed text reads at 0.85-1.0; seals, signatures, stamp artwork and
            // handwritten scribbles come out as short or garbled strings ("XXX", "A698", "BeLE SeLDI") below ~0.8.
            if (r.Confidence < 0.6f) return false;
            if (alnum <= 5 && r.Confidence < 0.8f) return false;
        }
        return true;
    }
}
