#!/usr/bin/env bash
# Gera dist/DvrNext-<versao>-<rid>.deb a partir da pasta publicada (requer ar/binutils).
set -euo pipefail

VERSION="${1:-0.56.0}"
RID="${2:-linux-x64}"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PAYLOAD="$ROOT/dist/DvrNext-$VERSION-$RID"
OUT="$ROOT/dist/DvrNext-$VERSION-$RID.deb"
case "$RID" in
  linux-x64) DEB_ARCH="amd64" ;;
  linux-arm64) DEB_ARCH="arm64" ;;
  *) echo "RID não suportado para .deb: $RID" >&2; exit 1 ;;
esac
if [ ! -x "$PAYLOAD/DvrNext" ]; then
  echo "Pasta publicada não encontrada: $PAYLOAD. Rode scripts/publish.sh antes." >&2
  exit 1
fi
if ! command -v ar >/dev/null 2>&1; then
  echo "ar (binutils) não encontrado; .deb não gerado." >&2
  exit 1
fi

WORK="$ROOT/dist/.deb-$$"
trap 'rm -rf "$WORK"' EXIT
mkdir -p "$WORK/data/usr/lib/dvrnext" "$WORK/data/usr/bin" "$WORK/data/usr/share/applications" "$WORK/data/usr/share/icons/hicolor/256x256/apps" "$WORK/control"
cp -a "$PAYLOAD/." "$WORK/data/usr/lib/dvrnext/"
cat > "$WORK/data/usr/bin/dvrnext" <<'EOF'
#!/bin/sh
exec /usr/lib/dvrnext/DvrNext "$@"
EOF
chmod 0755 "$WORK/data/usr/bin/dvrnext"
cat > "$WORK/data/usr/share/applications/dvrnext.desktop" <<'EOF'
[Desktop Entry]
Type=Application
Name=DvrNext
Comment=Monitoramento de DVRs e câmeras IP
Exec=dvrnext
Terminal=false
Categories=AudioVideo;Video;Security;
Icon=dvrnext
EOF
if [ -f "$ROOT/src/DvrNext.App/Assets/icon.png" ]; then
  cp "$ROOT/src/DvrNext.App/Assets/icon.png" "$WORK/data/usr/share/icons/hicolor/256x256/apps/dvrnext.png"
fi
INSTALLED_SIZE="$(du -sk "$WORK/data" | cut -f1)"
cat > "$WORK/control/control" <<EOF
Package: dvrnext
Version: $VERSION
Section: video
Priority: optional
Architecture: $DEB_ARCH
Maintainer: AbsoultMMA <absoultmma@users.noreply.github.com>
Installed-Size: $INSTALLED_SIZE
Depends: libc6, libgcc-s1, libstdc++6, libx11-6, libice6, libsm6, libfontconfig1, libfreetype6, libgl1, libglib2.0-0t64 | libglib2.0-0, zlib1g, libssl3t64 | libssl3 | libssl1.1
Recommends: va-driver-all, libva2, libva-drm2
Description: DvrNext - monitoramento de DVRs e câmeras IP
 Aplicativo Avalonia/.NET para visualizar DVRs e câmeras IP Dahua/Intelbras,
 com reprodução, exportação MP4 e importação de dispositivos do SIM Next.
EOF
chmod 0644 "$WORK/control/control"
(cd "$WORK/data" && find usr -type f -print0 | sort -z | xargs -0 md5sum) > "$WORK/control/md5sums"
mkdir -p "$WORK/pkg"
cp "$WORK/control/control" "$WORK/control/md5sums" "$WORK/pkg/"
(cd "$WORK/pkg" && tar --owner=0 --group=0 -czf "$WORK/control.tar.gz" .)
(cd "$WORK/data" && tar --owner=0 --group=0 -czf "$WORK/data.tar.gz" .)
printf '2.0\n' > "$WORK/debian-binary"
rm -f "$OUT"
(cd "$WORK" && ar rc "$OUT" debian-binary control.tar.gz data.tar.gz)
echo "Pacote .deb: $OUT ($(du -h "$OUT" | cut -f1))"
