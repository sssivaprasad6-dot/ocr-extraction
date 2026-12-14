#!/usr/bin/env bash
# Builds the ODC upload ZIP (same as tools/package.ps1): publish for linux-x64, keep the chosen models,
# zip the *contents* of the publish folder. Works in Git Bash on Windows, WSL, Linux and macOS.
#
#   tools/package.sh                                   # everything
#   tools/package.sh --languages en,hi,ta,te           # only these scripts (en always included)
#   tools/package.sh --latin fast --out dist/x.zip     # latin: accurate | fast | both (default)
#   tools/package.sh --fp32                            # keep full-size model files (default: fp16 storage, half size)
set -euo pipefail
cd "$(dirname "$0")/.."

LANGS="en,hi,mr,ta,te,kn,bn,as,gu,pa,or,ml"; LATIN="both"; OUT="dist/LocalDocumentOcr.zip"; FP16=1
while [ $# -gt 0 ]; do
  case "$1" in
    --languages) LANGS="$2"; shift 2 ;;
    --latin) LATIN="$2"; shift 2 ;;
    --out) OUT="$2"; shift 2 ;;
    --fp32) FP16=0; shift ;;
    *) echo "unknown option $1" >&2; exit 2 ;;
  esac
done
has() { [[ ",$LANGS," == *",$1,"* ]]; }

PUB=src/LocalDocumentOcr/bin/Release/net10.0/linux-x64/publish
[ -f src/LocalDocumentOcr/models/det/ppocrv6_small_det.onnx ] || { echo "Models missing: run tools/fetch-models.sh" >&2; exit 1; }

rm -rf "$PUB"
dotnet publish src/LocalDocumentOcr/LocalDocumentOcr.csproj -c Release -r linux-x64 --self-contained false

drop() { if [ -e "$PUB/models/$1" ]; then rm -rf "$PUB/models/$1"; echo "  dropped models/$1"; fi; }
{ has hi || has mr || has ne || has sa; } || drop rec/devanagari
has ta || drop rec/ta
has te || drop rec/te
has kn || drop rec/ka
[ "$LATIN" = fast ] && drop rec/latin
[ "$LATIN" = accurate ] && drop rec/latin-fast

if ls "$PUB"/models/native/linux-x64/libtesseract.so* >/dev/null 2>&1; then TESS=1; else TESS=0; fi
for pair in ben:bn asm:as guj:gu pan:pa ori:or mal:ml; do
  code=${pair%%:*}; lang=${pair##*:}
  if [ $TESS = 0 ] || ! has "$lang"; then drop "tessdata/$code.traineddata"; fi
done
if [ $TESS = 0 ]; then
  drop native
  for l in bn as gu pa or ml; do
    if has $l; then echo "WARNING: no libtesseract in models/native/linux-x64: bn/as/gu/pa/or/ml will report RECOGNIZER_UNAVAILABLE (see tools/native/build-tesseract-linux.sh)" >&2; break; fi
  done
fi
drop native/win-x64

# Store model weights as fp16 (half the size; ONNX Runtime restores fp32 at load, so inference is unchanged).
# Measured: identical per-script accuracy, identical text on 9 of 10 ID cards, 1 differing line in 79 on a deed.
if [ $FP16 = 1 ]; then
  dotnet build tools/ModelFp16 -c Release -v q -nologo >/dev/null
  find "$PUB/models" -name "*.onnx" | while read -r m; do
    dotnet tools/ModelFp16/bin/Release/net10.0/ModelFp16.dll "$m" "$m.tmp" >/dev/null && mv -f "$m.tmp" "$m"
  done
  echo "  models stored as fp16"
fi

mkdir -p "$(dirname "$OUT")"; rm -f "$OUT"
OUT_ABS="$(cd "$(dirname "$OUT")" && pwd)/$(basename "$OUT")"
# Written with .NET ZipArchive (same format as ZipFile.CreateFromDirectory, which ODC accepts). Archives from
# tar.exe/bsdtar or Info-ZIP carry data descriptors and Unix extra fields; ODC's upload rejected such a ZIP
# with OS-ELGC-60011.
dotnet run --project tools/MakeZip -c Release -- "$PUB" "$OUT_ABS"

zipped=$(wc -c < "$OUT")
echo
echo "$OUT"
# Sizes in decimal MB (1 MB = 1,000,000 bytes), the unit the ODC 90 MB upload limit is given in.
awk -v z="$zipped" -v u="$(du -sk "$PUB" | cut -f1)" 'BEGIN { printf "  ZIP %d bytes = %.1f MB, unpacked %.1f MB\n", z, z/1000000, u*1024/1000000 }'
echo "  recognizers: $(ls "$PUB/models/rec" | tr '\n' ' ')"
if [ "$zipped" -gt 90000000 ]; then
  echo "ERROR: the ZIP is over ODC's 90 MB upload limit. Package fewer languages, e.g. --languages en,hi,mr,ta,te" >&2
  exit 1
elif [ "$zipped" -gt 85000000 ]; then
  echo "WARNING: the ZIP is close to ODC's 90 MB upload limit." >&2
fi
exit 0
