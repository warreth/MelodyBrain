# MelodyFlow API (.NET 8)

Read-only local music discovery engine. It loads the Python trainer bundle
(`brain.sqlite`, `vectors.usearch`, `artists.usearch`, `bundle_meta.json`) and
exposes fuzzy track resolution, recommendation modes and a zero-downtime model
updater.

## Run

```bash
cd server
dotnet run --project src/MelodyFlow.Api --urls http://127.0.0.1:5080
```

Swagger: <http://127.0.0.1:5080/swagger>

Default configuration points at `trainer/build/dev/export/bundle` and the
local dev manifest. Override with:

```bash
MELODYFLOW_MODEL_PATH=/absolute/path/to/bundle dotnet run --project src/MelodyFlow.Api
```

Tier and updater settings live under `Model` and `Updater` in
`src/MelodyFlow.Api/appsettings.json`.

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
dotnet build MelodyFlow.sln
dotnet test
```

The integration tests use the real dev artifacts from
`trainer/build/dev/export/` (unpacked bundle and `.tar.zst` + `manifest.json`).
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
