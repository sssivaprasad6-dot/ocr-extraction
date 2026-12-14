#!/usr/bin/env bash
# OPTIONAL. Builds a self-contained libtesseract.so for linux-x64 so the ODC package can read
# Bengali, Assamese, Gujarati, Gurmukhi, Odia and Malayalam (the scripts PaddleOCR has no model for).
# Without it those scripts return RECOGNIZER_UNAVAILABLE and everything else works unchanged.
#
# STATUS: NOT YET RUN by the author (no Docker on the development machine). Review before relying on it,
# then confirm in ODC with GetEngineInfo -> tesseract.loaded = true.
#
# Needs Docker. Output: src/LocalDocumentOcr/models/native/linux-x64/libtesseract.so.5
# after which tools/package.sh also packages the matching tessdata files.
#
# Design:
#   * Built on manylinux_2_28 (glibc 2.28), so it loads on any newer glibc (ODC / Amazon Linux / Debian / Ubuntu).
#   * Leptonica is built WITHOUT image codecs and linked statically: the library hands Tesseract raw pixels
#     (TessBaseAPISetImage), so no libpng/libjpeg/libtiff/... are needed at run time.
#   * No libarchive/libcurl; libstdc++/libgcc linked statically. Only glibc + libm + libpthread remain.
set -euo pipefail
cd "$(dirname "$0")/../.."

TESS_VER=5.5.1
LEPT_VER=1.85.0
OUT=src/LocalDocumentOcr/models/native/linux-x64
mkdir -p "$OUT"

docker run --rm --platform linux/amd64 -v "$PWD/$OUT:/out" quay.io/pypa/manylinux_2_28_x86_64 bash -euxc "
  dnf install -y -q cmake ninja-build >/dev/null || yum install -y -q cmake ninja-build
  cd /tmp
  curl -fsSL https://github.com/DanBloomberg/leptonica/releases/download/$LEPT_VER/leptonica-$LEPT_VER.tar.gz | tar xz
  curl -fsSL https://github.com/tesseract-ocr/tesseract/archive/refs/tags/$TESS_VER.tar.gz | tar xz

  cmake -S leptonica-$LEPT_VER -B lept -G Ninja -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=OFF \
    -DCMAKE_POSITION_INDEPENDENT_CODE=ON -DCMAKE_INSTALL_PREFIX=/opt/lept -DSW_BUILD=OFF \
    -DENABLE_ZLIB=OFF -DENABLE_PNG=OFF -DENABLE_GIF=OFF -DENABLE_JPEG=OFF -DENABLE_TIFF=OFF \
    -DENABLE_WEBP=OFF -DENABLE_OPENJPEG=OFF -DBUILD_PROG=OFF
  cmake --build lept && cmake --install lept

  cmake -S tesseract-$TESS_VER -B tess -G Ninja -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=ON \
    -DCMAKE_PREFIX_PATH=/opt/lept -DLeptonica_DIR=/opt/lept/lib/cmake/leptonica \
    -DBUILD_TRAINING_TOOLS=OFF -DDISABLE_ARCHIVE=ON -DDISABLE_CURL=ON -DGRAPHICS_DISABLED=ON \
    -DOPENMP_BUILD=OFF -DENABLE_NATIVE=OFF -DSW_BUILD=OFF -DBUILD_TESTS=OFF \
    -DCMAKE_SHARED_LINKER_FLAGS='-static-libstdc++ -static-libgcc'
  cmake --build tess --target libtesseract

  so=\$(ls tess/libtesseract.so.5.* | head -1)
  strip --strip-unneeded \"\$so\"
  cp \"\$so\" /out/libtesseract.so.5
  echo '--- runtime dependencies (expect only libc/libm/libpthread/ld-linux):'
  ldd /out/libtesseract.so.5
"
ls -la "$OUT"
echo "Done. Rebuild the package with tools/package.sh; check GetEngineInfo in ODC (tesseract.loaded)."
