#!/usr/bin/env bash
# Atualiza o DvrNext Server pela última versão publicada no repositório oficial.
# Chamado pelo systemd quando o servidor pede, ou à mão, como root: dvrnext-server-update
# O pedido não diz o que baixar: o endereço é fixo aqui, num arquivo que só o root muda.
set -euo pipefail

REPO="https://github.com/AbsoultMMA/DvrNext"
APP=/opt/dvrnext-server
DATA=/var/lib/dvrnext-server
STATE=/var/lib/dvrnext-server-update
UNITS="dvrnext-server.service dvrnext-server-update.service dvrnext-server-update.path"
CURL=/opt/dvrnext-server/curl
[ -x "$CURL" ] || CURL=curl
WORK=""
NEW=""

finish() { # ok|falhou, mensagem fixa
  local ok=false
  if [ "$1" = ok ]; then ok=true; fi
  printf '{"quando":"%s","ok":%s,"versao":"%s","texto":"%s"}\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$ok" "$NEW" "$2" > "$STATE/estado.json.novo"
  chmod 0644 "$STATE/estado.json.novo"
  mv -f "$STATE/estado.json.novo" "$STATE/estado.json"
  echo "$2"
  if [ "$ok" = true ]; then exit 0; else exit 1; fi
}
get() { "$CURL" -fsSL --proto '=https' --proto-redir '=https' --connect-timeout 20 --retry 2 "$@"; }
# O banco fica numa pasta do usuário do serviço. Copiar como ele, e não como root, impede que um atalho plantado ali alcance outros arquivos.
as_service() { runuser -u dvrnext -- sh -c "$1" sh "$DATA"; }

rollback() {
  systemctl stop dvrnext-server || true
  rm -rf "$APP"
  cp -a "$WORK/anterior" "$APP"
  for unit in $UNITS; do if [ -f "$WORK/$unit" ]; then install -m 0644 "$WORK/$unit" "/etc/systemd/system/$unit"; fi; done
  install -m 0755 "$WORK/dvrnext-server-update" /usr/local/sbin/dvrnext-server-update
  as_service 'cd "$1" && if [ -f dvrnext-server.db.antes ]; then rm -f dvrnext-server.db-wal dvrnext-server.db-shm && mv -f dvrnext-server.db.antes dvrnext-server.db; fi' || true
  systemctl daemon-reload
  systemctl start dvrnext-server || true
}

main() {
  [ "$(id -u)" -eq 0 ] || { echo "Rode como root." >&2; exit 1; }
  umask 022
  install -d -o root -g root -m 0755 "$STATE"
  exec 9> "$STATE/trava"
  flock -n 9 || { echo "Outra atualização está em andamento." >&2; exit 1; }
  rm -rf -- /run/dvrnext-server/atualizar "$STATE"/trabalho.*

  local current url name dir expected actual port
  current="$(cat "$APP/VERSAO" 2>/dev/null || true)"
  url="$(get --max-time 60 -o /dev/null -w '%{url_effective}' "$REPO/releases/latest")" || finish falhou "Não foi possível falar com o GitHub."
  NEW="${url##*/}"; NEW="${NEW#v}"
  if ! [[ "$NEW" =~ ^[0-9]{1,4}\.[0-9]{1,4}\.[0-9]{1,4}$ ]]; then NEW=""; finish falhou "Nenhuma versão publicada foi encontrada."; fi
  if [ "$NEW" = "$current" ] || { [ -n "$current" ] && [ "$(printf '%s\n%s\n' "$NEW" "$current" | sort -V | tail -n 1)" = "$current" ]; }; then
    NEW="$current"; finish ok "O servidor já está na versão mais nova."
  fi

  WORK="$(mktemp -d "$STATE/trabalho.XXXXXX")"
  trap 'rm -rf "$WORK"' EXIT
  name="DvrNext-Server-$NEW-linux-x64"
  dir="$REPO/releases/download/${url##*/}"
  get --max-time 60 --max-filesize 4096 -o "$WORK/soma" "$dir/$name.tar.gz.sha256" || finish falhou "O pacote do servidor desta versão não foi publicado."
  get --max-time 3600 --max-filesize 1073741824 -o "$WORK/pacote.tar.gz" "$dir/$name.tar.gz" || finish falhou "O download da versão nova parou no meio."
  expected="$(awk 'NR==1 {print tolower($1)}' "$WORK/soma")"
  actual="$(sha256sum "$WORK/pacote.tar.gz" | awk '{print $1}')"
  if ! [[ "$expected" =~ ^[0-9a-f]{64}$ ]] || [ "$expected" != "$actual" ]; then finish falhou "O pacote baixado não confere com o publicado. Nada foi instalado."; fi
  tar --no-same-owner -xzf "$WORK/pacote.tar.gz" -C "$WORK" || finish falhou "O pacote da versão nova está com defeito. Nada foi instalado."
  [ -f "$WORK/$name/install.sh" ] && [ -f "$WORK/$name/app/dvrnext-server" ] || finish falhou "O pacote da versão nova está incompleto. Nada foi instalado."

  cp -a "$APP" "$WORK/anterior" || finish falhou "Falta espaço para guardar a versão atual. Nada foi instalado."
  for unit in $UNITS; do if [ -f "/etc/systemd/system/$unit" ]; then cp "/etc/systemd/system/$unit" "$WORK/$unit"; fi; done
  cp /usr/local/sbin/dvrnext-server-update "$WORK/dvrnext-server-update"
  systemctl stop dvrnext-server
  if ! as_service 'cd "$1" && rm -rf dvrnext-server.db.antes && { [ ! -f dvrnext-server.db ] || cp dvrnext-server.db dvrnext-server.db.antes; }'; then
    systemctl start dvrnext-server || true
    finish falhou "Não foi possível guardar o cadastro. Nada foi instalado."
  fi

  if ! bash "$WORK/$name/install.sh"; then rollback; finish falhou "A versão nova não ligou. A anterior voltou."; fi
  port="$(sed -n 's/^PORT=//p' /etc/default/dvrnext-server)"
  for _ in $(seq 1 30); do
    if curl -fsS --max-time 5 "http://127.0.0.1:${port:-8080}/api/estado" 2>/dev/null | grep -qF "\"versao\":\"$NEW\""; then
      as_service 'rm -f "$1/dvrnext-server.db.antes"' || true
      finish ok "Versão instalada."
    fi
    sleep 2
  done
  rollback
  finish falhou "A versão nova não respondeu. A anterior voltou."
}
main "$@"
