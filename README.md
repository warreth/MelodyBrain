# MelodyBrain

[![CI](https://github.com/warreth/MelodyBrain/actions/workflows/ci.yml/badge.svg)](https://github.com/warreth/MelodyBrain/actions/workflows/ci.yml)

MelodyBrain is a self-hosted music discovery engine. It uses a local vector model
to find tracks related to the music you already listen to, including tracks that
are not in your library yet. Inference runs on the CPU and your library data stays
on your machine.

## Features

- Song radio from one or more tracks or artists.
- Discover Weekly and Daily Mixes from recent listening history.
- Playlist Extender with artist diversity and a discovery slider.
- Fuzzy matching for remaster tags, featured artists and punctuation.
- Automatic download requests for recommendations that are not in your library.
- Scheduled playlists with a per-run download limit.
- Model updates from Hugging Face without restarting the API.

## Music servers

MelodyBrain connects to:

- Jellyfin
- Navidrome and other OpenSubsonic compatible servers

Add the server URL and credentials in Settings. A library sync marks each
recommendation as `In library` or `New`.

## Personal listening

MelodyBrain can watch Jellyfin and OpenSubsonic sessions and keep a compact
local listening history. The reranker uses recent plays, skips and explicit
feedback to make song radio and mixes feel personal without sending data
anywhere. Live session watching and Jellyfin autoplay are off by default.

- Less like this on any recommendation, with an undo path in Taste.
- Import a ListenBrainz username or a Spotify JSON or CSV history file.
- Smart Shuffle for every server: a separate playlist with artist spacing and
  a known versus new discovery mix.
- Jellyfin autoplay can add available tracks to a supported session and
  prefetch missing discoveries through MelodyBridge Downloads with a daily
  limit.
- The original playlist is never changed and audio files stay under
  MelodyBridge control.

## Models

| Tier | Tracks | Vector size | Use case |
| --- | ---: | ---: | --- |
| Lite | 1M | 64 | Small servers and quick updates |
| Deep | 5M | 128 | Larger libraries and deeper discovery |

Both tiers use the same bundle format and API.

### Measured on Lite beta

Measured on Lite beta with 1,000,000 tracks and 64 dimensions:

- 255 MB download, 542 MB unpacked.
- 62.1% ISRC coverage and 78.2% tag coverage.
- 3.4 ms p50 and 9.1 ms p95 seed resolution on local loopback.
- About 410 MB peak API memory.

## Quick start

1. Download a Lite or Deep bundle and the matching `manifest.json` from the
   [model dataset](https://huggingface.co/datasets/wa-th/melodybrain-models).
   Unpack the bundle into `./model` and put `manifest.json` there as well, so
   that `brain.sqlite`, `vectors.usearch`, `artists.usearch`,
   `bundle_meta.json` and `manifest.json` sit in that directory.
2. Copy the example environment file and start the stack:

```bash
cp .env.example .env
docker compose up -d
```

Open <http://localhost:8080>. The API binds to `127.0.0.1` by default. Settings
and automation state are stored in the `melodybrain_data` volume. Downloaded
model updates are stored in the `melodybrain_models` volume.

MelodyBridge is optional and runs on port `3333`:

```bash
docker compose --profile bridge up -d
```

Set `MELODYBRIDGE_API_KEY` in `.env` before starting both services. MelodyBrain
uses `http://melodybridge:3333` and the shared key. The bridge profile keeps
downloads, playlists and state under `./melodybridge-data` by default. Point
`MELODYBRIDGE_MUSIC_PATH` at the folder that Jellyfin or Navidrome reads, then
open <http://localhost:3333> to configure sources and accounts.

## Downloader contract

MelodyBrain can send missing tracks to MelodyBridge or to any webhook that
implements the open contract.

Request:

```http
POST {base}/api/v1/tracks/request
Content-Type: application/json
X-Api-Key: {shared key}

{
  "isrc": "GBDUW0000059",
  "recording_mbid": "6e9fb609-dab3-4399-a29a-e7f5c01308e5",
  "artist": "Daft Punk",
  "title": "One More Time",
  "duration_seconds": 320,
  "format": "default",
  "target_playlist": "downloads",
  "target": "discovery"
}
```

MelodyBridge ignores `target`, follows the playlist quality for `default` and
accepts `downloads`, another playlist id or a playlist name. The generic
webhook uses `target` and receives `opus` when the selected format is `default`.

The response contains a job id:

```json
{
  "job_id": "job-123"
}
```

A track that is already present returns `200 OK` with `already_exists: true`,
`status: completed` and the file path. MelodyBrain completes that job without
polling. New work returns a job id and is polled with:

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
returns the saved file path.

When MelodyBridge is selected, MelodyBrain uses its v1 API with the `X-Api-Key`
header, requests into the `Downloads` playlist by default and can import or sync
the media server connection. Settings also shows the Downloads cleanup policy
and a direct link to MelodyBridge. MelodyBridge owns Downloads cleanup,
hardlinks, two-way playlist sync and quality upgrades. MelodyBrain never deletes
audio files or manages library links.

## Security

MelodyBrain has no user accounts or built-in authentication. Keep the default
`127.0.0.1` bind. If you expose the API to a network, put it behind a reverse
proxy that enforces authentication and TLS.

## Data and license

The model is trained from public ListenBrainz listening data and MusicBrainz
metadata. The source dumps are published by the MetaBrainz Foundation under
CC BY-NC-SA 4.0. Review the upstream terms before redistributing derived data.

MelodyBrain is intended for personal, non-commercial use.
