# MelodyBrain trainer

Python 3.11+ pipeline that turns public ListenBrainz and MusicBrainz dumps into
the read-only `brain.sqlite` and USearch bundle used by the C# server.

## Local development

```bash
cd trainer
uv sync
uv run python run.py --dev
```

The dev run resolves the newest dumps at runtime, downloads a small bounded
sample (a byte range with a few Spark parquet shards, the first canonical CSV
rows and the compact recording JSON dump), adds a deterministic synthetic
genre/session catalog for the benchmark anchors, and writes:

```text
build/dev/export/
├── brain.sqlite
├── vectors.usearch
├── artists.usearch
├── bundle_meta.json
├── melodybrain-lite.tar.zst
├── manifest.json
└── export_report.json
```

A dev run takes about a minute on a 4-core machine and is exempt from the
one-million-track size gate in `evaluate.py`. The synthetic catalog is only
created when `--dev` is set. A full lite or deep run never includes it.

A dry-run publish of the beta channel exercises the complete chain without
uploading:

```bash
uv run python run.py --dev --dry-run-publish --channel beta
```

## Query a bundle

```bash
uv run python test_query.py \
  --bundle build/dev/export \
  --artist "Daft Punk" --title "One More Time" --top 10
```

`--bundle` accepts the export directory or `melodybrain-lite.tar.zst`. The tool
resolves a seed in the same priority order as the C# engine (MBID, ISRC,
normalized/FTS match, artist fallback) and prints the top neighbours with cosine
similarity and genre tags. `--json` emits the same data as JSON.

## Production pipeline

The Modal app is split into four resumable stages on the persistent
`melodybrain-cache` volume:

1. `stage_fetch` inspects the Spark tar, builds a byte-offset index and
   downloads only missing shards. Complete files are skipped, partial files
   resume with HTTP ranges, and the volume is committed during the download.
2. `stage_prepare` supports `mini`, `lite` and `deep`. Mini is 100,000 tracks,
   64 dimensions and a 6 month listen window. Lite is 1,000,000 tracks and 24
   months; it can be prepared directly from the raw dump or derived from Deep.
   Deep uses 24 months. Raw dumps stay on the volume until the requested
   prepared tiers exist.
3. `stage_train_eval` runs on an L4 GPU, writes `bundle/`, the tar,
   `evaluate.json` and reports under `artifacts/{dump_id}/{tier}/`.
4. `stage_publish` refuses to upload unless `evaluate.json` says PASS, then
   publishes to `beta/` or stable and verifies the uploaded object.

The beta run calls `stage_prepare`, `stage_train_eval` and `stage_publish`
directly, so no idle orchestrator container is billed. The monthly cron still
uses the resumable wrapper.

Memory and disk are bounded at every stage:

- Prepare uses DuckDB `memory_limit=36GB` plus `temp_directory=/tmp/duckdb_tmp`
  on the local 512 GiB ephemeral disk, never on the network volume.
- Prepare checkpoints `candidates.parquet`, `metadata.parquet`,
  `tracks.parquet`, `indexed.parquet`, `interactions.parquet`,
  `sessions.parquet` and `sessions.txt`, and commits the volume after each
  completed substep. A preempted or restarted stage skips checkpoints that
  already exist. `stage_prepare` is preemptible and retries from the last
  checkpoint.
- The listens ranking keeps a bounded candidate pool inside DuckDB before the
  result is materialized in Python.
- Recording ISRCs, redirects and tags are streamed from the MusicBrainz
  `mbdump` and `mbdump-derived` tables and filtered to the candidate MBIDs.
  Production prepare logs ISRC and tag coverage and refuses a bundle with zero
  ISRC coverage.
- Sessions are written to a disk-backed `sessions.txt` corpus. Gensim streams
  one line per session instead of loading every session into a Python list.
  Mini and Lite cap the number of sessions used by Item2Vec so the L4 is not
  idle for long CPU-only periods.
- Lite can be derived from Deep by selecting the top tracks and filtering the
  interactions and sessions with DuckDB. A direct Lite prepare uses the same
  bounded ranking path. The recommendation algorithm itself is unchanged.

Stable publishes write to the repository root. Beta publishes write
`beta/melodybrain-mini.tar.zst`, `beta/melodybrain-lite.tar.zst`,
`beta/melodybrain-deep.tar.zst` and `beta/manifest.json`, so a beta run cannot
replace a stable release. Both
channels upload the dataset card and squash the Git LFS history after a
confirmed upload. Smoke publishes use `beta/smoke/` and never overwrite the
real beta artifacts.

## Measured on Lite beta

The published Lite beta uses 1,000,000 tracks and 64 dimensions. It has 62.1%
ISRC coverage and 78.2% tag coverage. The tar is 266,942,171 bytes, the
unpacked bundle is 568,377,368 bytes, and the local API measured 3.6 ms p50
and 9.2 ms p95 with about 421 MB peak RSS. See the private beta report for the
full comparison with Mini.

## Bundle contract

`brain.sqlite` contains `meta`, `artists`, `tracks` and the external-content
FTS5 table `tracks_fts`. Track and artist IDs are compact integers and are the
keys of the two USearch indexes (`cos`, `i8`, connectivity 16, expansion
128/64).

## Tests

```bash
uv run pytest -q
uv run ruff check src test_query.py run.py modal_app.py tests
```

The tests cover normalization, BM25 weighting, synthetic anchor coverage,
projection, SQLite/FTS schema, tar members, session corpus generation and a
complete mini-bundle round-trip query.
