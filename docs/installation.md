# Installation

MelodyBrain runs in one container as a credential-free local discovery Hub (`/api/v1/*`). Thin Jellyfin and Navidrome plugins push library items and playback events directly to MelodyBrain, while MelodyBridge handles optional downloads. Everything stays local.

## Before you start

- Docker with the Compose plugin.
- About 1 GB of free disk for the Lite model, or more for Deep.
- A free port. The compose files use `8080` for MelodyBrain and `3333` for MelodyBridge.

## Standalone

Download the compose file and start it. The entrypoint creates the data and
model folders and gives them to `PUID:PGID`, 1000 by default. No manual
`mkdir` or `chown` is needed.

```bash
mkdir melodybrain && cd melodybrain
wget https://brain.melodybridge.app/compose.yml
docker compose up -d
```

Set `PUID` and `PGID` in a `.env` file when your host user has different ids.

Open <http://localhost:8080>. A fresh install opens the first-install Setup guide automatically. Install the Lite 1M bundle, copy your local Hub URL into your Jellyfin or Navidrome plugin, and test optional MelodyBridge connectivity.

The compose file tags the image as `:latest`. Change it to `:beta` if you want the beta channel. The exact version tags, such as `0.1.0-beta.1`, are also published.

## Full stack

The full stack adds MelodyBridge for downloads and FlareSolverr for the Lucida plugin:

```bash
mkdir melodybrain && cd melodybrain
wget https://brain.melodybridge.app/compose-stack.yml
docker compose -f compose-stack.yml up -d
```

Open MelodyBrain on <http://localhost:8080> and MelodyBridge on
<http://localhost:3333>. Both containers run without API keys on the shared
local Docker network, and MelodyBrain is pre-wired to reach
`http://melodybridge:3333`.

Point `./melodybridge/data/music` at the folder Jellyfin or Navidrome reads. The container sees that folder as `/music`. MelodyBridge fixes ownership of its own data folders on start.

## Timezone

Set `TZ` in the compose file or in a local `.env` file:

```bash
TZ=Europe/Brussels
```

Any IANA zone works. The scheduler, Daily Mix times and the time-of-day reranker use it. UTC is the fallback. The runtime image includes `tzdata`, so .NET reads the zone correctly on Debian slim.

## Music server plugins

MelodyBrain never stores Jellyfin or Navidrome passwords or API keys.

1. Open Settings, Plugins & Hub API (or Setup guide Step 2) and click Copy Hub URL.
2. Paste that URL into the MelodyBrain plugin settings inside Jellyfin or Navidrome.
3. Run an initial library and playlist sync from the plugin.

## MelodyBridge

MelodyBridge owns downloads, the `Downloads` playlist, and retention cleanup. MelodyBrain only sends track requests to `POST /api/v1/tracks/request`.

1. In MelodyBrain Settings, MelodyBridge, confirm the URL is `http://melodybridge:3333` in the full stack (or your LAN address).
2. Click Test connection and save. No API key is needed.

## Reverse proxy

Both compose files bind to `127.0.0.1` only. To reach MelodyBrain from another machine, put Caddy, nginx or Traefik in front of it and add TLS. Keep the upstream on the Docker network and do not expose port `8080` directly.

## Updates

Pull the image and restart:

```bash
docker compose pull
docker compose up -d
```

The database schema is created on start and is safe to keep. Models live in `./models` and survive image updates. Install a newer bundle from the web UI when one is available.

## Backups

Stop the containers and copy `./data` and `./models`. In the full stack, copy `./melodybridge/data` too. There is no external database and no cloud state.

## Uninstall

Stop the containers and remove the folder:

```bash
docker compose down
cd ..
rm -rf melodybrain
```

This deletes the database, the model and any MelodyBridge data in that folder. Move the folder somewhere else first if you want to keep it.
