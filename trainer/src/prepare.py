"""Stream listens into canonical tracks, interactions, sessions and artists.

The heavy lifting is done by DuckDB so the production tier can aggregate
hundreds of millions of listens out-of-core. Dev mode adds a deterministic
synthetic catalog on top of the real ListenBrainz sample; that keeps the
end-to-end run fast while still exercising the real dump readers, FTS schema,
USearch export and the benchmark anchors.
"""

from __future__ import annotations

import argparse
import json
import logging
import os
import random
import re
import shutil
import tarfile
import tempfile
import time
import uuid
from collections import Counter, defaultdict
from collections.abc import Callable, Iterator
from pathlib import Path
from typing import Any

import duckdb
import polars as pl

from .anchors import ANCHORS
from .utils import (
    cpu_count,
    decade_bucket,
    iso_z,
    norm_key,
    normalize_text,
    parse_year,
    primary_artist_key,
    setup_logging,
    split_tags,
    tags_to_str,
    utc_now,
    write_json,
)

log = logging.getLogger("melodybrain.prepare")

TIER_TARGETS = {"mini": 100_000, "lite": 1_000_000, "deep": 5_000_000}
UUID_NS = uuid.UUID("f7f5f0e2-6c9b-4d5a-b5a8-6f3c1d2e4a90")

GENRES: dict[str, dict[str, Any]] = {
    "pop": {"tags": ["pop", "dance pop", "synth pop"], "years": (1990, 2025)},
    "rock": {"tags": ["rock", "alternative rock", "classic rock"], "years": (1970, 2015)},
    "indie": {"tags": ["indie", "indie rock", "dream pop"], "years": (2000, 2025)},
    "hiphop": {"tags": ["hip hop", "rap", "trap"], "years": (1990, 2025)},
    "techno": {"tags": ["techno", "minimal", "acid"], "years": (1990, 2025)},
    "electronic": {"tags": ["electronic", "french house", "dance"], "years": (1995, 2025)},
    "house": {"tags": ["house", "deep house", "tech house"], "years": (1990, 2025)},
    "jazz": {"tags": ["jazz", "bebop", "smooth jazz"], "years": (1955, 2020)},
    "classical": {"tags": ["classical", "orchestral", "baroque"], "years": (1960, 2015)},
    "metal": {"tags": ["metal", "heavy metal", "thrash"], "years": (1980, 2020)},
    "folk": {"tags": ["folk", "acoustic", "singer-songwriter"], "years": (1965, 2020)},
    "rnb": {"tags": ["r&b", "soul", "neo-soul"], "years": (1990, 2025)},
    "disco": {"tags": ["disco", "funk", "soul"], "years": (1975, 1985)},
    "ambient": {"tags": ["ambient", "drone", "chillout"], "years": (1990, 2025)},
    "punk": {"tags": ["punk", "hardcore", "pop punk"], "years": (1977, 2010)},
    "soul": {"tags": ["soul", "motown", "funk"], "years": (1965, 1980)},
    "funk": {"tags": ["funk", "groove", "disco"], "years": (1970, 1985)},
    "country": {"tags": ["country", "americana", "bluegrass"], "years": (1970, 2020)},
    "reggae": {"tags": ["reggae", "dub", "dancehall"], "years": (1975, 2010)},
    "blues": {"tags": ["blues", "electric blues", "delta blues"], "years": (1950, 2010)},
    "trance": {"tags": ["trance", "progressive trance", "psytrance"], "years": (1995, 2020)},
    "synthwave": {"tags": ["synthwave", "retrowave", "electronic"], "years": (2010, 2025)},
    "dnb": {"tags": ["drum and bass", "jungle", "liquid"], "years": (1995, 2025)},
    "triphop": {"tags": ["trip hop", "downtempo", "electronic"], "years": (1995, 2010)},
    "latin": {"tags": ["latin", "reggaeton", "salsa"], "years": (1990, 2025)},
    "afrobeat": {"tags": ["afrobeat", "afropop", "highlife"], "years": (1970, 2025)},
}

ADJECTIVES = [
    "Velvet", "Neon", "Midnight", "Golden", "Silver", "Electric", "Broken", "Crystal",
    "Static", "Lunar", "Northern", "Paper", "Cosmic", "Hollow", "Wild", "Quiet",
    "Burning", "Frozen", "Scarlet", "Ocean", "Desert", "City", "Secret", "Slow",
]
NOUNS = [
    "Circuit", "Harbor", "Avenue", "Signal", "Garden", "Machine", "Rivers", "Echoes",
    "Lanterns", "Drift", "Motel", "Parade", "Satellites", "Chorus", "Vultures", "Orbit",
    "Wires", "Tides", "Windows", "Pressure", "Bloom", "Chambers", "Static", "Hearts",
]
TITLE_NOUNS = [
    "Night Drive", "Afterglow", "Parallel Lines", "Low Tide", "Neon Rain", "Slow Motion",
    "Paper Planes", "Cold Light", "Open Road", "Black Glass", "Soft Focus", "Last Train",
    "Silver Screen", "Deep Water", "Ghost Town", "New Dawn", "Heat Wave", "Blue Hour",
]

ANCHOR_GENRES: dict[str, list[str]] = defaultdict(list)
for _anchor in ANCHORS:
    ANCHOR_GENRES[_anchor.genre].append(_anchor.artist)


def _sql_str(value: str | Path) -> str:
    return str(value).replace("'", "''")


def _new_con(
    db_path: Path,
    threads: int,
    memory_limit: str,
    temp_dir: Path | None = None,
) -> duckdb.DuckDBPyConnection:
    con = duckdb.connect(str(db_path))
    con.execute(f"PRAGMA threads={threads}")
    con.execute(f"PRAGMA memory_limit='{memory_limit}'")
    con.execute("PRAGMA preserve_insertion_order=false")
    if temp_dir is not None:
        temp_dir.mkdir(parents=True, exist_ok=True)
        con.execute(f"PRAGMA temp_directory='{_sql_str(temp_dir)}'")
    return con


def _fetch_scalar(con: duckdb.DuckDBPyConnection, query: str) -> Any:
    result = con.execute(query)
    try:
        row = result.fetchone()
    finally:
        result.fetchall()
    return row[0] if row else None


def load_recording_metadata(
    path: Path,
    wanted_mbids: set[str] | None = None,
) -> tuple[dict[str, dict[str, Any]], dict[str, list[str]]]:
    """Read the MusicBrainz recording JSONL dump into compact lookup tables.

    Production passes the candidate recording ids so metadata for recordings
    that did not survive the listens ranking is never kept in memory.
    """
    if not path.exists():
        return {}, {}
    by_mbid: dict[str, dict[str, Any]] = {}
    artist_tags: dict[str, list[str]] = {}
    total = 0
    with path.open("r", encoding="utf-8", errors="replace") as handle:
        for line in handle:
            if not line.strip():
                continue
            total += 1
            try:
                row = json.loads(line)
            except json.JSONDecodeError:
                continue
            mbid = row.get("id")
            if not mbid:
                continue
            mbid = str(mbid)
            if wanted_mbids is not None and mbid not in wanted_mbids:
                continue
            credits = row.get("artist-credit") or []
            artist = (credits[0].get("artist") if credits else {}) or {}
            artist_name = artist.get("name") or (credits[0].get("name") if credits else "")
            tag_counter: Counter[str] = Counter()
            for tag in row.get("tags") or []:
                tag_counter[str(tag.get("name", ""))] += int(tag.get("count") or 1)
            for tag in row.get("genres") or []:
                tag_counter[str(tag.get("name", ""))] += int(tag.get("count") or 1)
            for tag in artist.get("tags") or []:
                tag_counter[str(tag.get("name", ""))] += int(tag.get("count") or 1)
            for tag in artist.get("genres") or []:
                tag_counter[str(tag.get("name", ""))] += int(tag.get("count") or 1)
            tags = [name for name, _ in tag_counter.most_common(8) if name]
            isrcs = [str(value) for value in row.get("isrcs") or [] if value]
            title = row.get("title") or ""
            by_mbid[mbid] = {
                "title": title,
                "artist_name": artist_name,
                "artist_mbid": artist.get("id"),
                "isrc": isrcs[0] if isrcs else None,
                "tags": tags,
                "year": None,
            }
            if artist_name and tags:
                key = f"name:{normalize_text(artist_name)}"
                artist_tags.setdefault(key, tags)
    if wanted_mbids and total:
        coverage = len(by_mbid) / max(len(wanted_mbids), 1)
        if coverage < 0.01:
            log.warning(
                "recording JSON covers only %.3f%% of the candidate MBIDs; "
                "the MusicBrainz core dump is the authoritative source",
                coverage * 100,
            )
    log.info("recording metadata: %s rows parsed, %s usable", total, len(by_mbid))
    return by_mbid, artist_tags


