#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$SCRIPT_DIR"

RAW_VER="${1:-0.2.0.0}"
VER_CORE="${RAW_VER#v}"
VER_CORE="${VER_CORE%%-*}"
if [[ "$VER_CORE" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
  ASSEMBLY_VER="${VER_CORE}.0"
elif [[ "$VER_CORE" =~ ^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
  ASSEMBLY_VER="$VER_CORE"
else
  echo "Invalid numeric version '${RAW_VER}'" >&2
  exit 1
fi

DEFAULT_TAG="v${RAW_VER#v}"
if [[ "$RAW_VER" =~ ^[0-9]+\.[0-9]+\.[0-9]+\.0$ ]]; then
  DEFAULT_TAG="v${RAW_VER%.0}"
fi
RELEASE_TAG="${2:-$DEFAULT_TAG}"
ZIP_VER="${RELEASE_TAG#v}"

OUT_DIR="$SCRIPT_DIR/dist"
PKG_DIR="$OUT_DIR/package"
ZIP_NAME="melodybrain-jellyfin-${ZIP_VER}.zip"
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

rm -rf "$PKG_DIR" "$OUT_DIR"/melodybrain-jellyfin-*.zip "$OUT_DIR/manifest.json"
mkdir -p "$PKG_DIR"

dotnet publish src/MelodyBrain.JellyfinPlugin/MelodyBrain.JellyfinPlugin.csproj \
  --configuration Release \
  -p:Version="$ASSEMBLY_VER" \
  -p:AssemblyVersion="$ASSEMBLY_VER" \
  -p:FileVersion="$ASSEMBLY_VER" \
  --output "$PKG_DIR"

for bad in "$PKG_DIR"/MediaBrowser.*.dll "$PKG_DIR"/Jellyfin.*.dll "$PKG_DIR"/Microsoft.Extensions.*.dll; do
  if [ -e "$bad" ]; then
    echo "ERROR: Jellyfin host DLL leaked into package output: $bad" >&2
    exit 1
  fi
done

# Jellyfin supplies every runtime dependency. Ship just the plugin assembly,
# icon, and manifest, not publish sidecars that could drift from the host.
find "$PKG_DIR" -maxdepth 1 -type f \
  ! -name 'MelodyBrain.JellyfinPlugin.dll' \
  ! -name 'meta.json' \
  ! -name 'melodybrain-icon.png' \
  -delete

cp "$SCRIPT_DIR/assets/melodybrain-icon.png" "$PKG_DIR/melodybrain-icon.png"

cat > "$PKG_DIR/meta.json" <<EOF
{
  "guid": "e6f4a8d2-5b1c-4f2d-9e1a-7c3b8f2014d9",
  "name": "MelodyBrain",
  "description": "Connects Jellyfin to your local MelodyBrain Hub API without polling or triggering library scans.",
  "overview": "Credential-free local discovery, event tracking, and playlist actions for MelodyBrain.",
  "owner": "warreth",
  "category": "General",
  "imagePath": "melodybrain-icon.png",
  "version": "${ASSEMBLY_VER}",
  "targetAbi": "12.0.0.0"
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

TIMESTAMP="$(date -u +"%Y-%m-%dT%H:%M:%SZ")"
SOURCE_URL="https://github.com/warreth/MelodyBrain/releases/download/${RELEASE_TAG}/${ZIP_NAME}"

if command -v jq >/dev/null 2>&1; then
  jq \
    --arg ver "${ASSEMBLY_VER}" \
    --arg sum "$CHECKSUM" \
    --arg url "$SOURCE_URL" \
    --arg ts "$TIMESTAMP" \
    '.[0].versions[0].version = $ver | .[0].versions[0].checksum = $sum | .[0].versions[0].sourceUrl = $url | .[0].versions[0].timestamp = $ts' \
    manifest.json > dist/manifest.json
elif [ -n "$PY" ]; then
  "$PY" - <<PYEOF
import json
data = json.load(open("manifest.json", encoding="utf-8"))
data[0]["versions"][0]["version"] = "${ASSEMBLY_VER}"
data[0]["versions"][0]["checksum"] = "${CHECKSUM}"
data[0]["versions"][0]["sourceUrl"] = "${SOURCE_URL}"
data[0]["versions"][0]["timestamp"] = "${TIMESTAMP}"
open("dist/manifest.json", "w", encoding="utf-8").write(json.dumps(data, indent=2) + "\n")
PYEOF
fi

echo "Built dist/$ZIP_NAME (md5: $CHECKSUM)"
