# Builds the ODC upload ZIP: publishes the library for linux-x64 (the runtime ODC uses), keeps only the
# models you choose, and zips the *contents* of the publish folder to the root of the ZIP.
#
# Usage (from the repository root; -ExecutionPolicy Bypass applies to this one process only):
#   powershell -ExecutionPolicy Bypass -File tools\package.ps1                        # everything (~92 MB: over the 90 MB limit, choose languages)
#   powershell -ExecutionPolicy Bypass -File tools\package.ps1 -Languages en,hi,ta,te  # only these scripts
#   powershell -ExecutionPolicy Bypass -File tools\package.ps1 -Latin fast             # tiny English model only
#
# -Languages  scripts to ship. en is always included. hi/mr = Devanagari, ta, te, kn = ONNX models (~7 MB each).
#             bn, as, gu, pa, or, ml need libtesseract in models\native\linux-x64 (see tools/native); their
#             traineddata is packaged only when that library is present.
# -Latin      accurate (PP-OCRv6 small, 18 MB zipped) | fast (v6 tiny, 4 MB) | both (default: mode='fast' available).
# Recognizers left out simply report RECOGNIZER_UNAVAILABLE / are skipped in auto mode; nothing else changes.
param(
    [string[]]$Languages = @("en", "hi", "mr", "ta", "te", "kn", "bn", "as", "gu", "pa", "or", "ml"),
    [ValidateSet("accurate", "fast", "both")][string]$Latin = "both",
    [string]$Out = "dist\LocalDocumentOcr.zip"
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

$proj = "src\LocalDocumentOcr\LocalDocumentOcr.csproj"
$pub = "src\LocalDocumentOcr\bin\Release\net10.0\linux-x64\publish"
$langs = @($Languages | ForEach-Object { $_ -split "," } | ForEach-Object { $_.Trim().ToLowerInvariant() } | Where-Object { $_ })

if (-not (Test-Path "src\LocalDocumentOcr\models\det\ppocrv6_small_det.onnx")) {
    throw "Models are missing. Run tools/fetch-models.sh (Git Bash/WSL) first."
}

if (Test-Path $pub) { Remove-Item -Recurse -Force $pub }
dotnet publish $proj -c Release -r linux-x64 --self-contained false
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

# --- model selection -------------------------------------------------------------------------------
function Remove-Model([string]$rel) {
    $p = Join-Path $pub "models\$rel"
    if (Test-Path $p) { Remove-Item -Recurse -Force $p; Write-Host "  dropped models\$rel" }
}
$onnx = @{ "devanagari" = @("hi", "mr", "ne", "sa"); "ta" = @("ta"); "te" = @("te"); "ka" = @("kn") }
foreach ($dir in $onnx.Keys) {
    if (-not ($onnx[$dir] | Where-Object { $langs -contains $_ })) { Remove-Model "rec\$dir" }
}
if ($Latin -eq "fast") { Remove-Model "rec\latin" }
if ($Latin -eq "accurate") { Remove-Model "rec\latin-fast" }

$hasTess = [bool](Get-ChildItem "$pub\models\native\linux-x64" -Filter "libtesseract.so*" -ErrorAction SilentlyContinue)
$tess = @{ "ben" = "bn"; "asm" = "as"; "guj" = "gu"; "pan" = "pa"; "ori" = "or"; "mal" = "ml" }
foreach ($code in $tess.Keys) {
    if (-not $hasTess -or $langs -notcontains $tess[$code]) { Remove-Model "tessdata\$code.traineddata" }
}
if (-not $hasTess) {
    Remove-Model "native"
    if ($langs | Where-Object { $tess.Values -contains $_ }) {
        Write-Warning "No libtesseract in models\native\linux-x64: bn/as/gu/pa/or/ml will report RECOGNIZER_UNAVAILABLE in ODC (see tools/native/build-tesseract-linux.sh)."
    }
}
Remove-Model "native\win-x64"

# --- fp16 model storage (half size; ONNX Runtime restores fp32 at load, inference unchanged) --------
dotnet build tools\ModelFp16 -c Release -v q -nologo | Out-Null
Get-ChildItem "$pub\models" -Recurse -Filter *.onnx | ForEach-Object {
    dotnet tools\ModelFp16\bin\Release\net10.0\ModelFp16.dll $_.FullName "$($_.FullName).tmp" | Out-Null
    Move-Item -Force "$($_.FullName).tmp" $_.FullName
}
Write-Host "  models stored as fp16"

# --- zip -------------------------------------------------------------------------------------------
# Written with .NET ZipArchive (same format as ZipFile.CreateFromDirectory, which ODC accepts). A tar.exe
# (bsdtar) ZIP carries data descriptors and Unix extra fields, and ODC's upload rejected it (OS-ELGC-60011).
$outFull = Join-Path $root $Out
New-Item -ItemType Directory -Force (Split-Path -Parent $outFull) | Out-Null
if (Test-Path $outFull) { Remove-Item -Force $outFull }
dotnet run --project tools\MakeZip -c Release -- $pub $outFull
if ($LASTEXITCODE -ne 0) { throw "zip failed" }

$unzipped = (Get-ChildItem -Recurse -File $pub | Measure-Object -Sum Length).Sum
$zipped = (Get-Item $outFull).Length
""
"{0}" -f $outFull
"  ZIP {0:N0} bytes = {1:N1} MB (1 MB = 1,000,000 bytes), unpacked {2:N1} MB" -f $zipped, ($zipped / 1e6), ($unzipped / 1e6)
if ($zipped -gt 90000000) { Write-Error "The ZIP is over ODC's 90 MB upload limit. Package fewer languages, e.g. -Languages en,hi,mr,ta,te" }
"  recognizers: " + ((Get-ChildItem "$pub\models\rec" -Directory | ForEach-Object { $_.Name }) -join ", ")