def _first_artist_mbid(value: Any) -> str | None:
    """MusicBrainz stores credit artist ids as comma separated text."""
    if value is None:
        return None
    first = re.split(r"[;,]", str(value).strip(), maxsplit=1)[0].strip()
    return first or None


def load_canonical_metadata(
    con: duckdb.DuckDBPyConnection,
    path: Path,
    wanted_mbids: set[str],
) -> dict[str, dict[str, Any]]:
    """Join only the canonical rows that belong to our candidate recordings."""
    if not path.exists() or not wanted_mbids:
        return {}
    started = time.time()
    con.register("wanted_frame", pl.DataFrame({"mbid": sorted(wanted_mbids)}).to_arrow())
    con.execute(
        "CREATE OR REPLACE TEMP TABLE wanted_mbids AS "
        "SELECT DISTINCT mbid FROM wanted_frame"
    )
    con.unregister("wanted_frame")
    columns = (
        "{id: VARCHAR, artist_credit_id: VARCHAR, artist_mbids: VARCHAR, "
        "artist_credit_name: VARCHAR, release_mbid: VARCHAR, release_name: VARCHAR, "
        "recording_mbid: VARCHAR, recording_name: VARCHAR, combined_lookup: VARCHAR, "
        "score: VARCHAR}"
    )
    rows = con.execute(
        f"""
        SELECT c.recording_mbid, any_value(c.artist_credit_name) AS artist_name,
               any_value(c.recording_name) AS title,
               any_value(c.artist_mbids) AS artist_mbids,
               any_value(c.release_mbid) AS release_mbid,
               any_value(c.release_name) AS release_name,
               max(try_cast(c.score AS BIGINT)) AS score
        FROM read_csv('{_sql_str(path)}', header=true, all_varchar=true, columns={columns}) c
        JOIN wanted_mbids w ON w.mbid = c.recording_mbid
        GROUP BY c.recording_mbid
        """
    ).fetchall()
    result: dict[str, dict[str, Any]] = {}
    for mbid, artist_name, title, artist_mbids, release_mbid, release_name, _score in rows:
        if not mbid:
            continue
        artist_mbid = _first_artist_mbid(artist_mbids)
        result[str(mbid)] = {
            "artist_name": artist_name,
            "title": title,
            "artist_mbid": artist_mbid,
            "release_mbid": release_mbid,
            "release_name": release_name,
        }
    log.info("canonical: matched %s recordings in %.1fs", len(result), time.time() - started)
    return result


def _iter_tar_text(handle: Any) -> Iterator[str]:
    """Yield decoded lines without wrapping tar stream proxies in TextIOWrapper."""
    pending = b""
    while True:
        chunk = handle.read(4 * 1024 * 1024)
        if not chunk:
            break
        pending += chunk
        lines = pending.split(b"\n")
        pending = lines.pop()
        for line in lines:
            yield line.decode("utf-8", errors="replace")
    if pending:
        yield pending.decode("utf-8", errors="replace")


def _stream_mb_tables(
    tar_path: Path,
    handlers: dict[str, Callable[[Any], None]],
    *,
    stop_after: str,
) -> bool:
    """Stream selected MusicBrainz COPY tables and stop after one member."""
    if not tar_path.exists():
        return False
    seen = False
    with tarfile.open(tar_path, mode="r|bz2") as archive:
        for member in archive:
            handler = handlers.get(member.name)
            if handler is not None:
                handle = archive.extractfile(member)
                if handle is not None:
                    handler(handle)
                    seen = True
            if member.name == stop_after:
                break
    return seen


def _top_tags(pairs: list[tuple[int, int]], names: dict[int, str]) -> list[str]:
    counter: Counter[str] = Counter()
    for tag_id, count in pairs:
        name = names.get(tag_id)
        if name:
            counter[name] += max(count, 1)
    return [name for name, _ in counter.most_common(8)]


def load_mb_metadata(
    core_tar: Path,
    derived_tar: Path,
    wanted_mbids: set[str],
    wanted_artist_mbids: set[str],
) -> tuple[dict[str, dict[str, Any]], dict[str, list[str]], dict[str, int]]:
    """Join ISRCs, redirects and tags from the MusicBrainz mbdump tables.

    The core dump is streamed twice: one pass builds the numeric id mapping
    (including redirect targets), the second pass filters the ISRC and artist
    tables against that mapping. The derived dump is streamed once and keeps
    tag rows only for candidates, so memory stays bounded by the candidate
    pool instead of the full MusicBrainz database.
    """
    wanted = {str(value) for value in wanted_mbids if value}
    wanted_artists = {str(value) for value in wanted_artist_mbids if value}
    if not wanted or not core_tar.exists():
        return {}, {}, {"source": "none", "recordings": 0, "isrc": 0, "tags": 0}

    started = time.time()
    gid_to_id: dict[str, int] = {}
    redirects: dict[str, int] = {}
    recording_names: dict[int, str] = {}
    artist_ids: dict[int, str] = {}
    isrc_by_id: dict[int, str] = {}
    recording_tags: dict[int, list[tuple[int, int]]] = {}
    artist_tags: dict[int, list[tuple[int, int]]] = {}
    tag_names: dict[int, str] = {}

    def read_recording(handle: Any) -> None:
        for raw in _iter_tar_text(handle):
            parts = raw.split("\t")
            if len(parts) < 4:
                continue
            gid = parts[1]
            if gid not in wanted:
                continue
            try:
                recording_id = int(parts[0])
            except ValueError:
                continue
            gid_to_id[gid] = recording_id
            if len(parts) > 2 and parts[2]:
                recording_names[recording_id] = parts[2]

    def read_redirect(handle: Any) -> None:
        for raw in _iter_tar_text(handle):
            parts = raw.split("\t")
            if len(parts) < 2:
                continue
            gid = parts[0]
            if gid not in wanted or gid in gid_to_id:
                continue
            try:
                redirects[gid] = int(parts[1])
            except ValueError:
                continue

    _stream_mb_tables(
        core_tar,
        {
            "mbdump/recording": read_recording,
            "mbdump/recording_gid_redirect": read_redirect,
        },
        stop_after="mbdump/recording_gid_redirect",
    )
    wanted_ids = set(gid_to_id.values()) | set(redirects.values())
    log.info(
        "mbdump: %s recording ids, %s redirects, %s target ids",
        f"{len(gid_to_id):,}",
        f"{len(redirects):,}",
        f"{len(wanted_ids):,}",
    )

    def read_artist(handle: Any) -> None:
        for raw in _iter_tar_text(handle):
            parts = raw.split("\t")
            if len(parts) < 2:
                continue
            gid = parts[1]
            if gid not in wanted_artists:
                continue
            try:
                artist_ids[int(parts[0])] = gid
            except ValueError:
                continue

    def read_isrc(handle: Any) -> None:
        for raw in _iter_tar_text(handle):
            parts = raw.split("\t")
            if len(parts) < 3:
                continue
            try:
                recording_id = int(parts[1])
            except ValueError:
                continue
            if recording_id not in wanted_ids:
                continue
            value = parts[2].strip()
            if value:
                isrc_by_id.setdefault(recording_id, value)

    _stream_mb_tables(
        core_tar,
        {"mbdump/artist": read_artist, "mbdump/isrc": read_isrc},
        stop_after="mbdump/isrc",
    )
    log.info(
        "mbdump: %s ISRCs for %s recordings, %s artist ids",
        f"{len(isrc_by_id):,}",
        f"{len(wanted_ids):,}",
        f"{len(artist_ids):,}",
    )

    if derived_tar.exists():
        wanted_artist_ids = set(artist_ids)

        def tag_fields(parts: list[str]) -> tuple[int, int] | None:
            # The derived dump writes <entity>, <tag>, <count>, <last_updated>
            # without the serial id column that the live database has.
            if len(parts) < 3:
                return None
            try:
                tag_id = int(parts[1])
                count = max(int(parts[2]), 1)
            except ValueError:
                return None
            return tag_id, count

        def read_recording_tag(handle: Any) -> None:
            for raw in _iter_tar_text(handle):
                parts = raw.split("\t")
                if len(parts) < 4:
                    continue
                try:
                    recording_id = int(parts[0])
                except ValueError:
                    continue
                if recording_id not in wanted_ids:
                    continue
                fields = tag_fields(parts)
                if fields is not None:
                    recording_tags.setdefault(recording_id, []).append(fields)

        def read_artist_tag(handle: Any) -> None:
            for raw in _iter_tar_text(handle):
                parts = raw.split("\t")
                if len(parts) < 4:
                    continue
                try:
                    artist_id = int(parts[0])
                except ValueError:
                    continue
                if artist_id not in wanted_artist_ids:
                    continue
                fields = tag_fields(parts)
                if fields is not None:
                    artist_tags.setdefault(artist_id, []).append(fields)

        def read_tag(handle: Any) -> None:
            for raw in _iter_tar_text(handle):
                parts = raw.split("\t")
                if len(parts) < 2:
                    continue
                try:
                    tag_names[int(parts[0])] = parts[1]
                except ValueError:
                    continue

        _stream_mb_tables(
            derived_tar,
            {
                "mbdump/recording_tag": read_recording_tag,
                "mbdump/artist_tag": read_artist_tag,
                "mbdump/tag": read_tag,
            },
            stop_after="mbdump/tag",
        )
    log.info(
        "mbdump: %s recording tag rows, %s artist tag rows, %s tag names",
        f"{len(recording_tags):,}",
        f"{len(artist_tags):,}",
        f"{len(tag_names):,}",
    )

    metadata: dict[str, dict[str, Any]] = {}
    for mbid in wanted:
        recording_id = gid_to_id.get(mbid)
        if recording_id is None:
            recording_id = redirects.get(mbid)
        if recording_id is None:
            continue
        tags = _top_tags(recording_tags.get(recording_id, []), tag_names)
        isrc = isrc_by_id.get(recording_id)
        title = recording_names.get(recording_id)
        if not tags and not isrc and not title:
            continue
        metadata[mbid] = {
            "title": title,
            "isrc": isrc,
            "tags": tags,
        }

    artist_tag_index: dict[str, list[str]] = {}
    for artist_id, pairs in artist_tags.items():
        mbid = artist_ids.get(artist_id)
        if not mbid:
            continue
        tags = _top_tags(pairs, tag_names)
        if tags:
            artist_tag_index[f"mbid:{mbid}"] = tags

    stats = {
        "source": "mbdump",
        "recordings": len(metadata),
        "isrc": sum(1 for item in metadata.values() if item.get("isrc")),
        "tags": sum(1 for item in metadata.values() if item.get("tags")),
        "redirects": len(redirects),
        "artist_tags": len(artist_tag_index),
        "seconds": round(time.time() - started, 2),
    }
    log.info(
        "mbdump metadata: %s recordings, %s ISRCs, %s recording tags, "
        "%s artist tags in %.1fs",
        f"{stats['recordings']:,}",
        f"{stats['isrc']:,}",
        f"{stats['tags']:,}",
        f"{stats['artist_tags']:,}",
        stats["seconds"],
    )
    return metadata, artist_tag_index, stats


