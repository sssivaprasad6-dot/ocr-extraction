# LocalDocumentOcr: page-wise text extraction for OutSystems ODC, fully local

An ODC External Library (C#, .NET 10, `OutSystems.ExternalLibraries.SDK`). It takes a file's bytes and returns
**page-by-page JSON text** for an upstream AI agent. Inputs can be PDFs (digital, scanned or mixed), images (PNG, JPEG, WEBP, TIFF including
multi-page, BMP, GIF) and DOCX. Everything runs inside the library: ONNX Runtime with PaddleOCR models, optional
Tesseract, PDFium and SkiaSharp. **No external API, SaaS OCR or cloud AI is called** (`processing.externalCallsMade`
is always `false`).

## ODC actions

```
ExtractDocumentTextAsJson(fileBytes, fileNameOrMimeType?, languageHints?, startPage?, maxPages?, includeLineDetails?, mode?, outputFormat?) -> Text (JSON)
GetDocumentPlan(fileBytes, fileNameOrMimeType?, languageHints?, mode?, secondsPerOcrPage?) -> Text (JSON: pages, suggested calls, time estimate)
GetEngineInfo() -> Text (JSON: models, scripts, native libraries, limits)
```

| Parameter | Notes |
|---|---|
| `fileBytes` | Binary Data. ODC caps inputs + outputs of one call at 5.5 MB, and binary travels as base64, so the practical file limit is **~3.9 MB** |
| `fileNameOrMimeType` | `deed.pdf`, `.pdf`, `pdf` or `application/pdf`. Only a hint: the format is detected from the bytes (magic numbers), and a mismatch gives a `FORMAT_MISMATCH` warning |
| `languageHints` | e.g. `hi,en`, `ta,en`, `te,en`. Empty = auto (Latin + Devanagari first, other Indic scripts tried on uncertain lines and promoted per document). Hints are faster and more reliable |
| `startPage`, `maxPages` | page window; use with `nextStartPage` (below) |
| `includeLineDetails` | default true: per-line boxes, confidence, script and segments. False makes the JSON ~3× smaller |
| `mode` | `accurate` (default) or `fast` (tiny English model, 150 DPI PDF rendering). On a 26-page Tamil deed: 121 s instead of 205 s, with near-identical text |
| `outputFormat` | `json` (default, full detail below) or `agent` (compact text for an AI agent, see next section) |

The action never throws into ODC. Problems are reported as `status: "failed"` plus an `errors[]` entry, or as
`warnings[]` on partial success.

### Plan first: `GetDocumentPlan`

Call it before extracting. It counts pages and finds which ones need OCR (text-layer analysis only, no OCR: about
1.5–2.5 s for a 10–26 page deed), then splits the document into page ranges that each fit in one call:

```json
{ "status": "success", "pageCount": 26, "textPages": 0, "ocrPages": 26, "pageKinds": ["ocr", "ocr", ...],
  "fitsOdcPayload": true, "languageHints": "ta,en", "mode": "accurate", "secondsPerOcrPage": 12,
  "callCount": 6, "estimatedTotalSeconds": 318, "estimatedParallelSeconds": 66,
  "suggestedCalls": [ { "startPage": 1, "endPage": 4, "maxPages": 4, "ocrPages": 4, "estimatedSeconds": 54 },
                      { "startPage": 5, "endPage": 9, "maxPages": 5, "ocrPages": 5, "estimatedSeconds": 60 }, ... ],
  "notes": [...], "warnings": [], "errors": [] }
```

Then call `ExtractDocumentTextAsJson` once per `suggestedCalls` entry with its `startPage` and `maxPages`. The calls are
independent, so they can run in parallel (wall time ≈ the slowest call instead of the sum). A call returns
`nextStartPage = endPage + 1` when its range is done; ignore that. Only a `nextStartPage` inside the call's own range means
it ran out of time: call again from there up to the same `endPage`.

Estimates are deliberately cautious: about 12 s per scanned page (accurate, with hints), 7 s fast, ×1.4 without hints, measured on a
laptop. On ODC, measure one real call and pass `durationMs / pagesProcessed / 1000` as `secondsPerOcrPage` to
calibrate. `fitsOdcPayload: false` means the file must be split or recompressed before any call.

### Agent output (`outputFormat = "agent"`)

For handing a document to an LLM agent (identify the document, extract fields), use the compact form:

```json
{ "status": "partial", "fileName": "deed.pdf", "pageCount": 26, "startPage": 1, "endPage": 8, "nextStartPage": 9,
  "text": "--- Page 1 ---
INDIA NON JUDICIAL
...

--- Page 2 (low OCR quality) ---
...",
  "warnings": [], "errors": [] }
```

`text` is the page text only (tables stay as Markdown), with no boxes or confidences. OCR readings of seals, signatures, stamp
artwork and handwriting scribbles are removed (confidence < 0.6, or short strings below 0.8). Printed stamp-paper text
(stamp value, serial number, vendor) is kept, since it is real text and often helps identify the document. Pages with weak OCR
are marked `(low OCR quality)`. In ODC, concatenate `text` across calls and pass it to the agent.

### Long documents: call until `nextStartPage` is empty

A call stops cleanly before ODC's 95 s limit (80 s budget, configurable). It sets `processing.nextStartPage` when
pages remain. In the ODC app:

```
StartPage = 1
repeat:
    Json = ExtractDocumentTextAsJson(File, "deed.pdf", "te,en", StartPage)
    store/append pages from Json
    StartPage = Json.processing.nextStartPage   (absent -> done)
```

Pass the same `languageHints` on every call. Each call is independent (ODC may route it to any instance).

### Output (abridged)

```json
{
  "schemaVersion": "1.0",
  "status": "success | partial | failed",
  "document": { "fileName": "deed.pdf", "detectedFormat": "pdf", "mimeType": "application/pdf",
                "formatDetectedBy": "magic-bytes", "sizeBytes": 1164483, "sha256": "...", "pageCount": 10 },
  "processing": { "languageHints": ["te","en"], "recognizersUsed": ["telugu:te_PP-OCRv5_mobile_rec", "latin:PP-OCRv6_small_rec"],
                  "startPage": 1, "endPage": 6, "pagesProcessed": 6, "nextStartPage": 7, "truncated": false,
                  "durationMs": 71700, "timeBudgetMs": 80000, "externalCallsMade": false },
  "pages": [{
      "pageNumber": 1, "status": "ok | partial | empty | skipped | error",
      "source": "pdf-text | ocr | pdf-text+ocr | pdf-ocr-layer | docx",
      "width": 1700, "height": 2200, "unit": "px | pt", "rotationApplied": 0,
      "text": "Reading-order text. Segments of a row are tab-separated; detected tables are Markdown:\n| Survey No | Area |\n| --- | --- |\n| 123/4 | 2.5 acres |",
      "lines":  [{ "text": "...", "bbox": [0.07, 0.06, 0.95, 0.15], "confidence": 0.98, "script": "Telugu", "tableIndex": 0, "segments": [...] }],
      "tables": [{ "index": 0, "bbox": [...], "rowCount": 3, "columnCount": 2, "detectionMethod": "layout-columns | docx-structure", "confidence": 0.86, "cells": [["Survey No","Area"], ...] }],
      "stats":  { "lineCount": 41, "charCount": 1934, "meanConfidence": 0.9, "lowConfidenceLineCount": 3, "scripts": { "Telugu": 30, "Latin": 11 }, "durationMs": 11200 },
      "warnings": []
  }],
  "warnings": [{ "code": "TIME_BUDGET_REACHED", "message": "...", "page": 7 }],
  "errors": []
}
```

`bbox` is `[x0, y0, x1, y1]`, normalized 0..1 from the top-left of the upright page. For agents, `pages[].text` is
usually enough; use `confidence` and `lowConfidenceLineCount` to flag pages for human review.

Codes you may see: `EMPTY_INPUT`, `INVALID_FILE`, `UNSUPPORTED_FORMAT`, `LEGACY_OFFICE_FORMAT`, `PDF_ENCRYPTED`, `PDF_CORRUPT`,
`FORMAT_MISMATCH`, `UNKNOWN_LANGUAGE_HINT`, `RECOGNIZER_UNAVAILABLE`, `SCRIPT_AUTO_DETECTED`, `TIME_BUDGET_REACHED`,
`START_PAGE_OUT_OF_RANGE`, `PAYLOAD_REDUCED`, `PAYLOAD_TRUNCATED`, `INPUT_EXCEEDS_ODC_PAYLOAD`, `DOCX_NO_PAGE_INFO`, `MODELS_MISSING`,
`GARBLED_TEXT_LAYER_IGNORED`, `LEGACY_FONT_TEXT_IGNORED`, `SCANNER_OCR_LAYER_REPLACED`, `PAGE_FAILED`, `OUT_OF_MEMORY`, `INTERNAL_ERROR`.

## How it works

```
bytes → FormatDetector (magic bytes, then hint)
  PDF  → per page: text layer usable? (PdfPig: garbled/PUA text, legacy Indic fonts such as KrutiDev, invisible scanner layers)
           yes → text + layout   | no → render with PDFium (200 DPI) → OCR   | mixed → text + OCR of image areas
  image/TIFF frame → OCR          DOCX → paragraphs/tables/page breaks (OpenXML) + OCR of embedded images
OCR: orientation classifier (0/90/180/270) → PP-OCRv6 text detector → per-line crops
     → script routing: Indic recognizers (they also read Latin) + English model for Latin-only lines,
       fallback scripts for low-confidence lines, per-document script learning
     → script fixes (Kannada repha, Telugu ra-vattu, Malayalam chillu)
Layout: rows → segments → table detection by column alignment → Markdown in page text
Guards: time budget with resumable nextStartPage, JSON trimmed to fit the 5.5 MB payload, memory < 1 GB
```

## Languages and models

All models are local files in `models/` (Apache-2.0), loaded lazily: a call only loads what it needs.

| Script / languages | Engine and model | Zipped size | Accuracy on clean synthetic text* |
|---|---|---|---|
| English / Latin | PP-OCRv6 small rec (`fast`: v6 tiny) | 18 MB (4 MB) | 100 % |
| Devanagari: Hindi, Marathi, Nepali, Sanskrit, Konkani | PP-OCRv5 mobile | 7 MB | hi 100 %, mr 93 % |
| Tamil | PP-OCRv5 mobile | 7 MB | 100 % |
| Telugu | PP-OCRv5 mobile | 7 MB | 84 % (real deeds read well) |
| Kannada | PP-OCRv4 mobile | 7 MB | 96 % |
| Bengali, Assamese, Gujarati, Gurmukhi (Punjabi), Odia, Malayalam | Tesseract 5 LSTM (`tessdata_fast`) | 0.5–5 MB each | 92–100 % |
| Detection / orientation | PP-OCRv6 small det, PP-LCNet doc orientation | 7 + 6 MB | n/a |

\* `dotnet run --project local-test/LocalTestRunner -- synth`, measured locally. Real scans score lower.

PaddleOCR publishes no recognizer for Bengali, Gujarati, Gurmukhi, Odia or Malayalam, so those use Tesseract via its
C API. That requires a native `libtesseract.so` in the package (`tools/native/build-tesseract-linux.sh`). Without it,
those scripts return `RECOGNIZER_UNAVAILABLE` and everything else still works.

**Why these engines.** ODC gives each call about one vCPU, 1 GB RAM and 95 s. Server-size PaddleOCR models (80–200 MB each,
several seconds per page more), TrOCR or Donut-style transformers, and VLMs don't fit that envelope. Mobile/small
CTC recognizers do: ~50–230 ms per line on one core. That costs some accuracy on degraded scans compared with
server models.

**Handwriting.** These are printed-text models. Neat handwritten block letters and digits are often read;
cursive and Indic handwriting mostly are not, and show up as low-confidence lines (`confidence < 0.6`). No model that
fits ODC's limits reads Indic handwriting reliably; route such pages to human review.

**Tables.** DOCX tables come from the document structure (merged cells kept as empty fillers). In PDFs and scans,
tables are rebuilt from column alignment of text (`detectionMethod: layout-columns`). Ruled-line detection isn't done;
borderless key-value blocks can merge with neighbouring boxes.

## Formats

PDF, PNG, JPEG, WEBP, TIFF (multi-page, BigTIFF), BMP, GIF (first frame), DOCX, TXT (form feeds = pages).

**Legacy `.doc` (Word 97–2003)** is detected (OLE2 signature) and returns `LEGACY_OFFICE_FORMAT`. Parsing it locally
would need LibreOffice (~300 MB+, can't run inside ODC). Convert to DOCX or PDF before the call: at the source,
on your own server with `soffice --headless --convert-to docx`, or by asking users for DOCX/PDF.
RTF, XLSX, PPTX, ODT and HEIC return `UNSUPPORTED_FORMAT` with guidance.

## ODC limits and what to do about them

| Limit | Handling |
|---|---|
| 95 s per call | 80 s budget (`LOCALOCR_TIME_BUDGET_SECONDS`), stops between pages, `nextStartPage` |
| 1 GB memory | measured peak ~700–760 MB on scanned deeds (ONNX arena disabled for the detector; see `OnnxSessions.cs`) |
| 5.5 MB payload | output trimmed to fit the space the input leaves (`PAYLOAD_REDUCED`/`PAYLOAD_TRUNCATED`) |
| Large input files | ~3.9 MB max per call. The MH sample deeds (6–7 MB) **must be split or recompressed before calling** (e.g. split PDF pages in the app, or ask for lower-DPI scans) |
| 512 MB /tmp | nothing is written to disk |

## Build, test, package

Prerequisites: .NET 10 SDK, Bash (Git Bash on Windows) for the scripts.

```bash
bash tools/fetch-models.sh                         # once: downloads ~85 MB of models into src/LocalDocumentOcr/models
dotnet test tests/LocalDocumentOcr.UnitTests       # 63 unit tests
dotnet run --project tests/LocalDocumentOcr.IntegrationTests -c Release   # ODC-limit checks on real samples
bash tools/package.sh                              # -> dist/LocalDocumentOcr.zip (upload this to ODC)
```

Local manual testing with timings: see [local-test/README.md](local-test/README.md).

**Package size.** A 27.4 MB package uploaded to ODC; 67 MB and larger ones failed with `OS-ELGC-60011`, so the practical
upload limit is lower than 90 MB (probably 50 MB, still being confirmed). The scripts store model weights as fp16 (half the size;
ONNX Runtime restores fp32 when loading, so inference is unchanged). Measured: identical per-script accuracy, the same text on 9 of
10 ID cards (one line split differently), one differing line in 79 on a deed. `--fp32` keeps the original files.

| Command | ZIP |
|---|---|
| `tools/package.sh` (every ONNX language, accurate + fast English) | 59.8 MB |
| `tools/package.sh --languages en,hi,mr,ta,te --latin fast` | 47.1 MB |

About 27 MB is fixed (ONNX Runtime, Skia, PDFium, .NET libraries).

`tools/package.ps1` does the same from PowerShell.

The ZIP is written by `tools/MakeZip` (.NET `ZipArchive`, the same plain format as `ZipFile.CreateFromDirectory`). Don't re-zip it with
`tar.exe`/bsdtar, 7-Zip or Info-ZIP: their data descriptors and Unix extra fields made ODC reject the upload with `OS-ELGC-60011`.

**Optional Linux container test** (needs Docker; not required for local testing):
`docker build --platform linux/amd64 -t localocr-it . && docker run --rm --platform linux/amd64 --memory=1g --memory-swap=1g --cpus=1 localocr-it`

## Configuration (environment variables, for local use)

| Variable | Default | Purpose |
|---|---|---|
| `LOCALOCR_MODELS_DIR` | `<assembly dir>/models` | models location |
| `LOCALOCR_TIME_BUDGET_SECONDS` | 80 | per-call budget |
| `LOCALOCR_THREADS` | min(cores, 4) | ONNX intra-op threads |
| `LOCALOCR_ORT_MEM` | detector none, others arena | `arena`, `pattern`, `arena,pattern`, `none` |
| `LOCALOCR_ORT_OPT` | all | graph optimisation level |
| `LOCALOCR_TESSERACT_LIB` | probe | explicit libtesseract path |
| `LOCALOCR_DEBUG=1`, `LOCALOCR_DEBUG_CROPS=<dir>` | off | per-line routing log, dump line crops |

## Status: verified vs not

- Verified on Windows x64 (.NET 10): unit tests (63), integration tests (7), all samples in `samples/`.
- **Not yet verified:** running inside ODC itself, the Linux container test (no Docker on the dev machine), and the
  Linux Tesseract build script. Run `GetEngineInfo` after the first upload and check `detector.available`
  and `tesseract.loaded`.

## Licenses

Code: yours. Dependencies: ONNX Runtime (MIT), SkiaSharp (MIT), PDFtoImage (MIT) with PDFium (BSD-3/Apache-2.0),
PdfPig (Apache-2.0), DocumentFormat.OpenXml (MIT), LibTiff.NET (BSD), OutSystems SDK. Models: PaddleOCR (Apache-2.0),
tessdata_fast (Apache-2.0). Tesseract (Apache-2.0), Leptonica (BSD-2).
