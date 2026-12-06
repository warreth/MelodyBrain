#!/usr/bin/env bash
# Launch the real live full-stack E2E from the MelodyBrain checkout.
# The harness lives in MelodyBridge because it owns the downloads and the
# managed Jellyfin library; this script only finds both checkouts.
set -Eeuo pipefail

BRAIN_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BRIDGE_ROOT="${MELODYBRIDGE_ROOT:-}"

if [[ -z "$BRIDGE_ROOT" ]]; then
  for candidate in "$BRAIN_ROOT/../melodybridge" "$BRAIN_ROOT/../MelodyBridge"; do
    if [[ -x "$candidate/scripts/run-live-e2e.sh" ]]; then
      BRIDGE_ROOT="$candidate"
      break
    fi
  done
fi

if [[ -z "$BRIDGE_ROOT" || ! -x "$BRIDGE_ROOT/scripts/run-live-e2e.sh" ]]; then
  echo "Could not find the MelodyBridge checkout next to MelodyBrain." >&2
  echo "Run with MELODYBRIDGE_ROOT=/path/to/melodybridge." >&2
  exit 2
fi

exec "$BRIDGE_ROOT/scripts/run-live-e2e.sh" --brain-root "$BRAIN_ROOT" "$@"
