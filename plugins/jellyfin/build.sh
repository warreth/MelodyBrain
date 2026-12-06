#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$SCRIPT_DIR"

VERSION="${1:-0.1.0}"
OUT_DIR="$SCRIPT_DIR/dist"
PKG_DIR="$OUT_DIR/package"
ZIP_NAME="melodybrain-jellyfin-${VERSION}.zip"
ZIP_PATH="$OUT_DIR/$ZIP_NAME"

find_python() {
  for cand in python3 python "${LOCALAPPDATA:-}/Programs/Python/Python312/python.exe" "${LOCALAPPDATA:-}/Programs/Python/Python311/python.exe"; do
    if command -v "$cand" >/dev/null 2>&1 && "$cand" -c "import sys" >/dev/null 2>&1; then
      echo "$cand"
      return 0
    fi
  done
  return 1
}

rm -rf "$PKG_DIR" "$ZIP_PATH"
mkdir -p "$PKG_DIR"

dotnet publish src/MelodyBrain.JellyfinPlugin/MelodyBrain.JellyfinPlugin.csproj \
  --configuration Release \
  --output "$PKG_DIR"

cat > "$PKG_DIR/meta.json" <<EOF
{
  "guid": "e6f4a8d2-5b1c-4f2d-9e1a-7c3b8f2014d9",
  "name": "MelodyBrain",
  "description": "Connects Jellyfin to your local MelodyBrain Hub API without polling or triggering library scans.",
  "overview": "Credential-free local discovery, event tracking, and playlist actions for MelodyBrain.",
  "owner": "warreth",
  "category": "General",
  "version": "${VERSION}.0",
  "targetAbi": "10.10.0.0"
}
EOF

PY="$(find_python || true)"

if command -v zip >/dev/null 2>&1; then
  (cd "$PKG_DIR" && zip -r "../$ZIP_NAME" .)
elif [ -n "$PY" ]; then
  "$PY" - <<PYEOF
import os, zipfile
pkg_dir = "dist/package"
with zipfile.ZipFile("dist/${ZIP_NAME}", "w", compression=zipfile.ZIP_DEFLATED) as zf:
    for root, _, files in os.walk(pkg_dir):
        for fn in files:
            full = os.path.join(root, fn)
            zf.write(full, os.path.relpath(full, pkg_dir))
PYEOF
else
  echo "Neither zip nor python is available to package dist/$ZIP_NAME" >&2
  exit 1
fi

if command -v md5sum >/dev/null 2>&1; then
  CHECKSUM="$(md5sum "dist/$ZIP_NAME" | awk '{print $1}')"
elif [ -n "$PY" ]; then
  CHECKSUM="$("$PY" -c "import hashlib; print(hashlib.md5(open('dist/${ZIP_NAME}','rb').read()).hexdigest())")"
else
  echo "Neither md5sum nor python is available to compute checksum" >&2
  exit 1
fi

if command -v jq >/dev/null 2>&1; then
  jq \
    --arg ver "${VERSION}.0" \
    --arg sum "$CHECKSUM" \
    --arg url "https://github.com/warreth/MelodyBrain/releases/download/v${VERSION}/${ZIP_NAME}" \
    '.[0].versions[0].version = $ver | .[0].versions[0].checksum = $sum | .[0].versions[0].sourceUrl = $url' \
    manifest.json > dist/manifest.json
elif [ -n "$PY" ]; then
  "$PY" - <<PYEOF
import json
data = json.load(open("manifest.json", encoding="utf-8"))
data[0]["versions"][0]["version"] = "${VERSION}.0"
data[0]["versions"][0]["checksum"] = "${CHECKSUM}"
data[0]["versions"][0]["sourceUrl"] = "https://github.com/warreth/MelodyBrain/releases/download/v${VERSION}/${ZIP_NAME}"
open("dist/manifest.json", "w", encoding="utf-8").write(json.dumps(data, indent=2) + "\n")
PYEOF
fi

echo "Built dist/$ZIP_NAME (md5: $CHECKSUM)"
