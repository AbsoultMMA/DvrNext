#!/usr/bin/env bash
# Instala o DvrNext para o usuário atual no Linux (sem root) e ativa a inicialização automática.
# Uso: ./install.sh [--no-autostart] [--no-start] [--restart] [--uninstall]
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$HERE/.." && pwd)"
VERSION="${DVRNEXT_VERSION:-0.55.0}"
RID="${DVRNEXT_RID:-linux-x64}"
LIB="$HOME/.local/lib/dvrnext"
BIN_DIR="$HOME/.local/bin"
DATA_HOME="${XDG_DATA_HOME:-$HOME/.local/share}"
DB="$DATA_HOME/dvrnext/dvrnext.db"
CONFIG_HOME="${XDG_CONFIG_HOME:-$HOME/.config}"
APPS="$DATA_HOME/applications"
ICONS="$DATA_HOME/icons/hicolor/256x256/apps"
AUTOSTART="$CONFIG_HOME/autostart/dvrnext.desktop"

AUTOSTART_ON=1
START=1
RESTART=0
UNINSTALL=0

while [ "$#" -gt 0 ]; do
  case "$1" in
    --no-autostart) AUTOSTART_ON=0 ;;
    --no-start) START=0 ;;
    --restart) RESTART=1 ;;
    --uninstall) UNINSTALL=1 ;;
    -h|--help) sed -n '2,9p' "$0"; exit 0 ;;
    *) echo "Opção desconhecida: $1" >&2; exit 1 ;;
  esac
  shift
done

desktop_quote() {
  local s="$1"
  s="${s//\\/\\\\}"
  s="${s//\"/\\\"}"
  s="${s//\`/\\\`}"
  s="${s//\$/\\\$}"
  s="${s//%/%%}"
  printf '"%s"' "$s"
}

if [ "$UNINSTALL" = 1 ]; then
  rm -rf "$LIB"
  rm -f "$BIN_DIR/dvrnext" "$APPS/dvrnext.desktop" "$AUTOSTART" "$ICONS/dvrnext.png"
  echo "DvrNext removido da instalação do usuário. O cadastro e as gravações em $DATA_HOME/dvrnext foram mantidos."
  exit 0
fi

if [ -n "${DVRNEXT_PAYLOAD:-}" ]; then
  PAYLOAD="$DVRNEXT_PAYLOAD"
elif [ -x "$HERE/DvrNext" ]; then
  PAYLOAD="$HERE"
elif [ -x "$ROOT/dist/DvrNext-$VERSION-$RID/DvrNext" ]; then
  PAYLOAD="$ROOT/dist/DvrNext-$VERSION-$RID"
else
  echo "Pacote publicado não encontrado. Rode scripts/publish.sh antes." >&2
  exit 1
fi

[ -x "$PAYLOAD/DvrNext" ] || { echo "Pacote incompleto: falta DvrNext em $PAYLOAD." >&2; exit 1; }

if [ -x "$LIB/DvrNext" ] && pgrep -x DvrNext >/dev/null 2>&1 && [ "$RESTART" != 1 ]; then
  echo "O DvrNext está aberto. Feche-o antes de atualizar (ou use --restart)." >&2
  exit 1
fi

mkdir -p "$LIB" "$BIN_DIR" "$APPS" "$ICONS" "$(dirname "$DB")"
rm -rf "$LIB"/* "$LIB"/.[!.]* 2>/dev/null || true
cp -a "$PAYLOAD/." "$LIB/"
chmod 0755 "$LIB/DvrNext"

cat > "$BIN_DIR/dvrnext" <<EOF
#!/bin/sh
exec "$LIB/DvrNext" "\$@"
EOF
chmod 0755 "$BIN_DIR/dvrnext"

ICON_SOURCE=""
for candidate in "$PAYLOAD/icon.png" "$ROOT/src/DvrNext.App/Assets/icon.png" "$PAYLOAD/Assets/icon.png"; do
  if [ -f "$candidate" ]; then ICON_SOURCE="$candidate"; break; fi
done
if [ -n "$ICON_SOURCE" ]; then
  cp "$ICON_SOURCE" "$ICONS/dvrnext.png"
fi

cat > "$APPS/dvrnext.desktop" <<EOF
[Desktop Entry]
Type=Application
Version=1.0
Name=DvrNext
Comment=Monitoramento de DVRs e câmeras IP
Exec=$(desktop_quote "$BIN_DIR/dvrnext")
Terminal=false
Categories=AudioVideo;Video;Security;
Icon=dvrnext
EOF

if [ "$AUTOSTART_ON" = 1 ]; then
  mkdir -p "$(dirname "$AUTOSTART")"
  cat > "$AUTOSTART" <<EOF
[Desktop Entry]
Type=Application
Version=1.0
Name=DvrNext
Comment=Monitoramento de DVRs e câmeras IP
Exec=$(desktop_quote "$LIB/DvrNext") --db $(desktop_quote "$DB")
Terminal=false
X-GNOME-Autostart-enabled=true
EOF
  echo "Inicialização automática ativada: $AUTOSTART"
else
  rm -f "$AUTOSTART"
  echo "Inicialização automática não foi ativada."
fi

if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database "$APPS" >/dev/null 2>&1 || true
fi
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
  gtk-update-icon-cache -q "$DATA_HOME/icons/hicolor" >/dev/null 2>&1 || true
fi

echo "Instalado em: $LIB"
echo "Atalho: $BIN_DIR/dvrnext"
echo "Banco: $DB"

if [ "$START" = 1 ]; then
  if [ "$RESTART" = 1 ] && pgrep -x DvrNext >/dev/null 2>&1; then
    pkill -x DvrNext 2>/dev/null || true
    sleep 1
  fi
  if pgrep -x DvrNext >/dev/null 2>&1; then
    echo "O DvrNext já está aberto; feche-o e abra pelo atalho $BIN_DIR/dvrnext."
  else
    (cd / && nohup "$LIB/DvrNext" >/dev/null 2>&1 &)
    sleep 2
    if pgrep -x DvrNext >/dev/null 2>&1; then
      echo "DvrNext iniciado."
    else
      echo "Não foi possível confirmar a janela do DvrNext; abra pelo atalho $BIN_DIR/dvrnext." >&2
    fi
  fi
fi