def _release_year_from_dumps(
    release_mbids: set[str],
    core_tar: Path,
    derived_tar: Path,
    con: duckdb.DuckDBPyConnection,
    out_file: Path,
) -> dict[str, int]:
    """Map release MBIDs to the release-group first release year.

    The core dump is streamed once and only releases we care about are kept,
    so memory stays bounded by our candidate set instead of all 30M releases.
    """
    if not release_mbids or not core_tar.exists() or not derived_tar.exists():
        return {}
    started = time.time()
    release_to_group: dict[str, int] = {}
    log.info("years: streaming core release table (%s)", core_tar.name)
    with tarfile.open(core_tar, mode="r|bz2") as archive:
        for member in archive:
            if member.name != "mbdump/release":
                continue
            handle = archive.extractfile(member)
            if handle is None:
                break
            for raw in _iter_tar_text(handle):
                parts = raw.split("\t", 5)
                if len(parts) < 5:
                    continue
                gid = parts[1]
                if gid in release_mbids:
                    try:
                        release_to_group[gid] = int(parts[4])
                    except ValueError:
                        continue
            break
    log.info("years: %s release ids matched", len(release_to_group))

    wanted_groups = set(release_to_group.values())
    years: dict[int, int] = {}
    log.info("years: streaming derived release_group_meta (%s)", derived_tar.name)
    with tarfile.open(derived_tar, mode="r|bz2") as archive:
        for member in archive:
            if member.name != "mbdump/release_group_meta":
                continue
            handle = archive.extractfile(member)
            if handle is None:
                break
            for raw in _iter_tar_text(handle):
                parts = raw.split("\t", 3)
                if len(parts) < 3:
                    continue
                try:
                    group_id = int(parts[0])
                except ValueError:
                    continue
                if group_id not in wanted_groups:
                    continue
                year = parse_year(parts[2])
                if year:
                    years[group_id] = year
            break

    result = {
        gid: years[group_id]
        for gid, group_id in release_to_group.items()
        if group_id in years
    }
    if result:
        frame = pl.DataFrame(
            {"release_mbid": list(result.keys()), "release_year": list(result.values())}
        )
        con.register("release_year_frame", frame.to_arrow())
        con.execute(
            f"COPY release_year_frame TO '{_sql_str(out_file)}' (FORMAT PARQUET, COMPRESSION ZSTD)"
        )
        con.unregister("release_year_frame")
    log.info(
        "years: %s releases enriched in %.1fs",
        len(result),
        time.time() - started,
    )
    return result


def _create_listens_view(
    con: duckdb.DuckDBPyConnection,
    spark_dir: Path,
    *,
    months: int = 0,
) -> str:
    """Create the filtered listens view once and return the SQL cutoff filter."""
    parquet_glob = spark_dir / "*.parquet"
    if not any(spark_dir.glob("*.parquet")):
        raise FileNotFoundError(f"No Spark parquet shards in {spark_dir}")
    cutoff = ""
    if months and months > 0:
        cutoff = (
            f" AND listened_at >= current_date - INTERVAL '{int(months)} months'"
        )
    con.execute(
        f"""
        CREATE OR REPLACE VIEW listens_clean AS
        SELECT
            listened_at,
            user_id,
            recording_mbid,
            coalesce(nullif(trim(artist_name), ''), 'Unknown Artist') AS artist_name,
            coalesce(nullif(trim(recording_name), ''), '') AS title,
            nullif(trim(release_mbid), '') AS release_mbid,
            nullif(trim(release_name), '') AS release_name,
            nullif(trim(list_extract(artist_credit_mbids, 1)), '') AS artist_mbid
        FROM read_parquet('{_sql_str(parquet_glob)}', union_by_name=false)
        WHERE recording_mbid IS NOT NULL
          AND user_id IS NOT NULL
          AND listened_at IS NOT NULL
          AND coalesce(trim(recording_name), '') <> ''
          {cutoff}
        """
    )
    if months:
        log.info("listen window: last %s months", months)
    return cutoff


