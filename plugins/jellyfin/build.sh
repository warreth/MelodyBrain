#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$SCRIPT_DIR"

# Jellyfin plugin version mapping.
#
# Jellyfin compares plugin versions as strict four part numbers
# (Major.Minor.Build.Revision) and the "beta" suffix of a git tag is not
# part of that number. Reusing one four part version across releases
# makes Jellyfin skip the update, so every release tag maps to a unique,
# strictly increasing four part version. A prerelease maps below its
# stable release (X.Y.Z.0) and above the previous stable release:
#
#   input                plugin version   case
#   v1.0.0-beta9         0.9.0.9          1.0 prerelease line (special case below)
#   v1.0.0-beta.9        0.9.0.9          dotted beta suffix, same result
#   v1.0.0               1.0.0.0          stable
#   v1.2.3-beta9         1.2.2.9          Z > 0: build is Z-1, revision is N
#   v1.2.0-beta9         1.1.9.9          Z = 0 and Y > 0: minor is Y-1, build is 9
#   v2.0.0-beta9         1.9.9.9          Z = 0, Y = 0, X > 1: (X-1).9.9.N
#   v0.1.0-beta9         0.0.9.9          Z = 0 and Y > 0 with X = 0
#   0.2.0.0              0.2.0.0          explicit four part input passes through
#
# The 1.0 line is the special case X = 1, Y = 0, Z = 0 and uses 0.9.0.N,
# so v1.0.0-beta9 ships as plugin version 0.9.0.9, below the stable
# 1.0.0.0. A prerelease of 0.0.0 has no version space below 0.0.0.0 and
# is rejected. The beta number N only needs to grow within its line:
# higher components stay fixed, so 0.9.0.10 still sorts below 1.0.0.0
# and above 0.9.0.9.
#
# Usage:
#   ./build.sh v1.0.0-beta9                  tag input, version derived by the mapping
#   ./build.sh 1.0.0-beta9                   same, without the leading v
#   ./build.sh 0.9.0.9 v1.0.0-beta9          legacy explicit four part version plus tag
#   ./build.sh                               local dev build (0.2.0.0, tag v0.2.0)
#   ./build.sh --print-assembly-version TAG  print the mapped version and exit
#
# The zip file name keeps the exact git tag
# (melodybrain-jellyfin-1.0.0-beta9.zip for v1.0.0-beta9); only the
# plugin version inside the zip and in meta.json uses the mapping.

