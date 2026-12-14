using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalDocumentOcr.Ocr;

internal sealed class ModelManifest
{
    public DetectorConfig Detector { get; set; } = new();
    public OrientationConfig? Orientation { get; set; }
    public List<RecognizerConfig> Recognizers { get; set; } = new();
}

internal sealed class DetectorConfig
{
    public string Id { get; set; } = "";
    public string Path { get; set; } = "";
    public int MaxSideLen { get; set; } = 1920;
    public int MinSideLen { get; set; } = 960;
    public float BinaryThreshold { get; set; } = 0.3f;
    public float BoxThreshold { get; set; } = 0.5f;
    public float UnclipRatio { get; set; } = 1.6f;
    public int MinBoxSize { get; set; } = 3;
}

internal sealed class OrientationConfig
{
    public string Id { get; set; } = "";
    public string Path { get; set; } = "";
    public int[] Labels { get; set; } = { 0, 90, 180, 270 };
    public float MinConfidence { get; set; } = 0.85f;
}

internal sealed class RecognizerConfig
{
    public string Id { get; set; } = "";
    public string Engine { get; set; } = "onnx-ctc";
    public string? Model { get; set; }
    public string? Path { get; set; }
    public string? Dict { get; set; }
    public string? Traineddata { get; set; }
    public string[] Scripts { get; set; } = Array.Empty<string>();
    public string[]? AllowedScripts { get; set; }
}

/// <summary>
/// Locates the models folder and reads manifest.json.
/// Resolution order: LOCALOCR_MODELS_DIR env var (local dev/self-hosting), then the first of several candidate
/// folders that contains models/manifest.json (see <see cref="ResolveModelsDir"/>).
/// The ODC runtime file system is read-only apart from /tmp, so models are only ever read.
/// </summary>
internal sealed class ModelRegistry
{
    public string ModelsDir { get; }
    public ModelManifest Manifest { get; }
    public string? LoadError { get; }

    private static readonly Lazy<ModelRegistry> _default = new(() => new ModelRegistry(ResolveModelsDir()));
    public static ModelRegistry Default => _default.Value;

    public ModelRegistry(string modelsDir)
    {
        ModelsDir = modelsDir;
        try
        {
            var path = System.IO.Path.Combine(modelsDir, "manifest.json");
            Manifest = JsonSerializer.Deserialize<ModelManifest>(File.ReadAllText(path), new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
                NumberHandling = JsonNumberHandling.AllowReadingFromString,
            }) ?? new ModelManifest();
        }
        catch (Exception ex)
        {
            Manifest = new ModelManifest();
            LoadError = $"Cannot read models/manifest.json in '{modelsDir}': {ex.Message}" +
                (ProbedDirs.Count > 1 ? $" Searched: {string.Join(", ", ProbedDirs)}." : "");
        }
    }

    public string Resolve(string relative) => System.IO.Path.GetFullPath(System.IO.Path.Combine(ModelsDir, relative));

    public bool FileExists(string? relative) => relative != null && File.Exists(Resolve(relative));

    /// <summary>Folders searched for models/manifest.json, for diagnostics (GetEngineInfo).</summary>
    public static IReadOnlyList<string> ProbedDirs { get; private set; } = Array.Empty<string>();

    /// <summary>
    /// ODC advises against assuming where assemblies live, so several roots are tried: the assembly folder, the app
    /// base folder, the current directory, the AWS Lambda task root (ODC external logic runs on Lambda-style hosts),
    /// and up to two parents of each. The first folder that contains models/manifest.json wins.
    /// </summary>
    public static string ResolveModelsDir()
    {
        var env = Environment.GetEnvironmentVariable("LOCALOCR_MODELS_DIR");
        if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env)) return env;

        var roots = new List<string?>();
        try { roots.Add(System.IO.Path.GetDirectoryName(typeof(ModelRegistry).Assembly.Location)); } catch { }
        roots.Add(AppContext.BaseDirectory);
        try { roots.Add(Environment.CurrentDirectory); } catch { }
        roots.Add(Environment.GetEnvironmentVariable("LAMBDA_TASK_ROOT"));
        try { roots.Add(System.IO.Path.GetDirectoryName(Environment.ProcessPath)); } catch { }

        var tried = new List<string>();
        foreach (var root in roots.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct())
        {
            var dir = new DirectoryInfo(root!);
            for (int up = 0; up <= 2 && dir != null; up++, dir = dir.Parent)
            {
                var p = System.IO.Path.Combine(dir.FullName, "models");
                if (tried.Contains(p)) continue;
                tried.Add(p);
                if (File.Exists(System.IO.Path.Combine(p, "manifest.json"))) { ProbedDirs = tried; return p; }
            }
        }
        ProbedDirs = tried;
        return tried.Count > 0 ? tried[0] : System.IO.Path.Combine(AppContext.BaseDirectory, "models");
    }
}
