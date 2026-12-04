"""Train the hybrid three-signal MelodyBrain embedding.

Signal A: BM25-weighted implicit ALS over user/track play counts (50%).
Signal B: session skip-gram (Item2Vec) over 30-minute listening sessions (35%).
Signal C: TF-IDF -> TruncatedSVD over tags, artist identity and era (15%).
The three L2-normalized signals are concatenated, projected to the tier
dimensionality (64 Lite / 128 Deep) and normalized again. Artist fallback
vectors are popularity-weighted averages of their track vectors.
"""

from __future__ import annotations

import argparse
import json
import logging
import os
import shutil
import time
from collections.abc import Iterator
from pathlib import Path
from typing import Any

import duckdb
import numpy as np
import polars as pl
from scipy import sparse
from sklearn.decomposition import IncrementalPCA, TruncatedSVD
from sklearn.feature_extraction.text import TfidfVectorizer

from .utils import cpu_count, iso_z, setup_logging, utc_now, write_json

log = logging.getLogger("melodybrain.train")

TIER_DIMS = {"mini": 64, "lite": 64, "deep": 128}
TIER_FACTORS = {"mini": 64, "lite": 64, "deep": 128}
TIER_SESSION_DIMS = {"mini": 48, "lite": 48, "deep": 64}


def _bm25_weight(matrix: sparse.csr_matrix, k1: float = 100.0, b: float = 0.8) -> sparse.csr_matrix:
    try:
        from implicit.nearest_neighbours import bm25_weight

        weighted = bm25_weight(matrix, K1=k1, B=b)
    except Exception:
        # Same formula as implicit.nearest_neighbours.bm25_weight, kept as a
        # fallback so a dependency drift cannot silently disable signal A.
        coo = matrix.tocoo()
        n_users = float(matrix.shape[0])
        idf = np.log(n_users) - np.log1p(np.bincount(coo.col, minlength=matrix.shape[1]))
        row_sums = np.ravel(matrix.sum(axis=1))
        average_length = max(float(row_sums.mean()), 1e-9)
        length_norm = (1.0 - b) + b * row_sums / average_length
        coo.data = (
            coo.data
            * (k1 + 1.0)
            / (k1 * length_norm[coo.row] + coo.data)
            * idf[coo.col]
        )
        weighted = coo
    weighted = sparse.csr_matrix(weighted, dtype=np.float32)
    weighted.sum_duplicates()
    return weighted


def _fit_als(
    user_items: sparse.csr_matrix,
    factors: int,
    iterations: int,
    regularization: float,
    use_gpu: bool,
) -> Any:
    if use_gpu:
        try:
            from implicit.gpu.als import AlternatingLeastSquares as GPUALS

            model = GPUALS(
                factors=factors,
                iterations=iterations,
                regularization=regularization,
                random_state=42,
                calculate_training_loss=True,
            )
            log.info("ALS: using GPU backend")
            model.fit(user_items, show_progress=True)
            return model
        except Exception as exc:  # pragma: no cover - only on CUDA hosts
            log.warning("ALS: GPU backend unavailable (%s), falling back to CPU", exc)
    import implicit.cpu.als as implicit_cpu_als
    from implicit.als import AlternatingLeastSquares

    if not hasattr(np.__config__, "get_info"):
        # implicit 0.7.1 calls the removed NumPy 1.x get_info helper while
        # checking BLAS. The CPU solver itself works with NumPy 2, so skip
        # only that obsolete check. The GPU image uses the same pin.
        implicit_cpu_als.check_blas_config = lambda: None

    model = AlternatingLeastSquares(
        factors=factors,
        iterations=iterations,
        regularization=regularization,
        random_state=42,
        calculate_training_loss=True,
    )
    log.info("ALS: using CPU backend on %s users x %s items", *user_items.shape)
    model.fit(user_items, show_progress=True)
    return model


def _l2(matrix: np.ndarray) -> np.ndarray:
    norms = np.linalg.norm(matrix, axis=1, keepdims=True)
    norms[norms == 0] = 1.0
    return (matrix / norms).astype(np.float32)


def _sql_str(value: str | Path) -> str:
    return str(value).replace("'", "''")


