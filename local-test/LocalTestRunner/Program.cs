using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using LocalDocumentOcr;
using Microsoft.Extensions.Logging;

// Local test runner: calls the library through the same IDocumentOcr interface ODC uses,
// writes one pretty JSON (+ a readable .txt) per input file, and prints a summary table.
//
//   dotnet run -- <file-or-folder> [--lang hi,en] [--out <dir>] [--start N] [--max N] [--no-details] [--budget SECONDS] [--all]
//   dotnet run -- info

Console.OutputEncoding = Encoding.UTF8;
if (args.Length == 0 || args[0] is "-h" or "--help")
{
    Console.WriteLine("""
        Usage:
          dotnet run -- <file-or-folder> [options]
          dotnet run -- info                      show installed models / scripts
          dotnet run -- plan <file-or-folder> [--lang te,en] [--mode fast] [--spp SECONDS]
                                                  page count, OCR pages and suggested calls (no OCR)
          dotnet run -- render <pdf> <page> <out.png> [dpi]   render a PDF page to check results
          dotnet run -- bench                     raw model speed on this machine

        Options:
          --lang <codes>     language hints, e.g. hi,en  ta,en  auto (default auto)
          --out <dir>        output folder (default: local-test/output)
          --start <n>        first page (default 1)
          --max <n>          max pages per call
          --mode <m>         accurate (default) or fast
          --no-details       omit per-line boxes/segments
          --budget <sec>     time budget per call (default 80, like ODC)
          --repeat <n>       run each file n times (n>1 shows warm timings)
          --format agent     compact output for an AI agent: clean page text only (writes .agent.txt)
          --all              process the whole document: repeat the call from nextStartPage
                             until done (like an ODC app), and report total time and calls
        """);
    return 1;
}

IDocumentOcr ocr = new DocumentOcr(new ConsoleLogger());

if (args[0] == "tessprobe") return LocalTestRunner.TessProbe.Run(args);
if (args[0] == "synth") return LocalTestRunner.Synth.Run(args, ocr);
if (args[0] == "render") return LocalTestRunner.Render.Run(args);
if (args[0] == "bench") { LocalTestRunner.Bench.Run(args.Skip(1)); return 0; }

if (args[0] == "plan" && args.Length > 1)
{
    // dotnet run -- plan <file-or-folder> [--lang te,en] [--mode fast] [--spp 8.5]
    var t = Path.GetFullPath(args[1]);
    var fs2 = Directory.Exists(t) ? Directory.EnumerateFiles(t, "*", SearchOption.AllDirectories).OrderBy(f => f).ToList() : new List<string> { t };
    decimal? spp = decimal.TryParse(Opt("--spp"), System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
    foreach (var f in fs2)
    {
        var sw = Stopwatch.StartNew();
        var planJson = ocr.GetDocumentPlan(File.ReadAllBytes(f), Path.GetFileName(f), Opt("--lang"), Opt("--mode"), spp);
        Console.WriteLine($"== {Path.GetFileName(f)}  (planned in {sw.ElapsedMilliseconds} ms)");
        Console.WriteLine(Pretty(planJson));
    }
    return 0;
}

if (args[0] == "info")
{
    Console.WriteLine(Pretty(ocr.GetEngineInfo()));
    return 0;
}

string target = Path.GetFullPath(args[0]);
string? lang = Opt("--lang");
string outDir = Path.GetFullPath(Opt("--out") ?? Path.Combine(FindLocalTestDir(), "output"));
int? start = int.TryParse(Opt("--start"), out var s) ? s : null;
int? max = int.TryParse(Opt("--max"), out var m) ? m : null;
bool details = !args.Contains("--no-details");
string? mode = Opt("--mode");
bool all = args.Contains("--all");
string? format = Opt("--format")?.ToLowerInvariant();
int repeat = int.TryParse(Opt("--repeat"), out var rp) && rp > 1 ? rp : 1;
if (Opt("--budget") is { } b) Environment.SetEnvironmentVariable("LOCALOCR_TIME_BUDGET_SECONDS", b);

var files = Directory.Exists(target)
    ? Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).OrderBy(f => f).ToList()
    : new List<string> { target };
string root = Directory.Exists(target) ? target : Path.GetDirectoryName(target)!;
Directory.CreateDirectory(outDir);

