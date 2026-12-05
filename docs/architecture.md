# Architecture

MelodyBrain is one ASP.NET Core service with a static web UI. A local SQLite database holds settings and state. A model bundle supplies the vector index and track metadata.

## Components

- `MelodyBrain.Api` hosts the HTTP API and the web UI. The UI is plain HTML, CSS and JavaScript with no build step.
- `BrainStore` loads a bundle, keeps immutable snapshots and swaps a new bundle in without dropping in-flight requests.
- `RecommendationService` resolves seeds, runs USearch queries, applies diversity and returns the response.
- `PersonalReranker` reorders candidates with local taste signals.
- `AppConfigStore` is the only writer for `app_config.sqlite`. It uses WAL and a write gate.
- `SessionWatcherWorker` polls Jellyfin or OpenSubsonic for live playback when tracking is enabled.
- `SmartQueueService` appends tracks to Jellyfin sessions that support media control.
- `SmartShuffleService` reads, previews and writes server playlists.
- `AutomationWorker` runs the scheduled playlists.
- `ModelUpdater` downloads and verifies a model bundle from the manifest.

## Storage

`app_config.sqlite` lives in `./data`. It holds:

- Settings and automation schedules.
- The library match cache.
- Download jobs and queue actions.
- Listening events, aggregates and sync state.
- User feedback and feedback undo state.

A model bundle lives in `./models` and contains `brain.sqlite`, `vectors.usearch`, `artists.usearch` and metadata. `models/active.json` points at the active bundle after an install.

No audio is stored by MelodyBrain. MelodyBridge owns the audio library and its cleanup.

## Request flow

A radio request does the following in one process:

1. Resolve the seed to a track or artist vector.
2. Query USearch for nearby tracks.
3. Filter seeds, recent plays and the library when configured.
4. Apply the personal reranker.
5. Apply artist diversity and, when needed, the wider fallback pass.
6. Return metadata, a reason and a library flag for each track.

The browser never sees the model files. It receives JSON and static assets only.

## Network calls

MelodyBrain only calls out when a feature needs it:

- The configured Jellyfin or Navidrome server.
- MelodyBridge on the downloader endpoint.
- ListenBrainz for a public history import.
- Hugging Face for a model download or update check.

There is no telemetry. The web UI loads no third party scripts or fonts.

## Safety boundaries

- CORS is not opened for arbitrary origins. The UI is served from the same origin.
- Media server URLs are validated and local network targets are allowed only through explicit configuration.
- Uploaded history is capped at 50 MB. Zip entries are read entry by entry with limits on entry count, expanded size and path names.
- Model bundles are checked against the manifest hash before they are made active.
- MelodyBrain never deletes audio, never writes to the music library and never changes files owned by MelodyBridge.

## Deployment

The image is published to `ghcr.io/warreth/melodybrain`. Compose files use local bind mounts: `./data` and `./models`. The full stack adds MelodyBridge and FlareSolverr on one Docker network.

The container runs as an unprivileged user. The host folders must be writable by that user. `TZ` sets the local timezone; the runtime image includes `tzdata` for IANA zone support.

## Tests

The xUnit project covers the API, importer, reranker, smart queue, smart shuffle, automation and web UI static checks. The Python trainer has its own pytest suite and ruff lint. CI builds and runs both. The web UI is checked with headless Chromium in local runs, not in CI.