def _build_session_corpus(
    sessions_path: Path,
    corpus_path: Path,
    *,
    memory_limit: str = "8GB",
) -> dict[str, Any]:
    """Write one space-separated track-id line per session with DuckDB."""
    if not sessions_path.exists():
        raise FileNotFoundError(sessions_path)
    started = time.time()
    temp_dir = Path(os.getenv("MELODYBRAIN_DUCKDB_TEMP", corpus_path.parent / "duckdb_tmp"))
    temp_dir.mkdir(parents=True, exist_ok=True)
    con = duckdb.connect()
    try:
        con.execute(f"PRAGMA memory_limit='{memory_limit}'")
        con.execute(f"PRAGMA temp_directory='{_sql_str(temp_dir)}'")
        con.execute("PRAGMA preserve_insertion_order=false")
        con.execute(
            f"""
            COPY (
                SELECT string_agg(CAST(track_id AS VARCHAR), ' ' ORDER BY position) AS sentence
                FROM read_parquet('{_sql_str(sessions_path)}')
                GROUP BY session_id
                HAVING count(*) BETWEEN 2 AND 200
                ORDER BY session_id
            ) TO '{_sql_str(corpus_path)}'
            (FORMAT CSV, HEADER false, DELIMITER '\t')
            """
        )
    finally:
        con.close()
        shutil.rmtree(temp_dir, ignore_errors=True)
    return {
        "path": str(corpus_path),
        "bytes": corpus_path.stat().st_size if corpus_path.exists() else 0,
        "seconds": round(time.time() - started, 2),
    }


def _corpus_sentences(path: Path, max_sessions: int = 0) -> Iterator[list[str]]:
    with path.open("r", encoding="utf-8") as handle:
        for count, line in enumerate(handle, start=1):
            if max_sessions and count > max_sessions:
                break
            tokens = line.split()
            if tokens:
                yield tokens


class _SessionCorpus:
    """Re-iterable view of the disk-backed session corpus for gensim."""

    def __init__(self, path: Path, max_sessions: int = 0):
        self.path = path
        self.max_sessions = max_sessions

    def __iter__(self) -> Iterator[list[str]]:
        return _corpus_sentences(self.path, self.max_sessions)


def _session_vectors(
    corpus_path: Path,
    n_tracks: int,
    vector_size: int,
    min_count: int,
    workers: int,
    max_sessions: int = 0,
) -> tuple[np.ndarray, dict[str, Any]]:
    vectors = np.zeros((n_tracks, vector_size), dtype=np.float32)
    if not corpus_path.exists() or corpus_path.stat().st_size == 0:
        return vectors, {"sessions": 0, "trained": False, "corpus": str(corpus_path)}
    started = time.time()
    from gensim.models import Word2Vec

    model = Word2Vec(
        sentences=_SessionCorpus(corpus_path, max_sessions),
        vector_size=vector_size,
        window=5,
        min_count=min_count,
        sg=1,
        negative=10,
        workers=workers,
        seed=42,
        epochs=6,
    )
    for token, index in model.wv.key_to_index.items():
        vectors[int(token)] = model.wv.vectors[index]
    vectors = _l2(vectors)
    trained = int((np.linalg.norm(vectors, axis=1) > 0).sum())
    report = {
        "sessions": int(model.corpus_count),
        "vocab": len(model.wv.key_to_index),
        "trained_tracks": trained,
        "corpus": str(corpus_path),
        "seconds": round(time.time() - started, 2),
    }
    return vectors, report


def _tag_vectors(
    tracks: pl.DataFrame,
    n_components: int,
) -> tuple[np.ndarray, dict[str, Any]]:
    docs: list[str] = []
    for row in tracks.select("tags", "artist_id", "artist_mbid", "era_bucket").iter_rows(
        named=True
    ):
        tags = [
            tag.strip().replace(" ", "_")
            for tag in (row["tags"] or "").split(",")
            if tag.strip()
        ]
        tags = tags[:5]
        artist_token = row["artist_mbid"] or f"id_{row['artist_id']}"
        tags.append(f"artist_{artist_token}")
        tags.append(str(row["era_bucket"] or "era_unknown"))
        docs.append(" ".join(tags))

    vectorizer = TfidfVectorizer(
        analyzer=lambda text: text.split(),
        lowercase=False,
        dtype=np.float32,
    )
    tfidf = vectorizer.fit_transform(docs)
    components = min(n_components, max(2, tfidf.shape[1] - 1), max(2, tfidf.shape[0] - 1))
    svd = TruncatedSVD(n_components=components, random_state=42)
    reduced = svd.fit_transform(tfidf).astype(np.float32)
    if reduced.shape[1] < n_components:
        reduced = np.pad(reduced, ((0, 0), (0, n_components - reduced.shape[1])))
    reduced = _l2(reduced)
    report = {
        "features": int(tfidf.shape[1]),
        "components": int(components),
        "explained_variance": float(svd.explained_variance_ratio_.sum()),
    }
    return reduced, report