Console.WriteLine($"Output: {outDir}\n");
var rows = new List<string[]>();
foreach (var file in files)
{
    var bytes = File.ReadAllBytes(file);
    if (format == "agent") { rows.Add(RunAgent(file, bytes)); continue; }
    string json = "";
    var sw = new Stopwatch();
    int calls = 1;
    for (int k = 0; k < repeat; k++)
    {
        sw.Restart();
        json = ocr.ExtractDocumentTextAsJson(bytes, Path.GetFileName(file), lang, start, max, details, mode);
        calls = 1;
        // --all: keep calling with nextStartPage, exactly as an ODC app would, and merge the pages.
        while (all && System.Text.Json.Nodes.JsonNode.Parse(json) is { } first
               && first["processing"]?["nextStartPage"]?.GetValue<int>() is int next)
        {
            Console.WriteLine($"  call {calls} done at {sw.Elapsed.TotalSeconds:0.0}s, continuing from page {next}");
            var more = System.Text.Json.Nodes.JsonNode.Parse(ocr.ExtractDocumentTextAsJson(bytes, Path.GetFileName(file), lang, next, max, details, mode))!;
            calls++;
            foreach (var p in more["pages"]!.AsArray().ToList()) { more["pages"]!.AsArray().Remove(p); first["pages"]!.AsArray().Add(p); }
            foreach (var key in new[] { "warnings", "errors" })
                foreach (var w in more[key]!.AsArray().ToList()) { more[key]!.AsArray().Remove(w); first[key]!.AsArray().Add(w); }
            var fp = first["processing"]!.AsObject();
            var mp = more["processing"]!.AsObject();
            fp["pagesProcessed"] = fp["pagesProcessed"]!.GetValue<int>() + mp["pagesProcessed"]!.GetValue<int>();
            fp["endPage"] = mp["endPage"]?.DeepClone();
            fp["nextStartPage"] = mp["nextStartPage"]?.DeepClone();
            fp["truncated"] = mp["truncated"]?.DeepClone();
            fp["durationMs"] = sw.ElapsedMilliseconds;
            fp["calls"] = calls;
            first["status"] = more["status"]!.GetValue<string>() == "success" && first["errors"]!.AsArray().Count == 0 ? "success" : more["status"]!.DeepClone();
            json = first.ToJsonString();
        }
        sw.Stop();
        if (repeat > 1) Console.WriteLine($"  run {k + 1}: {sw.ElapsedMilliseconds} ms");
    }

    var rel = Path.GetRelativePath(root, file);
    var outBase = Path.Combine(outDir, rel);
    Directory.CreateDirectory(Path.GetDirectoryName(outBase)!);
    File.WriteAllText(outBase + ".json", Pretty(json), Encoding.UTF8);

    using var doc = JsonDocument.Parse(json);
    var r = doc.RootElement;
    var pages = r.GetProperty("pages");
    var txt = new StringBuilder();
    var sources = new SortedSet<string>();
    double confSum = 0; int confN = 0, tables = 0;
    foreach (var p in pages.EnumerateArray())
    {
        sources.Add(p.GetProperty("source").GetString()!);
        tables += p.GetProperty("tables").GetArrayLength();
        if (p.GetProperty("stats").TryGetProperty("meanConfidence", out var mc)) { confSum += mc.GetDouble(); confN++; }
        txt.Append($"===== Page {p.GetProperty("pageNumber").GetInt32()} [{p.GetProperty("source").GetString()}, {p.GetProperty("status").GetString()}] =====\n");
        txt.Append(p.GetProperty("text").GetString()).Append("\n\n");
    }
    foreach (var e in r.GetProperty("errors").EnumerateArray()) txt.Append($"ERROR {e.GetProperty("code").GetString()}: {e.GetProperty("message").GetString()}\n");
    foreach (var w in r.GetProperty("warnings").EnumerateArray()) txt.Append($"WARN  {w.GetProperty("code").GetString()}: {w.GetProperty("message").GetString()}\n");
    File.WriteAllText(outBase + ".txt", txt.ToString(), Encoding.UTF8);

    var proc = r.GetProperty("processing");
    rows.Add(new[]
    {
        Trim(rel, 48),
        r.GetProperty("status").GetString()!,
        r.GetProperty("document").GetProperty("detectedFormat").GetString()!,
        $"{proc.GetProperty("pagesProcessed").GetInt32()}/{(r.GetProperty("document").TryGetProperty("pageCount", out var pc) ? pc.GetInt32() : 0)}",
        string.Join("+", sources),
        tables.ToString(),
        confN > 0 ? (confSum / confN).ToString("0.00") : "-",
        $"{sw.ElapsedMilliseconds / 1000.0:0.0}s",
        calls.ToString(),
        $"{Encoding.UTF8.GetByteCount(json) / 1024}KB",
    });
    Console.WriteLine($"done  {rel}  ({sw.ElapsedMilliseconds} ms, peak RSS {System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 / 1048576} MB, managed {GC.GetTotalMemory(false) / 1048576} MB)");
}

