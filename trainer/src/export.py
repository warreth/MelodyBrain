"""Export a trained model to the shared MelodyBrain bundle contract.

The bundle contains exactly the files the C# runtime expects:

* brain.sqlite      -- metadata, artists, tracks, FTS5 index
* vectors.usearch   -- int8 cosine index keyed by track_id
* artists.usearch   -- int8 cosine index keyed by artist_id
* bundle_meta.json  -- format and training metadata

A compressed melodybrain-{tier}.tar.zst and a root manifest.json are written
next to the bundle directory.
"""

from __future__ import annotations

import argparse
import json
import logging
import os
import shutil
import sqlite3
import tarfile
import time
from pathlib import Path
from typing import Any

import numpy as np
import polars as pl
import zstandard as zstd
from usearch.index import Index

from .utils import (
    human_bytes,
    iso_z,
    model_version,
    read_json,
    setup_logging,
    sha256_file,
    utc_now,
    write_json,
)

log = logging.getLogger("melodybrain.export")

BUNDLE_FILES = ("brain.sqlite", "vectors.usearch", "artists.usearch", "bundle_meta.json")
USSEARCH_SETTINGS = {
    "metric": "cos",
    "dtype": "i8",
    "connectivity": 16,
    "expansion_add": 128,
    "expansion_search": 64,
}


def _sqlite_schema(con: sqlite3.Connection) -> None:
    con.executescript(
        """
        PRAGMA journal_mode = OFF;
        PRAGMA synchronous = OFF;
        PRAGMA temp_store = FILE;
        PRAGMA foreign_keys = OFF;

        CREATE TABLE meta (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );

        CREATE TABLE artists (
            artist_id INTEGER PRIMARY KEY,
            artist_mbid TEXT,
            name TEXT NOT NULL,
            norm_name TEXT NOT NULL,
            popularity REAL NOT NULL
        );
        CREATE INDEX idx_artists_mbid ON artists(artist_mbid);
        CREATE INDEX idx_artists_norm ON artists(norm_name);

        CREATE TABLE tracks (
            track_id INTEGER PRIMARY KEY,
            recording_mbid TEXT,
            isrc TEXT,
            artist_id INTEGER NOT NULL,
            artist_name TEXT NOT NULL,
            title TEXT NOT NULL,
            norm_key TEXT NOT NULL,
            release_year INTEGER,
            popularity REAL NOT NULL,
            tags TEXT
        );
        CREATE INDEX idx_tracks_mbid ON tracks(recording_mbid);
        CREATE INDEX idx_tracks_isrc ON tracks(isrc);
        CREATE INDEX idx_tracks_artist ON tracks(artist_id);
        CREATE INDEX idx_tracks_norm_key ON tracks(norm_key);

        CREATE VIRTUAL TABLE tracks_fts USING fts5(
            norm_key,
            content='tracks',
            content_rowid='track_id',
            tokenize='unicode61 remove_diacritics 2'
        );
        """
    )


def _insert_rows(
    con: sqlite3.Connection,
    sql: str,
    rows: list[tuple[Any, ...]],
    batch_size: int = 10_000,
) -> None:
    for start in range(0, len(rows), batch_size):
        con.executemany(sql, rows[start : start + batch_size])
    con.commit()


def _build_sqlite(
    path: Path,
    tracks: pl.DataFrame,
    artists: pl.DataFrame,
    meta: dict[str, str],
) -> dict[str, Any]:
    started = time.time()
    if path.exists():
        path.unlink()
    con = sqlite3.connect(path)
    try:
        _sqlite_schema(con)
        con.executemany(
            "INSERT INTO meta(key, value) VALUES (?, ?)",
            sorted(meta.items()),
        )
        artist_rows = [
            (
                int(row["artist_id"]),
                row["artist_mbid"],
                row["name"],
                row["norm_name"],
                float(row["popularity"]),
            )
            for row in artists.iter_rows(named=True)
        ]
        _insert_rows(
            con,
            "INSERT INTO artists(artist_id, artist_mbid, name, norm_name, popularity) "
            "VALUES (?, ?, ?, ?, ?)",
            artist_rows,
        )
        for batch in tracks.iter_slices(10_000):
            track_rows = [
                (
                    int(row["track_id"]),
                    row["recording_mbid"],
                    row["isrc"],
                    int(row["artist_id"]),
                    row["artist_name"],
                    row["title"],
                    row["norm_key"],
                    int(row["release_year"]) if row["release_year"] is not None else None,
                    float(row["popularity"]),
                    row["tags"],
                )
                for row in batch.iter_rows(named=True)
            ]
            _insert_rows(
                con,
                "INSERT INTO tracks(track_id, recording_mbid, isrc, artist_id, artist_name, "
                "title, norm_key, release_year, popularity, tags) "
                "VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)",
                track_rows,
            )
        con.execute("INSERT INTO tracks_fts(tracks_fts) VALUES('rebuild')")
        con.execute("ANALYZE")
        con.commit()
        fts_count = con.execute("SELECT count(*) FROM tracks_fts").fetchone()[0]
    finally:
        con.close()
    return {
        "seconds": round(time.time() - started, 2),
        "bytes": path.stat().st_size,
        "fts_rows": int(fts_count),
    }


