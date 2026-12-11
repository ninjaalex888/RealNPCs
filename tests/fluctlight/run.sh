#!/usr/bin/env bash
# Runs every FluctlightDB-memory test: the bridge's (Python, real FluctlightDB brain), the C# unit tests, and the C# tests against
# a real running bridge. Needs: python3 with  pip install fluctlightdb fluctlightdb-native , and the .NET SDK (8 or newer).
#   PYTHON=/path/to/python bash tests/fluctlight/run.sh
set -euo pipefail
cd "$(dirname "$0")/../.."
PY="${PYTHON:-python3}"

echo "== bridge tests (Python) =="
"$PY" -m unittest discover -s tests/fluctlight -v

echo "== C# tests, against a real bridge =="
BRAIN="$(mktemp -d)"
LOG="$(mktemp)"
"$PY" fluctlight/fluctlight_bridge.py --port 0 --data "$BRAIN" > "$LOG" 2>&1 &
BRIDGE=$!
trap 'kill $BRIDGE 2>/dev/null || true; rm -rf "$BRAIN" "$LOG"' EXIT
for _ in $(seq 1 100); do grep -q "listening on" "$LOG" && break; sleep 0.1; done
URL="$(grep -o 'http://127.0.0.1:[0-9]*' "$LOG" | head -1)"
[ -n "$URL" ] || { echo "the bridge didn't start:"; cat "$LOG"; exit 1; }
echo "bridge at $URL"
FLUCT_BRIDGE_URL="$URL" dotnet run -c Release --project tests/fluctlight/FluctlightTests