def _real_recordings(
    con: duckdb.DuckDBPyConnection,
    spark_dir: Path,
    *,
    limit: int = 0,
    months: int = 0,
    metadata_mode: str = "full",
) -> pl.DataFrame:
    """Return per-recording aggregates, optionally limited to a recent window.

    A production limit is applied inside DuckDB before the result is
    materialized. That keeps the Python heap bounded by the candidate pool
    instead of every recording in the full ListenBrainz dump.
    """
    _create_listens_view(con, spark_dir, months=months)
    approx = os.getenv("MELODYBRAIN_APPROX_LISTENERS") == "1"
    listener_expr = (
        "CAST(approx_count_distinct(user_id) AS BIGINT)"
        if approx
        else "count(DISTINCT user_id)"
    )
    if approx:
        log.info("listener counts: approximate (HyperLogLog)")
    if metadata_mode == "counts":
        # At the Lite and Deep scale the string payload in the group-by is
        # what drives the external spill. Artist is the only string that has
        # no reliable replacement for every candidate; titles, releases and
        # MBIDs are filled from the canonical and mbdump joins later.
        metadata_select = """
               any_value(artist_name) AS artist_name,
               CAST(NULL AS VARCHAR) AS title,
               CAST(NULL AS VARCHAR) AS artist_mbid,
               CAST(NULL AS VARCHAR) AS release_mbid,
               CAST(NULL AS VARCHAR) AS release_name,"""
        log.info("candidate metadata: counts only; names come from canonical and mbdump")
    else:
        metadata_select = """
               any_value(artist_name) AS artist_name,
               any_value(title) AS title,
               any_value(artist_mbid) AS artist_mbid,
               any_value(release_mbid) AS release_mbid,
               any_value(release_name) AS release_name,"""

    fast_rank = limit > 0 and metadata_mode == "counts"
    if fast_rank:
        # Ranking every recording by an HLL listener count makes the group-by
        # hold a distinct-listener sketch for every recording in the window.
        # Rank by plays first, which is a small hash table, then compute the
        # expensive listener count only for the bounded candidate set.
        started = time.time()
        con.execute(
            "CREATE OR REPLACE TEMP TABLE candidate_counts AS "
            "SELECT recording_mbid, count(*) AS play_count "
            "FROM listens_clean GROUP BY recording_mbid"
        )
        total = _fetch_scalar(con, "SELECT sum(play_count) FROM candidate_counts")
        counted = _fetch_scalar(con, "SELECT count(*) FROM candidate_counts")
        log.info(
            "real listens: %s rows, %s recordings in %.1fs",
            f"{total or 0:,}",
            f"{counted:,}",
            time.time() - started,
        )
        con.execute(
            f"CREATE OR REPLACE TEMP TABLE candidate_top AS "
            f"SELECT recording_mbid, play_count "
            f"FROM candidate_counts "
            f"ORDER BY play_count DESC LIMIT {int(limit)}"
        )
        con.execute("DROP TABLE IF EXISTS candidate_counts")
        log.info(
            "real recordings: keeping the top %s by plays",
            f"{limit:,}",
        )
        # A distinct-listener HLL for 1.5M groups does not fit the 64 GB
        # prepare host next to the Python process. Plays are the ranking
        # signal here and the same value is stored as listener_count, so
        # popularity stays play-based for this candidate pool. The three
        # hybrid recommendation signals are unchanged.
        query = """
            SELECT recording_mbid,
                   CAST(NULL AS VARCHAR) AS artist_name,
                   CAST(NULL AS VARCHAR) AS title,
                   CAST(NULL AS VARCHAR) AS artist_mbid,
                   CAST(NULL AS VARCHAR) AS release_mbid,
                   CAST(NULL AS VARCHAR) AS release_name,
                   play_count AS listener_count,
                   play_count
            FROM candidate_top
            """
        relation = con.sql(query)
        try:
            frame = relation.to_arrow_table()
        finally:
            relation.close()
        con.execute("DROP TABLE IF EXISTS candidate_top")
        result = pl.from_arrow(frame).sort(
            ["listener_count", "play_count"], descending=[True, True]
        )
        return result

    total = _fetch_scalar(con, "SELECT count(*) FROM listens_clean")
    log.info("real listens: %s rows", f"{total:,}")
    query = f"""
        SELECT recording_mbid,
               {metadata_select}
               {listener_expr} AS listener_count,
               count(*) AS play_count
        FROM listens_clean
        GROUP BY recording_mbid
        """
    if limit > 0:
        log.info("real recordings: keeping the top %s by listeners", f"{limit:,}")
        query = f"""
            SELECT * FROM ({query}) AS ranked
            ORDER BY listener_count DESC, play_count DESC
            LIMIT {int(limit)}
            """
    relation = con.sql(query)
    try:
        frame = relation.to_arrow_table()
    finally:
        relation.close()
    return pl.from_arrow(frame)


def _synthetic_catalog(
    users: int = 320,
    seed: int = 42,
) -> tuple[pl.DataFrame, pl.DataFrame]:
    """Deterministic catalog with dense genre/session structure for dev tests."""
    rng = random.Random(seed)
    catalog: list[dict[str, Any]] = []
    genre_tracks: dict[str, list[dict[str, Any]]] = defaultdict(list)
    artist_names: dict[str, list[str]] = {}
    used_names: set[str] = set()

    def make_artist(genre: str, index: int) -> str:
        for _ in range(100):
            candidate = f"{rng.choice(ADJECTIVES)} {rng.choice(NOUNS)}"
            if candidate not in used_names:
                used_names.add(candidate)
                return candidate
        candidate = f"{genre.title()} Ensemble {index}"
        used_names.add(candidate)
        return candidate

    for genre, cfg in GENRES.items():
        names: list[str] = list(ANCHOR_GENRES.get(genre, []))
        while len(names) < 14:
            names.append(make_artist(genre, len(names) + 1))
        artist_names[genre] = names
        year_low, year_high = cfg["years"]
        for artist in names:
            anchor_tracks = [a for a in ANCHORS if a.artist == artist]
            track_count = max(3, len(anchor_tracks))
            for track_index in range(track_count):
                if track_index < len(anchor_tracks):
                    anchor = anchor_tracks[track_index]
                    title = anchor.title
                    year = anchor.year
                    tags = list(anchor.tags)
                    is_anchor = True
                else:
                    title = f"{rng.choice(TITLE_NOUNS)} {track_index + 1}"
                    year = rng.randint(year_low, year_high)
                    tags = list(cfg["tags"])
                    is_anchor = False
                mbid = str(uuid.uuid5(UUID_NS, norm_key(artist, title) + genre))
                record = {
                    "recording_mbid": mbid,
                    "artist_name": artist,
                    "artist_mbid": str(uuid.uuid5(UUID_NS, "artist:" + artist)),
                    "title": title,
                    "release_name": f"{title} - Single",
                    "release_mbid": None,
                    "isrc": None,
                    "tags": tags,
                    "release_year": year,
                    "is_anchor": is_anchor,
                    "source": "synthetic",
                    "genre": genre,
                }
                catalog.append(record)
                genre_tracks[genre].append(record)

    listens: list[dict[str, Any]] = []
    base_time = 1_700_000_000
    for user_index in range(users):
        primary = rng.choice(list(GENRES))
        secondary = rng.choice(list(GENRES))
        user_id = -(user_index + 1)
        session_count = rng.randint(9, 18)
        clock = base_time + user_index * 86_400
        for _session in range(session_count):
            genre = primary if rng.random() < 0.72 else secondary
            pool = genre_tracks[genre]
            artist_pool = artist_names[genre]
            if rng.random() < 0.2:
                anchor_tracks = [item for item in pool if item["is_anchor"]]
                if anchor_tracks:
                    pool = anchor_tracks + pool[:30]
            chosen_artists = rng.sample(artist_pool, k=min(len(artist_pool), rng.randint(7, 12)))
            session_tracks: list[dict[str, Any]] = []
            for artist in chosen_artists:
                options = [item for item in pool if item["artist_name"] == artist]
                if options:
                    session_tracks.append(rng.choice(options))
            rng.shuffle(session_tracks)
            for track in session_tracks[: rng.randint(6, 14)]:
                clock += rng.randint(90, 320)
                listens.append(
                    {
                        "listened_at": clock,
                        "user_id": user_id,
                        "recording_mbid": track["recording_mbid"],
                        "artist_name": track["artist_name"],
                        "title": track["title"],
                        "artist_mbid": track["artist_mbid"],
                        "release_mbid": track["release_mbid"],
                        "release_name": track["release_name"],
                        "source": "synthetic",
                    }
                )
            clock += rng.randint(3600, 96 * 3600)

    # Dedicated fans make the benchmark anchors dense in their genre cluster.
    for genre in ANCHOR_GENRES:
        anchors = [item for item in genre_tracks[genre] if item["is_anchor"]]
        if not anchors:
            continue
        for fan in range(36):
            user_id = -(users + 1000 + len(listens) + fan)
            clock = base_time + user_id * 1000
            for _ in range(12):
                session = [rng.choice(anchors)]
                artist_pool = artist_names[genre]
                session += [
                    rng.choice([item for item in genre_tracks[genre] if item["artist_name"] == artist])
                    for artist in rng.sample(artist_pool, k=min(10, len(artist_pool)))
                ]
                rng.shuffle(session)
                for track in session[: rng.randint(6, 12)]:
                    clock += rng.randint(120, 300)
                    listens.append(
                        {
                            "listened_at": clock,
                            "user_id": user_id,
                            "recording_mbid": track["recording_mbid"],
                            "artist_name": track["artist_name"],
                            "title": track["title"],
                            "artist_mbid": track["artist_mbid"],
                            "release_mbid": None,
                            "release_name": track["release_name"],
                            "source": "synthetic",
                        }
                    )
                clock += rng.randint(7200, 120000)

    track_frame = pl.DataFrame(catalog).unique(subset=["recording_mbid"], keep="first")
    listen_frame = pl.DataFrame(listens).unique(
        subset=["user_id", "recording_mbid", "listened_at"], keep="first"
    )
    listen_frame = listen_frame.with_columns(
        pl.from_epoch("listened_at", time_unit="s").alias("listened_at")
    )
    log.info(
        "synthetic: %s tracks, %s listens, %s users",
        f"{track_frame.height:,}",
        f"{listen_frame.height:,}",
        f"{listen_frame['user_id'].n_unique():,}",
    )
    return track_frame, listen_frame