def _build_index(path: Path, keys: np.ndarray, vectors: np.ndarray) -> dict[str, Any]:
    started = time.time()
    if path.exists():
        path.unlink()
    index = Index(
        ndim=int(vectors.shape[1]),
        metric=USSEARCH_SETTINGS["metric"],
        dtype=USSEARCH_SETTINGS["dtype"],
        connectivity=USSEARCH_SETTINGS["connectivity"],
        expansion_add=USSEARCH_SETTINGS["expansion_add"],
        expansion_search=USSEARCH_SETTINGS["expansion_search"],
    )
    chunk = 250_000
    for start in range(0, vectors.shape[0], chunk):
        index.add(
            keys[start : start + chunk].astype(np.uint64),
            vectors[start : start + chunk].astype(np.float32),
            copy=True,
        )
    index.save(str(path))
    return {
        "seconds": round(time.time() - started, 2),
        "size": int(index.size),
        "bytes": path.stat().st_size,
    }


def _package(bundle_dir: Path, tar_path: Path) -> None:
    if tar_path.exists():
        tar_path.unlink()
    compressor = zstd.ZstdCompressor(level=10)
    with tar_path.open("wb") as raw:
        with compressor.stream_writer(raw, closefd=False) as compressed:
            with tarfile.open(fileobj=compressed, mode="w|") as archive:
                for name in BUNDLE_FILES:
                    path = bundle_dir / name
                    info = archive.gettarinfo(str(path), arcname=name)
                    info.uid = info.gid = 0
                    info.uname = info.gname = "root"
                    with path.open("rb") as handle:
                        archive.addfile(info, handle)


def promote_export(local_dir: Path, out_dir: Path, tier: str) -> dict[str, Any]:
    """Copy a locally built export to the persistent volume and rewrite paths."""
    bundle_source = local_dir / "bundle"
    if not bundle_source.is_dir():
        raise FileNotFoundError(f"local export bundle is missing: {bundle_source}")
    out_dir.mkdir(parents=True, exist_ok=True)
    bundle_target = out_dir / "bundle"
    shutil.rmtree(bundle_target, ignore_errors=True)
    shutil.copytree(bundle_source, bundle_target)
    tar_name = f"melodybrain-{tier}.tar.zst"
    for name in (tar_name, "manifest.json"):
        source = local_dir / name
        if not source.exists():
            raise FileNotFoundError(f"local export file is missing: {source}")
        shutil.copy2(source, out_dir / name)
    report = read_json(local_dir / "export_report.json")
    report["bundle_dir"] = str(bundle_target)
    report["tar"] = str(out_dir / tar_name)
    write_json(out_dir / "export_report.json", report)
    return report


