#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")/.."
STARTUP_TIMEOUT_SECONDS="${STARTUP_TIMEOUT_SECONDS:-240}"
[[ "$STARTUP_TIMEOUT_SECONDS" =~ ^[1-9][0-9]*$ ]] || { echo "STARTUP_TIMEOUT_SECONDS must be positive" >&2; exit 2; }
trap 'echo "Pornirea clusterului a eșuat." >&2; docker compose ps >&2' ERR

echo "=== [PAD Lab 3] Pornire simultană a întregului cluster distribuit ==="
timeout --foreground "${STARTUP_TIMEOUT_SECONDS}s" docker compose up -d --build

echo "=== Așteptare inițializare Gateway (:8000) ==="
deadline=$((SECONDS + STARTUP_TIMEOUT_SECONDS))
until curl --connect-timeout 1 --max-time 3 -sf http://localhost:8000/health >/dev/null 2>&1; do
  if (( SECONDS >= deadline )); then echo "Gateway indisponibil după timeout." >&2; exit 1; fi
  sleep 1
done

echo "=== Așteptare înregistrare și Health Check în Consul (:8500) pentru cele 3 noduri API ==="
while (( SECONDS < deadline )); do
  passing=$(curl --connect-timeout 1 --max-time 3 -sf "http://localhost:8500/v1/health/service/warehouse-node?passing=true" |
    python3 -c 'import json,sys; print(len({e["Service"]["ID"] for e in json.load(sys.stdin)}))' 2>/dev/null || echo 0)
  if [ "${passing}" -ge 3 ]; then
    break
  fi
  sleep 1
done
if [ "${passing:-0}" -lt 3 ]; then
  echo "Consul nu confirmă trei API-uri sănătoase; clusterul nu este pregătit." >&2
  exit 1
fi

echo ""
echo "Clusterul este activ:"
echo "  - API Gateway (Ocelot):      http://localhost:8000"
echo "  - Consul Service Discovery:  http://localhost:8500"
echo "  - Mongo Express UI Shard 0:  http://localhost:8081"
echo "  - Mongo Express UI Shard 1:  http://localhost:8082"
echo "  - Mongo Express UI Shard 2:  http://localhost:8083"
