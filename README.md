# MelodyFlow

[![CI](https://github.com/warreth/MelodyBrain/actions/workflows/ci.yml/badge.svg)](https://github.com/warreth/MelodyBrain/actions/workflows/ci.yml)

MelodyFlow is a self-hosted music discovery engine. It uses a local vector model
to find related tracks from your own library and from music you do not own yet.
The API and web interface run on CPU, and the model is stored locally.

## What it does

- Song radio from a track or artist seed.
- Discover Weekly and Daily Mixes based on recent listening history.
- Playlist Extender with artist diversity and a discovery slider.
- Fuzzy matching for titles with remaster tags, featured artists and punctuation.
- Automatic download requests for recommended tracks that are not in your library.
- Scheduled Discover Weekly and Daily Mixes playlists with a per-run download limit.
- Model updates from a Hugging Face dataset without restarting the API.

## Music servers

MelodyFlow connects to:

- Jellyfin
- Navidrome and other OpenSubsonic compatible servers

Configure the server URL, credentials and library sync in Settings. The server
caches library matches so recommendations show an In library or New badge.

## Models

| Tier | Tracks | Vector size | Use case |
| --- | ---: | ---: | --- |
| Lite | about 1 million | 64 | Small servers and quick updates |
| Deep | about 5 million | 128 | Larger libraries and deeper discovery |

Both tiers use the same bundle format and API contract.

## Quick start

1. Download a Lite or Deep bundle from the Hugging Face dataset and unpack it
   into `./model`.
2. Copy `.env.example` to `.env` and keep `MODEL_PATH=./model` and
   `MODEL_MANIFEST_PATH=./model`.
3. Start the stack with `docker compose up -d`.

Open <http://localhost:8080>. The default compose file pulls the published
container image. The API binds to `127.0.0.1` by default. The Model Manager can
check for and install a newer release once the service is running.

The stack creates a shared Docker network named `melodyflow`. MelodyBridge is
optional and uses the `bridge` profile:

```bash
docker compose --profile bridge up -d
```

Set `DOWNLOADER_URL=http://melodybridge:8080` in `.env` or configure the URL in
Settings. Set `MELODYBRIDGE_IMAGE` and `MELODYBRIDGE_API_KEY` for the bridge
image and key you use.

Data is stored in the `melodyflow_data` and `melodyflow_models` volumes.

## Container images

The Docker workflow publishes `ghcr.io/warreth/melodybrain`:

- `latest` and `edge` on every main build that changes the server sources or Dockerfile.
- `1.2.3`, `1.2` and `1` for a `v1.2.3` tag.

```bash
docker pull ghcr.io/warreth/melodybrain:latest
```

Update an existing install with `docker compose pull && docker compose up -d`.

The image is `linux/amd64`. `Cloud.Unum.USearch` 2.26.6 includes native
binaries only for `linux-x64`, so a `linux/arm64` image is not built. Add
arm64 to the workflow when the package ships a `linux-arm64` runtime.

The first publish creates a private GHCR package. Set its visibility to public
in GitHub Packages so self-hosters can pull it without credentials. For a
private image, run `docker login ghcr.io` first.

To build locally, uncomment the build block in `docker-compose.yml` and run:

```bash
docker compose up -d --build
```

## Automation

Settings > Automation & Schedules can refresh Discover Weekly and Daily Mixes
automatically. Times use the server timezone. Schedules, last run state and
playlist results are stored in `app_config.sqlite`. Existing MelodyFlow
playlists are updated in place, so the scheduler does not create a new copy on
every run.

Missing-track downloads are opt-in. `Max downloads per run` is a hard cap
across all playlists in one run, and the scheduler skips downloads when no
downloader is configured.

## Security

MelodyFlow has no user accounts and no built-in authentication. Keep
`MELODYFLOW_BIND=127.0.0.1` for a single-machine install. If you expose the API
to a LAN or the internet, put it behind a reverse proxy that enforces
authentication and TLS, and restrict access to trusted clients.

The API stores Jellyfin, Navidrome and downloader credentials in
`app_config.sqlite`. The settings API masks secrets in responses. Protect and
back up the `melodyflow_data` volume. The container runs as the unprivileged
`app` user.

## Downloader contract

Any downloader can be used when it implements this JSON contract:

```http
POST {base}/api/v1/tracks/request
Content-Type: application/json

{
  "isrc": "GBDUW0000059",
  "recording_mbid": "6e9fb609-dab3-4399-a29a-e7f5c01308e5",
  "artist": "Daft Punk",
  "title": "One More Time",
  "format": "opus",
  "target": "discovery"
}
```

The request returns a job identifier:

```json
{
  "job_id": "job-123"
}
```

Poll the job with:

```http
GET {base}/api/v1/tracks/status/job-123
```

```json
{
  "status": "queued",
  "path": null
}
```

Statuses are `queued`, `downloading`, `completed` and `failed`. A completed job
returns the saved file path. MelodyBridge uses this same contract and can be
selected in Settings.

## Data and license

The model is trained from public ListenBrainz listening data and MusicBrainz
metadata. The source dumps are published by the MetaBrainz Foundation under
CC BY-NC-SA 4.0. Review the upstream terms before redistributing derived data.

MelodyFlow is intended for personal, non-commercial use.
