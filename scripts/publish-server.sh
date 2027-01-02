#!/usr/bin/env bash
# Gera o pacote do DvrNext Server para Linux x64 em dist/. Funciona no Linux e no Git Bash do Windows.
set -euo pipefail

VERSION="${1:-0.56.0}"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
NAME="DvrNext-Server-$VERSION-linux-x64"
OUT="dist/$NAME"

FFMPEG_DIR="third_party/ffmpeg/linux-x64"
if [ ! -x "$FFMPEG_DIR/bin/ffmpeg" ]; then "$ROOT/scripts/fetch-ffmpeg.sh"; fi
CURL_DIR="third_party/curl/linux-x64"
if [ ! -x "$CURL_DIR/curl" ]; then "$ROOT/scripts/fetch-curl.sh"; fi

rm -rf "$OUT"
mkdir -p "$OUT/app"
dotnet publish src/DvrNext.Server/DvrNext.Server.csproj -c Release -r linux-x64 --self-contained true \
  -p:DebugType=None -p:DebugSymbols=false -o "$OUT/app" --nologo -v q ${NUGET_SOURCE:+--source "$NUGET_SOURCE"}
printf '%s\n' "$VERSION" > "$OUT/VERSAO"

# O servidor não recodifica nem exporta: só precisa do ffmpeg, que vai no pacote para não depender do apt.
mkdir -p "$OUT/app/ffmpeg"
install -m 0755 "$FFMPEG_DIR/bin/ffmpeg" "$OUT/app/ffmpeg/ffmpeg"
if [ -f "$FFMPEG_DIR/LICENSE.txt" ]; then cp "$FFMPEG_DIR/LICENSE.txt" "$OUT/app/ffmpeg/LICENSE.txt"; fi
# curl estático para o atualizador automático (o serviço já chama /opt/dvrnext-server/curl).
install -m 0755 "$CURL_DIR/curl" "$OUT/app/curl"
if [ -f "$CURL_DIR/SHA256SUMS" ]; then cp "$CURL_DIR/SHA256SUMS" "$OUT/app/curl.SHA256SUMS"; fi
cp LICENSE NOTICE.md THIRD-PARTY.md docs/servidor-proxmox.md packaging/server/install.sh packaging/server/dvrnext-server.service \
  packaging/server/atualizar.sh packaging/server/dvrnext-server-update.service packaging/server/dvrnext-server-update.path "$OUT/"
tar -C dist --owner=0 --group=0 --mode='u=rwX,go=rX' -czf "dist/$NAME.tar.gz" "$NAME"
(cd dist && sha256sum "$NAME.tar.gz" > "$NAME.tar.gz.sha256")
echo "Pacote: dist/$NAME.tar.gz ($(du -h "dist/$NAME.tar.gz" | cut -f1))"
