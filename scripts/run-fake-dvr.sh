#!/usr/bin/env bash
# Sobe SeedDemo + FakeDvr (protocolo legado + RTSP com imagens sintéticas suaves) + DvrNext para demonstração local.
# Por padrão simula 6 canais, sendo os canais 3 e 5 sem vídeo, para exercitar a auto-detecção.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DB="${1:-$ROOT/artifacts/demo/fake-dvr.db}"
CONTROL_PORT="${FAKE_DVR_PORT:-37777}"
RTSP_PORT="${FAKE_DVR_RTSP_PORT:-8554}"
CHANNELS="${FAKE_DVR_CHANNELS:-Entrada,Garagem,Pátio,Recepção,Corredor,Depósito}"
FAIL_CHANNELS="${FAKE_DVR_FAIL_CHANNELS:-3,5}"
export DOTNET_ROLL_FORWARD="${DOTNET_ROLL_FORWARD:-Major}"
IFS=',' read -ra _channel_list <<< "$CHANNELS"
CHANNEL_COUNT="${#_channel_list[@]}"

mkdir -p "$(dirname "$DB")"
echo "== Criando banco de demonstração em $DB (porta de controle $CONTROL_PORT, $CHANNEL_COUNT canais) =="
dotnet run --project "$ROOT/tools/SeedDemo/SeedDemo.csproj" -- --local "$DB" "$CONTROL_PORT" "$CHANNEL_COUNT"
echo "== Compilando FakeDvr e DvrNext =="
dotnet build "$ROOT/tools/FakeDvr/FakeDvr.csproj" -c Release --nologo -v q
dotnet build "$ROOT/DvrNext.slnx" -c Release --nologo -v q
echo "== Iniciando FakeDvr (controle $CONTROL_PORT, RTSP $RTSP_PORT, canais sem vídeo: ${FAIL_CHANNELS:-nenhum}) =="
"$ROOT/tools/FakeDvr/bin/Release/net10.0/FakeDvr" --port "$CONTROL_PORT" --rtsp-port "$RTSP_PORT" --channels "$CHANNELS" --fail-channels "$FAIL_CHANNELS" &
DVR_PID=$!
cleanup() {
    kill "$DVR_PID" 2>/dev/null || true
    wait "$DVR_PID" 2>/dev/null || true
}
trap cleanup EXIT INT TERM
sleep 0.5
echo "== Abrindo DvrNext: clique em 'DVR Local (teste)' na barra lateral =="
"$ROOT/src/DvrNext.App/bin/Release/net10.0/DvrNext" --db "$DB" --rtsp-port "$RTSP_PORT" "$@"
