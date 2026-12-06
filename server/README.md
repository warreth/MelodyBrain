# MelodyBrain API (.NET 8)

Read-only local music discovery engine. It loads the Python trainer bundle
(`brain.sqlite`, `vectors.usearch`, `artists.usearch`, `bundle_meta.json`) and
exposes fuzzy track resolution, recommendation modes and a zero-downtime model
updater.

## Run

```bash
cd server
dotnet run --project src/MelodyBrain.Api --urls http://127.0.0.1:5080
```

Swagger: <http://127.0.0.1:5080/swagger>

Default configuration points at `trainer/build/dev/export/bundle` and the
local dev manifest. Override with:

```bash
MELODYBRAIN_MODEL_PATH=/absolute/path/to/bundle dotnet run --project src/MelodyBrain.Api
```

If the path does not exist, the API still starts: the web UI reports that no
model is installed and Settings, Model can download one. Tier and updater
settings live under `Model` and `Updater` in
`src/MelodyBrain.Api/appsettings.json`. The production appsettings use the
public model dataset and `/app/models`.

## Endpoints

| Method | Route | Purpose |
| --- | --- | --- |
| GET | `/health` | Process health + active model |
| GET | `/api/model` | Active model metadata |
| GET | `/api/tracks/{id}` | Track detail |
| GET | `/api/tracks/resolve?artist=&title=&mbid=&isrc=&query=` | 4-step fuzzy resolver |
| GET | `/api/tracks/search?q=&limit=` | FTS5 search |
| POST | `/api/recommend/radio` | Seed radio with diversity/adventure filters |
| POST | `/api/recommend/playlist-extend` | 1-3 K-Means taste clusters |
| POST | `/api/recommend/discover-weekly` | Unknown tracks outside the library |
| POST | `/api/recommend/daily-mixes` | 3-5 mixes, 60% known / 40% new |
| GET | `/api/automation` | Read schedules, limits and last run states |
| PUT | `/api/automation` | Update schedules and the download limit |
| POST | `/api/automation/{task}/run` | Run `discover-weekly` or `daily-mixes` now |
| GET | `/api/updater/check?manifestUrl=` | Compare manifest with active model |
| POST | `/api/updater/apply` | Download, SHA256 verify, extract and hot-swap |
| GET | `/api/updater/status` | Current model + updater configuration |

Example:

```bash
curl -X POST http://127.0.0.1:5080/api/recommend/radio \
  -H 'Content-Type: application/json' \
  -d '{"seeds":[{"artist":"Daft Punk","title":"One More Time (Remastered 2014)"}],"limit":10}'
```

## Verification

```bash
dotnet build MelodyBrain.sln
dotnet test
```

The integration tests use the real dev artifacts from
`trainer/build/dev/export/` (unpacked bundle and `.tar.zst` + `manifest.json`).
Generate them first when they are missing:

```bash
cd trainer
uv sync
uv run python run.py --dev
```

They cover the native USearch mmap/int8/cosine smoke test, SQLite FTS5,
ZstdSharp + SharpCompress extraction, fuzzy resolution, every recommendation
mode, artist diversity, genre/adventure filters, Swagger and a local-mock
updater hot-swap.

## Notes

- `BrainStore` publishes snapshots with an atomic reference-counted swap;
  in-flight requests keep the old USearch indexes alive until their lease ends.
- `brain.sqlite` is opened read-only; FTS5 remains external-content (`tracks`).
- The updater accepts HTTP(S) URLs and local paths for both the manifest and
  artifact, which makes offline integration tests possible.


## Hub API and web UI

The API serves the local web app from `wwwroot/` at `/`.

- Credential-free Hub endpoints under `/api/v1/*` (`servers/register`, `library/sync`, `playlists/sync`, `events`, `favorites/sync`, `recommend/similar`, `recommend/mix`, `playlists/extend`, `playlists/smart-shuffle`, `playlists/actions/{id}/undo`, `plugins/{serverId}/pending-actions`).
- `MelodyBridgeDownloader` & `GenericWebhookDownloader`: open local downloader contract (`/api/v1/health`, `/api/v1/tracks/request`, `/api/v1/tracks/status/{job_id}`, `/api/v1/playlists`, `/api/v1/downloads-playlist/settings`) with zero API keys.
- `DownloadQueue`: bounded background processing with persisted `download_jobs` in local `app_config.sqlite`.

The web app has four views (`Overview`, `Explore`, `Playlists`, `Settings`) plus a first-install Setup guide modal. It uses plain ES modules and CSS, with no Node build in the container.

## Docker

From the repository root:

```bash
docker compose up -d
```

The compose file pulls `ghcr.io/warreth/melodybrain:latest` and starts on
`127.0.0.1:8080`. Open the UI and use the Setup guide (or Settings, Model & updates)
to download and hot-swap the local model bundle.

The full stack compose file (`site/compose-stack.yml`) pre-configures
`DOWNLOADER_URL=http://melodybridge:3333` with zero API keys required.

The published image is `linux/amd64` because the current USearch NuGet package
only ships `linux-x64` native binaries. To build locally:

```bash
docker build -t melodybrain:local ./server
```

Then point the compose image at `melodybrain:local`.

The runtime image is Debian `bookworm-slim` and installs the native USearch
runtime dependencies explicitly. It runs as the unprivileged `app` user. The
native USearch and SQLite libraries come from the NuGet runtime assets.
