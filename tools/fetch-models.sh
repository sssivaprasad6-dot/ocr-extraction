#!/usr/bin/env bash
# Downloads the local OCR models into src/LocalDocumentOcr/models.
# Run once on a build machine with internet access. At runtime the library
# never touches the network: it only reads these files from disk.
#
# All models are Apache-2.0 (PaddleOCR / RapidOCR / tesseract-ocr tessdata_fast).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DEST="${1:-$ROOT/src/LocalDocumentOcr/models}"
HF="https://huggingface.co/PaddlePaddle"
MS="https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/master"
TD="https://raw.githubusercontent.com/tesseract-ocr/tessdata_fast/main"

fetch() { # url dest
  local url="$1" out="$DEST/$2"
  mkdir -p "$(dirname "$out")"
  if [[ -s "$out" ]]; then echo "skip  $2"; return; fi
  echo "get   $2"
  curl -fsSL --retry 3 --max-time 600 -o "$out.part" "$url"
  mv "$out.part" "$out"
}

# --- Text detection (shared by every script) -------------------------------
fetch "$HF/PP-OCRv6_small_det_onnx/resolve/main/inference.onnx"           det/ppocrv6_small_det.onnx
fetch "$HF/PP-OCRv6_small_det_onnx/resolve/main/inference.yml"            det/ppocrv6_small_det.yml

# --- Page orientation (0/90/180/270) for scans and photos -------------------
fetch "$HF/PP-LCNet_x1_0_doc_ori_onnx/resolve/main/inference.onnx"        cls/doc_ori.onnx
fetch "$HF/PP-LCNet_x1_0_doc_ori_onnx/resolve/main/inference.yml"         cls/doc_ori.yml

# --- Recognition: Latin/English (PP-OCRv6 small: best printed + handwritten EN)
fetch "$HF/PP-OCRv6_small_rec_onnx/resolve/main/inference.onnx"           rec/latin/rec.onnx
fetch "$HF/PP-OCRv6_small_rec_onnx/resolve/main/inference.yml"            rec/latin/rec.yml

# --- Recognition: Latin/English fast (PP-OCRv6 tiny, used when mode='fast')
fetch "$HF/PP-OCRv6_tiny_rec_onnx/resolve/main/inference.onnx"            rec/latin-fast/rec.onnx
fetch "$HF/PP-OCRv6_tiny_rec_onnx/resolve/main/inference.yml"             rec/latin-fast/rec.yml

# --- Recognition: Indic PP-OCRv5 mobile (each also reads English) ----------
for s in devanagari ta te; do
  fetch "$HF/${s}_PP-OCRv5_mobile_rec_onnx/resolve/main/inference.onnx"   rec/$s/rec.onnx
  fetch "$HF/${s}_PP-OCRv5_mobile_rec_onnx/resolve/main/inference.yml"    rec/$s/rec.yml
done

# --- Recognition: Kannada (no v5 model exists; PP-OCRv4 via RapidOCR) ------
fetch "$MS/onnx/PP-OCRv4/rec/ka_PP-OCRv4_rec_mobile.onnx"                  rec/ka/rec.onnx
fetch "$MS/paddle/PP-OCRv4/rec/kannada_PP-OCRv4_rec_mobile/ka_dict.txt"    rec/ka/dict.txt

# --- Tesseract LSTM (tessdata_fast) for scripts PaddleOCR does not cover ----
# Used only when a libtesseract native library is present (see README).
for l in ben guj pan ori mal asm; do
  fetch "$TD/$l.traineddata" tessdata/$l.traineddata
done

echo
echo "SHA-256 of fetched models:"
( cd "$DEST" && find . -type f \( -name '*.onnx' -o -name '*.traineddata' \) -print0 | sort -z | xargs -0 sha256sum )
