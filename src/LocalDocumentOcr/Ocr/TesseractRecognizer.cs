using System.Reflection;
using System.Runtime.InteropServices;
using LocalDocumentOcr.Imaging;
using SkiaSharp;

namespace LocalDocumentOcr.Ocr;

/// <summary>
/// Optional line recognizer backed by the Tesseract 4/5 LSTM engine through its C API, used for the
/// scripts PaddleOCR has no model for (Bengali/Assamese, Gujarati, Gurmukhi, Odia, Malayalam).
/// PaddleOCR still does the detection; Tesseract only reads single-line crops in raw-line mode (PSM 13).
/// Layout and
/// tables are handled the same way for every script.
///
/// Native library: ODC's runtime image has no Tesseract, so libtesseract must travel in the ZIP
/// (see tools/native/build-tesseract-linux.sh). When it cannot be loaded these recognizers report as
/// unavailable and the JSON says which scripts were not covered: nothing crashes.
/// </summary>
internal sealed class TesseractRecognizer : ITextRecognizer, IDisposable
{
    private readonly IntPtr _api;
    private readonly object _gate = new(); // a TessBaseAPI handle is not thread-safe

    public string Id { get; }
    public string Model { get; }
    public IReadOnlyList<string> Scripts { get; }

    private TesseractRecognizer(string id, string model, IReadOnlyList<string> scripts, IntPtr api)
    {
        Id = id; Model = model; Scripts = scripts; _api = api;
    }

    public static TesseractRecognizer? TryCreate(string id, string model, IReadOnlyList<string> scripts,
        string tessdataDir, string language, out string? error)
    {
        error = null;
        if (!Native.EnsureLoaded(out error)) return null;
        if (!File.Exists(Path.Combine(tessdataDir, language + ".traineddata")))
        {
            error = $"{language}.traineddata not found in {tessdataDir}";
            return null;
        }
        var api = Native.TessBaseAPICreate();
        // OEM 1 = LSTM only (tessdata_fast models are LSTM-only).
        if (Native.TessBaseAPIInit2(api, tessdataDir, language, 1) != 0)
        {
            Native.TessBaseAPIDelete(api);
            error = $"Tesseract failed to initialise language '{language}'.";
            return null;
        }
        // PSM 13 = raw line: PaddleOCR already found the line, and Tesseract's own line analysis (PSM 7)
        // returns nothing for Bengali/Assamese because of the headline stroke (verified on test crops).
        Native.TessBaseAPISetPageSegMode(api, 13);
        Native.TessBaseAPISetVariable(api, "debug_file", OperatingSystem.IsWindows() ? "NUL" : "/dev/null");
        return new TesseractRecognizer(id, model, scripts, api);
    }

    public Recognition[] Recognize(IReadOnlyList<SKBitmap> crops, Func<bool>? shouldStop = null)
    {
        var results = new Recognition[crops.Count];
        lock (_gate)
        {
            for (int i = 0; i < crops.Count; i++)
            {
                if (shouldStop?.Invoke() == true) break;
                results[i] = RecognizeOne(crops[i]);
            }
        }
        return results;
    }

    private unsafe Recognition RecognizeOne(SKBitmap crop)
    {
        // Line height and a white margin matter a lot for Tesseract; feed 8-bit greyscale.
        const int TargetH = 96, Pad = 12; // 96 px measured best for Indic LSTM models in raw-line mode
        int w = Math.Max(1, (int)Math.Round(crop.Width * (double)TargetH / Math.Max(1, crop.Height)));
        using var scaled = BitmapOps.Resize(crop, w, TargetH);
        int gw = w + 2 * Pad, gh = TargetH + 2 * Pad;
        var grey = new byte[gw * gh];
        Array.Fill(grey, (byte)255);
        var src = (byte*)scaled.GetPixels().ToPointer();
        for (int y = 0; y < TargetH; y++)
        {
            var row = src + (long)y * scaled.RowBytes;
            for (int x = 0; x < w; x++)
                grey[(y + Pad) * gw + x + Pad] = (byte)((row[x * 4] * 29 + row[x * 4 + 1] * 150 + row[x * 4 + 2] * 77) >> 8);
        }

        fixed (byte* g = grey)
        {
            Native.TessBaseAPISetImage(_api, g, gw, gh, 1, gw);
            Native.TessBaseAPISetSourceResolution(_api, 300);
            var textPtr = Native.TessBaseAPIGetUTF8Text(_api);
            string text = textPtr == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(textPtr) ?? "";
            if (textPtr != IntPtr.Zero) Native.TessDeleteText(textPtr);
            int conf = Native.TessBaseAPIMeanTextConf(_api);
            Native.TessBaseAPIClear(_api);
            return new Recognition(text.Replace('\n', ' ').Trim(), Math.Clamp(conf, 0, 100) / 100f);
        }
    }

