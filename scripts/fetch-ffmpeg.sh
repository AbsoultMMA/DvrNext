#!/usr/bin/env bash
# Baixa o FFmpeg 8.1 LGPL estático (build BtbN) para Linux e instala em
# third_party/ffmpeg/<rid>/bin (ffmpeg, ffprobe) com LICENSE.txt ao lado.
set -euo pipefail

VERSION="${FFMPEG_VERSION:-8.1}"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

case "$(uname -s):$(uname -m)" in
  Linux:x86_64|Linux:amd64) BTB_ARCH="linux64"; RID="linux-x64" ;;
  Linux:aarch64|Linux:arm64) BTB_ARCH="linuxarm64"; RID="linux-arm64" ;;
  *) echo "Sistema/arquitetura não suportados por este script: $(uname -s) $(uname -m)" >&2; exit 1 ;;
esac

DEST="$ROOT/third_party/ffmpeg/$RID"
BIN="$DEST/bin"
if [ -x "$BIN/ffmpeg" ] && [ -x "$BIN/ffprobe" ]; then
  echo "FFmpeg já está em $BIN"
  exit 0
fi

WORK="$ROOT/third_party/ffmpeg/.fetch-$$"
trap 'rm -rf "$WORK"' EXIT
mkdir -p "$WORK/extract"

URL="https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/latest/ffmpeg-n${VERSION}-latest-${BTB_ARCH}-lgpl-${VERSION}.tar.xz"
ARCHIVE="$WORK/ffmpeg.tar.xz"
echo "Baixando $URL"
if command -v curl >/dev/null 2>&1; then
  curl -fL --retry 3 --show-error -o "$ARCHIVE" "$URL"
elif command -v wget >/dev/null 2>&1; then
  wget -O "$ARCHIVE" "$URL"
else
  echo "É necessário curl ou wget para baixar o FFmpeg." >&2
  exit 1
fi

tar -xJf "$ARCHIVE" -C "$WORK/extract"
SOURCE_BIN="$(find "$WORK/extract" -type d -name bin | head -n 1)"
if [ -z "$SOURCE_BIN" ] || [ ! -f "$SOURCE_BIN/ffmpeg" ] || [ ! -f "$SOURCE_BIN/ffprobe" ]; then
  echo "Pacote FFmpeg inesperado: bin/ffmpeg ou bin/ffprobe não encontrados." >&2
  exit 1
fi

mkdir -p "$BIN"
install -m 0755 "$SOURCE_BIN/ffmpeg" "$BIN/ffmpeg"
install -m 0755 "$SOURCE_BIN/ffprobe" "$BIN/ffprobe"
LICENSE="$(find "$WORK/extract" -type f -name LICENSE.txt | head -n 1)"
if [ -n "$LICENSE" ]; then cp "$LICENSE" "$ROOT/third_party/ffmpeg/$RID/LICENSE.txt"; fi

echo "FFmpeg $VERSION (LGPL, estático) instalado em $BIN"
