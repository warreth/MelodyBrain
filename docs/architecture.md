# Architecture

MelodyBrain is one ASP.NET Core service with a static web UI. A local SQLite database holds settings and state. A model bundle supplies the vector index and track metadata.

## Components

- `MelodyBrain.Api` hosts the HTTP API and the web UI. The UI is plain HTML, CSS and JavaScript with no build step.
- `BrainStore` loads a bundle, keeps immutable snapshots and swaps a new bundle in without dropping in-flight requests.
- `RecommendationService` resolves seeds, runs USearch queries, applies diversity and returns the response.
- `PersonalReranker` reorders candidates with local taste signals.
- `AppConfigStore` persists settings, synced server library maps (`server_library_map`), synced playlists, playlist undo snapshots, and listening history in `app_config.sqlite`.
- `HubService` handles `/api/v1/*` registration, server block/unblock/delete management, plugin sync, playlist extend/Smart Shuffle action queuing, and snapshot Undo.
- `ActivityService` records human-readable decisions and track statuses across recommendations, Smart Queue/Shuffle, downloads, playlists, and sync runs (with raw payloads available behind the Developer view switch).
- `HistoryImportJobService` runs background paginated ListenBrainz imports alongside streaming `.zip`/`.json`/`.csv` archive uploads, persists the last status, and supports token validation.
- `AutomationWorker` runs scheduled Discover Weekly, Daily Mixes, and incremental ListenBrainz syncs.
- `ModelUpdater` downloads and verifies a model bundle from the manifest.

## Storage

`app_config.sqlite` lives in `./data`. It holds:

- Settings and automation schedules.
- The library match cache.
- Download jobs, queue actions, and activity events (capped at the latest 2,000 rows).
- Listening events, aggregates and sync state.
- User feedback and feedback undo state.

A model bundle lives in `./models` and contains `brain.sqlite`, `vectors.usearch`, `artists.usearch` and metadata. `models/active.json` points at the active bundle after an install.

No audio is stored by MelodyBrain. MelodyBridge owns the audio library and its cleanup.

## Request flow

A radio request does the following in one process:

1. Resolve the seed to a track or artist vector.
2. Query USearch for nearby tracks.
3. Filter seeds, queued items, recent plays, and the library when configured.
4. Apply the personal reranker.
5. Apply artist diversity and, when needed, the wider fallback pass.
6. Return metadata, a reason, and a library flag for each track.

The browser never sees the model files. It receives JSON and static assets only.

## Network calls

MelodyBrain only makes outbound calls when an enabled feature needs them:

- MelodyBridge on the configured local downloader endpoint (unauthenticated `/api/v1/*`).
- ListenBrainz for a user-initiated history import.
- Hugging Face for a model download or update check.

MelodyBrain never calls Jellyfin or Navidrome outbound; thin plugins connect inward to MelodyBrain's Hub API. There is no telemetry and the web UI loads no third-party scripts or fonts.

## Safety boundaries

- CORS is not opened for arbitrary origins. The UI is served from the same origin.
- Uploaded archives are capped at 250 MB compressed / 1 GB decompressed with zip-bomb and path-traversal guards.
- Model bundles are checked against the manifest hash before they are made active.
- MelodyBrain never deletes audio, never writes to the music library and never changes files owned by MelodyBridge.

## Deployment

The image is published to `ghcr.io/warreth/melodybrain`. Compose files use local bind mounts: `./data` and `./models`. The full stack adds MelodyBridge and FlareSolverr on one Docker network.

The container runs as an unprivileged user. The host folders must be writable by that user. `TZ` sets the local timezone; the runtime image includes `tzdata` for IANA zone support.

## Tests

The xUnit project covers the API, importer, reranker, smart queue, smart shuffle, automation and web UI static checks. The Python trainer has its own pytest suite and ruff lint. CI builds and runs both. The web UI is checked with headless Chromium in local runs, not in CI.