def _merge_track_metadata(
    recordings: pl.DataFrame,
    metadata: dict[str, dict[str, Any]],
    canonical: dict[str, dict[str, Any]],
    artist_tags: dict[str, list[str]],
) -> pl.DataFrame:
    schema = {
        "recording_mbid": pl.String,
        "artist_name": pl.String,
        "title": pl.String,
        "artist_mbid": pl.String,
        "release_mbid": pl.String,
        "release_name": pl.String,
        "listener_count": pl.Int64,
        "play_count": pl.Int64,
        "isrc": pl.String,
        "tags": pl.List(pl.String),
        "release_year": pl.Int64,
        "is_anchor": pl.Boolean,
        "source": pl.String,
        "genre": pl.String,
    }
    # Column lists avoid one dict per recording, which matters at the 5M tier.
    columns: dict[str, list[Any]] = {name: [] for name in schema}
    for row in recordings.iter_rows(named=True):
        mbid = row["recording_mbid"]
        meta = metadata.get(mbid, {})
        canon = canonical.get(mbid, {})
        artist_name = canon.get("artist_name") or meta.get("artist_name") or row["artist_name"]
        title = canon.get("title") or meta.get("title") or row["title"]
        artist_mbid = _first_artist_mbid(
            canon.get("artist_mbid") or row.get("artist_mbid") or meta.get("artist_mbid")
        )
        tags = split_tags(meta.get("tags") or [])
        if not tags and artist_mbid:
            tags = split_tags(artist_tags.get(f"mbid:{artist_mbid}", []))
        if not tags:
            tags = split_tags(artist_tags.get(f"name:{normalize_text(artist_name)}", []))
        columns["recording_mbid"].append(mbid)
        columns["artist_name"].append(artist_name)
        columns["title"].append(title)
        columns["artist_mbid"].append(artist_mbid)
        columns["release_mbid"].append(canon.get("release_mbid") or row.get("release_mbid"))
        columns["release_name"].append(canon.get("release_name") or row.get("release_name"))
        columns["listener_count"].append(row["listener_count"])
        columns["play_count"].append(row["play_count"])
        columns["isrc"].append(meta.get("isrc"))
        columns["tags"].append(tags)
        columns["release_year"].append(meta.get("year"))
        columns["is_anchor"].append(False)
        columns["source"].append("listenbrainz")
        columns["genre"].append(None)
    return pl.DataFrame(columns, schema=schema, strict=False)


def _select_tracks(
    tracks: pl.DataFrame,
    target_tracks: int,
    min_listeners: int,
) -> pl.DataFrame:
    if "tags" not in tracks.columns:
        tracks = tracks.with_columns(pl.lit([], dtype=pl.List(pl.String)).alias("tags"))
    tracks = tracks.with_columns(
        pl.struct(["artist_name", "title"])
        .map_elements(
            lambda value: norm_key(value["artist_name"], value["title"]),
            return_dtype=pl.String,
        )
        .alias("norm_key")
    )
    tracks = tracks.filter(pl.col("norm_key").str.len_chars() > 1)
    tracks = tracks.filter(pl.col("listener_count") >= min_listeners)
    # Keep anchors ahead of a duplicate real recording, then the most listened.
    tracks = tracks.sort(
        ["is_anchor", "listener_count", "play_count"],
        descending=[True, True, True],
    ).unique(subset=["norm_key"], keep="first", maintain_order=True)
    if target_tracks:
        tracks = tracks.sort(
            ["listener_count", "play_count"], descending=[True, True]
        ).head(target_tracks)
    tracks = tracks.sort(["listener_count", "play_count"], descending=[True, True])
    return tracks


def _add_ids(tracks: pl.DataFrame) -> tuple[pl.DataFrame, pl.DataFrame]:
    tracks = tracks.with_row_index("track_id")
    tracks = tracks.with_columns(
        pl.col("track_id").cast(pl.Int64),
        pl.struct(["artist_name"]).map_elements(
            lambda value: normalize_text(value["artist_name"]), return_dtype=pl.String
        ).alias("norm_artist"),
        pl.struct(["title"]).map_elements(
            lambda value: normalize_text(value["title"]), return_dtype=pl.String
        ).alias("norm_title"),
    )
    tracks = tracks.with_columns(
        pl.col("artist_mbid")
        .map_elements(_first_artist_mbid, return_dtype=pl.String)
        .fill_null("")
        .alias("artist_mbid_clean"),
    ).with_columns(
        pl.when(pl.col("artist_mbid_clean").str.len_chars() > 0)
        .then(pl.col("artist_mbid_clean"))
        .otherwise(
            pl.struct(["artist_name"]).map_elements(
                lambda value: primary_artist_key(value["artist_name"]),
                return_dtype=pl.String,
            )
        )
        .alias("artist_key")
    )
    tracks = tracks.with_columns(
        (pl.col("listener_count").rank(method="average") / max(tracks.height, 1)).alias(
            "popularity"
        )
    )
    artist_stats = (
        tracks.group_by("artist_key")
        .agg(
            pl.col("artist_name")
            .min_by(pl.col("artist_name").str.len_chars())
            .alias("name"),
            pl.col("artist_mbid_clean").mode().first().alias("artist_mbid"),
            pl.col("listener_count").sum().alias("artist_listeners"),
            pl.len().alias("track_count"),
        )
        .sort("artist_listeners", descending=True)
        .with_row_index("artist_id")
        .with_columns(
            (
                pl.col("artist_listeners").rank(method="average")
                / max(tracks.select(pl.col("artist_key").n_unique()).item(), 1)
            ).alias("popularity"),
            pl.struct(["name"])
            .map_elements(
                lambda value: primary_artist_key(value["name"]), return_dtype=pl.String
            )
            .alias("norm_name"),
        )
    )
    artists = artist_stats.select(
        pl.col("artist_id").cast(pl.Int64),
        pl.col("artist_mbid").replace("", None).alias("artist_mbid"),
        pl.col("name").alias("name"),
        pl.col("norm_name"),
        pl.col("popularity").cast(pl.Float64),
        pl.col("track_count"),
    )
    tracks = tracks.join(
        artist_stats.select("artist_key", "artist_id"), on="artist_key", how="left"
    )
    return tracks, artists


