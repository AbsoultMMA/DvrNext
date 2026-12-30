#!/usr/bin/env bash
# Baixa o curl estático (musl) usado pelo atualizador do DvrNext Server.
set -euo pipefail

VERSION="${CURL_VERSION:-8.24.0}"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DEST="$ROOT/third_party/curl/linux-x64"
BIN="$DEST/curl"
if [ -x "$BIN" ]; then
  echo "curl estático já está em $BIN"
  exit 0
fi

# Hash do arquivo curl-linux-x86_64-musl-8.24.0.tar.xz publicado em stunnel/static-curl.
EXPECTED_SHA256="baedef270fcafd7aa5cbf45a53848ac50d8ad26478a205bc1eb5c0c79155b7a6"
URL="https://github.com/stunnel/static-curl/releases/download/$VERSION/curl-linux-x86_64-musl-$VERSION.tar.xz"
WORK="$ROOT/third_party/curl/.fetch-$$"
trap 'rm -rf "$WORK"' EXIT
mkdir -p "$WORK" "$DEST"

echo "Baixando $URL"
if command -v curl >/dev/null 2>&1; then
  curl -fsSL --retry 3 -o "$WORK/curl.tar.xz" "$URL"
elif command -v wget >/dev/null 2>&1; then
  wget -O "$WORK/curl.tar.xz" "$URL"
else
  echo "É necessário curl ou wget para baixar o curl estático." >&2
  exit 1
fi

ACTUAL="$(sha256sum "$WORK/curl.tar.xz" | awk '{print $1}')"
if [ "$ACTUAL" != "$EXPECTED_SHA256" ]; then
  echo "O curl baixado não confere com o hash esperado; nada foi instalado." >&2
  exit 1
fi

tar -xJf "$WORK/curl.tar.xz" -C "$WORK"
[ -f "$WORK/curl" ] || { echo "Pacote do curl inesperado." >&2; exit 1; }
install -m 0755 "$WORK/curl" "$BIN"
[ -f "$WORK/SHA256SUMS" ] && cp "$WORK/SHA256SUMS" "$DEST/SHA256SUMS"
echo "curl $VERSION (estático) instalado em $BIN"
