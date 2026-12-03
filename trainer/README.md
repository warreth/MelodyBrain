# MelodyFlow trainer

Python 3.11+ / Modal pipeline that turns public ListenBrainz and MusicBrainz
dumps into the read-only `brain.sqlite` + USearch bundle used by the C# server.

## Quick start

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
├── melodyflow-lite.tar.zst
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

`--bundle` accepts the export directory or `melodyflow-lite.tar.zst`. The tool
resolves a seed in the same priority order as the C# engine (MBID, ISRC,
normalized/FTS match, artist fallback) and prints the top neighbours with
cosine similarity and genre tags. `--json` emits the same data as JSON.

## Production tiers

```bash
modal secret create hf-secret HF_TOKEN=... HF_REPO_ID=owner/dataset
modal deploy modal_app.py
```

The monthly cron runs on the 2nd at 03:00 UTC. Each tier runs on an L4 with
64 GB RAM, streams Spark shards to the persistent Modal Volume, trains the
hybrid embedding, exports the bundle, runs the mandatory anchor benchmark and
only then uploads the channel artifact and manifest before calling
`super_squash_history()`. Stable publishes use the repository root. Beta
publishes use `beta/` and cannot replace stable files.

Raw dump directories are removed after prepare and before training/export. The
DuckDB temp directory and the prepare database are removed after prepare.

One-off runs:

```bash
modal run modal_app.py --tier lite --no-dev --channel stable
modal run modal_app.py --tier lite --no-dev --channel beta
modal run modal_app.py::main --help   # parse/validate without starting compute
```

The scheduled Spark cap is deliberately bounded (150k shards for Lite, 450k
for Deep) so the 150 GB ephemeral disk and the monthly window stay sane; the
raw cache lives on the `melodyflow-cache` Volume.

## Bundle contract

`brain.sqlite` contains `meta`, `artists`, `tracks` and the external-content
FTS5 table `tracks_fts`, exactly as specified in `SPEC.md` section 4. Track
and artist IDs are compact integers and are the keys of the two USearch
indexes (`cos`, `i8`, connectivity 16, expansion 128/64).

## Tests

```bash
uv run pytest -q
uv run ruff check src test_query.py run.py modal_app.py tests
```

The tests cover normalization, BM25 weighting, synthetic anchor coverage,
projection, SQLite/FTS schema, tar members and a complete mini-bundle
round-trip query.