def export(
    prepared_dir: Path,
    model_dir: Path,
    out_dir: Path,
    *,
    tier: str,
    dims: int,
    version: str,
    repo_id: str,
    dev: bool,
    channel: str = "stable",
    sources: dict[str, Any] | None = None,
) -> dict[str, Any]:
    if channel not in {"stable", "beta"}:
        raise ValueError("channel must be 'stable' or 'beta'")
    started = time.time()
    out_dir.mkdir(parents=True, exist_ok=True)
    bundle_dir = out_dir / "bundle"
    bundle_dir.mkdir(parents=True, exist_ok=True)

    tracks = pl.read_parquet(prepared_dir / "tracks.parquet").sort("track_id")
    artists = pl.read_parquet(prepared_dir / "artists.parquet").sort("artist_id")
    embeddings = np.load(model_dir / "embeddings.npz")
    track_vectors = embeddings["track_vectors"].astype(np.float32)
    artist_vectors = embeddings["artist_vectors"].astype(np.float32)
    if track_vectors.shape != (tracks.height, dims):
        raise ValueError(
            f"Track vector shape {track_vectors.shape} does not match {tracks.height} x {dims}"
        )
    if artist_vectors.shape != (artists.height, dims):
        raise ValueError(
            f"Artist vector shape {artist_vectors.shape} does not match {artists.height} x {dims}"
        )

    built_at = iso_z(utc_now())
    train_report: dict[str, Any] = {}
    if (model_dir / "train_report.json").exists():
        train_report = read_json(model_dir / "train_report.json")
    meta = {
        "version": version,
        "tier": tier,
        "dims": str(dims),
        "built_at": built_at,
        "tracks": f"{tracks.height}",
        "artists": f"{artists.height}",
        "metric": USSEARCH_SETTINGS["metric"],
        "dtype": USSEARCH_SETTINGS["dtype"],
        "format_version": "1",
        "channel": channel,
    }
    log.info("sqlite: writing %s tracks / %s artists", f"{tracks.height:,}", f"{artists.height:,}")
    sqlite_report = _build_sqlite(bundle_dir / "brain.sqlite", tracks, artists, meta)
    log.info("usearch: indexing %s track vectors", f"{tracks.height:,}")
    track_index_report = _build_index(
        bundle_dir / "vectors.usearch",
        tracks["track_id"].to_numpy().astype(np.uint64),
        track_vectors,
    )
    log.info("usearch: indexing %s artist vectors", f"{artists.height:,}")
    artist_index_report = _build_index(
        bundle_dir / "artists.usearch",
        artists["artist_id"].to_numpy().astype(np.uint64),
        artist_vectors,
    )

    bundle_meta = {
        "format_version": 1,
        "version": version,
        "tier": tier,
        "dims": dims,
        "tracks": tracks.height,
        "artists": artists.height,
        "built_at": built_at,
        "metric": USSEARCH_SETTINGS["metric"],
        "dtype": USSEARCH_SETTINGS["dtype"],
        "connectivity": USSEARCH_SETTINGS["connectivity"],
        "expansion_add": USSEARCH_SETTINGS["expansion_add"],
        "expansion_search": USSEARCH_SETTINGS["expansion_search"],
        "normalized": True,
        "channel": channel,
        "signals": {"bm25_als": 0.50, "session_item2vec": 0.35, "tag_era_svd": 0.15},
        "training": {
            "factors": train_report.get("factors"),
            "iterations": train_report.get("iterations"),
            "regularization": train_report.get("regularization"),
            "session_dims": train_report.get("session_dims"),
            "tag_dims": train_report.get("tag_dims"),
        },
        "sources": sources or {},
    }
    write_json(bundle_dir / "bundle_meta.json", bundle_meta)

    tar_path = out_dir / f"melodybrain-{tier}.tar.zst"
    log.info("package: %s", tar_path.name)
    _package(bundle_dir, tar_path)
    tar_size = tar_path.stat().st_size
    digest = sha256_file(tar_path)

    manifest = {
        "updated_at": built_at,
        "models": {
            tier: {
                "version": version,
                "tracks": tracks.height,
                "artists": artists.height,
                "dims": dims,
                "size_bytes": tar_size,
                "sha256": digest,
                "url": (
                    f"https://huggingface.co/datasets/{repo_id}/resolve/main/"
                    f"{'beta/' if channel == 'beta' else ''}{tar_path.name}"
                ),
            }
        },
    }
    write_json(out_dir / "manifest.json", manifest)
    write_json(bundle_dir / "manifest.json", manifest)

    report = {
        "tier": tier,
        "version": version,
        "channel": channel,
        "dev": dev,
        "tracks": tracks.height,
        "artists": artists.height,
        "dims": dims,
        "bundle_dir": str(bundle_dir),
        "tar": str(tar_path),
        "tar_bytes": tar_size,
        "tar_human": human_bytes(tar_size),
        "sha256": digest,
        "sqlite": sqlite_report,
        "vectors_index": track_index_report,
        "artists_index": artist_index_report,
        "seconds": round(time.time() - started, 2),
        "built_at": built_at,
    }
    write_json(out_dir / "export_report.json", report)
    log.info(
        "exported %s (%s) in %.1fs",
        tar_path.name,
        human_bytes(tar_size),
        time.time() - started,
    )
    return report


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--prepared", type=Path, default=Path("build/dev/prepared"))
    parser.add_argument("--model", type=Path, default=Path("build/dev/model"))
    parser.add_argument("--out", type=Path, default=Path("build/dev/export"))
    parser.add_argument("--tier", choices=("mini", "lite", "deep"), default="lite")
    parser.add_argument("--dims", type=int, default=0)
    parser.add_argument("--version", default="")
    parser.add_argument(
        "--repo-id",
        default=os.getenv("HF_REPO_ID", "wa-th/melodybrain-models"),
    )
    parser.add_argument("--channel", choices=("stable", "beta"), default="stable")
    parser.add_argument("--dev", action="store_true")
    parser.add_argument("--log-level", default="INFO")
    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    setup_logging(args.log_level)
    dims = args.dims or (64 if args.tier in {"mini", "lite"} else 128)
    version = args.version or model_version()
    sources: dict[str, Any] = {}
    fetch_report = args.out.parent / "raw" / "fetch_report.json"
    if fetch_report.exists():
        sources = read_json(fetch_report).get("sources", {})
    report = export(
        args.prepared,
        args.model,
        args.out,
        tier=args.tier,
        dims=dims,
        version=version,
        repo_id=args.repo_id,
        dev=args.dev,
        channel=args.channel,
        sources=sources,
    )
    print(json.dumps(report, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
