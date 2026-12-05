from __future__ import annotations

import io
import json
import tarfile
from datetime import datetime, timedelta
from pathlib import Path

import numpy as np
import polars as pl
import pytest
import zstandard as zstd

from src import export as export_mod
from src import publish as publish_mod
from src.fetch import _latest_named
from src.pipeline import _cleanup_raw
from src.prepare import (
    _add_ids,
    _real_recordings,
    _select_tracks,
    _synthetic_catalog,
    derive_lite_from_deep,
    load_recording_metadata,
    prepare,
)
from src.query import Bundle
from src.train import _bm25_weight, _build_session_corpus, _corpus_sentences, _project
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


def test_recording_metadata_filters_to_candidate_mbids(tmp_path: Path) -> None:
    path = tmp_path / "recording.jsonl"
    rows = [
        {
            "id": "rec-1",
            "title": "One",
            "artist-credit": [{"artist": {"id": "artist-1", "name": "Artist One"}}],
            "isrcs": ["AAA00000001"],
        },
        {
            "id": "rec-2",
            "title": "Two",
            "artist-credit": [{"artist": {"id": "artist-2", "name": "Artist Two"}}],
            "isrcs": ["AAA00000002"],
            "tags": [{"name": "rock", "count": 1}],
        },
    ]
    path.write_text("\n".join(json.dumps(row) for row in rows) + "\n", encoding="utf-8")

    metadata, artists = load_recording_metadata(path, {"rec-2"})

    assert set(metadata) == {"rec-2"}
    assert metadata["rec-2"]["title"] == "Two"
    assert "name:artist two" in artists


def test_session_corpus_orders_tracks_and_drops_singletons(tmp_path: Path) -> None:
    sessions = tmp_path / "sessions.parquet"
    corpus = tmp_path / "sessions.txt"
    pl.DataFrame(
        {
            "session_id": ["a", "a", "b"],
            "track_id": [5, 3, 9],
            "position": [1, 2, 1],
        }
    ).write_parquet(sessions)

    report = _build_session_corpus(sessions, corpus, memory_limit="1GB")

    assert report["bytes"] > 0
    assert list(_corpus_sentences(corpus)) == [["5", "3"]]


def test_real_recordings_limits_candidates_inside_duckdb(tmp_path: Path) -> None:
    import duckdb

    spark = tmp_path / "spark"
    spark.mkdir()
    rows = []
    for recording in ("rec-1", "rec-2", "rec-3"):
        listeners = {"rec-1": 3, "rec-2": 2, "rec-3": 1}[recording]
        for user in range(listeners):
            rows.append(
                {
                    "listened_at": datetime(2026, 1, 1, 0, user),
                    "user_id": user,
                    "recording_mbid": recording,
                    "artist_name": "Artist",
                    "recording_name": recording,
                    "release_mbid": None,
                    "release_name": None,
                    "artist_credit_mbids": ["artist-1"],
                }
            )
    pl.DataFrame(rows).write_parquet(spark / "0.parquet")
    con = duckdb.connect()
    try:
        frame = _real_recordings(con, spark, limit=2)
    finally:
        con.close()

    assert frame.height == 2
    assert set(frame["recording_mbid"].to_list()) == {"rec-1", "rec-2"}
    assert frame["listener_count"].to_list() == [3, 2]


def test_real_recordings_fast_rank_keeps_counts(tmp_path: Path) -> None:
    import duckdb

    spark = tmp_path / "spark"
    spark.mkdir()
    rows = []
    for recording in ("rec-1", "rec-2", "rec-3"):
        listeners = {"rec-1": 3, "rec-2": 2, "rec-3": 1}[recording]
        for user in range(listeners):
            rows.append(
                {
                    "listened_at": datetime(2026, 1, 1, 0, user),
                    "user_id": user,
                    "recording_mbid": recording,
                    "artist_name": "Artist",
                    "recording_name": recording,
                    "release_mbid": None,
                    "release_name": None,
                    "artist_credit_mbids": ["artist-1"],
                }
            )
    pl.DataFrame(rows).write_parquet(spark / "0.parquet")
    con = duckdb.connect()
    try:
        frame = _real_recordings(
            con,
            spark,
            limit=2,
            metadata_mode="counts",
        )
    finally:
        con.close()

    assert set(frame["recording_mbid"].to_list()) == {"rec-1", "rec-2"}
    assert frame["listener_count"].to_list() == [3, 2]
    assert frame["artist_name"].to_list() == [None, None]
    assert frame["title"].to_list() == [None, None]


