#!/usr/bin/env bash
# Publica o DvrNext self-contained para Linux (tar.gz) em dist/.
set -euo pipefail

VERSION="${1:-0.55.0}"
RID="${2:-linux-x64}"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

case "$RID" in
  linux-x64) FFMPEG_DIR="third_party/ffmpeg/linux-x64" ;;
  linux-arm64) FFMPEG_DIR="third_party/ffmpeg/linux-arm64" ;;
  *) echo "RID não suportado por publish.sh: $RID (use linux-x64 ou linux-arm64)" >&2; exit 1 ;;
esac
if [ ! -x "$FFMPEG_DIR/bin/ffmpeg" ] || [ ! -x "$FFMPEG_DIR/bin/ffprobe" ]; then
  "$ROOT/scripts/fetch-ffmpeg.sh"
fi

export DOTNET_ROLL_FORWARD="${DOTNET_ROLL_FORWARD:-Major}"
dotnet test tests/DvrNext.Tests/DvrNext.Tests.csproj -c Release --nologo -v q

OUT="$ROOT/dist/DvrNext-$VERSION-$RID"
rm -rf "$OUT"
dotnet publish src/DvrNext.App/DvrNext.App.csproj -c Release -r "$RID" --self-contained true -p:DebugType=None -p:DebugSymbols=false -o "$OUT" --nologo -v q

for file in README.md LICENSE THIRD-PARTY.md NOTICE.md; do
  if [ -f "$ROOT/$file" ]; then cp "$ROOT/$file" "$OUT/"; fi
done
if [ -d "$ROOT/docs" ]; then cp -r "$ROOT/docs" "$OUT/"; fi

# Instalador por usuário (com autostart XDG) e ícone para o atalho.
install -m 0755 "$ROOT/packaging/app/install.sh" "$OUT/install.sh"
if [ -f "$ROOT/src/DvrNext.App/Assets/icon.png" ]; then
  install -m 0644 "$ROOT/src/DvrNext.App/Assets/icon.png" "$OUT/icon.png"
fi

# Garante o FFmpeg e a licença no pacote mesmo se a cópia do MSBuild for ignorada.
mkdir -p "$OUT/ffmpeg"
install -m 0755 "$FFMPEG_DIR/bin/ffmpeg" "$OUT/ffmpeg/ffmpeg"
install -m 0755 "$FFMPEG_DIR/bin/ffprobe" "$OUT/ffmpeg/ffprobe"
if [ -f "$FFMPEG_DIR/LICENSE.txt" ]; then cp "$FFMPEG_DIR/LICENSE.txt" "$OUT/ffmpeg/LICENSE.txt"; fi

cat > "$OUT/dvrnext.desktop" <<'EOF'
[Desktop Entry]
Type=Application
Name=DvrNext
Comment=Monitoramento de DVRs e câmeras IP
Exec=./DvrNext
Terminal=false
Categories=AudioVideo;Video;Security;
EOF

TAR="$ROOT/dist/DvrNext-$VERSION-$RID.tar.gz"
rm -f "$TAR" "$TAR.sha256"
tar -C "$ROOT/dist" -czf "$TAR" "DvrNext-$VERSION-$RID"
(cd "$ROOT/dist" && sha256sum "$(basename "$TAR")" > "$(basename "$TAR").sha256")
echo "Pacote: $TAR"
echo "Tamanho: $(du -h "$TAR" | cut -f1)"

if command -v ar >/dev/null 2>&1; then
  "$ROOT/scripts/build-deb.sh" "$VERSION" "$RID"
else
  echo "ar (binutils) não encontrado; .deb não gerado."
fi