assembly_version_for_input() {
  local raw="$1"
  local core="${raw#v}"
  if [[ "$core" =~ ^([0-9]+)\.([0-9]+)\.([0-9]+)-beta\.?([0-9]+)$ ]]; then
    local x="${BASH_REMATCH[1]}" y="${BASH_REMATCH[2]}" z="${BASH_REMATCH[3]}" n="${BASH_REMATCH[4]}"
    if (( n < 1 )); then
      echo "Invalid beta number in version '${raw}': must be >= 1" >&2
      return 1
    fi
    if (( z > 0 )); then
      echo "${x}.${y}.$((z - 1)).${n}"
    elif (( y > 0 )); then
      echo "${x}.$((y - 1)).9.${n}"
    elif (( x > 1 )); then
      echo "$((x - 1)).9.9.${n}"
    elif (( x == 1 )); then
      echo "0.9.0.${n}"
    else
      echo "No four part plugin version exists below 0.0.0.0 for prerelease '${raw}'" >&2
      return 1
    fi
  elif [[ "$core" =~ ^([0-9]+)\.([0-9]+)\.([0-9]+)$ ]]; then
    echo "${BASH_REMATCH[1]}.${BASH_REMATCH[2]}.${BASH_REMATCH[3]}.0"
  elif [[ "$core" =~ ^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
    echo "$core"
  else
    echo "Invalid version or tag '${raw}' (want vX.Y.Z, vX.Y.Z-betaN, or an explicit four part version)" >&2
    return 1
  fi
}

if [[ "${1:-}" == "--print-assembly-version" ]]; then
  if [[ -z "${2:-}" ]]; then
    echo "Usage: build.sh --print-assembly-version <tag>" >&2
    exit 1
  fi
  assembly_version_for_input "$2"
  exit $?
fi

RAW_VER="${1:-0.2.0.0}"
if [[ -n "${2:-}" && "$RAW_VER" =~ ^v?[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
  # Legacy form: explicit four part version plus release tag.
  ASSEMBLY_VER="${RAW_VER#v}"
  RELEASE_TAG="$2"
else
  ASSEMBLY_VER="$(assembly_version_for_input "$RAW_VER")" || exit 1
  if [[ -n "${2:-}" ]]; then
    RELEASE_TAG="$2"
  elif [[ "$RAW_VER" == v* ]]; then
    RELEASE_TAG="$RAW_VER"
  elif [[ "$RAW_VER" =~ ^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
    RELEASE_TAG="v${RAW_VER%.0}"
  else
    RELEASE_TAG="v$RAW_VER"
  fi
fi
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

# Jellyfin supplies every runtime dependency. Ship just the plugin assembly
# and meta.json, not publish sidecars that could drift from the host. The
# icon is an embedded resource in the assembly (Plugin.GetThumbImage), so
# the loose png is not part of the package.
find "$PKG_DIR" -maxdepth 1 -type f \
  ! -name 'MelodyBrain.JellyfinPlugin.dll' \
  -delete

cat > "$PKG_DIR/meta.json" <<EOF
{
  "guid": "e6f4a8d2-5b1c-4f2d-9e1a-7c3b8f2014d9",
  "name": "MelodyBrain",
  "description": "Connects Jellyfin to your local MelodyBrain Hub API without polling or triggering library scans.",
  "overview": "Credential-free local discovery, event tracking, and playlist actions for MelodyBrain.",
  "owner": "warreth",
  "category": "General",
  "version": "${ASSEMBLY_VER}",
  "targetAbi": "12.0.0.0"
}
EOF

PY="$(find_python || true)"

# Package with a fixed zip timestamp and sorted entries so the zip bytes
# do not change with file modification times. Fall back to the zip
# command when python is unavailable.
if [ -n "$PY" ]; then
  "$PY" - <<PYEOF
import os, zipfile
pkg_dir = "dist/package"
names = []
for root, _, files in os.walk(pkg_dir):
    for fn in files:
        full = os.path.join(root, fn)
        names.append((os.path.relpath(full, pkg_dir), full))
with zipfile.ZipFile("dist/${ZIP_NAME}", "w", compression=zipfile.ZIP_DEFLATED) as zf:
    for arcname, full in sorted(names):
        info = zipfile.ZipInfo(arcname, date_time=(1980, 1, 1, 0, 0, 0))
        info.compress_type = zipfile.ZIP_DEFLATED
        info.external_attr = 0o644 << 16
        with open(full, "rb") as fh:
            zf.writestr(info, fh.read())
PYEOF
elif command -v zip >/dev/null 2>&1; then
  (cd "$PKG_DIR" && zip -r "../$ZIP_NAME" .)
else
  echo "Neither python3 nor zip is available to package dist/$ZIP_NAME" >&2
  exit 1
fi

if [ -z "$PY" ]; then
  echo "python3 is required to generate dist/manifest.json (update-manifest.py)" >&2
  exit 1
fi

# The dist manifest gets the new entry on top of the versions list from
# the source manifest. update-manifest.py is the single implementation
# shared with the release workflow, which rewrites both repository
# manifest copies from the actual built zip in CI.
cp "$SCRIPT_DIR/manifest.json" "$SCRIPT_DIR/dist/manifest.json"
"$PY" "$SCRIPT_DIR/update-manifest.py" \
  --zip "$ZIP_PATH" \
  --tag "$RELEASE_TAG" \
  --version "$ASSEMBLY_VER" \
  --manifest "$SCRIPT_DIR/dist/manifest.json"

CHECKSUM="$($PY -c "import hashlib; print(hashlib.md5(open('dist/${ZIP_NAME}','rb').read()).hexdigest())")"
echo "Built dist/$ZIP_NAME (md5: $CHECKSUM)"
