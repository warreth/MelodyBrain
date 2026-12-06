#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$SCRIPT_DIR"

find_python() {
  for cand in python3 python "${LOCALAPPDATA:-}/Programs/Python/Python312/python.exe" "${LOCALAPPDATA:-}/Programs/Python/Python311/python.exe"; do
    if [ -n "$cand" ] && command -v "$cand" >/dev/null 2>&1 && "$cand" -c "import sys" >/dev/null 2>&1; then
      echo "$cand"
      return 0
    fi
  done
  return 1
}

mkdir -p dist

if command -v tinygo >/dev/null 2>&1; then
  echo "Building Navidrome plugin with tinygo..."
  tinygo build -target wasip1 -buildmode=c-shared -o plugin.wasm .
else
  echo "Building Navidrome plugin with Go (GOOS=wasip1 GOARCH=wasm)..."
  GOOS=wasip1 GOARCH=wasm go build -buildmode=c-shared -o plugin.wasm .
fi

rm -f dist/melodybrain.ndp

if command -v zip >/dev/null 2>&1; then
  zip -j dist/melodybrain.ndp manifest.json plugin.wasm
else
  PY="$(find_python || true)"
  if [ -z "$PY" ]; then
    echo "Neither zip nor python is available to package dist/melodybrain.ndp" >&2
    exit 1
  fi
  "$PY" - <<'PYEOF'
import zipfile
with zipfile.ZipFile("dist/melodybrain.ndp", "w", compression=zipfile.ZIP_DEFLATED) as zf:
    zf.write("manifest.json", "manifest.json")
    zf.write("plugin.wasm", "plugin.wasm")
PYEOF
fi

echo "Built plugins/navidrome/dist/melodybrain.ndp"
ls -lh dist/melodybrain.ndp plugin.wasm
