#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$SCRIPT_DIR"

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
elif command -v python3 >/dev/null 2>&1; then
  python3 - <<'PY'
import zipfile
with zipfile.ZipFile("dist/melodybrain.ndp", "w", compression=zipfile.ZIP_DEFLATED) as zf:
    zf.write("manifest.json", "manifest.json")
    zf.write("plugin.wasm", "plugin.wasm")
PY
elif command -v python >/dev/null 2>&1; then
  python - <<'PY'
import zipfile
with zipfile.ZipFile("dist/melodybrain.ndp", "w", compression=zipfile.ZIP_DEFLATED) as zf:
    zf.write("manifest.json", "manifest.json")
    zf.write("plugin.wasm", "plugin.wasm")
PY
else
  echo "Neither zip nor python is available to package dist/melodybrain.ndp" >&2
  exit 1
fi

echo "Built plugins/navidrome/dist/melodybrain.ndp"
ls -lh dist/melodybrain.ndp plugin.wasm
