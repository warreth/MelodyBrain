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

from .utils import edit_distance, norm_key, normalize_text, primary_artist_key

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

    def _fts_prefix_query(self, text: str, min_last_token: int = 3) -> str:
        tokens = [token for token in FTS_TOKEN_RE.split(normalize_text(text)) if token]
        if not tokens:
            return ""
        last = tokens[-1]
        if len(last) < min_last_token:
            return ""
        head = " ".join(f'"{token}"' for token in tokens[:-1])
        return f"{head} {last}*".strip()

    def _search_fts(self, match: str) -> dict[str, Any] | None:
        if not match:
            return None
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
                (match,),
            ).fetchone()
        except sqlite3.OperationalError:
            return None
        if row is None:
            return None
        result = dict(row)
        result.pop("rank", None)
        return result

    def _fuzzy_by_artist(self, artist: str, title: str) -> dict[str, Any] | None:
        normalized_title = normalize_text(title)
        if len(normalized_title) < 4:
            return None
        artist_row = self.find_artist(artist)
        if artist_row is None:
            return None
        rows = self.con.execute(
            """
            SELECT t.track_id, t.recording_mbid, t.isrc, t.artist_id, t.artist_name,
                   t.title, t.norm_key, t.release_year, t.popularity, t.tags
            FROM tracks t
            WHERE t.artist_id = ?
            ORDER BY t.popularity DESC
            LIMIT 400
            """,
            (int(artist_row["artist_id"]),),
        ).fetchall()
        best: dict[str, Any] | None = None
        best_distance = 3
        for row in rows:
            candidate = dict(row)
            distance = edit_distance(
                normalized_title, normalize_text(candidate["title"]), 2
            )
            if distance > 2:
                continue
            if distance < best_distance or (
                distance == best_distance
                and (
                    best is None
                    or float(candidate["popularity"]) > float(best["popularity"])
                )
            ):
                best = candidate
                best_distance = distance
        return best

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
        row = self._search_fts(self._fts_query(text))
        if row:
            return row, "fts", None
        row = self._search_fts(self._fts_prefix_query(text))
        if row:
            return row, "fts_prefix", None
        if artist and (title or query):
            row = self._fuzzy_by_artist(artist, title or query)
            if row:
                return row, "fuzzy", None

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
        candidate_limit = max(limit * 8, 50)
        if seed is None:
            # An artist fallback needs a wider radius: the artist vector can
            # otherwise return only that artist's small set after diversity.
            candidate_limit = max(limit * 12, 100)
        candidates = self.search(vector, min(candidate_limit, 500))
        chosen: list[dict[str, Any]] = []
        per_artist_key: dict[str, int] = {}
        per_artist_id: dict[int, int] = {}
        previous_key = ""
        previous_id: int | None = None
        for row in candidates:
            if exclude_seed and seed and int(row["track_id"]) == int(seed["track_id"]):
                continue
            artist_id = int(row["artist_id"])
            artist_key = primary_artist_key(row["artist_name"]) or f"id:{artist_id}"
            if per_artist_key.get(artist_key, 0) >= max_per_artist:
                continue
            if per_artist_id.get(artist_id, 0) >= max_per_artist:
                continue
            if artist_key == previous_key or artist_id == previous_id:
                continue
            chosen.append(row)
            per_artist_key[artist_key] = per_artist_key.get(artist_key, 0) + 1
            per_artist_id[artist_id] = per_artist_id.get(artist_id, 0) + 1
            previous_key = artist_key
            previous_id = artist_id
            if len(chosen) >= limit:
                break
        return chosen
