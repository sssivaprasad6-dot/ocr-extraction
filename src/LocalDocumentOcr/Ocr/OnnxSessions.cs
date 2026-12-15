using System.Collections.Concurrent;
using Microsoft.ML.OnnxRuntime;

namespace LocalDocumentOcr.Ocr;

/// <summary>
/// Process-wide cache of ONNX Runtime sessions. ODC reuses a warm instance between calls, so models
/// load once (cold start) and are then shared. Sessions are created lazily: a call that only needs
/// English never loads the Tamil model, which keeps memory well under the 1 GB limit.
/// InferenceSession.Run is thread-safe.
/// </summary>
internal static class OnnxSessions
{
    private static readonly ConcurrentDictionary<string, Lazy<InferenceSession>> Cache = new(StringComparer.Ordinal);

    /// <summary>
    /// ODC external logic runs on small serverless instances (around one vCPU at 1 GB): more threads
    /// than cores only adds contention. Override with LOCALOCR_THREADS for local benchmarking.
    /// </summary>
    public static int Threads
    {
        get
        {
            if (int.TryParse(Environment.GetEnvironmentVariable("LOCALOCR_THREADS"), out var t) && t > 0) return t;
            return Math.Clamp(Environment.ProcessorCount, 1, 4);
        }
    }

    /// <summary>Graph optimisation level; LOCALOCR_ORT_OPT=basic|extended|all (default all) for benchmarking.</summary>
    private static GraphOptimizationLevel OptLevel => Environment.GetEnvironmentVariable("LOCALOCR_ORT_OPT") switch
    {
        "basic" => GraphOptimizationLevel.ORT_ENABLE_BASIC,
        "extended" => GraphOptimizationLevel.ORT_ENABLE_EXTENDED,
        "none" => GraphOptimizationLevel.ORT_DISABLE_ALL,
        _ => GraphOptimizationLevel.ORT_ENABLE_ALL,
    };

    /// <summary>
    /// Memory strategy, measured on a 10-page scanned deed (te,en, 200 DPI) on a 4-thread laptop:
    ///   arena+pattern on all models: peak RSS ~1.07-1.23 GB  (over ODC's 1 GB)
    ///   arena on all, no pattern:     ~0.86 GB, 7 pages per 80 s call
    ///   neither:                      ~0.55 GB, 4 pages per call (every Run re-allocates)
    /// Memory patterns are cached per input shape, and recognizer widths vary per line, so they only grow.
    /// The detector runs once per page with very large activations, so keeping its arena costs hundreds of
    /// MB for little gain; recognizers run hundreds of times per page on small tensors, where the arena pays.
    /// LOCALOCR_ORT_MEM=default|arena|pattern|arena,pattern|none overrides this for every model.
    /// </summary>
    private static string? MemOverride => Environment.GetEnvironmentVariable("LOCALOCR_ORT_MEM") is { Length: > 0 } v && v != "default" ? v : null;

    /// <param name="fullPath">Model file.</param>
    /// <param name="largeActivations">True for the detector: no arena by default, so its peak is returned after each page.</param>
    /// <param name="intraOpThreads">Optional thread override; CTC recognizers use 1 thread and parallelize across line crops.</param>
    public static InferenceSession Get(string fullPath, bool largeActivations = false, int? intraOpThreads = null)
    {
        string key = intraOpThreads is int t ? $"{fullPath}#t{t}" : fullPath;
        return Cache.GetOrAdd(key, _ => new Lazy<InferenceSession>(() => Create(fullPath, largeActivations, intraOpThreads), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
    }

    public static bool IsLoaded(string fullPath) =>
        Cache.TryGetValue(fullPath, out var l) && l.IsValueCreated
        || Cache.Any(kv => kv.Key.StartsWith(fullPath + "#t", StringComparison.Ordinal) && kv.Value.IsValueCreated);

    private static InferenceSession Create(string path, bool largeActivations, int? intraOpThreads)
    {
        string mem = MemOverride ?? (largeActivations ? "none" : "arena");
        var o = new SessionOptions
        {
            GraphOptimizationLevel = OptLevel,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            IntraOpNumThreads = intraOpThreads ?? Threads,
            InterOpNumThreads = 1,
            EnableMemoryPattern = mem.Contains("pattern"),
            EnableCpuMemArena = mem.Contains("arena"),
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
        };
        // Spinning threads burn the small CPU share for nothing between batches.
        o.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        return new InferenceSession(path, o);
    }
}
