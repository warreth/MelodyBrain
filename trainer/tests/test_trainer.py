from __future__ import annotations

import tarfile
from pathlib import Path

import numpy as np
import polars as pl
import zstandard as zstd

from src import export as export_mod
from src.fetch import _latest_named
from src.prepare import _synthetic_catalog
from src.query import Bundle
from src.train import _bm25_weight, _project
from src.utils import norm_key, normalize_text


def test_normalize_text_strips_release_noise() -> None:
    assert normalize_text("One More Time (Remastered 2001)") == "one more time"
    assert normalize_text("Song (feat. Someone)") == "song"
    assert normalize_text("Café del Mar - 2012 Remaster") == "cafe del mar"
    assert normalize_text("Don't Stop Me Now") == "don t stop me now"


def test_norm_key_is_artist_plus_title() -> None:
    assert norm_key("Daft Punk", "One More Time") == "daft punk one more time"


def test_latest_named_uses_date() -> None:
    entries = [
        ("listenbrainz-dump-1-20260101-000000-full", "https://example/1"),
        ("listenbrainz-dump-2-20260201-000000-full", "https://example/2"),
        ("unrelated", "https://example/3"),
    ]
    name, href = _latest_named(entries, "listenbrainz-dump-")
    assert name.endswith("20260201-000000-full")
    assert href == "https://example/2"


def test_bm25_weight_keeps_shape_and_is_finite() -> None:
    from scipy import sparse

    matrix = sparse.csr_matrix(
        np.array([[1, 2, 0], [0, 1, 3], [2, 0, 1]], dtype=np.float32)
    )
    weighted = _bm25_weight(matrix)
    assert weighted.shape == matrix.shape
    assert np.isfinite(weighted.data).all()
    assert weighted.nnz == matrix.nnz


def test_projection_normalizes_to_target_dims() -> None:
    matrix = np.random.default_rng(1).normal(size=(50, 20)).astype(np.float32)
    projected, report = _project(matrix, 8)
    assert projected.shape == (50, 8)
    assert report["output_dims"] == 8
    assert np.allclose(np.linalg.norm(projected, axis=1), 1.0, atol=1e-5)


def test_synthetic_catalog_contains_every_anchor() -> None:
    tracks, listens = _synthetic_catalog(users=12)
    anchor_titles = set(zip(tracks.filter(pl.col("is_anchor"))["artist_name"], tracks.filter(pl.col("is_anchor"))["title"], strict=False))
    expected = {
        ("Daft Punk", "One More Time"),
        ("Arctic Monkeys", "Do I Wanna Know?"),
        ("Radiohead", "Karma Police"),
        ("Kendrick Lamar", "HUMBLE."),
        ("Charlotte de Witte", "Kali"),
        ("Amelie Lens", "In My Mind"),
        ("Tame Impala", "Let It Happen"),
        ("Dua Lipa", "Levitating"),
    }
    assert expected.issubset(anchor_titles)
    assert listens.height > 0
    assert listens.schema["listened_at"] == pl.Datetime("us")


