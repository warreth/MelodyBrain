# Installation

MelodyBrain runs as two containers: the discovery API and MelodyBridge for
downloads. You need Docker and a music server. The first model is installed from
the web UI, so there is no model file to download by hand.

## 1. Start the stack

```bash
docker compose up -d
```

The compose file starts both services. MelodyBrain listens on
<http://localhost:8080> and MelodyBridge on <http://localhost:3333>. Both bind to
127.0.0.1 by default. If you expose them, put them behind a reverse proxy with
authentication and TLS. MelodyBrain has no user accounts of its own.

## 2. Install a model

Open <http://localhost:8080>, go to Settings, Model and pick Lite or Deep.
Press `Find model`, then `Install model`. The manager downloads the bundle from
Hugging Face, verifies its checksum, unpacks it and hot-swaps it without a
restart.

The public dataset currently carries the Lite beta bundle, so the model manager
starts on the beta channel. Deep uses the same manager when its manifest is
published. Switch to stable after a stable manifest exists.

Lite is about 255 MB compressed and needs about 421 MB of API memory. Deep is
about 2.6 GB and needs about 4 GB. Models and settings live in Docker volumes by
default. To use host folders instead, create `./data` and `./models`, make them
writable by uid 1654, and replace the volume lines in the compose file with bind
mounts:

```bash
mkdir -p data models
sudo chown -R 1654:1654 data models
```

## 3. Connect a music server

Open Settings, Connections. Add the Jellyfin or Navidrome URL and credentials,
save, then run a library sync. The sync matches your server items to the local
model and fills the `In library` badges.

## 4. Connect MelodyBridge

MelodyBridge handles downloads, playlist sync and the managed Jellyfin library.
It starts with the stack. In MelodyBridge, open Advanced, API access and create
an API key. In MelodyBrain Settings, choose MelodyBridge as the downloader and
paste the key. The endpoint is prefilled with `http://melodybridge:3333`.

The `Import from MelodyBridge` button asks for the shared media connection with
`include_secrets=true`. MelodyBridge only returns those credentials when its
Advanced setting allows credential export, or when
`MELODYBRIDGE_API_ALLOW_CREDENTIAL_EXPORT=true` is set. The UI explains this when
the request is refused.

`Sync to MelodyBridge` does not replace an existing MelodyBridge connection
unless you enable `Replace the existing MelodyBridge default connection`.

## Timezone

The scheduler and the day-part reranker use the container timezone. Set `TZ` in
`.env`:

```dotenv
TZ=Europe/Brussels
```

The compose file uses UTC when the variable is unset. The image includes
`tzdata`, so the usual IANA names work.

## Stable or beta image

The compose file defaults to `ghcr.io/warreth/melodybrain:latest`.

- `latest` follows stable releases.
- `beta` follows prerelease builds.

Change the image tag in `docker-compose.yml`. The beta image and the beta model
are separate choices.

## Remove MelodyBridge

If you already run MelodyBridge elsewhere, or use your own downloader, remove the
`melodybridge` service from `docker-compose.yml`. For another downloader, choose
`Custom webhook` in Settings and point it at that service.