    public void Dispose()
    {
        Native.TessBaseAPIEnd(_api);
        Native.TessBaseAPIDelete(_api);
    }

    /// <summary>P/Invoke surface of the stable Tesseract C API (capi.h).</summary>
    internal static unsafe class Native
    {
        private const string Lib = "tesseract";
        private static readonly object Gate = new();
        private static bool? _loaded;
        private static string? _loadError;
        private static IntPtr _handle;

        /// <summary>Explicit native path, otherwise probes next to the assembly, models/native/&lt;rid&gt;, then the OS.</summary>
        public static bool EnsureLoaded(out string? error)
        {
            lock (Gate)
            {
                if (_loaded == null)
                {
                    try
                    {
                        NativeLibrary.SetDllImportResolver(typeof(Native).Assembly, Resolve);
                    }
                    catch (InvalidOperationException) { /* resolver already set */ }
                    _handle = Probe(out _loadError);
                    _loaded = _handle != IntPtr.Zero;
                }
                error = _loadError;
                return _loaded.Value;
            }
        }

        public static string? LoadedFrom { get; private set; }

        private static IntPtr Resolve(string name, Assembly asm, DllImportSearchPath? path)
            => name == Lib ? _handle : IntPtr.Zero;

        private static IntPtr Probe(out string? error)
        {
            var candidates = new List<string>();
            var explicitPath = Environment.GetEnvironmentVariable("LOCALOCR_TESSERACT_LIB");
            if (!string.IsNullOrWhiteSpace(explicitPath)) candidates.Add(explicitPath);

            var asmDir = Path.GetDirectoryName(typeof(Native).Assembly.Location) ?? AppContext.BaseDirectory;
            string rid = OperatingSystem.IsWindows() ? "win-x64" : OperatingSystem.IsMacOS() ? "osx-x64" : "linux-x64";
            var names = OperatingSystem.IsWindows()
                ? new[] { "tesseract55.dll", "tesseract54.dll", "tesseract53.dll", "tesseract50.dll", "libtesseract-5.dll", "tesseract.dll" }
                : OperatingSystem.IsMacOS() ? new[] { "libtesseract.5.dylib", "libtesseract.dylib" }
                : new[] { "libtesseract.so.5", "libtesseract.so" };
            foreach (var dir in new[] { asmDir, Path.Combine(asmDir, "models", "native", rid), Path.Combine(asmDir, "native", rid) })
                foreach (var n in names) candidates.Add(Path.Combine(dir, n));
            candidates.AddRange(names); // OS search path (e.g. apt-installed libtesseract5)

            foreach (var c in candidates)
            {
                // Windows builds need their leptonica DLL found next to them.
                if (Path.IsPathRooted(c) && !File.Exists(c)) continue;
                if (NativeLibrary.TryLoad(c, typeof(Native).Assembly, DllImportSearchPath.SafeDirectories | DllImportSearchPath.AssemblyDirectory, out var h)
                    || NativeLibrary.TryLoad(c, out h))
                {
                    if (NativeLibrary.TryGetExport(h, "TessBaseAPICreate", out _))
                    {
                        LoadedFrom = c;
                        error = null;
                        return h;
                    }
                }
            }
            error = "libtesseract native library not found (Bengali/Gujarati/Gurmukhi/Odia/Malayalam/Assamese need it).";
            return IntPtr.Zero;
        }

        [DllImport(Lib)] public static extern IntPtr TessBaseAPICreate();
        [DllImport(Lib)] public static extern void TessBaseAPIDelete(IntPtr h);
        [DllImport(Lib)] public static extern void TessBaseAPIEnd(IntPtr h);
        [DllImport(Lib)] public static extern void TessBaseAPIClear(IntPtr h);
        [DllImport(Lib)]
        public static extern int TessBaseAPIInit2(IntPtr h,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string datapath, [MarshalAs(UnmanagedType.LPUTF8Str)] string language, int oem);
        [DllImport(Lib)] public static extern void TessBaseAPISetPageSegMode(IntPtr h, int mode);
        [DllImport(Lib)]
        public static extern int TessBaseAPISetVariable(IntPtr h,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
        [DllImport(Lib)] public static extern void TessBaseAPISetImage(IntPtr h, byte* data, int width, int height, int bytesPerPixel, int bytesPerLine);
        [DllImport(Lib)] public static extern void TessBaseAPISetSourceResolution(IntPtr h, int ppi);
        [DllImport(Lib)] public static extern IntPtr TessBaseAPIGetUTF8Text(IntPtr h);
        [DllImport(Lib)] public static extern int TessBaseAPIMeanTextConf(IntPtr h);
        [DllImport(Lib)] public static extern void TessDeleteText(IntPtr text);
    }
}