def _write_mini_bundle(tmp_path: Path) -> Path:
    prepared = tmp_path / "prepared"
    model = tmp_path / "model"
    out = tmp_path / "export"
    prepared.mkdir()
    model.mkdir()
    tracks = pl.DataFrame(
        {
            "track_id": [0, 1, 2],
            "recording_mbid": ["mbid-0", "mbid-1", "mbid-2"],
            "isrc": ["AAA00000001", "AAA00000002", "AAA00000003"],
            "artist_id": [0, 0, 1],
            "artist_key": ["a", "a", "b"],
            "artist_mbid": ["am-0", "am-0", "am-1"],
            "artist_name": ["Artist A", "Artist A", "Artist B"],
            "title": ["Alpha One", "Alpha Two", "Beta One"],
            "norm_artist": ["artist a", "artist a", "artist b"],
            "norm_title": ["alpha one", "alpha two", "beta one"],
            "norm_key": ["artist a alpha one", "artist a alpha two", "artist b beta one"],
            "release_year": [2001, 2002, 2003],
            "era_bucket": ["era_2000s", "era_2000s", "era_2000s"],
            "popularity": [1.0, 0.5, 0.2],
            "tags": ["house,electronic", "house", "rock"],
            "listener_count": [100, 50, 10],
            "play_count": [500, 100, 20],
            "is_anchor": [False, False, False],
            "source": ["synthetic", "synthetic", "synthetic"],
        }
    )
    artists = pl.DataFrame(
        {
            "artist_id": [0, 1],
            "artist_mbid": ["am-0", "am-1"],
            "name": ["Artist A", "Artist B"],
            "norm_name": ["artist a", "artist b"],
            "popularity": [1.0, 0.3],
            "track_count": [2, 1],
        }
    )
    tracks.write_parquet(prepared / "tracks.parquet")
    artists.write_parquet(prepared / "artists.parquet")
    rng = np.random.default_rng(7)
    track_vectors = rng.normal(size=(3, 64)).astype(np.float32)
    track_vectors /= np.linalg.norm(track_vectors, axis=1, keepdims=True)
    artist_vectors = rng.normal(size=(2, 64)).astype(np.float32)
    artist_vectors /= np.linalg.norm(artist_vectors, axis=1, keepdims=True)
    np.savez(
        model / "embeddings.npz",
        track_vectors=track_vectors,
        artist_vectors=artist_vectors,
        track_ids=np.array([0, 1, 2]),
        artist_ids=np.array([0, 1]),
    )
    export_mod.export(
        prepared,
        model,
        out,
        tier="lite",
        dims=64,
        version="test",
        repo_id="example/repo",
        dev=True,
    )
    return out


def test_export_roundtrip_and_query(tmp_path: Path) -> None:
    out = _write_mini_bundle(tmp_path)
    assert (out / "melodyflow-lite.tar.zst").exists()
    with (out / "melodyflow-lite.tar.zst").open("rb") as raw:
        with zstd.ZstdDecompressor().stream_reader(raw) as reader:
            with tarfile.open(fileobj=reader, mode="r|") as archive:
                assert archive.getnames() == [
                    "brain.sqlite",
                    "vectors.usearch",
                    "artists.usearch",
                    "bundle_meta.json",
                ]
    bundle = Bundle(out)
    try:
        seed, method, _ = bundle.find_track(query="Alpha One", artist="Artist A")
        assert method == "norm_key"
        assert seed is not None and seed["title"] == "Alpha One"
        rows = bundle.recommend(seed, limit=2)
        assert rows
        assert all("score" in row and "tags" in row for row in rows)
        artist_only, artist_method, _ = bundle.find_track(artist="Artist B")
        assert artist_only is not None and artist_method in {"fts", "artist_fallback"}
        artist_row = bundle.find_artist("Artist B")
        assert artist_row is not None
        artist_vector = bundle.artists.get(int(artist_row["artist_id"]))
        fallback_rows = bundle.recommend(None, vector=artist_vector, limit=2)
        assert fallback_rows
    finally:
        bundle.close()


def test_export_schema_has_required_indexes(tmp_path: Path) -> None:
    out = _write_mini_bundle(tmp_path)
    import sqlite3

    con = sqlite3.connect(out / "bundle" / "brain.sqlite")
    try:
        names = {
            row[0]
            for row in con.execute(
                "SELECT name FROM sqlite_master WHERE type IN ('table','index')"
            )
        }
        assert {"meta", "artists", "tracks", "tracks_fts"} <= names
        assert {"idx_artists_mbid", "idx_artists_norm", "idx_tracks_mbid"} <= names
        assert con.execute(
            "SELECT count(*) FROM tracks_fts WHERE tracks_fts MATCH 'alpha'"
        ).fetchone()[0] == 2
    finally:
        con.close()