def _write_mini_bundle(tmp_path: Path, channel: str = "stable") -> Path:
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
        channel=channel,
    )
    return out


def test_export_roundtrip_and_query(tmp_path: Path) -> None:
    out = _write_mini_bundle(tmp_path)
    assert (out / "melodybrain-lite.tar.zst").exists()
    with (out / "melodybrain-lite.tar.zst").open("rb") as raw:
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


def test_promote_export_rewrites_paths(tmp_path: Path) -> None:
    local = _write_mini_bundle(tmp_path)
    target = tmp_path / "promoted"

    report = export_mod.promote_export(local, target, "lite")

    assert (target / "bundle" / "brain.sqlite").exists()
    assert (target / "melodybrain-lite.tar.zst").exists()
    assert report["tar"] == str(target / "melodybrain-lite.tar.zst")
    assert report["bundle_dir"] == str(target / "bundle")
    persisted = json.loads((target / "export_report.json").read_text())
    assert persisted["tar"] == report["tar"]
    assert persisted["bundle_dir"] == report["bundle_dir"]


def test_query_resolves_prefix_and_one_character_typo(tmp_path: Path) -> None:
    out = _write_mini_bundle(tmp_path)
    bundle = Bundle(out)
    try:
        prefix, prefix_method, _ = bundle.find_track(artist="Artist A", title="Alph")
        assert prefix is not None
        assert prefix["title"] == "Alpha One"
        assert prefix_method == "fts_prefix"

        typo, typo_method, _ = bundle.find_track(artist="Artist A", title="Alpha Onx")
        assert typo is not None
        assert typo["title"] == "Alpha One"
        assert typo_method == "fuzzy"

        unrelated, unrelated_method, _ = bundle.find_track(
            artist="Artist A", title="Zeta Nine"
        )
        assert unrelated is None
        assert unrelated_method == "artist_fallback"
    finally:
        bundle.close()


