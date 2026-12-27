#!/usr/bin/env bash
# Gera o pacote do DvrNext Server para Linux x64 em dist/. Funciona no Linux e no Git Bash do Windows.
set -euo pipefail

VERSION="${1:-0.55.0}"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
NAME="DvrNext-Server-$VERSION-linux-x64"
OUT="dist/$NAME"

rm -rf "$OUT"
mkdir -p "$OUT/app"
dotnet publish src/DvrNext.Server/DvrNext.Server.csproj -c Release -r linux-x64 --self-contained true \
  -p:DebugType=None -p:DebugSymbols=false -o "$OUT/app" --nologo -v q ${NUGET_SOURCE:+--source "$NUGET_SOURCE"}
printf '%s\n' "$VERSION" > "$OUT/VERSAO"
cp LICENSE NOTICE.md THIRD-PARTY.md docs/servidor-proxmox.md packaging/server/install.sh packaging/server/dvrnext-server.service \
  packaging/server/atualizar.sh packaging/server/dvrnext-server-update.service packaging/server/dvrnext-server-update.path "$OUT/"
tar -C dist --owner=0 --group=0 --mode='u=rwX,go=rX' -czf "dist/$NAME.tar.gz" "$NAME"
(cd dist && sha256sum "$NAME.tar.gz" > "$NAME.tar.gz.sha256")
echo "Pacote: dist/$NAME.tar.gz ($(du -h "dist/$NAME.tar.gz" | cut -f1))"