def _project(
    matrix: np.ndarray,
    dims: int,
) -> tuple[np.ndarray, dict[str, Any]]:
    if matrix.shape[1] == dims:
        return _l2(matrix), {"projection": "identity"}
    if matrix.shape[1] < dims:
        padded = np.pad(matrix, ((0, 0), (0, dims - matrix.shape[1])))
        return _l2(padded), {"projection": "pad"}
    started = time.time()
    if matrix.shape[0] > 1_500_000:
        ipca = IncrementalPCA(n_components=dims, batch_size=100_000)
        for start in range(0, matrix.shape[0], 100_000):
            ipca.partial_fit(matrix[start : start + 100_000])
        projected = np.empty((matrix.shape[0], dims), dtype=np.float32)
        for start in range(0, matrix.shape[0], 100_000):
            projected[start : start + 100_000] = ipca.transform(matrix[start : start + 100_000])
        explained = float(ipca.explained_variance_ratio_.sum())
        method = "incremental_pca"
    else:
        svd = TruncatedSVD(n_components=dims, random_state=42)
        projected = svd.fit_transform(matrix).astype(np.float32)
        explained = float(svd.explained_variance_ratio_.sum())
        method = "truncated_svd"
    report = {
        "projection": method,
        "input_dims": int(matrix.shape[1]),
        "output_dims": dims,
        "explained_variance": explained,
        "seconds": round(time.time() - started, 2),
    }
    return _l2(projected), report


def _artist_vectors(
    tracks: pl.DataFrame,
    track_vectors: np.ndarray,
    n_artists: int,
) -> np.ndarray:
    vectors = np.zeros((n_artists, track_vectors.shape[1]), dtype=np.float32)
    weights = np.zeros((n_artists, 1), dtype=np.float32)
    artist_ids = tracks["artist_id"].to_numpy()
    popularity = tracks["popularity"].to_numpy().astype(np.float32)
    popularity = np.clip(popularity, 0.001, 1.0)[:, None]
    np.add.at(vectors, artist_ids, track_vectors * popularity)
    np.add.at(weights, artist_ids, popularity)
    weights[weights == 0] = 1.0
    return _l2(vectors / weights)


