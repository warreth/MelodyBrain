# MelodyFlow

MelodyFlow is a self-hosted music discovery engine. It uses a local vector model
to find related tracks from your own library and from music you do not own yet.
The API and web interface run on CPU, and the model is stored locally.

## What it does

- Song radio from a track or artist seed.
- Discover Weekly and Daily Mixes based on recent listening history.
- Playlist Extender with artist diversity and a discovery slider.
- Fuzzy matching for titles with remaster tags, featured artists and punctuation.
- Automatic download requests for recommended tracks that are not in your library.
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

```bash
cp .env.example .env
docker compose up -d
```

Open <http://localhost:8080>. Download a Lite or Deep bundle, point `MODEL_PATH`
at the unpacked bundle directory and `MODEL_MANIFEST_PATH` at the directory that
contains `manifest.json`, then start the stack. The Model Manager can also check
for and install a newer release once the service is running.

The stack creates a shared Docker network named `melodyflow`. The MelodyFlow
container reaches the optional MelodyBridge service at
`http://melodybridge:8080`. Set `MELODYBRIDGE_IMAGE` and
`MELODYBRIDGE_API_KEY` in `.env` for the bridge image and key you use.

Data is stored in the `melodyflow_data` and `melodyflow_models` volumes.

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
