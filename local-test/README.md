# Local testing

Runs the library on your own machine through the same `IDocumentOcr` interface ODC calls.
Docker isn't needed. Requires the .NET 10 SDK and the models (`bash tools/fetch-models.sh`, once).

Run from the repository root:

```powershell
# Every file in a folder (one ODC-style call per file, 80 s budget)
dotnet run --project local-test/LocalTestRunner -c Release -- samples

# One file with language hints
dotnet run --project local-test/LocalTestRunner -c Release -- "samples/Property documents/AP/File_Pro-10116308_Scan Title Deed.pdf" --lang te,en

# Whole document, calling again from nextStartPage like an ODC app: shows total time and number of calls
dotnet run --project local-test/LocalTestRunner -c Release -- "samples/Property documents/TN" --lang ta,en --all

# Warm timings (ODC reuses a running instance, so only the first call loads models)
dotnet run --project local-test/LocalTestRunner -c Release -- samples/Documents --repeat 3

# Plan only: page count, which pages need OCR, suggested calls and time estimate (no OCR, ~2 s)
dotnet run --project local-test/LocalTestRunner -c Release -- plan "samples/Property documents/TN/File_Pro-10643188_Scan Title Deed.pdf" --lang ta,en

# Run one suggested call from the plan
dotnet run --project local-test/LocalTestRunner -c Release -- "samples/Property documents/TN/File_Pro-10643188_Scan Title Deed.pdf" --lang ta,en --start 6 --max 6 --format agent

# Installed models and scripts
dotnet run --project local-test/LocalTestRunner -c Release -- info
```

| Option | Meaning |
|---|---|
| `--lang hi,en` | language hints (`auto` if omitted). Hints are the biggest speed-up for deeds |
| `--all` | process the whole document across several calls |
| `--start N` / `--max N` | page window for one call |
| `--mode fast` | tiny English model + 150 DPI: ~40 % faster on deeds, near-identical text |
| `--format agent` | compact agent output; writes `<name>.agent.txt` (the text the agent would get) |
| `--budget SECONDS` | time budget per call (default 80, as in ODC) |
| `--no-details` | omit per-line boxes and segments |
| `--repeat N` | run each file N times |
| `--out DIR` | output folder (default `local-test/output`) |

For each input, the runner writes `<name>.json` (exactly what ODC returns) and `<name>.txt` (page text, warnings) to `local-test/output/`. It prints time and peak memory per file, then a summary table.

Other commands: `render <pdf> <page> <out.png> [dpi]` renders a page to compare against the text; `bench` times the raw models; `synth` measures per-script accuracy on generated text.

## Reference timings

Measured on an Intel i3-7020U laptop (2 cores / 4 threads). It throttles when hot, so expect ±30 %. ODC's servers have a different CPU, so measure there too.

| Input | Time |
|---|---|
| ID card image (Aadhaar, PAN, DL, passport, voter ID) | 2.5–5 s; the first call adds model loading |
| Digital (text) PDF | < 1 s per document |
| Scanned deed, `te,en` | ~10–12 s/page, 6–7 pages per call |
| Scanned deed, auto (no hints) | ~12–18 s/page, 4–6 pages per call |
| TN deed, 26 pages (23 scanned), `ta,en`, `--all` | 3 calls, 197–205 s total (~8.5 s per scanned page) |
| same, `--mode fast` | 2 calls, 121 s total (~5 s per scanned page) |

Peak memory is about 700–760 MB for deeds (ODC limit 1 GB) and under 200 MB for ID cards.

## Windows-only extras

`local-test/native/win-x64/` has a Tesseract 5 DLL used only on this machine, for the Bengali, Assamese, Gujarati, Gurmukhi, Odia and Malayalam recognizers. It is never packaged; for ODC see `tools/native/build-tesseract-linux.sh`.
