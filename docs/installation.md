# Installation

MelodyBrain runs in one container. It needs a Jellyfin or Navidrome server for the library and can use MelodyBridge for downloads. Everything else stays local.

## Before you start

- Docker with the Compose plugin.
- A Jellyfin or Navidrome server reachable from the container.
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

Open <http://localhost:8080>. A fresh install starts without a model. Open Settings, Model and press Find model. The manager downloads the Lite beta bundle and installs it without a restart. After that, add your Jellyfin or Navidrome server in Settings, Connections and run Sync library.

The compose file tags the image as `:latest`. Change it to `:beta` if you want the beta channel. The exact version tags, such as `0.1.0-beta.1`, are also published.

## Full stack

The full stack adds MelodyBridge for downloads and FlareSolverr for the Lucida plugin:

```bash
mkdir melodybrain && cd melodybrain
wget https://brain.melodybridge.app/compose-stack.yml
docker compose -f compose-stack.yml up -d
```

Open MelodyBrain on <http://localhost:8080> and MelodyBridge on
<http://localhost:3333>. The stack sets a local API key for both containers and
points MelodyBrain at `http://melodybridge:3333`, so the downloader works
without pasting a key. Change `MELODYBRIDGE_API_KEY` in the compose file before
you expose either port. The stack also sets
`MELODYBRIDGE_API_ALLOW_CREDENTIAL_EXPORT=true`, so Import from MelodyBridge can
copy the shared media connection.

Point `./melodybridge/data/music` at the folder Jellyfin or Navidrome reads. The container sees that folder as `/music`. MelodyBridge fixes ownership of its own data folders on start.

## Timezone

Set `TZ` in the compose file or in a local `.env` file:

```bash
TZ=Europe/Brussels
```

Any IANA zone works. The scheduler, Daily Mix times and the time-of-day reranker use it. UTC is the fallback. The runtime image includes `tzdata`, so .NET reads the zone correctly on Debian slim.

## Music server

Jellyfin: enter the server URL, an API key and optionally a user id. The user id is used for playlists and favorites. A normal API key is enough for library reads.

Navidrome: enter the server URL, a username and password. MelodyBrain uses the OpenSubsonic API read only.

From inside Docker, use a hostname the container can resolve. A Jellyfin on the same host is reachable through `host.docker.internal` in the full stack, or through the host IP in the standalone file. A Jellyfin in another container should share a Docker network with MelodyBrain.

## MelodyBridge

MelodyBridge owns downloads, the `Downloads` playlist, the managed Jellyfin library and cleanup. MelodyBrain only asks it for tracks.

1. Create an API key in MelodyBridge Advanced, API access.
2. In MelodyBrain Settings, Connections, choose MelodyBridge.
3. Use `http://melodybridge:3333` in the full stack, or the host address when MelodyBridge runs elsewhere.
4. Paste the key and press Test connection.

Optional: turn on Send connection to MelodyBridge to copy the MelodyBrain media connection the other way. Leave Replace existing off unless you want to overwrite the bridge default.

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
