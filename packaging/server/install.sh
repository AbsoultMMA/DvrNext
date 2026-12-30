#!/usr/bin/env bash
# Instala ou atualiza o DvrNext Server em Debian 12+ ou Ubuntu 24.04+ (contêiner LXC ou VM).
# Rodar de novo com um pacote mais novo atualiza o programa e mantém cadastro, senha e gravações.
set -euo pipefail

[ "$(id -u)" -eq 0 ] || { echo "Rode como root." >&2; exit 1; }
[ "$(uname -m)" = "x86_64" ] || { echo "Este pacote é para processadores x86_64." >&2; exit 1; }
[ -d /run/systemd/system ] || { echo "Este instalador precisa do systemd." >&2; exit 1; }
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
[ -f "$HERE/app/dvrnext-server" ] || { echo "Pacote incompleto: falta app/dvrnext-server." >&2; exit 1; }

FFMPEG_BIN="$HERE/app/ffmpeg/ffmpeg"
NEED_APT=0
if [ ! -x "$FFMPEG_BIN" ] && ! command -v ffmpeg >/dev/null 2>&1; then NEED_APT=1; fi
[ -x "$HERE/app/curl" ] || command -v curl >/dev/null 2>&1 || NEED_APT=1
[ -s /etc/ssl/certs/ca-certificates.crt ] || NEED_APT=1
[ -d /usr/share/zoneinfo ] || NEED_APT=1
if [ "$NEED_APT" = 1 ]; then
  export DEBIAN_FRONTEND=noninteractive
  apt-get update
  apt-get install -y curl ca-certificates tzdata
  if [ ! -x "$FFMPEG_BIN" ] && ! command -v ffmpeg >/dev/null 2>&1; then apt-get install -y ffmpeg; fi
fi
if [ ! -x "$FFMPEG_BIN" ]; then FFMPEG_BIN="$(command -v ffmpeg)"; fi
FFMPEG_MAJOR="$("$FFMPEG_BIN" -version | sed -nE '1s/^ffmpeg version [^0-9]*([0-9]+).*/\1/p')"
if [ -n "$FFMPEG_MAJOR" ] && [ "$FFMPEG_MAJOR" -lt 5 ]; then
  echo "O FFmpeg deste sistema é antigo demais (versão $FFMPEG_MAJOR). Use Debian 12 ou Ubuntu 24.04, ou mais novos." >&2
  exit 1
fi

id dvrnext >/dev/null 2>&1 || useradd --system --home-dir /var/lib/dvrnext-server --shell /usr/sbin/nologin dvrnext
install -d -o dvrnext -g dvrnext -m 0700 /var/lib/dvrnext-server
if [ ! -f /etc/default/dvrnext-server ]; then
  cat > /etc/default/dvrnext-server <<'CONF'
# Depois de mudar: systemctl restart dvrnext-server
PORT=8080
RTSP_PORT=554
RECORDINGS=/var/lib/dvrnext-server/gravacoes
CONF
fi

rm -rf /opt/dvrnext-server.novo
cp -r "$HERE/app" /opt/dvrnext-server.novo
cp "$HERE/VERSAO" /opt/dvrnext-server.novo/VERSAO
chown -R root:root /opt/dvrnext-server.novo
chmod -R u=rwX,go=rX /opt/dvrnext-server.novo
chmod 0755 /opt/dvrnext-server.novo/dvrnext-server
systemctl stop dvrnext-server 2>/dev/null || true
rm -rf /opt/dvrnext-server
mv /opt/dvrnext-server.novo /opt/dvrnext-server
install -m 0644 "$HERE/dvrnext-server.service" /etc/systemd/system/dvrnext-server.service
install -m 0755 "$HERE/atualizar.sh" /usr/local/sbin/dvrnext-server-update
install -m 0644 "$HERE/dvrnext-server-update.service" "$HERE/dvrnext-server-update.path" /etc/systemd/system/
install -d -o root -g root -m 0755 /var/lib/dvrnext-server-update
systemctl daemon-reload
systemctl enable dvrnext-server-update.path >/dev/null
systemctl restart dvrnext-server-update.path
systemctl enable dvrnext-server >/dev/null
SINCE="$(date '+%Y-%m-%d %H:%M:%S')"
systemctl start dvrnext-server

PORT="$(sed -n 's/^PORT=//p' /etc/default/dvrnext-server)"
IP="$(hostname -I 2>/dev/null | awk '{print $1}')"
for _ in $(seq 1 20); do
  journalctl -u dvrnext-server --since "$SINCE" -o cat --no-pager | grep -q "DvrNext Server" && break
  sleep 1
done
if ! systemctl is-active --quiet dvrnext-server; then
  echo "O serviço não ficou ligado. Últimas mensagens:" >&2
  journalctl -u dvrnext-server -n 30 --no-pager >&2
  exit 1
fi
echo
echo "Pronto."
echo "Administração: http://${IP:-IP-deste-servidor}:${PORT}/admin"
echo "TV:            http://${IP:-IP-deste-servidor}:${PORT}/tv"
journalctl -u dvrnext-server --since "$SINCE" -o cat --no-pager | grep "Primeiro acesso" | tail -n 1 || true