Console.WriteLine();
if (format == "agent") PrintTable(new[] { "file", "status", "pages", "time", "calls", "text" }, rows);
else PrintTable(new[] { "file", "status", "format", "pages", "source", "tables", "conf", "time", "calls", "json" }, rows);
Console.WriteLine($"\nJSON and .txt outputs are in {outDir}");
return 0;

// --format agent: one call (or several with --all, concatenating text), written as .agent.json + .agent.txt.
string[] RunAgent(string file, byte[] bytes)
{
    var sw = Stopwatch.StartNew();
    var text = new StringBuilder();
    int calls = 0; int? next = start; string status = ""; int pageCount = 0, lastPage = 0;
    var raw = new List<string>();
    do
    {
        var json = ocr.ExtractDocumentTextAsJson(bytes, Path.GetFileName(file), lang, next, max, null, mode, "agent");
        calls++; raw.Add(json);
        using var d = JsonDocument.Parse(json);
        var r = d.RootElement;
        status = r.GetProperty("status").GetString()!;
        if (r.TryGetProperty("pageCount", out var pc)) pageCount = pc.GetInt32();
        if (r.TryGetProperty("endPage", out var ep)) lastPage = ep.GetInt32();
        if (text.Length > 0) text.Append("\n\n");
        text.Append(r.GetProperty("text").GetString());
        foreach (var w in r.GetProperty("warnings").EnumerateArray().Concat(r.GetProperty("errors").EnumerateArray()))
            Console.WriteLine("  " + w.GetString());
        next = r.TryGetProperty("nextStartPage", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt32() : null;
        if (all && next != null) Console.WriteLine($"  call {calls} done at {sw.Elapsed.TotalSeconds:0.0}s, continuing from page {next}");
    } while (all && next != null);
    sw.Stop();

    var rel = Path.GetRelativePath(root, file);
    var outBase = Path.Combine(outDir, rel);
    Directory.CreateDirectory(Path.GetDirectoryName(outBase)!);
    File.WriteAllText(outBase + ".agent.json", string.Join("\n", raw.Select(Pretty)), Encoding.UTF8);
    File.WriteAllText(outBase + ".agent.txt", text.ToString(), Encoding.UTF8);
    Console.WriteLine($"done  {rel}  ({sw.ElapsedMilliseconds} ms, peak RSS {Process.GetCurrentProcess().PeakWorkingSet64 / 1048576} MB)");
    return new[] { Trim(rel, 48), status, $"{lastPage}/{pageCount}", $"{sw.ElapsedMilliseconds / 1000.0:0.0}s", calls.ToString(), $"{Encoding.UTF8.GetByteCount(text.ToString()) / 1024.0:0.0}KB" };
}

string? Opt(string name)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

static string Pretty(string json)
{
    using var d = JsonDocument.Parse(json);
    return JsonSerializer.Serialize(d.RootElement, new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });
}

static string Trim(string s, int n) => s.Length <= n ? s : "…" + s[^(n - 1)..];

static void PrintTable(string[] head, List<string[]> rows)
{
    var w = head.Select((h, i) => Math.Max(h.Length, rows.Count == 0 ? 0 : rows.Max(r => r[i].Length))).ToArray();
    Console.WriteLine(string.Join("  ", head.Select((h, i) => h.PadRight(w[i]))));
    Console.WriteLine(string.Join("  ", w.Select(x => new string('-', x))));
    foreach (var r in rows) Console.WriteLine(string.Join("  ", r.Select((c, i) => c.PadRight(w[i]))));
}

static string FindLocalTestDir()
{
    var d = new DirectoryInfo(AppContext.BaseDirectory);
    while (d != null && d.Name != "local-test") d = d.Parent;
    return d?.FullName ?? Directory.GetCurrentDirectory();
}

sealed class ConsoleLogger : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning
        || Environment.GetEnvironmentVariable("LOCALOCR_VERBOSE") == "1";
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        Console.Error.WriteLine($"[{logLevel}] {formatter(state, exception)}{(exception != null ? " " + exception : "")}");
    }
}
