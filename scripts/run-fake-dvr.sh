#!/usr/bin/env bash
# Sobe SeedDemo + FakeDvr (protocolo legado + RTSP com imagens aleatórias) + DvrNext para demonstração local.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DB="${1:-$ROOT/artifacts/demo/fake-dvr.db}"
CONTROL_PORT="${FAKE_DVR_PORT:-37777}"
RTSP_PORT="${FAKE_DVR_RTSP_PORT:-8554}"
export DOTNET_ROLL_FORWARD="${DOTNET_ROLL_FORWARD:-Major}"

mkdir -p "$(dirname "$DB")"
echo "== Criando banco de demonstração em $DB (porta de controle $CONTROL_PORT) =="
dotnet run --project "$ROOT/tools/SeedDemo/SeedDemo.csproj" -- --local "$DB" "$CONTROL_PORT"
echo "== Compilando FakeDvr e DvrNext =="
dotnet build "$ROOT/tools/FakeDvr/FakeDvr.csproj" -c Release --nologo -v q
dotnet build "$ROOT/DvrNext.slnx" -c Release --nologo -v q
echo "== Iniciando FakeDvr (controle $CONTROL_PORT, RTSP $RTSP_PORT) =="
"$ROOT/tools/FakeDvr/bin/Release/net10.0/FakeDvr" --port "$CONTROL_PORT" --rtsp-port "$RTSP_PORT" &
DVR_PID=$!
cleanup() {
    kill "$DVR_PID" 2>/dev/null || true
    wait "$DVR_PID" 2>/dev/null || true
}
trap cleanup EXIT INT TERM
sleep 0.5
echo "== Abrindo DvrNext: clique em 'DVR Local (teste)' na barra lateral =="
"$ROOT/src/DvrNext.App/bin/Release/net10.0/DvrNext" --db "$DB" --rtsp-port "$RTSP_PORT" "$@"
