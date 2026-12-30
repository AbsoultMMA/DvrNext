#!/usr/bin/env bash
# Gera dist/DvrNext-Server-<versao>-<rid>.deb a partir da pasta publicada por publish-server.sh.
# O pacote registra o serviço systemd e deixa o DvrNext Server iniciando sozinho no boot.
set -euo pipefail

VERSION="${1:-0.55.0}"
RID="${2:-linux-x64}"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PAYLOAD="$ROOT/dist/DvrNext-Server-$VERSION-$RID"
OUT="$ROOT/dist/DvrNext-Server-$VERSION-$RID.deb"
case "$RID" in
  linux-x64) DEB_ARCH="amd64" ;;
  linux-arm64) DEB_ARCH="arm64" ;;
  *) echo "RID não suportado para .deb: $RID" >&2; exit 1 ;;
esac

if [ ! -x "$PAYLOAD/app/dvrnext-server" ]; then
  echo "Pasta publicada não encontrada: $PAYLOAD. Rode scripts/publish-server.sh antes." >&2
  exit 1
fi
if ! command -v ar >/dev/null 2>&1; then
  echo "ar (binutils) não encontrado; .deb não gerado." >&2
  exit 1
fi

WORK="$ROOT/dist/.server-deb-$$"
trap 'rm -rf "$WORK"' EXIT
DATA="$WORK/data"
CONTROL="$WORK/control"
mkdir -p "$DATA/opt/dvrnext-server" "$DATA/etc/systemd/system" "$DATA/etc/default" \
         "$DATA/usr/local/sbin" "$DATA/usr/share/doc/dvrnext-server" "$CONTROL"

cp -a "$PAYLOAD/app/." "$DATA/opt/dvrnext-server/"
cp "$PAYLOAD/VERSAO" "$DATA/opt/dvrnext-server/VERSAO"
chmod 0755 "$DATA/opt/dvrnext-server/dvrnext-server"

install -m 0644 "$ROOT/packaging/server/dvrnext-server.service" "$DATA/etc/systemd/system/"
install -m 0644 "$ROOT/packaging/server/dvrnext-server-update.service" "$DATA/etc/systemd/system/"
install -m 0644 "$ROOT/packaging/server/dvrnext-server-update.path" "$DATA/etc/systemd/system/"
install -m 0755 "$ROOT/packaging/server/atualizar.sh" "$DATA/usr/local/sbin/dvrnext-server-update"

cat > "$DATA/etc/default/dvrnext-server" <<'EOF'
# Depois de mudar: systemctl restart dvrnext-server
PORT=8080
RTSP_PORT=554
RECORDINGS=/var/lib/dvrnext-server/gravacoes
EOF

for doc in LICENSE NOTICE.md THIRD-PARTY.md; do
  if [ -f "$ROOT/$doc" ]; then install -m 0644 "$ROOT/$doc" "$DATA/usr/share/doc/dvrnext-server/$doc"; fi
done
if [ -f "$ROOT/docs/servidor-proxmox.md" ]; then
  install -m 0644 "$ROOT/docs/servidor-proxmox.md" "$DATA/usr/share/doc/dvrnext-server/servidor-proxmox.md"
fi

INSTALLED_SIZE="$(du -sk "$DATA" | cut -f1)"

cat > "$CONTROL/control" <<EOF
Package: dvrnext-server
Version: $VERSION
Section: video
Priority: optional
Architecture: $DEB_ARCH
Maintainer: AbsoultMMA <absoultmma@users.noreply.github.com>
Installed-Size: $INSTALLED_SIZE
Depends: ca-certificates, tzdata, libc6, libgcc-s1, libstdc++6, libssl3t64 | libssl3 | libssl1.1, zlib1g
Description: DvrNext Server - câmeras, gravação e página para TV
 Servidor sem janela do DvrNext: conecta aos DVRs, grava, mostra as câmeras
 numa página para TV e navegador e inicia sozinho com o computador. O
 runtime .NET e o FFmpeg vão incluídos no pacote.
EOF
chmod 0644 "$CONTROL/control"
printf '/etc/default/dvrnext-server\n' > "$CONTROL/conffiles"

cat > "$CONTROL/postinst" <<'EOF'
#!/bin/sh
set -e
if [ "$1" = "configure" ]; then
  if ! getent passwd dvrnext >/dev/null 2>&1; then
    useradd --system --home-dir /var/lib/dvrnext-server --shell /usr/sbin/nologin dvrnext
  fi
  install -d -o dvrnext -g dvrnext -m 0700 /var/lib/dvrnext-server
  install -d -o root -g root -m 0755 /var/lib/dvrnext-server-update
  if [ -d /run/systemd/system ]; then
    systemctl daemon-reload
    systemctl enable dvrnext-server-update.path >/dev/null
    systemctl restart dvrnext-server-update.path
    systemctl enable dvrnext-server >/dev/null
    systemctl restart dvrnext-server
    sleep 2
    systemctl is-active --quiet dvrnext-server || {
      echo "O DvrNext Server não ficou ativo. Veja: journalctl -u dvrnext-server -n 30" >&2
      exit 1
    }
  else
    # Sem systemd ativo (imagem/chroot): habilita os links para o próximo boot.
    systemctl enable dvrnext-server-update.path >/dev/null 2>&1 || true
    systemctl enable dvrnext-server >/dev/null 2>&1 || true
  fi
fi
exit 0
EOF
chmod 0755 "$CONTROL/postinst"

cat > "$CONTROL/prerm" <<'EOF'
#!/bin/sh
set -e
if [ "$1" = "remove" ]; then
  if [ -d /run/systemd/system ]; then
    systemctl disable --now dvrnext-server-update.path >/dev/null 2>&1 || true
    systemctl disable --now dvrnext-server >/dev/null 2>&1 || true
  else
    systemctl disable dvrnext-server-update.path >/dev/null 2>&1 || true
    systemctl disable dvrnext-server >/dev/null 2>&1 || true
  fi
fi
exit 0
EOF
chmod 0755 "$CONTROL/prerm"

cat > "$CONTROL/postrm" <<'EOF'
#!/bin/sh
set -e
if [ "$1" = "remove" ] || [ "$1" = "purge" ]; then
  systemctl daemon-reload >/dev/null 2>&1 || true
fi
exit 0
EOF
chmod 0755 "$CONTROL/postrm"

(cd "$DATA" && find . -type f -print0 | sort -z | xargs -0 md5sum | sed 's#  \./#  #') > "$CONTROL/md5sums"
chmod 0644 "$CONTROL/md5sums"

mkdir -p "$WORK/pkg"
cp "$CONTROL/control" "$CONTROL/md5sums" "$CONTROL/conffiles" \
   "$CONTROL/postinst" "$CONTROL/prerm" "$CONTROL/postrm" "$WORK/pkg/"
(cd "$WORK/pkg" && tar --owner=0 --group=0 --numeric-owner -czf "$WORK/control.tar.gz" .)
(cd "$DATA" && tar --owner=0 --group=0 --numeric-owner -czf "$WORK/data.tar.gz" .)
printf '2.0\n' > "$WORK/debian-binary"
rm -f "$OUT"
(cd "$WORK" && ar rc "$OUT" debian-binary control.tar.gz data.tar.gz)
echo "Pacote .deb: $OUT ($(du -h "$OUT" | cut -f1))"