def train(
    prepared_dir: Path,
    out_dir: Path,
    *,
    tier: str,
    dev: bool,
    factors: int | None = None,
    dims: int | None = None,
    session_dims: int | None = None,
    tag_dims: int = 24,
    iterations: int = 20,
    regularization: float = 0.05,
    use_gpu: bool = False,
    workers: int | None = None,
    skip_sessions: bool = False,
    max_sessions: int = 0,
) -> dict[str, Any]:
    started = time.time()
    out_dir.mkdir(parents=True, exist_ok=True)
    dims = dims or TIER_DIMS[tier]
    factors = factors or TIER_FACTORS[tier]
    session_dims = session_dims or TIER_SESSION_DIMS[tier]
    workers = workers or cpu_count()

    tracks = pl.read_parquet(prepared_dir / "tracks.parquet").sort("track_id")
    artists = pl.read_parquet(prepared_dir / "artists.parquet").sort("artist_id")
    interactions = pl.read_parquet(prepared_dir / "interactions.parquet")
    n_tracks = tracks.height
    n_artists = artists.height
    log.info(
        "training %s: %s tracks, %s artists, %s interactions",
        tier,
        f"{n_tracks:,}",
        f"{n_artists:,}",
        f"{interactions.height:,}",
    )

    users = interactions["user_id"].unique(maintain_order=True)
    user_frame = users.to_frame("user_id").with_row_index("user_index")
    joined = interactions.select("user_id", "track_id", "plays").join(
        user_frame, on="user_id", how="left"
    )
    track_ids = tracks["track_id"].to_numpy()
    rows = joined["user_index"].to_numpy().astype(np.int32)
    if np.array_equal(track_ids, np.arange(n_tracks, dtype=track_ids.dtype)):
        cols = joined["track_id"].to_numpy().astype(np.int32)
    else:
        track_index = {int(track): index for index, track in enumerate(track_ids.tolist())}
        cols = np.fromiter(
            (track_index[int(track)] for track in joined["track_id"].to_list()),
            dtype=np.int32,
            count=joined.height,
        )
    data = joined["plays"].to_numpy().astype(np.float32)
    user_items = sparse.csr_matrix((data, (rows, cols)), shape=(users.len(), n_tracks))
    log.info("ALS matrix: %s users x %s tracks, nnz=%s", *user_items.shape, f"{user_items.nnz:,}")

    weighted = _bm25_weight(user_items)
    als = _fit_als(weighted, factors, iterations, regularization, use_gpu)
    item_factors = als.item_factors
    if hasattr(item_factors, "to_numpy"):
        item_factors = item_factors.to_numpy()
    signal_a = _l2(np.asarray(item_factors, dtype=np.float32))
    if signal_a.shape[0] != n_tracks:
        log.warning("ALS returned %s items, expected %s", signal_a.shape[0], n_tracks)

    if skip_sessions:
        signal_b = np.zeros((n_tracks, session_dims), dtype=np.float32)
        session_report = {"sessions": 0, "trained": False, "skipped": True}
    else:
        corpus_path = prepared_dir / "sessions.txt"
        if corpus_path.exists():
            log.info("Item2Vec: streaming %s", corpus_path)
            signal_b, session_report = _session_vectors(
                corpus_path,
                n_tracks,
                session_dims,
                min_count=3,
                workers=workers,
                max_sessions=max_sessions,
            )
        else:
            corpus_path = out_dir / "sessions.txt"
            log.info("Item2Vec: building a disk-backed corpus from sessions.parquet")
            _build_session_corpus(prepared_dir / "sessions.parquet", corpus_path)
            try:
                signal_b, session_report = _session_vectors(
                    corpus_path,
                    n_tracks,
                    session_dims,
                    min_count=3,
                    workers=workers,
                    max_sessions=max_sessions,
                )
            finally:
                corpus_path.unlink(missing_ok=True)
        log.info("Item2Vec: %s sessions", f"{session_report.get('sessions', 0):,}")
    log.info("Tag/Era: TF-IDF + SVD(%s)", tag_dims)
    signal_c, tag_report = _tag_vectors(tracks, tag_dims)

    fused = np.hstack(
        [
            (0.50 * signal_a).astype(np.float32),
            (0.35 * signal_b).astype(np.float32),
            (0.15 * signal_c).astype(np.float32),
        ]
    )
    log.info("fusion: %s dims -> %s dims", fused.shape[1], dims)
    track_vectors, projection_report = _project(fused, dims)
    artist_vectors = _artist_vectors(tracks, track_vectors, n_artists)

    np.savez(
        out_dir / "embeddings.npz",
        track_vectors=track_vectors.astype(np.float32),
        artist_vectors=artist_vectors.astype(np.float32),
        track_ids=tracks["track_id"].to_numpy().astype(np.int64),
        artist_ids=artists["artist_id"].to_numpy().astype(np.int64),
    )
    report = {
        "tier": tier,
        "mode": "dev" if dev else "full",
        "tracks": n_tracks,
        "artists": n_artists,
        "dims": dims,
        "factors": factors,
        "session_dims": session_dims,
        "tag_dims": tag_dims,
        "iterations": iterations,
        "regularization": regularization,
        "signals": {"a": 0.50, "b": 0.35, "c": 0.15},
        "als": {
            "backend": type(als).__module__,
            "users": int(user_items.shape[0]),
            "interactions": int(user_items.nnz),
        },
        "sessions": session_report,
        "session_limit": max_sessions,
        "tags": tag_report,
        "projection": projection_report,
        "zero_track_vectors": int((np.linalg.norm(track_vectors, axis=1) == 0).sum()),
        "zero_artist_vectors": int((np.linalg.norm(artist_vectors, axis=1) == 0).sum()),
        "seconds": round(time.time() - started, 2),
        "built_at": iso_z(utc_now()),
    }
    write_json(out_dir / "train_report.json", report)
    log.info(
        "trained %s tracks / %s artists in %.1fs",
        f"{n_tracks:,}",
        f"{n_artists:,}",
        time.time() - started,
    )
    return report


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--prepared", type=Path, default=Path("build/dev/prepared"))
    parser.add_argument("--out", type=Path, default=Path("build/dev/model"))
    parser.add_argument("--tier", choices=sorted(TIER_DIMS), default="lite")
    parser.add_argument("--dev", action="store_true")
    parser.add_argument("--factors", type=int, default=0)
    parser.add_argument("--dims", type=int, default=0)
    parser.add_argument("--session-dims", type=int, default=0)
    parser.add_argument("--tag-dims", type=int, default=24)
    parser.add_argument("--iterations", type=int, default=20)
    parser.add_argument("--regularization", type=float, default=0.05)
    parser.add_argument("--gpu", action="store_true", default=os.getenv("MELODYBRAIN_GPU") == "1")
    parser.add_argument("--workers", type=int, default=0)
    parser.add_argument("--skip-sessions", action="store_true")
    parser.add_argument("--max-sessions", type=int, default=0)
    parser.add_argument("--log-level", default="INFO")
    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    setup_logging(args.log_level)
    report = train(
        args.prepared,
        args.out,
        tier=args.tier,
        dev=args.dev,
        factors=args.factors or None,
        dims=args.dims or None,
        session_dims=args.session_dims or None,
        tag_dims=args.tag_dims,
        iterations=args.iterations,
        regularization=args.regularization,
        use_gpu=args.gpu,
        workers=args.workers or None,
        skip_sessions=args.skip_sessions,
        max_sessions=args.max_sessions,
    )
    print(json.dumps(report, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
