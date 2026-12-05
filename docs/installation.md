# Installation

MelodyBrain runs as one container. You need Docker, a music server and an
unpacked model bundle.

## 1. Get a model

Download `melodybrain-lite.tar.zst` or `melodybrain-deep.tar.zst` and the
matching `manifest.json` from the
[model dataset](https://huggingface.co/datasets/wa-th/melodybrain-models).
Unpack the bundle into `./model`. The directory should contain `brain.sqlite`,
`vectors.usearch`, `artists.usearch`, `bundle_meta.json` and `manifest.json`.

## 2. Choose stable or beta

The compose file defaults to `ghcr.io/warreth/melodybrain:latest`.

- `latest` follows stable releases.
- `beta` follows prerelease builds.

Change the image tag in `docker-compose.yml` or set `MELODYBRAIN_IMAGE` in
`.env`.

## 3. Set the timezone

The scheduler and the day-part reranker use the container timezone. Set `TZ` in
`.env`:

```dotenv
TZ=Europe/Brussels
```

`UTC` is used when the variable is unset. The image includes `tzdata`, so the
usual IANA names work.

## 4. Start MelodyBrain

```bash
cp .env.example .env
docker compose up -d
```

Open <http://localhost:8080>. The default bind is `127.0.0.1:8080`. If you
expose the API to a network, put it behind a reverse proxy with authentication
and TLS. MelodyBrain has no user accounts of its own.

## 5. Connect a music server

Open Settings, Connections. Add the Jellyfin or Navidrome URL and credentials,
save, then run a library sync. The sync matches your server items to the local
model and fills the `In library` badges.

## Optional: MelodyBridge

MelodyBridge handles downloads, playlist sync and the managed Jellyfin library.
It is not required. If you use it, start the bridge profile:

```bash
docker compose --profile bridge up -d
```

Set `MELODYBRIDGE_API_KEY` first. The profile uses the published
`ghcr.io/warreth/melodybridge:latest` image. Point `MELODYBRIDGE_MUSIC_PATH` at
the folder Jellyfin or Navidrome reads.

In MelodyBrain Settings, choose MelodyBridge as the downloader and use
`http://melodybridge:3333` as the endpoint. The `Import from MelodyBridge`
button asks for the shared media connection with `include_secrets=true`.
MelodyBridge only returns those credentials when its Advanced setting allows
credential export, or when `MELODYBRIDGE_API_ALLOW_CREDENTIAL_EXPORT=true` is
set. The UI explains this when the request is refused.

`Sync to MelodyBridge` does not replace an existing MelodyBridge connection
unless you enable `Replace the existing MelodyBridge default connection`.