def _write_sessions_and_interactions(
    con: duckdb.DuckDBPyConnection,
    tracks: pl.DataFrame,
    synth_listens: pl.DataFrame,
    out_dir: Path,
    *,
    commit: Callable[[], None] | None = None,
) -> dict[str, int]:
    track_index = out_dir / "track_index.parquet"
    con.register("tracks_frame", tracks.select("track_id", "recording_mbid").to_arrow())
    if not track_index.exists():
        con.execute(
            f"COPY tracks_frame TO '{_sql_str(track_index)}' "
            "(FORMAT PARQUET, COMPRESSION ZSTD)"
        )
        if commit is not None:
            commit()
    if synth_listens.height:
        con.register("synth_listens_frame", synth_listens.to_arrow())
        con.execute(
            "CREATE OR REPLACE TABLE synth_listens AS "
            "SELECT user_id, recording_mbid, listened_at FROM synth_listens_frame"
        )
        con.unregister("synth_listens_frame")
    else:
        con.execute(
            "CREATE OR REPLACE TABLE synth_listens "
            "(user_id BIGINT, recording_mbid VARCHAR, listened_at TIMESTAMP)"
        )

    indexed_path = out_dir / "indexed.parquet"
    indexed_marker = out_dir / "indexed.complete"
    interactions_path = out_dir / "interactions.parquet"
    interactions_marker = out_dir / "interactions.complete"
    sessions_path = out_dir / "sessions.parquet"
    sessions_marker = out_dir / "sessions.complete"
    corpus_path = out_dir / "sessions.txt"
    corpus_marker = out_dir / "sessions_corpus.complete"
    indexed_reused = indexed_path.exists() and indexed_marker.exists()
    if indexed_reused:
        log.info("indexed checkpoint: reusing %s", indexed_path)
        con.execute(
            f"CREATE OR REPLACE TABLE indexed AS "
            f"SELECT * FROM read_parquet('{_sql_str(indexed_path)}')"
        )
    else:
        con.execute(
            """
            CREATE OR REPLACE TABLE indexed AS
            SELECT user_id, track_id, listened_at FROM (
                SELECT r.user_id, t.track_id, r.listened_at
                FROM listens_clean r
                JOIN tracks_frame t ON t.recording_mbid = r.recording_mbid
                UNION ALL
                SELECT s.user_id, t.track_id, s.listened_at
                FROM synth_listens s
                JOIN tracks_frame t ON t.recording_mbid = s.recording_mbid
            )
            """
        )
        con.execute(
            f"COPY indexed TO '{_sql_str(indexed_path)}' "
            "(FORMAT PARQUET, COMPRESSION ZSTD)"
        )
        indexed_marker.write_text(iso_z(utc_now()), encoding="utf-8")
        if commit is not None:
            commit()
    indexed = _fetch_scalar(con, "SELECT count(*) FROM indexed")
    interactions_reused = (
        interactions_path.exists()
        and interactions_path.stat().st_size > 0
        and interactions_marker.exists()
    )
    if interactions_reused:
        log.info("interactions checkpoint: reusing %s", interactions_path)
    else:
        con.execute(
            f"""
            COPY (
                SELECT user_id, track_id, count(*) AS plays
                FROM indexed
                GROUP BY user_id, track_id
            ) TO '{_sql_str(interactions_path)}'
            (FORMAT PARQUET, COMPRESSION ZSTD)
            """
        )
        interactions_marker.write_text(iso_z(utc_now()), encoding="utf-8")
        if commit is not None:
            commit()
    sessions_reused = (
        sessions_path.exists()
        and sessions_path.stat().st_size > 0
        and sessions_marker.exists()
    )
    if sessions_reused:
        log.info("sessions checkpoint: reusing %s", sessions_path)
    else:
        con.execute(
            f"""
            COPY (
                WITH ordered AS (
                    SELECT user_id, track_id, listened_at,
                           lag(listened_at) OVER (
                               PARTITION BY user_id ORDER BY listened_at, track_id
                           ) AS prev_listen
                    FROM indexed
                ), marked AS (
                    SELECT *,
                           CASE WHEN prev_listen IS NULL
                                     OR date_diff('second', prev_listen, listened_at) > 1800
                                THEN 1 ELSE 0 END AS new_session
                    FROM ordered
                ), numbered AS (
                    SELECT *,
                           sum(new_session) OVER (
                               PARTITION BY user_id ORDER BY listened_at, track_id
                               ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW
                           ) AS session_num
                    FROM marked
                ), sized AS (
                    SELECT *,
                           count(*) OVER (PARTITION BY user_id, session_num) AS session_size
                    FROM numbered
                )
                SELECT
                    CAST(user_id AS VARCHAR) || ':' || CAST(session_num AS VARCHAR) AS session_id,
                    CAST(user_id AS VARCHAR) AS user_id,
                    track_id,
                    row_number() OVER (
                        PARTITION BY user_id, session_num ORDER BY listened_at, track_id
                    ) AS position,
                    listened_at
                FROM sized
                WHERE session_size BETWEEN 2 AND 200
                ORDER BY user_id, session_num, position
            ) TO '{_sql_str(sessions_path)}'
            (FORMAT PARQUET, COMPRESSION ZSTD)
            """
        )
        sessions_marker.write_text(iso_z(utc_now()), encoding="utf-8")
        if commit is not None:
            commit()
    sessions = _fetch_scalar(
        con,
        f"SELECT count(DISTINCT session_id) FROM read_parquet('{_sql_str(sessions_path)}')",
    )
    corpus_reused = (
        corpus_path.exists()
        and corpus_path.stat().st_size > 0
        and corpus_marker.exists()
    )
    if corpus_reused:
        log.info("session corpus checkpoint: reusing %s", corpus_path)
    else:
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
        corpus_marker.write_text(iso_z(utc_now()), encoding="utf-8")
        if commit is not None:
            commit()
    interactions = _fetch_scalar(
        con,
        f"SELECT count(*) FROM read_parquet('{_sql_str(interactions_path)}')",
    )
    return {
        "indexed_listens": int(indexed),
        "sessions": int(sessions),
        "interactions": int(interactions),
        "session_corpus_bytes": corpus_path.stat().st_size if corpus_path.exists() else 0,
        "indexed_reused": indexed_reused,
        "interactions_reused": interactions_reused,
        "sessions_reused": sessions_reused,
        "corpus_reused": corpus_reused,
    }


def derive_lite_from_deep(
    deep_dir: Path,
    lite_dir: Path,
    *,
    target_tracks: int = 1_000_000,
    memory_limit: str = "16GB",
    threads: int | None = None,
    local_db: bool = False,
) -> dict[str, Any]:
    """Build the Lite tier from the prepared Deep tier without touching raw data."""
    started = time.time()
    lite_dir.mkdir(parents=True, exist_ok=True)
    threads = threads or cpu_count()
    deep_tracks = pl.read_parquet(deep_dir / "tracks.parquet")
    columns = deep_tracks.columns
    selected = deep_tracks.sort(
        ["listener_count", "play_count"], descending=[True, True]
    ).head(target_tracks)
    selected = selected.rename({"track_id": "source_track_id"}).drop(
        ["artist_id", "artist_key", "norm_artist", "norm_title", "popularity"]
    )
    lite, artists = _add_ids(selected)
    mapping = lite.select("source_track_id", "track_id")
    lite = lite.select(columns).unique(subset=["track_id"], keep="first").sort("track_id")
    artists = artists.sort("artist_id")
    lite.write_parquet(lite_dir / "tracks.parquet", compression="zstd")
    artists.write_parquet(lite_dir / "artists.parquet", compression="zstd")

    if local_db:
        db_path = Path(tempfile.gettempdir()) / f"melodybrain-derive-{uuid.uuid4().hex}.duckdb"
    else:
        db_path = lite_dir / "derive.duckdb"
    if db_path.exists():
        db_path.unlink()
    duckdb_temp = Path(os.getenv("MELODYBRAIN_DUCKDB_TEMP", lite_dir / "duckdb_tmp"))
    con = _new_con(db_path, threads, memory_limit, duckdb_temp)
    try:
        con.register("mapping_frame", mapping.to_arrow())
        con.execute(
            "CREATE OR REPLACE TEMP TABLE track_mapping AS "
            "SELECT source_track_id, track_id FROM mapping_frame"
        )
        con.unregister("mapping_frame")
        con.register("lite_tracks_frame", lite.select("track_id", "recording_mbid").to_arrow())
        con.execute(
            f"COPY lite_tracks_frame TO '{_sql_str(lite_dir / 'track_index.parquet')}' "
            "(FORMAT PARQUET, COMPRESSION ZSTD)"
        )
        con.unregister("lite_tracks_frame")
        con.execute(
            f"""
            COPY (
                SELECT i.user_id, m.track_id, i.plays
                FROM read_parquet('{_sql_str(deep_dir / 'interactions.parquet')}') i
                JOIN track_mapping m ON m.source_track_id = i.track_id
            ) TO '{_sql_str(lite_dir / 'interactions.parquet')}'
            (FORMAT PARQUET, COMPRESSION ZSTD)
            """
        )
        con.execute(
            f"""
            CREATE OR REPLACE TEMP TABLE lite_sessions AS
            SELECT s.session_id, s.user_id, m.track_id, s.position, s.listened_at
            FROM read_parquet('{_sql_str(deep_dir / 'sessions.parquet')}') s
            JOIN track_mapping m ON m.source_track_id = s.track_id
            """
        )
        con.execute(
            f"""
            COPY (
                SELECT * FROM lite_sessions
                WHERE session_id IN (
                    SELECT session_id FROM lite_sessions
                    GROUP BY session_id HAVING count(*) BETWEEN 2 AND 200
                )
            ) TO '{_sql_str(lite_dir / 'sessions.parquet')}'
            (FORMAT PARQUET, COMPRESSION ZSTD)
            """
        )
        corpus_path = lite_dir / "sessions.txt"
        con.execute(
            f"""
            COPY (
                SELECT string_agg(CAST(track_id AS VARCHAR), ' ' ORDER BY position) AS sentence
                FROM lite_sessions
                GROUP BY session_id
                HAVING count(*) BETWEEN 2 AND 200
                ORDER BY session_id
            ) TO '{_sql_str(corpus_path)}'
            (FORMAT CSV, HEADER false, DELIMITER '\t')
            """
        )
        interactions = _fetch_scalar(
            con,
            f"SELECT count(*) FROM read_parquet('{_sql_str(lite_dir / 'interactions.parquet')}')",
        )
        sessions = _fetch_scalar(
            con,
            f"SELECT count(DISTINCT session_id) FROM read_parquet('{_sql_str(lite_dir / 'sessions.parquet')}')",
        )
    finally:
        con.close()
        for path in (db_path, db_path.with_name(db_path.name + ".wal")):
            if path.exists():
                path.unlink()
        shutil.rmtree(duckdb_temp, ignore_errors=True)

    anchor_keys = [norm_key(anchor.artist, anchor.title) for anchor in ANCHORS]
    anchor_present = lite.filter(pl.col("norm_key").is_in(anchor_keys)).height
    deep_report_path = deep_dir / "prepare_report.json"
    deep_months = None
    if deep_report_path.exists():
        deep_months = json.loads(deep_report_path.read_text(encoding="utf-8")).get("months")
    report = {
        "mode": "full",
        "tier": "lite",
        "derived_from": "deep",
        "months": deep_months,
        "tracks": lite.height,
        "anchor_tracks_present": anchor_present,
        "anchor_tracks_total": len(ANCHORS),
        "artists": artists.height,
        "synthetic_tracks": 0,
        "synthetic_disabled": True,
        "target_tracks": target_tracks,
        "interactions": int(interactions),
        "sessions": int(sessions),
        "session_corpus_bytes": corpus_path.stat().st_size if corpus_path.exists() else 0,
        "memory_limit": memory_limit,
        "seconds": round(time.time() - started, 2),
        "built_at": iso_z(utc_now()),
    }
    write_json(lite_dir / "prepare_report.json", report)
    log.info(
        "derived lite: %s tracks / %s artists / %s sessions in %.1fs",
        f"{lite.height:,}",
        f"{artists.height:,}",
        f"{int(sessions):,}",
        time.time() - started,
    )
    return report


