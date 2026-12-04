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

The Modal app runs lite and deep as separate jobs on an L4 GPU with 64 GB RAM
and a 512 GiB ephemeral disk. A monthly schedule trains both tiers, runs the
mandatory anchor benchmark and publishes only when the gate passes.

Memory and disk are bounded at every stage:

- DuckDB uses `memory_limit=32GB` plus a `temp_directory` on the ephemeral disk,
  so large aggregations spill instead of consuming the whole host.
- The listens ranking keeps the top candidate pool inside DuckDB before the
  result is materialized in Python.
- Recording metadata is filtered to the candidate MBIDs before it is stored.
- Sessions are written to a disk-backed `sessions.txt` corpus. Gensim streams
  one line per session instead of loading every session into a Python list.
- Raw Spark and MusicBrainz dumps are removed after prepare and before
  training, export and upload. The DuckDB temp directory and prepare database
  are removed at the end of prepare.

Stable publishes write to the repository root. Beta publishes write
`beta/melodybrain-lite.tar.zst`, `beta/melodybrain-deep.tar.zst` and
`beta/manifest.json`, so a beta run cannot replace a stable release. Both
channels upload the dataset card and squash the Git LFS history after a
confirmed upload.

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