def test_recommend_blocks_adjacent_same_artist_id(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    out = _write_mini_bundle(tmp_path)
    bundle = Bundle(out)
    try:
        def fake_search(vector, limit):
            return [
                {"track_id": 10, "artist_id": 1, "artist_name": "Daft Punk", "popularity": 1.0},
                {
                    "track_id": 11,
                    "artist_id": 1,
                    "artist_name": "Daft Punk feat. Guest",
                    "popularity": 0.9,
                },
                {"track_id": 12, "artist_id": 2, "artist_name": "Other", "popularity": 0.8},
            ]

        monkeypatch.setattr(bundle, "search", fake_search)
        rows = bundle.recommend(None, vector=np.zeros(64, dtype=np.float32), limit=3)
        assert [row["track_id"] for row in rows] == [10, 12]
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
        assert {
            "idx_artists_mbid",
            "idx_artists_norm",
            "idx_tracks_mbid",
            "idx_tracks_norm_key",
        } <= names
        assert con.execute(
            "SELECT count(*) FROM tracks_fts WHERE tracks_fts MATCH 'alpha'"
        ).fetchone()[0] == 2
    finally:
        con.close()


def test_primary_artist_key_collapses_featured_credits() -> None:
    from src.utils import primary_artist_key

    assert primary_artist_key("Daft Punk feat. Pharrell Williams") == "daft punk"
    assert primary_artist_key("Daft Punk, Pharrell Williams & Nile Rodgers") == "daft punk"
    assert primary_artist_key("Daft Punk, Pharrell Williams") == "daft punk"
    assert primary_artist_key("Daft Punk & Pharrell Williams") == "daft punk"
    assert primary_artist_key("Daft Punk x Pharrell Williams") == "daft punk"
    assert primary_artist_key("Bazart & Pommelien Thijs") == "bazart"
    assert primary_artist_key("The Weeknd featuring Daft Punk") == "the weeknd"
    assert primary_artist_key("Simon & Garfunkel") == "simon and garfunkel"
    assert primary_artist_key("Above & Beyond") == "above and beyond"
    assert primary_artist_key("Chase & Status") == "chase and status"
    assert primary_artist_key("Earth, Wind & Fire") == "earth wind and fire"
    assert primary_artist_key("Crosby, Stills & Nash") == "crosby stills and nash"
    assert primary_artist_key("Tyler, The Creator") == "tyler the creator"
    assert primary_artist_key("Hootie & the Blowfish") == "hootie and the blowfish"
    assert primary_artist_key("With Confidence") == "with confidence"


def test_edit_distance_is_bounded() -> None:
    from src.utils import edit_distance

    assert edit_distance("one more tim", "one more time", 2) == 1
    assert edit_distance("one more tim", "one more time", 0) == 1
    assert edit_distance("completely different", "one more time", 2) == 3


def _write_mb_table(archive: tarfile.TarFile, name: str, rows: list[str]) -> None:
    payload = ("\n".join(rows) + "\n").encode("utf-8")
    info = tarfile.TarInfo(name)
    info.size = len(payload)
    archive.addfile(info, io.BytesIO(payload))


def test_load_mb_metadata_joins_isrc_tags_and_redirects(tmp_path: Path) -> None:
    from src.prepare import load_mb_metadata

    core = tmp_path / "mbdump.tar.bz2"
    with tarfile.open(core, "w:bz2") as archive:
        _write_mb_table(
            archive,
            "mbdump/artist",
            ["1\tartist-a\tArtist A\tArtist A"],
        )
        _write_mb_table(
            archive,
            "mbdump/recording",
            [
                "10\tmbid-a\tTrack A\t1\t0",
                "11\tmbid-b\tTrack B\t1\t0",
            ],
        )
        _write_mb_table(
            archive,
            "mbdump/isrc",
            [
                "100\t10\tUSAAA0000001\t0",
                "101\t11\tUSAAA0000002\t0",
            ],
        )
        _write_mb_table(
            archive,
            "mbdump/recording_gid_redirect",
            ["mbid-old\t11\t2020-01-01"],
        )

    derived = tmp_path / "mbdump-derived.tar.bz2"
    with tarfile.open(derived, "w:bz2") as archive:
        _write_mb_table(
            archive,
            "mbdump/recording_tag",
            [
                "10\t100\t2\t2024-01-01",
                "11\t101\t1\t2024-01-01",
            ],
        )
        _write_mb_table(
            archive,
            "mbdump/artist_tag",
            ["1\t102\t3\t2024-01-01"],
        )
        _write_mb_table(
            archive,
            "mbdump/tag",
            ["100\ttechno\t1", "101\thouse\t1", "102\tdance\t1"],
        )

    metadata, artist_tags, stats = load_mb_metadata(
        core,
        derived,
        {"mbid-a", "mbid-old"},
        {"artist-a"},
    )

    assert metadata["mbid-a"]["isrc"] == "USAAA0000001"
    assert metadata["mbid-a"]["tags"] == ["techno"]
    assert metadata["mbid-old"]["isrc"] == "USAAA0000002"
    assert metadata["mbid-old"]["tags"] == ["house"]
    assert artist_tags["mbid:artist-a"] == ["dance"]
    assert stats["source"] == "mbdump"
    assert stats["redirects"] == 1


def test_real_recordings_applies_recent_month_window(tmp_path: Path) -> None:
    import duckdb

    spark = tmp_path / "spark"
    spark.mkdir()
    now = datetime.now()
    rows = []
    for recording, days_ago in (("old", 240), ("recent", 10)):
        rows.append(
            {
                "listened_at": now - timedelta(days=days_ago),
                "user_id": 1,
                "recording_mbid": recording,
                "artist_name": "Artist",
                "recording_name": recording,
                "release_mbid": None,
                "release_name": None,
                "artist_credit_mbids": ["artist-1"],
            }
        )
    pl.DataFrame(rows).write_parquet(spark / "0.parquet")
    con = duckdb.connect()
    try:
        frame = _real_recordings(con, spark, months=6)
    finally:
        con.close()

    assert frame.height == 1
    assert frame["recording_mbid"].to_list() == ["recent"]


def test_prepare_reuses_candidates_checkpoint(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    raw = tmp_path / "raw"
    prepared = tmp_path / "prepared"
    (raw / "spark").mkdir(parents=True)
    pl.DataFrame(
        {
            "listened_at": [
                datetime(2026, 1, 1, 0, 0),
                datetime(2026, 1, 1, 0, 1),
                datetime(2026, 1, 2, 0, 0),
            ],
            "user_id": [1, 1, 2],
            "recording_mbid": ["rec-1", "rec-2", "rec-3"],
            "artist_name": ["Artist One", "Artist Two", "Artist Three"],
            "recording_name": ["Track One", "Track Two", "Track Three"],
            "release_mbid": [None, None, None],
            "release_name": [None, None, None],
            "artist_credit_mbids": [["artist-1"], ["artist-2"], ["artist-3"]],
        }
    ).write_parquet(raw / "spark" / "0.parquet")

    first = prepare(
        raw,
        prepared,
        tier="lite",
        dev=False,
        target_tracks=3,
        min_listeners=1,
        memory_limit="1GB",
        threads=2,
    )
    assert first["candidates_reused"] is False
    for name in ("tracks.complete", "tracks.parquet", "artists.parquet"):
        (prepared / name).unlink()

    def fail(*args, **kwargs):
        raise AssertionError("the candidates checkpoint should be reused")

    monkeypatch.setattr("src.prepare._real_recordings", fail)
    second = prepare(
        raw,
        prepared,
        tier="lite",
        dev=False,
        target_tracks=3,
        min_listeners=1,
        memory_limit="1GB",
        threads=2,
    )
    assert second["candidates_reused"] is True
    assert second["tracks"] == 3


def test_prepare_reuses_tracks_checkpoint_without_report(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    raw = tmp_path / "raw"
    prepared = tmp_path / "prepared"
    (raw / "spark").mkdir(parents=True)
    pl.DataFrame(
        {
            "listened_at": [
                datetime(2026, 1, 1, 0, 0),
                datetime(2026, 1, 1, 0, 1),
                datetime(2026, 1, 2, 0, 0),
            ],
            "user_id": [1, 1, 2],
            "recording_mbid": ["rec-1", "rec-2", "rec-3"],
            "artist_name": ["Artist One", "Artist Two", "Artist Three"],
            "recording_name": ["Track One", "Track Two", "Track Three"],
            "release_mbid": [None, None, None],
            "release_name": [None, None, None],
            "artist_credit_mbids": [["artist-1"], ["artist-2"], ["artist-3"]],
        }
    ).write_parquet(raw / "spark" / "0.parquet")

    first = prepare(
        raw,
        prepared,
        tier="lite",
        dev=False,
        target_tracks=3,
        min_listeners=1,
        memory_limit="1GB",
        threads=2,
    )
    assert first["tracks_reused"] is False
    (prepared / "prepare_report.json").unlink()

    def fail(*args, **kwargs):
        raise AssertionError("the tracks checkpoint should be reused")

    monkeypatch.setattr("src.prepare._real_recordings", fail)
    second = prepare(
        raw,
        prepared,
        tier="lite",
        dev=False,
        target_tracks=3,
        min_listeners=1,
        memory_limit="1GB",
        threads=2,
    )
    assert second["tracks_reused"] is True
    assert second["tracks"] == 3
    assert second["metadata_source"] == "tracks_checkpoint"


def test_production_prepare_never_adds_synthetic_tracks(tmp_path: Path) -> None:
    raw = tmp_path / "raw"
    prepared = tmp_path / "prepared"
    (raw / "spark").mkdir(parents=True)
    tracks = pl.DataFrame(
        {
            "listened_at": pl.Series(
                ["2026-01-01T00:00:00", "2026-01-01T00:01:00", "2026-01-02T00:00:00"],
                dtype=pl.Datetime("us"),
            ),
            "user_id": [1, 1, 2],
            "recording_mbid": ["rec-1", "rec-2", "rec-3"],
            "artist_name": ["Artist One", "Artist Two", "Artist Three"],
            "recording_name": ["Track One", "Track Two", "Track Three"],
            "release_mbid": [None, None, None],
            "release_name": [None, None, None],
            "artist_credit_mbids": [["artist-1"], ["artist-2"], ["artist-3"]],
        }
    )
    tracks.write_parquet(raw / "spark" / "0.parquet")

    report = prepare(
        raw,
        prepared,
        tier="lite",
        dev=False,
        target_tracks=3,
        min_listeners=1,
        memory_limit="1GB",
        threads=2,
    )

    assert report["mode"] == "full"
    assert report["synthetic_tracks"] == 0
    assert report["synthetic_disabled"] is True
    output = pl.read_parquet(prepared / "tracks.parquet")
    assert output["source"].unique().to_list() == ["listenbrainz"]
    assert (prepared / "sessions.txt").exists()
    assert (prepared / "sessions.txt").read_text(encoding="utf-8").strip()
    assert not (prepared / "duckdb_tmp").exists()
    assert not (prepared / "prepare.duckdb").exists()


def test_derive_lite_from_deep_remaps_ids_and_filters_sessions(tmp_path: Path) -> None:
    deep = tmp_path / "deep"
    lite = tmp_path / "lite"
    deep.mkdir()
    raw_tracks = pl.DataFrame(
        {
            "recording_mbid": ["rec-1", "rec-2", "rec-3", "rec-4"],
            "artist_name": ["Artist A", "Artist A", "Artist B", "Artist C"],
            "title": ["One", "Two", "Three", "Four"],
            "artist_mbid": [None, None, None, None],
            "release_mbid": [None, None, None, None],
            "release_name": [None, None, None, None],
            "isrc": [None, None, None, None],
            "tags": [["pop"], ["pop"], ["rock"], ["jazz"]],
            "release_year": [2020, 2020, 2021, 2022],
            "is_anchor": [False, False, False, False],
            "source": ["listenbrainz"] * 4,
            "genre": [None] * 4,
            "listener_count": [100, 90, 80, 70],
            "play_count": [10, 9, 8, 7],
        }
    )
    selected = _select_tracks(raw_tracks, 0, 1)
    tracks, artists = _add_ids(selected)
    tracks = tracks.with_columns(pl.lit("2020s").alias("era_bucket"))
    tracks.write_parquet(deep / "tracks.parquet")
    artists.write_parquet(deep / "artists.parquet")
    pl.DataFrame(
        {
            "user_id": [1, 1, 1, 2, 2],
            "track_id": [0, 1, 2, 2, 3],
            "plays": [5, 4, 3, 2, 1],
        }
    ).write_parquet(deep / "interactions.parquet")
    pl.DataFrame(
        {
            "session_id": ["s1", "s1", "s1", "s2", "s2"],
            "user_id": [1, 1, 1, 2, 2],
            "track_id": [0, 1, 2, 2, 3],
            "position": [1, 2, 3, 1, 2],
            "listened_at": pl.Series(
                [
                    "2026-01-01T00:00:00",
                    "2026-01-01T00:10:00",
                    "2026-01-01T00:20:00",
                    "2026-01-02T00:00:00",
                    "2026-01-02T00:10:00",
                ],
                dtype=pl.Datetime("us"),
            ),
        }
    ).write_parquet(deep / "sessions.parquet")

    report = derive_lite_from_deep(deep, lite, target_tracks=2, memory_limit="1GB", threads=2)

    lite_tracks = pl.read_parquet(lite / "tracks.parquet").sort("track_id")
    assert lite_tracks["recording_mbid"].to_list() == ["rec-1", "rec-2"]
    assert lite_tracks["track_id"].to_list() == [0, 1]
    assert lite_tracks["artist_id"].to_list() == [0, 0]
    assert pl.read_parquet(lite / "artists.parquet").height == 1
    interactions = pl.read_parquet(lite / "interactions.parquet").sort("track_id")
    assert interactions["track_id"].to_list() == [0, 1]
    assert interactions["plays"].to_list() == [5, 4]
    sessions = pl.read_parquet(lite / "sessions.parquet").sort("position")
    assert sessions["session_id"].unique().to_list() == ["s1"]
    assert sessions["track_id"].to_list() == [0, 1]
    assert (lite / "sessions.txt").read_text(encoding="utf-8").strip() == "0 1"
    assert report["derived_from"] == "deep"
    assert report["tracks"] == 2


def test_export_channel_changes_manifest_url(tmp_path: Path) -> None:
    out = _write_mini_bundle(tmp_path, channel="beta")
    manifest = json.loads((out / "manifest.json").read_text())
    assert "/beta/melodybrain-lite.tar.zst" in manifest["models"]["lite"]["url"]
    assert json.loads((out / "bundle" / "bundle_meta.json").read_text())["channel"] == "beta"


def test_publish_dry_run_uses_beta_prefix_and_requires_evaluation(tmp_path: Path) -> None:
    out = _write_mini_bundle(tmp_path, channel="beta")
    with pytest.raises(FileNotFoundError):
        publish_mod.publish(
            out, tier="lite", repo_id="example/repo", token=None,
            confirm=False, channel="beta",
        )

    (out / "evaluation_report.json").write_text(json.dumps({"passed": False, "dev": True, "tracks": 3}))
    with pytest.raises(RuntimeError):
        publish_mod.publish(
            out, tier="lite", repo_id="example/repo", token=None,
            confirm=False, channel="beta",
        )

    (out / "evaluation_report.json").write_text(json.dumps({"passed": True, "dev": True, "tracks": 3}))
    result = publish_mod.publish(
        out,
        tier="lite",
        repo_id="example/repo",
        token=None,
        confirm=False,
        channel="beta",
    )
    assert result["uploaded"] is False
    assert result["channel"] == "beta"
    assert result["artifact_path"] == "beta/melodybrain-lite.tar.zst"
    assert result["manifest_path"] == "beta/manifest.json"
    assert "/beta/" in result["url"]

    smoke = publish_mod.publish(
        out,
        tier="lite",
        repo_id="example/repo",
        token=None,
        confirm=False,
        channel="beta",
        prefix="smoke",
    )
    assert smoke["artifact_path"] == "beta/smoke/melodybrain-lite.tar.zst"
    assert smoke["manifest_path"] == "beta/smoke/manifest.json"


def test_hf_dataset_card_names_sources_and_license() -> None:
    card = publish_mod.dataset_card()
    assert "ListenBrainz" in card
    assert "MusicBrainz" in card
    assert "CC BY-NC-SA 4.0" in card
    assert "\u2014" not in card and "\u2013" not in card


def test_cleanup_raw_removes_dump_directories(tmp_path: Path) -> None:
    raw = tmp_path / "raw"
    (raw / "spark").mkdir(parents=True)
    (raw / "mb").mkdir(parents=True)
    (raw / "spark" / "0.parquet").write_bytes(b"x")
    (raw / "mb" / "canonical.csv").write_text("x")
    (raw / "fetch_report.json").write_text("{}")
    _cleanup_raw(raw)
    assert not raw.exists()
