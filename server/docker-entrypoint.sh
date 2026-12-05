#!/bin/sh
# Prepare the local state folders and drop privileges before starting the API.
# Root is used only for mkdir/chown; the app itself always runs as PUID:PGID.
set -eu

APP_UID="${PUID:-1000}"
APP_GID="${PGID:-1000}"
DATA_DIR="${MELODYBRAIN_DATA_DIR:-/app/data}"
MODELS_DIR="${MELODYBRAIN_MODELS_DIR:-/app/models}"
APP_DLL="${MELODYBRAIN_APP_DLL:-/app/MelodyBrain.Api.dll}"
export HOME="${HOME:-$DATA_DIR}"

if [ "$(id -u)" = "0" ]; then
    mkdir -p "$DATA_DIR" "$MODELS_DIR"

    for dir in "$DATA_DIR" "$MODELS_DIR"; do
        owner="$(stat -c '%u:%g' "$dir" 2>/dev/null || true)"
        writable=0
        if gosu "$APP_UID:$APP_GID" test -w "$dir" 2>/dev/null; then
            writable=1
        fi
        if [ "$owner" != "$APP_UID:$APP_GID" ] || [ "$writable" != "1" ]; then
            if ! chown -R "$APP_UID:$APP_GID" "$dir"; then
                echo "melodybrain: cannot give $dir to $APP_UID:$APP_GID." >&2
                echo "melodybrain: fix the host folder ownership or set PUID and PGID to its owner." >&2
                exit 1
            fi
        fi
    done

    exec gosu "$APP_UID:$APP_GID" dotnet "$APP_DLL" "$@"
fi

exec dotnet "$APP_DLL" "$@"