def prepare(
    raw_dir: Path,
    out_dir: Path,
    *,
    tier: str,
    dev: bool,
    target_tracks: int = 0,
    min_listeners: int = -1,
    memory_limit: str = "4GB",
    threads: int | None = None,
    skip_synthetic: bool = False,
    candidate_limit: int = 0,
    local_db: bool = False,
    months: int = 0,
    commit: Callable[[], None] | None = None,
) -> dict[str, Any]:
    started = time.time()
    out_dir.mkdir(parents=True, exist_ok=True)
    threads = threads or cpu_count()
    if target_tracks <= 0:
        target_tracks = 0 if dev else TIER_TARGETS[tier]
    if min_listeners < 0:
        min_listeners = 1 if dev else 2
    if candidate_limit <= 0 and target_tracks:
        # Keep a bounded Python-side candidate pool. The old 2x multiplier is
        # too large for the 5M tier on a 64 GB host.
        candidate_limit = target_tracks + max(500_000, target_tracks // 3)
    fast_candidates = not dev and target_tracks >= 100_000
    listener_count_mode = (
        "play_proxy"
        if fast_candidates
        else ("approximate" if os.getenv("MELODYBRAIN_APPROX_LISTENERS") == "1" else "exact")
    )

    if local_db:
        db_path = Path(tempfile.gettempdir()) / f"melodybrain-prepare-{uuid.uuid4().hex}.duckdb"
    else:
        db_path = out_dir / "prepare.duckdb"
    if db_path.exists():
        db_path.unlink()
    duckdb_temp = Path(os.getenv("MELODYBRAIN_DUCKDB_TEMP", out_dir / "duckdb_tmp"))
    con = _new_con(db_path, threads, memory_limit, duckdb_temp)
    try:
        tracks_meta_path = out_dir / "tracks.meta.json"
        expected_tracks_meta = {
            "schema": 1,
            "tier": tier,
            "months": months,
            "target_tracks": target_tracks,
            "candidate_limit": candidate_limit,
            "min_listeners": min_listeners,
            "mode": "dev" if dev else "full",
        }
        tracks_ready = (
            not dev
            and (out_dir / "tracks.complete").exists()
            and (out_dir / "tracks.parquet").exists()
            and (out_dir / "artists.parquet").exists()
            and tracks_meta_path.exists()
        )
        if tracks_ready:
            try:
                tracks_ready = (
                    json.loads(tracks_meta_path.read_text(encoding="utf-8"))
                    == expected_tracks_meta
                )
            except (json.JSONDecodeError, OSError):
                tracks_ready = False
        candidates_reused = False
        tracks_reused = tracks_ready
        metadata_reused = False
        metadata_source = "tracks_checkpoint" if tracks_ready else "none"
        metadata_stats: dict[str, Any] = {}
        if tracks_ready:
            tracks = pl.read_parquet(out_dir / "tracks.parquet")
            artists = pl.read_parquet(out_dir / "artists.parquet")
            synth_tracks = pl.DataFrame()
            synth_listens = pl.DataFrame()
            log.info("tracks checkpoint: reusing %s tracks", f"{tracks.height:,}")
        else:
            _create_listens_view(con, raw_dir / "spark", months=months)
            candidates_path = out_dir / "candidates.parquet"
            candidates_meta_path = out_dir / "candidates.meta.json"
            expected_candidates_meta = {
                "months": months,
                "limit": 0 if dev else candidate_limit,
                "listener_count_mode": listener_count_mode,
            }
            candidates_reused = False
            if candidates_path.exists() and candidates_meta_path.exists():
                cached_meta = json.loads(candidates_meta_path.read_text(encoding="utf-8"))
                candidates_reused = cached_meta == expected_candidates_meta
            if candidates_reused:
                real = pl.read_parquet(candidates_path)
                log.info("candidates checkpoint: reusing %s rows", f"{real.height:,}")
            else:
                real = _real_recordings(
                    con,
                    raw_dir / "spark",
                    limit=0 if dev else candidate_limit,
                    months=months,
                    metadata_mode="counts" if fast_candidates else "full",
                )
                log.info("real recordings: %s candidates", f"{real.height:,}")
                real.write_parquet(candidates_path, compression="zstd")
                candidates_meta_path.write_text(
                    json.dumps(expected_candidates_meta, indent=2) + "\n",
                    encoding="utf-8",
                )
                if commit is not None:
                    commit()

            wanted = set(real["recording_mbid"].to_list())
            metadata_path = out_dir / "metadata.parquet"
            metadata_meta_path = out_dir / "metadata.meta.json"
            expected_metadata_meta = {
                "months": months,
                "limit": 0 if dev else candidate_limit,
                "candidates": real.height,
                "metadata_version": 3,
            }
            if metadata_path.exists() and metadata_meta_path.exists():
                cached_meta = json.loads(
                    metadata_meta_path.read_text(encoding="utf-8")
                )
                metadata_reused = cached_meta == expected_metadata_meta
            if metadata_reused:
                real = pl.read_parquet(metadata_path)
                metadata_source = "checkpoint"
                metadata_stats = {"reused": True}
                log.info("metadata checkpoint: reusing %s rows", f"{real.height:,}")
            else:
                canonical_path = raw_dir / "mb" / "canonical.csv"
                if not canonical_path.exists():
                    canonical_path = raw_dir / "mb" / "canonical_sample.csv"
                canonical = load_canonical_metadata(con, canonical_path, wanted)
                artist_mbids = {
                    value
                    for value in (
                        _first_artist_mbid(item) for item in real["artist_mbid"].to_list()
                    )
                    if value
                }
                artist_mbids.update(
                    value
                    for value in (
                        _first_artist_mbid(item.get("artist_mbid"))
                        for item in canonical.values()
                    )
                    if value
                )
                metadata, artist_tags, metadata_stats = load_mb_metadata(
                    raw_dir / "mb" / "mbdump.tar.bz2",
                    raw_dir / "mb" / "mbdump-derived.tar.bz2",
                    wanted,
                    artist_mbids,
                )
                metadata_source = str(metadata_stats.get("source", "none"))
                if not metadata:
                    metadata, artist_tags = load_recording_metadata(
                        raw_dir / "mb" / "recording.jsonl",
                        wanted,
                    )
                    metadata_source = "recording_json"
                    metadata_stats = {
                        "source": metadata_source,
                        "recordings": len(metadata),
                        "isrc": sum(
                            1 for item in metadata.values() if item.get("isrc")
                        ),
                        "tags": sum(
                            1 for item in metadata.values() if item.get("tags")
                        ),
                    }

                real = _merge_track_metadata(real, metadata, canonical, artist_tags)
                real.write_parquet(metadata_path, compression="zstd")
                metadata_meta_path.write_text(
                    json.dumps(expected_metadata_meta, indent=2) + "\n",
                    encoding="utf-8",
                )
                if commit is not None:
                    commit()
            synth_tracks = pl.DataFrame()
            synth_listens = pl.DataFrame()
            if dev and not skip_synthetic:
                synth_tracks, synth_listens = _synthetic_catalog()
            if synth_tracks.height:
                # Synthetic rows already carry listener/play counts after aggregation.
                counts = synth_listens.group_by("recording_mbid").agg(
                    pl.col("user_id").n_unique().alias("listener_count"),
                    pl.len().alias("play_count"),
                )
                synth_tracks = synth_tracks.join(counts, on="recording_mbid", how="left").with_columns(
                    pl.col("listener_count").fill_null(0),
                    pl.col("play_count").fill_null(0),
                )
                synth_tracks = synth_tracks.with_columns(
                    pl.col("release_year").cast(pl.Int64)
                )
            else:
                synth_tracks = pl.DataFrame(
                    schema={
                        "recording_mbid": pl.String,
                        "artist_name": pl.String,
                        "artist_mbid": pl.String,
                        "title": pl.String,
                        "release_name": pl.String,
                        "release_mbid": pl.String,
                        "isrc": pl.String,
                        "tags": pl.List(pl.String),
                        "release_year": pl.Int64,
                        "is_anchor": pl.Boolean,
                        "source": pl.String,
                        "genre": pl.String,
                        "listener_count": pl.Int64,
                        "play_count": pl.Int64,
                    }
                )

            tracks = (
                real
                if synth_tracks.height == 0
                else pl.concat([real, synth_tracks], how="diagonal_relaxed")
            )
            tracks = tracks.with_columns(
                pl.col("release_year").cast(pl.Int64, strict=False),
                pl.col("is_anchor").fill_null(False),
                pl.col("tags").fill_null([]),
            )
            synthetic_rows = tracks.filter(pl.col("source") == "synthetic").height
            if not dev and synthetic_rows:
                raise RuntimeError(
                    "synthetic tracks reached a production prepare run; refusing to continue"
                )
            tracks = _select_tracks(tracks, target_tracks, min_listeners)
            log.info("selected tracks: %s", f"{tracks.height:,}")
            tracks, artists = _add_ids(tracks)

            # Fill missing release years from MusicBrainz core/derived dumps when available.
            years_file = out_dir / "release_years.parquet"
            if not years_file.exists():
                release_mbids = set(
                    tracks.filter(pl.col("release_mbid").is_not_null())
                    .get_column("release_mbid")
                    .unique()
                    .to_list()
                )
                _release_year_from_dumps(
                    release_mbids,
                    raw_dir / "mb" / "mbdump.tar.bz2",
                    raw_dir / "mb" / "mbdump-derived.tar.bz2",
                    con,
                    years_file,
                )
            if years_file.exists():
                con.register("year_lookup", pl.read_parquet(years_file).to_arrow())
                con.register("tracks_with_release", tracks.select("track_id", "release_mbid").to_arrow())
                years = {
                    row[0]: row[1]
                    for row in con.execute(
                        """
                        SELECT t.track_id, y.release_year
                        FROM tracks_with_release t
                        JOIN year_lookup y USING (release_mbid)
                        WHERE t.release_mbid IS NOT NULL
                        """
                    ).fetchall()
                }
                con.unregister("year_lookup")
                con.unregister("tracks_with_release")
                if years:
                    tracks = tracks.with_columns(
                        pl.coalesce(
                            pl.col("release_year"),
                            pl.col("track_id").replace_strict(years, default=None, return_dtype=pl.Int64),
                        ).alias("release_year")
                    )
                    tracks = tracks.with_columns(
                        pl.col("release_year")
                        .map_elements(lambda year: decade_bucket(year), return_dtype=pl.String)
                        .alias("era_bucket")
                    )
                else:
                    tracks = tracks.with_columns(
                        pl.col("release_year")
                        .map_elements(lambda year: decade_bucket(year), return_dtype=pl.String)
                        .alias("era_bucket")
                    )
            else:
                tracks = tracks.with_columns(
                    pl.col("release_year")
                    .map_elements(lambda year: decade_bucket(year), return_dtype=pl.String)
                    .alias("era_bucket")
                )

            tracks = tracks.with_columns(
                pl.col("tags")
                .map_elements(lambda values: tags_to_str(values), return_dtype=pl.String)
                .alias("tags"),
                pl.col("title").fill_null(""),
                pl.col("artist_name").fill_null("Unknown Artist"),
                pl.col("isrc").cast(pl.String, strict=False),
                pl.col("recording_mbid").cast(pl.String),
            )
            tracks = tracks.unique(subset=["track_id"], keep="first").sort("track_id")
            artists = artists.sort("artist_id")

            tracks.select(
                "track_id",
                "recording_mbid",
                "isrc",
                "artist_id",
                "artist_key",
                "artist_mbid",
                "artist_name",
                "title",
                "norm_artist",
                "norm_title",
                "norm_key",
                "release_year",
                "era_bucket",
                "popularity",
                "tags",
                "listener_count",
                "play_count",
                "is_anchor",
                "source",
            ).write_parquet(out_dir / "tracks.parquet", compression="zstd")
            artists.write_parquet(out_dir / "artists.parquet", compression="zstd")
            for stale in (
                "track_index.parquet",
                "indexed.parquet",
                "indexed.complete",
                "interactions.parquet",
                "interactions.complete",
                "sessions.parquet",
                "sessions.complete",
                "sessions.txt",
                "sessions_corpus.complete",
            ):
                (out_dir / stale).unlink(missing_ok=True)
            tracks_meta_path.write_text(
                json.dumps(expected_tracks_meta, indent=2) + "\n",
                encoding="utf-8",
            )
            (out_dir / "tracks.complete").write_text(iso_z(utc_now()), encoding="utf-8")
            if commit is not None:
                commit()

        _create_listens_view(con, raw_dir / "spark", months=months)
        stats = _write_sessions_and_interactions(
            con, tracks, synth_listens, out_dir, commit=commit
        )
        anchor_keys = [norm_key(anchor.artist, anchor.title) for anchor in ANCHORS]
        anchor_present = tracks.filter(pl.col("norm_key").is_in(anchor_keys)).height
        track_total = max(tracks.height, 1)
        isrc_tracks = tracks.filter(
            pl.col("isrc").is_not_null() & (pl.col("isrc").str.len_chars() > 0)
        ).height
        tag_tracks = tracks.filter(pl.col("tags").str.len_chars() > 0).height
        isrc_coverage = round(isrc_tracks / track_total, 4)
        tag_coverage = round(tag_tracks / track_total, 4)
        log.info(
            "metadata coverage: ISRC %.1f%% (%s tracks), tags %.1f%% (%s tracks)",
            isrc_coverage * 100,
            f"{isrc_tracks:,}",
            tag_coverage * 100,
            f"{tag_tracks:,}",
        )
        if (
            not dev
            and tracks.height >= 10_000
            and metadata_source in {"mbdump", "recording_json"}
        ):
            if isrc_coverage == 0:
                raise RuntimeError(
                    "ISRC coverage is 0%; refusing to prepare a production bundle "
                    "without MusicBrainz ISRC data"
                )
            if tag_coverage < 0.10:
                log.warning(
                    "tag coverage is %.1f%%, below the 10%% production sanity floor",
                    tag_coverage * 100,
                )
        report = {
            "mode": "dev" if dev else "full",
            "tier": tier,
            "tracks": tracks.height,
            "anchor_tracks_present": anchor_present,
            "anchor_tracks_total": len(ANCHORS),
            "artists": artists.height,
            "synthetic_tracks": 0 if not dev else synth_tracks.height,
            "synthetic_disabled": not dev,
            "duckdb_temp_dir": str(duckdb_temp),
            "duckdb_memory_limit": memory_limit,
            "months": months,
            "candidates_reused": candidates_reused,
            "tracks_reused": tracks_reused,
            "metadata_source": metadata_source,
            "metadata_reused": metadata_reused,
            "metadata_stats": metadata_stats,
            "isrc_tracks": isrc_tracks,
            "isrc_coverage": isrc_coverage,
            "tag_tracks": tag_tracks,
            "tag_coverage": tag_coverage,
            "listener_count_mode": listener_count_mode,
            "listener_counts": "approximate" if os.getenv("MELODYBRAIN_APPROX_LISTENERS") == "1" else "exact",
            "target_tracks": target_tracks or None,
            "candidate_limit": candidate_limit or None,
            "min_listeners": min_listeners,
            **stats,
            "seconds": round(time.time() - started, 2),
            "built_at": iso_z(utc_now()),
        }
        write_json(out_dir / "prepare_report.json", report)
        log.info(
            "prepared %s tracks / %s artists / %s sessions in %.1fs",
            f"{tracks.height:,}",
            f"{artists.height:,}",
            f"{stats['sessions']:,}",
            time.time() - started,
        )
        return report
    finally:
        con.close()
        for path in (db_path, db_path.with_name(db_path.name + ".wal")):
            if path.exists():
                path.unlink()
        shutil.rmtree(duckdb_temp, ignore_errors=True)


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--raw", type=Path, default=Path("build/dev/raw"))
    parser.add_argument("--out", type=Path, default=Path("build/dev/prepared"))
    parser.add_argument("--tier", choices=sorted(TIER_TARGETS), default="lite")
    parser.add_argument("--dev", action="store_true")
    parser.add_argument("--target-tracks", type=int, default=0)
    parser.add_argument("--candidate-limit", type=int, default=0)
    parser.add_argument("--months", type=int, default=0)
    parser.add_argument("--min-listeners", type=int, default=-1)
    parser.add_argument("--memory-limit", default="4GB")
    parser.add_argument("--threads", type=int, default=0)
    parser.add_argument("--skip-synthetic", action="store_true")
    parser.add_argument("--log-level", default="INFO")
    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    setup_logging(args.log_level)
    report = prepare(
        args.raw,
        args.out,
        tier=args.tier,
        dev=args.dev,
        target_tracks=args.target_tracks,
        candidate_limit=args.candidate_limit,
        months=args.months,
        min_listeners=args.min_listeners,
        memory_limit=args.memory_limit,
        threads=args.threads or None,
        skip_synthetic=args.skip_synthetic,
    )
    print(json.dumps(report, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
