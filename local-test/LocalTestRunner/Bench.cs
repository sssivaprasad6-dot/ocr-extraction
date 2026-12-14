using System.Diagnostics;
using LocalDocumentOcr.Ocr;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace LocalTestRunner;

/// <summary>
/// `dotnet run -- bench [extra.onnx ...]`: raw recognizer speed on this machine, to separate model cost
/// from pre/post-processing and to compare candidate models before putting them in manifest.json.
/// </summary>
internal static class Bench
{
    public static void Run(IEnumerable<string> extraModels)
    {
        var reg = ModelRegistry.Default;
        var models = reg.Manifest.Recognizers.Where(r => r.Engine == "onnx-ctc" && reg.FileExists(r.Path))
            .Select(r => (Name: r.Id + " (" + r.Model + ")", Path: reg.Resolve(r.Path!)))
            .Concat(extraModels.Select(p => (Name: p, Path: Path.GetFullPath(p))));

        Console.WriteLine($"ONNX threads: {OnnxSessions.Threads}");
        foreach (var (name, path) in models)
        {
            var session = OnnxSessions.Get(path);
            var input = session.InputMetadata.First();
            Console.WriteLine($"{name}: {new FileInfo(path).Length / 1_000_000.0:0.0} MB, classes {session.OutputMetadata.First().Value.Dimensions[^1]}");
            foreach (var w in new[] { 320, 640 })
            {
                var t = new DenseTensor<float>(new[] { 1, 3, 48, w });
                var inputs = new[] { NamedOnnxValue.CreateFromTensor(input.Key, t) };
                using (session.Run(inputs)) { }
                var sw = Stopwatch.StartNew();
                for (int k = 0; k < 5; k++) using (session.Run(inputs)) { }
                Console.WriteLine($"  48x{w}: {sw.ElapsedMilliseconds / 5.0:0} ms/line");
            }
        }
    }
}
