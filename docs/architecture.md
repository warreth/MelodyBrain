# Architecture

MelodyBrain is an ASP.NET Core 8 API with a static web UI. The discovery model is
a local bundle. There is no separate database server and no Python process at
runtime.

## Runtime layout

```text
Jellyfin or Navidrome
        |
        | library, recent plays, favorites
        v
MelodyBrain.Api
  Connectors        server adapters
  Engine            bundle, resolver, retrieval, diversity
  Listening         history, feedback, reranker, queue
  Automation        scheduled playlists
  Downloads         downloader contract
        |
        +--> app_config.sqlite   settings, cache, history, feedback
        +--> brain.sqlite        model metadata and full-text index
        +--> vectors.usearch     track vectors
        +--> artists.usearch     artist vectors
```

## Request path

1. The controller fills library track ids from the local library cache when the
   request does not carry them.
2. `TrackResolver` resolves a track id, MBID, ISRC or artist and title. It tries
   exact values, a normalised key, a prefix on the last title token, then a
   bounded edit distance over a small candidate set.
3. `RecommendationService` performs USearch retrieval. It gathers more
   candidates when the first diversity pass is short, then relaxes the maximum
   per artist in steps.
4. `PersonalReranker` applies the taste profile, skip penalties, explicit
   feedback, cooldowns, time-of-day affinity and the known versus new mix.
5. Diversity selection applies the cleaned primary artist key and the raw
   artist id. Tracks are written to playlists or returned as JSON.

## Storage

`app_config.sqlite` uses WAL and a single write gate. The main tables are:

- `library_tracks` for the server to model match cache.
- `listening_events` for raw plays, skips, completions and replays.
- `listening_aggregates` for long-term counts after the 180-day prune.
- `track_feedback` for explicit and imported feedback.
- `queue_actions` for live queue attempts.
- `listening_sync_state` for play count deduplication.

The model bundle is separate and read-only at runtime. `BrainStore` holds a
reference counted snapshot so an update can swap in a new bundle while old
requests finish. On a fresh install there is no snapshot: the API still starts,
`/api/model` reports `not installed`, model-dependent endpoints answer `503`, and
the model manager downloads and hot-swaps the first bundle from Settings, Model.

## Integration contract

MelodyBridge v1 is optional. MelodyBrain uses `X-Api-Key` on every call. The
default connection is read with `include_secrets=true`. MelodyBridge returns
`403` when credential export is disabled, and MelodyBrain shows the exact
setting or environment variable to enable. Saving a connection sends
`update_existing` explicitly. The health response provides
`downloads_playlist_id` and `liked_playlist_id` when the bridge supports them.

The downloader contract is a POST to `/api/v1/tracks/request` and a status GET
to `/api/v1/tracks/status/{job_id}`. A generic webhook receives the same fields.

## Scheduling

The scheduler runs in the API process. It uses `TimeZoneInfo.Local`, which reads
the container `TZ` value. `TZ=UTC` is the default. The Docker image installs
`tzdata` so named zones such as `Europe/Brussels` resolve in `bookworm-slim`.

## Deployment

The image is published to `ghcr.io/warreth/melodybrain`. Main branch builds use
the `edge` tag. Stable tags publish `latest`, the exact version and the major
and minor aliases. Prerelease tags publish `beta` and the exact prerelease
version, never `latest`. The site is deployed to GitHub Pages with
`site/CNAME` set to `brain.melodybridge.app`.

`appsettings.Production.json` points the updater at the public model dataset and
uses `/app/models` for installed bundles. The public dataset currently publishes
the beta manifest, so the first-run channel is beta. The model manager can switch
to stable once a stable manifest exists.
