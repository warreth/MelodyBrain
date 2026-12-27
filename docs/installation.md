# Installation

MelodyBrain runs in one container as a credential-free local discovery Hub (`/api/v1/*`). Thin Jellyfin and Navidrome plugins push library items and playback events directly to MelodyBrain, while MelodyBridge handles optional downloads. Everything stays local.

## Before you start

- Docker with the Compose plugin.
- About 1 GB of free disk for the Lite model, or more for Deep.
- A free port. The compose files use `8080` for MelodyBrain and `3333` for MelodyBridge.

## Quick start (full stack)

The full stack includes MelodyBrain, MelodyBridge (for automatic recommendation downloads and cleanup), and FlareSolverr:

```bash
mkdir melodybrain && cd melodybrain
wget https://brain.melodybridge.app/compose-stack.yml
docker compose -f compose-stack.yml up -d
```

Open MelodyBrain on <http://localhost:8080> and MelodyBridge on <http://localhost:3333>. They communicate over the local Docker network with zero API keys (`http://melodybridge:3333`). Point `./melodybridge/data/music` at your media server's music folder.

## Standalone

If you do not need automatic downloads (or already run MelodyBridge):

```bash
mkdir melodybrain && cd melodybrain
wget https://brain.melodybridge.app/compose.yml
docker compose up -d
```

Open <http://localhost:8080> and follow the Setup guide to install Lite 1M, copy your Hub URL into your Jellyfin or Navidrome plugin, and run the first sync.

Use `:latest` for stable releases or `:beta` for beta builds. Set `PUID`, `PGID`, and `TZ` (for example `Europe/Brussels`) in `.env` if needed.

## Music server plugins

MelodyBrain never stores Jellyfin or Navidrome passwords or API keys.

1. Open Settings, Plugins & Hub API (or Setup guide Step 2) and click Copy Hub URL.
2. Paste that URL into the MelodyBrain plugin settings inside Jellyfin or Navidrome.
3. Run an initial library and playlist sync from the plugin.

### Supported client apps

- **Finamp (Desktop and Mobile)**: Works out of the box with the Jellyfin plugin. Radio modes (`Similar`, `Continuous`, and `Album Mix`) connect through InstantMix, Similar Albums, and AudioMuse compatibility endpoints. Chained `Continuous` calls stay separate from home-screen mix refreshes, and both Smart Queue and Live Smart Shuffle pause automatically while a client runs its own radio mode.
- **Jellyfin Web and Desktop**: Works out of the box for `InstantMix`, `More Like This`, live Smart Queue, and live Smart Shuffle.
- **Symfonium, Feishin, and Tempus**: Work out of the box via Navidrome's `melodybrain.ndp` OpenSubsonic plugin (`sonicSimilarity` and `getSimilarSongs2`). Symfonium also works through Jellyfin InstantMix and AudioMuse.
- **Other apps that disallow AudioMuse connections**: Any third-party Subsonic, Jellyfin, DLNA, or MPD player that blocks AudioMuse or does not support remote queue commands works through the MelodyBrain web UI. Open Explore or Song Radio in MelodyBrain to add songs and queue downloads, or create Discover Weekly, Daily Mixes, Extended, Running BPM, and Smart Shuffle playlists directly in MelodyBrain and sync them to your server.

## MelodyBridge

MelodyBrain owns discovery and automatically probes common local URLs on startup (including `http://melodybridge:3333` in the full stack and `http://host.docker.internal:3333` via `extra_hosts`). MelodyBridge owns downloads, the `Downloads` playlist, and retention cleanup. MelodyBrain only sends track requests to `POST /api/v1/tracks/request`.

1. Open the 4-step Setup guide (Step 3) or Settings, MelodyBridge to confirm the detected URL.
2. If auto-detection did not find your instance, enter its LAN address, click Test connection, and save. No API key is needed.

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
