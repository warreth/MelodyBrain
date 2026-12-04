"""Shared read-only bundle resolver used by test_query.py and evaluate.py."""

from __future__ import annotations

import re
import sqlite3
import tarfile
import tempfile
from pathlib import Path
from typing import Any

import numpy as np
import zstandard as zstd
from usearch.index import Index

from .utils import norm_key, normalize_text

FTS_TOKEN_RE = re.compile(r"[^\w]+", re.UNICODE)
USSEARCH_FILES = ("vectors.usearch", "artists.usearch")


class Bundle:
    def __init__(self, path: Path):
        self.source = Path(path)
        self._tmpdir: tempfile.TemporaryDirectory[str] | None = None
        self.root = self._materialize(self.source)
        self.sqlite_path = self.root / "brain.sqlite"
        if not self.sqlite_path.exists():
            raise FileNotFoundError(f"brain.sqlite not found in {self.root}")
        self.tracks = Index(path=str(self.root / "vectors.usearch"), view=True)
        self.artists = Index(path=str(self.root / "artists.usearch"), view=True)
        self.con = sqlite3.connect(
            f"file:{self.sqlite_path}?mode=ro", uri=True, check_same_thread=False
        )
        self.con.row_factory = sqlite3.Row

    def _materialize(self, path: Path) -> Path:
        path = path.resolve()
        if path.is_dir():
            nested = path / "bundle"
            if not (path / "brain.sqlite").exists() and (nested / "brain.sqlite").exists():
                return nested
            return path
        if path.is_file() and path.suffix in {".zst", ".zstd"}:
            self._tmpdir = tempfile.TemporaryDirectory(prefix="melodybrain-bundle-")
            with path.open("rb") as raw:
                with zstd.ZstdDecompressor().stream_reader(raw) as reader:
                    with tarfile.open(fileobj=reader, mode="r|") as archive:
                        archive.extractall(self._tmpdir.name, filter="data")
            return Path(self._tmpdir.name)
        raise FileNotFoundError(f"Bundle path is not a directory or .tar.zst: {path}")

    def close(self) -> None:
        self.con.close()
        if self._tmpdir is not None:
            self._tmpdir.cleanup()

    def _track_row(self, track_id: int) -> dict[str, Any] | None:
        row = self.con.execute(
            """
            SELECT t.track_id, t.recording_mbid, t.isrc, t.artist_id, t.artist_name,
                   t.title, t.norm_key, t.release_year, t.popularity, t.tags
            FROM tracks t WHERE t.track_id = ?
            """,
            (int(track_id),),
        ).fetchone()
        return dict(row) if row else None

    def track_by_mbid(self, mbid: str) -> dict[str, Any] | None:
        row = self.con.execute(
            """
            SELECT t.track_id, t.recording_mbid, t.isrc, t.artist_id, t.artist_name,
                   t.title, t.norm_key, t.release_year, t.popularity, t.tags
            FROM tracks t WHERE t.recording_mbid = ? LIMIT 1
            """,
            (mbid,),
        ).fetchone()
        return dict(row) if row else None

    def track_by_isrc(self, isrc: str) -> dict[str, Any] | None:
        row = self.con.execute(
            """
            SELECT t.track_id, t.recording_mbid, t.isrc, t.artist_id, t.artist_name,
                   t.title, t.norm_key, t.release_year, t.popularity, t.tags
            FROM tracks t WHERE t.isrc = ? LIMIT 1
            """,
            (isrc,),
        ).fetchone()
        return dict(row) if row else None

    def _fts_query(self, text: str) -> str:
        tokens = [token for token in FTS_TOKEN_RE.split(normalize_text(text)) if token]
        if not tokens:
            return ""
        return " ".join(f'"{token}"' for token in tokens)

    def find_track(
        self,
        *,
        query: str | None = None,
        artist: str | None = None,
        title: str | None = None,
        mbid: str | None = None,
        isrc: str | None = None,
    ) -> tuple[dict[str, Any] | None, str, str | None]:
        """Resolve a seed with the same priority order as the C# engine."""
        if mbid:
            row = self.track_by_mbid(mbid)
            if row:
                return row, "recording_mbid", None
        if isrc:
            row = self.track_by_isrc(isrc)
            if row:
                return row, "isrc", None

        if artist and (title or query):
            key = norm_key(artist, title or query)
            row = self.con.execute(
                """
                SELECT t.track_id, t.recording_mbid, t.isrc, t.artist_id, t.artist_name,
                       t.title, t.norm_key, t.release_year, t.popularity, t.tags
                FROM tracks t WHERE t.norm_key = ? LIMIT 1
                """,
                (key,),
            ).fetchone()
            if row:
                return dict(row), "norm_key", None

        text = " ".join(part for part in (artist, title, query) if part)
        fts = self._fts_query(text)
        if fts:
            try:
                row = self.con.execute(
                    """
                    SELECT t.track_id, t.recording_mbid, t.isrc, t.artist_id, t.artist_name,
                           t.title, t.norm_key, t.release_year, t.popularity, t.tags,
                           bm25(tracks_fts) AS rank
                    FROM tracks_fts
                    JOIN tracks t ON t.track_id = tracks_fts.rowid
                    WHERE tracks_fts MATCH ?
                    ORDER BY rank ASC, t.popularity DESC
                    LIMIT 1
                    """,
                    (fts,),
                ).fetchone()
                if row:
                    result = dict(row)
                    result.pop("rank", None)
                    return result, "fts", None
            except sqlite3.OperationalError:
                pass

        artist_name = artist or query
        if artist_name:
            artist_row = self.find_artist(artist_name)
            if artist_row:
                vector = self.artists.get(int(artist_row["artist_id"]))
                return None, "artist_fallback", {
                    "artist": artist_row,
                    "vector": vector,
                    "label": artist_row["name"],
                }
        return None, "none", None

    def find_artist(self, name: str) -> dict[str, Any] | None:
        key = normalize_text(name)
        row = self.con.execute(
            "SELECT * FROM artists WHERE norm_name = ? ORDER BY popularity DESC LIMIT 1",
            (key,),
        ).fetchone()
        if row:
            return dict(row)
        row = self.con.execute(
            """
            SELECT * FROM artists WHERE norm_name LIKE ?
            ORDER BY popularity DESC LIMIT 1
            """,
            (f"%{key}%",),
        ).fetchone()
        return dict(row) if row else None

    def search(self, vector: np.ndarray, limit: int) -> list[dict[str, Any]]:
        matches = self.tracks.search(vector, count=max(limit, 1), threads=1)
        keys = [int(key) for key in matches.keys]
        distances = [float(value) for value in matches.distances]
        if not keys:
            return []
        placeholders = ",".join("?" for _ in keys)
        rows = self.con.execute(
            f"""
            SELECT t.track_id, t.recording_mbid, t.isrc, t.artist_id, t.artist_name,
                   t.title, t.norm_key, t.release_year, t.popularity, t.tags
            FROM tracks t WHERE t.track_id IN ({placeholders})
            """,
            keys,
        ).fetchall()
        by_id = {int(row["track_id"]): dict(row) for row in rows}
        results = []
        for key, distance in zip(keys, distances, strict=True):
            row = by_id.get(key)
            if not row:
                continue
            row["score"] = 1.0 - distance
            results.append(row)
        return results

    def recommend(
        self,
        seed: dict[str, Any] | None,
        *,
        vector: np.ndarray | None = None,
        limit: int = 10,
        max_per_artist: int = 2,
        exclude_seed: bool = True,
    ) -> list[dict[str, Any]]:
        if vector is None:
            if seed is None:
                raise ValueError("recommend() needs a seed or a vector")
            vector = self.tracks.get(int(seed["track_id"]))
        candidates = self.search(vector, limit * 8)
        chosen: list[dict[str, Any]] = []
        per_artist: dict[int, int] = {}
        previous_artist = None
        for row in candidates:
            if exclude_seed and seed and int(row["track_id"]) == int(seed["track_id"]):
                continue
            artist_id = int(row["artist_id"])
            if per_artist.get(artist_id, 0) >= max_per_artist:
                continue
            if artist_id == previous_artist:
                continue
            chosen.append(row)
            per_artist[artist_id] = per_artist.get(artist_id, 0) + 1
            previous_artist = artist_id
            if len(chosen) >= limit:
                break
        return chosen
