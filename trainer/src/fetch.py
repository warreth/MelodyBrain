"""Resolve and fetch the newest public MusicBrainz / ListenBrainz dumps.

All data URLs are discovered at runtime from data.metabrainz.org. Nothing in
this module contains a hard-coded dump date, so a monthly run always picks up
the freshest complete export that has the files we need.

Dev mode deliberately downloads only a small, bounded slice:

* a byte range from the uncompressed ListenBrainz Spark tar (a few parquet
  shards),
* the first N lines of the canonical CSV (streamed out of its tar.zst),
* the small recording JSON dump (tags, ISRCs, artist metadata).

Those three pieces are enough to exercise every stage of the pipeline in a
couple of minutes without touching the hundreds of gigabytes of raw dumps.
"""

from __future__ import annotations

import argparse
import csv
import io
import json
import logging
import re
import shutil
import tarfile
import time
import urllib.error
import urllib.request
from collections.abc import Callable
from concurrent.futures import ThreadPoolExecutor, as_completed
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any
from urllib.parse import urljoin

import httpx
import zstandard as zstd

from .utils import (
    human_bytes,
    iso_z,
    read_json,
    setup_logging,
    utc_now,
    write_json,
)

log = logging.getLogger("melodybrain.fetch")

DATA_ROOT = "https://data.metabrainz.org/pub/musicbrainz"
LISTENBRAINZ_FULL = f"{DATA_ROOT}/listenbrainz/fullexport/"
CANONICAL_ROOT = f"{DATA_ROOT}/canonical_data/"
FULLEXPORT_ROOT = f"{DATA_ROOT}/data/fullexport/"
JSON_DUMPS_ROOT = f"{DATA_ROOT}/data/json-dumps/"

HREF_RE = re.compile(r'href="([^"]+)"')
DATE_DIR_RE = re.compile(r"(\d{8}-\d{6})")
USER_AGENT = "MelodyBrainTrainer/0.1 (+https://github.com/warreth/MelodyBrain)"


class FetchError(RuntimeError):
    pass


@dataclass
class DumpSources:
    listenbrainz_dump: str
    listenbrainz_spark_url: str
    listenbrainz_spark_size: int | None
    canonical_dump: str
    canonical_url: str
    canonical_size: int | None
    musicbrainz_dump: str
    musicbrainz_core_url: str
    musicbrainz_derived_url: str
    musicbrainz_core_size: int | None
    musicbrainz_derived_size: int | None
    json_dump: str
    recording_json_url: str
    recording_json_size: int | None
    resolved_at: str
    notes: list[str] = field(default_factory=list)

    def to_json(self) -> dict[str, Any]:
        return {
            "listenbrainz_dump": self.listenbrainz_dump,
            "listenbrainz_spark_url": self.listenbrainz_spark_url,
            "listenbrainz_spark_size": self.listenbrainz_spark_size,
            "canonical_dump": self.canonical_dump,
            "canonical_url": self.canonical_url,
            "canonical_size": self.canonical_size,
            "musicbrainz_dump": self.musicbrainz_dump,
            "musicbrainz_core_url": self.musicbrainz_core_url,
            "musicbrainz_derived_url": self.musicbrainz_derived_url,
            "musicbrainz_core_size": self.musicbrainz_core_size,
            "musicbrainz_derived_size": self.musicbrainz_derived_size,
            "json_dump": self.json_dump,
            "recording_json_url": self.recording_json_url,
            "recording_json_size": self.recording_json_size,
            "resolved_at": self.resolved_at,
            "notes": self.notes,
        }


def _client() -> httpx.Client:
    return httpx.Client(
        headers={"User-Agent": USER_AGENT},
        follow_redirects=True,
        timeout=httpx.Timeout(60.0, connect=20.0),
    )


def _get_text(client: httpx.Client, url: str, attempts: int = 4) -> str:
    last: Exception | None = None
    for attempt in range(1, attempts + 1):
        try:
            response = client.get(url)
            response.raise_for_status()
            return response.text
        except (httpx.HTTPError, httpx.StreamError) as exc:  # pragma: no cover - network
            last = exc
            log.warning("GET %s failed (%s/%s): %s", url, attempt, attempts, exc)
            time.sleep(min(2**attempt, 20))
    raise FetchError(f"Could not fetch {url}: {last}")


def _list_dir(client: httpx.Client, url: str) -> list[tuple[str, str]]:
    html = _get_text(client, url)
    entries: list[tuple[str, str]] = []
    for href in HREF_RE.findall(html):
        if href.startswith(("../", "/", "?")) or href.startswith("http"):
            continue
        entries.append((href.rstrip("/"), urljoin(url, href)))
    return entries


def _latest_named(entries: list[tuple[str, str]], prefix: str) -> tuple[str, str]:
    matches = [
        (name, href)
        for name, href in entries
        if name.startswith(prefix) and re.search(r"\d{8}-\d{6}", name)
    ]
    if not matches:
        raise FetchError(f"No entries starting with {prefix!r} available")
    matches.sort(key=lambda item: DATE_DIR_RE.search(item[0]).group(1))  # type: ignore[union-attr]
    return matches[-1]


def _content_length(client: httpx.Client, url: str) -> int | None:
    try:
        response = client.head(url)
        response.raise_for_status()
        length = response.headers.get("content-length")
        return int(length) if length and length.isdigit() else None
    except httpx.HTTPError:
        return None


def _pick_file(entries: list[tuple[str, str]], pattern: str) -> tuple[str, str] | None:
    regex = re.compile(pattern)
    for name, href in entries:
        if regex.fullmatch(name):
            return name, href
    return None


def resolve_sources(client: httpx.Client | None = None) -> DumpSources:
    """Discover the newest ListenBrainz Spark and MusicBrainz dumps."""
    own_client = client is None
    client = client or _client()
    notes: list[str] = []
    try:
        lb_entries = _list_dir(client, LISTENBRAINZ_FULL)
        lb_dirs = [
            (name, href)
            for name, href in lb_entries
            if name.startswith("listenbrainz-dump-") and name.endswith("-full")
        ]
        lb_dirs.sort(key=lambda item: DATE_DIR_RE.search(item[0]).group(1))  # type: ignore[union-attr]

        spark: tuple[str, str, str] | None = None
        lb_dump_name = ""
        for name, href in reversed(lb_dirs):
            files = _list_dir(client, href if href.endswith("/") else href + "/")
            match = _pick_file(files, r"listenbrainz-spark-dump-.*\.tar(?:\.zst)?")
            if match:
                spark = (name, match[1], match[1].rsplit("/", 1)[-1])
                lb_dump_name = name
                break
            notes.append(f"{name} has no spark tar; trying an older dump")
        if not spark:
            raise FetchError("No ListenBrainz Spark dump found in recent full exports")

        canon_entries = _list_dir(client, CANONICAL_ROOT)
        canon_name, canon_href = _latest_named(canon_entries, "musicbrainz-canonical-dump-")
        canon_files = _list_dir(client, canon_href if canon_href.endswith("/") else canon_href + "/")
        canon_file = _pick_file(canon_files, r"musicbrainz-canonical-dump-.*\.tar\.zst")
        if not canon_file:
            raise FetchError(f"No canonical tar.zst in {canon_href}")

        latest = _get_text(client, f"{FULLEXPORT_ROOT}LATEST").strip()
        if not DATE_DIR_RE.fullmatch(latest):
            raise FetchError(f"Unexpected fullexport LATEST value: {latest!r}")
        mb_base = f"{FULLEXPORT_ROOT}{latest}/"
        mb_files = _list_dir(client, mb_base)
        core = _pick_file(mb_files, r"mbdump\.tar\.bz2")
        derived = _pick_file(mb_files, r"mbdump-derived\.tar\.bz2")
        if not core or not derived:
            raise FetchError("MusicBrainz core or derived dump missing from fullexport")

        json_latest = _get_text(client, f"{JSON_DUMPS_ROOT}LATEST").strip()
        if not DATE_DIR_RE.fullmatch(json_latest):
            raise FetchError(f"Unexpected json-dumps LATEST value: {json_latest!r}")
        json_base = f"{JSON_DUMPS_ROOT}{json_latest}/"
        json_files = _list_dir(client, json_base)
        recording = _pick_file(json_files, r"recording\.tar\.xz")
        if not recording:
            raise FetchError("recording.tar.xz missing from json dumps")

        sources = DumpSources(
            listenbrainz_dump=lb_dump_name,
            listenbrainz_spark_url=spark[1],
            listenbrainz_spark_size=_content_length(client, spark[1]),
            canonical_dump=canon_name,
            canonical_url=canon_file[1],
            canonical_size=_content_length(client, canon_file[1]),
            musicbrainz_dump=latest,
            musicbrainz_core_url=core[1],
            musicbrainz_derived_url=derived[1],
            musicbrainz_core_size=_content_length(client, core[1]),
            musicbrainz_derived_size=_content_length(client, derived[1]),
            json_dump=json_latest,
            recording_json_url=recording[1],
            recording_json_size=_content_length(client, recording[1]),
            resolved_at=iso_z(utc_now()),
            notes=notes,
        )
        return sources
    finally:
        if own_client:
            client.close()


def _open_url(url: str, byte_range: tuple[int, int] | None = None) -> Any:
    request = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
    if byte_range:
        request.add_header("Range", f"bytes={byte_range[0]}-{byte_range[1]}")
    return urllib.request.urlopen(request, timeout=120)


class _NonSeekableReader(io.RawIOBase):
    """Minimal file-like shim for tarfile stream mode over HTTP/zstd objects."""

    def __init__(self, handle):
        self.handle = handle

    def readable(self) -> bool:
        return True

    def seekable(self) -> bool:
        return False

    def readinto(self, buffer) -> int:
        chunk = self.handle.read(len(buffer))
        if not chunk:
            return 0
        buffer[: len(chunk)] = chunk
        return len(chunk)

    def close(self) -> None:
        try:
            self.handle.close()
        finally:
            super().close()


def _tar_stream(url: str, compression: str, byte_range: tuple[int, int] | None = None):
    response = _open_url(url, byte_range)
    stream: Any = _NonSeekableReader(response)
    if compression == "zst":
        stream = _NonSeekableReader(zstd.ZstdDecompressor().stream_reader(response))
    mode = f"r|{compression}" if compression in {"gz", "bz2", "xz"} else "r|"
    return tarfile.open(fileobj=stream, mode=mode), response


def _compression_for(name: str) -> str:
    if name.endswith(".tar.zst"):
        return "zst"
    if name.endswith(".tar.xz"):
        return "xz"
    if name.endswith(".tar.bz2"):
        return "bz2"
    if name.endswith(".tar.gz"):
        return "gz"
    return ""


def extract_spark_shards(
    url: str,
    out_dir: Path,
    *,
    max_shards: int = 0,
    range_bytes: int = 0,
    progress_every: int = 100,
) -> dict[str, Any]:
    """Extract parquet shards from the Spark tar.

    The tar is uncompressed in current releases. In dev mode we ask the server
    for a byte range and stop as soon as enough shards are available. In
    production max_shards=0 walks the full tar as a stream without ever storing
    the tar itself.
    """
    out_dir.mkdir(parents=True, exist_ok=True)
    compression = _compression_for(url)
    byte_range = (0, range_bytes - 1) if range_bytes > 0 else None
    meta_path = out_dir / "_spark_meta.json"
    existing = sorted(out_dir.glob("*.parquet"))
    if (
        byte_range is None
        and max_shards
        and len(existing) >= max_shards
        and meta_path.exists()
        and read_json(meta_path).get("url") == url
    ):
        log.info("spark: reusing %s cached shards", len(existing))
        return read_json(meta_path)
    for stale in out_dir.glob("*.parquet"):
        stale.unlink()
    started = time.time()
    extracted = 0
    rows_bytes = 0
    archive = None
    response = None
    try:
        archive, response = _tar_stream(url, compression, byte_range)
        for member in archive:
            if not member.isfile() or not member.name.endswith(".parquet"):
                continue
            target = out_dir / Path(member.name).name
            if target.exists() and target.stat().st_size == member.size:
                extracted += 1
            else:
                source = archive.extractfile(member)
                if source is None:
                    continue
                with target.open("wb") as handle:
                    shutil.copyfileobj(source, handle, length=1024 * 1024)
                extracted += 1
                rows_bytes += member.size
            if extracted % progress_every == 0:
                log.info(
                    "spark: %s shards, %s extracted (%.1fs)",
                    extracted,
                    human_bytes(rows_bytes),
                    time.time() - started,
                )
            if max_shards and extracted >= max_shards:
                break
    except (tarfile.ReadError, EOFError, zstd.ZstdError, urllib.error.URLError) as exc:
        if max_shards:
            log.info("spark sample stopped at end of byte range: %s", type(exc).__name__)
        else:
            raise
    finally:
        if archive is not None:
            archive.close()
        if response is not None:
            response.close()

    shards = sorted(path.name for path in out_dir.glob("*.parquet"))
    for name in list(shards):
        path = out_dir / name
        with path.open("rb") as handle:
            handle.seek(max(0, path.stat().st_size - 4))
            magic = handle.read(4)
        if magic != b"PAR1" or path.stat().st_size < 12:
            log.warning("spark: dropping truncated shard %s", name)
            path.unlink()
            shards.remove(name)
    meta = {
        "url": url,
        "shards": len(shards),
        "bytes_extracted": sum((out_dir / name).stat().st_size for name in shards),
        "range_bytes": range_bytes,
        "max_shards": max_shards,
        "seconds": round(time.time() - started, 2),
        "downloaded_at": iso_z(utc_now()),
    }
    write_json(out_dir / "_spark_meta.json", meta)
    return meta


def _range_get(client: httpx.Client, url: str, start: int, end: int) -> bytes:
    """Read one HTTP byte range. The MetaBrainz host supports range requests."""
    response = client.get(url, headers={"Range": f"bytes={start}-{end}"})
    if response.status_code != 206:
        raise FetchError(
            f"range request failed for {url} at {start}-{end}: HTTP {response.status_code}"
        )
    return response.content


def _tar_name(block: bytes) -> tuple[str, int, bytes]:
    name = block[0:100].split(b"\0", 1)[0].decode("utf-8", "replace")
    prefix = block[345:500].split(b"\0", 1)[0].decode("utf-8", "replace")
    full = f"{prefix}/{name}" if prefix else name
    try:
        size = int(block[124:136].split(b"\0", 1)[0].strip() or b"0", 8)
    except ValueError:
        size = 0
    return full, size, block[156:157]


def build_spark_index(
    url: str,
    total_size: int,
    index_path: Path,
    *,
    progress_every: int = 100,
    commit: Callable[[], None] | None = None,
) -> dict[str, Any]:
    """Build a resumable index of tar member offsets without downloading data.

    A tar header is 512 bytes and the next header starts after the file data.
    Reading only the headers makes it possible to resume a large ListenBrainz
    download by HTTP range, one shard at a time.
    """
    if index_path.exists():
        existing = read_json(index_path)
        if (
            existing.get("url") == url
            and existing.get("total_size") == total_size
            and existing.get("complete")
        ):
            log.info("spark index: reusing %s shards", existing.get("parquet_shards"))
            return existing
    partial_path = index_path.with_name(index_path.name + ".partial.json")
    start_offset = 0
    entries: list[dict[str, Any]] = []
    members = 0
    if partial_path.exists():
        partial = read_json(partial_path)
        if partial.get("url") == url and partial.get("total_size") == total_size:
            start_offset = int(partial.get("next_offset", 0))
            entries = list(partial.get("entries", []))
            members = int(partial.get("members", 0))
            log.info(
                "spark index: resuming at byte %s with %s shards",
                f"{start_offset:,}",
                len(entries),
            )
    started = time.time()
    offset = start_offset
    pending_name = ""
    client = httpx.Client(
        headers={"User-Agent": USER_AGENT},
        timeout=httpx.Timeout(60.0, connect=30.0),
        follow_redirects=True,
        limits=httpx.Limits(max_connections=4, max_keepalive_connections=4),
    )
    try:
        while offset < total_size:
            block = _range_get(client, url, offset, offset + 511)
            if len(block) < 512:
                break
            full_name, size, typeflag = _tar_name(block)
            if not full_name:
                break
            data_offset = offset + 512
            next_offset = data_offset + ((size + 511) // 512) * 512
            if typeflag == b"L":
                long_name = _range_get(client, url, data_offset, data_offset + size - 1)
                pending_name = long_name.rstrip(b"\0").decode("utf-8", "replace")
                offset = next_offset
                continue
            name = pending_name or full_name
            pending_name = ""
            members += 1
            if typeflag in (b"0", b"\0", b"7") and name.endswith(".parquet"):
                entries.append(
                    {
                        "name": Path(name).name,
                        "path": name,
                        "offset": data_offset,
                        "size": size,
                    }
                )
            offset = next_offset
            if members % progress_every == 0:
                write_json(
                    partial_path,
                    {
                        "url": url,
                        "total_size": total_size,
                        "next_offset": offset,
                        "members": members,
                        "entries": entries,
                    },
                )
                if commit is not None:
                    commit()
                log.info(
                    "spark index: %s members, %s shards, %s / %s",
                    f"{members:,}",
                    f"{len(entries):,}",
                    human_bytes(offset),
                    human_bytes(total_size),
                )
    finally:
        client.close()
    index = {
        "url": url,
        "total_size": total_size,
        "complete": True,
        "members": members,
        "parquet_shards": len(entries),
        "parquet_bytes": sum(int(entry["size"]) for entry in entries),
        "entries": entries,
        "seconds": round(time.time() - started, 2),
        "built_at": iso_z(utc_now()),
    }
    write_json(index_path, index)
    if partial_path.exists():
        partial_path.unlink()
    if commit is not None:
        commit()
    log.info(
        "spark index complete: %s shards, %s",
        f"{len(entries):,}",
        human_bytes(index["parquet_bytes"]),
    )
    return index


def _download_index_shard(
    url: str,
    entry: dict[str, Any],
    target_dir: Path,
) -> dict[str, Any]:
    target = target_dir / entry["name"]
    expected = int(entry["size"])
    if target.exists() and target.stat().st_size == expected:
        return {"name": target.name, "status": "skipped", "bytes": 0}
    part = target.with_name(target.name + ".part")
    last_error = ""
    for attempt in range(1, 9):
        existing = part.stat().st_size if part.exists() else 0
        if existing > expected:
            part.unlink()
            existing = 0
        start = int(entry["offset"]) + existing
        end = int(entry["offset"]) + expected - 1
        try:
            with httpx.stream(
                "GET",
                url,
                headers={"Range": f"bytes={start}-{end}", "User-Agent": USER_AGENT},
                timeout=httpx.Timeout(120.0, connect=30.0),
                follow_redirects=True,
            ) as response:
                if response.status_code in {429, 500, 502, 503, 504}:
                    last_error = f"HTTP {response.status_code}"
                elif response.status_code != 206:
                    raise FetchError(
                        f"shard {entry['name']} range failed: HTTP {response.status_code}"
                    )
                else:
                    mode = "ab" if existing else "wb"
                    with part.open(mode) as handle:
                        for chunk in response.iter_bytes(8 * 1024 * 1024):
                            handle.write(chunk)
                    break
        except (httpx.HTTPError, OSError) as exc:
            last_error = f"{type(exc).__name__}: {exc}"
        if attempt < 8:
            time.sleep(min(2 * attempt, 30))
    else:
        raise FetchError(f"shard {entry['name']} failed after retries: {last_error}")
    if part.stat().st_size != expected:
        raise FetchError(
            f"shard {entry['name']} incomplete: {part.stat().st_size} != {expected}"
        )
    with part.open("rb") as handle:
        handle.seek(max(0, expected - 4))
        if handle.read(4) != b"PAR1":
            part.unlink()
            raise FetchError(f"shard {entry['name']} is not a complete parquet file")
    part.replace(target)
    return {"name": target.name, "status": "downloaded", "bytes": expected}


def download_spark_index(
    index_path: Path,
    out_dir: Path,
    *,
    max_shards: int = 0,
    workers: int = 8,
    commit_every: int = 20,
    commit: Callable[[], None] | None = None,
) -> dict[str, Any]:
    """Download parquet shards named by build_spark_index, skipping complete files."""
    index = read_json(index_path)
    if not index.get("complete"):
        raise FetchError("spark index is not complete")
    entries = list(index["entries"])
    if max_shards:
        entries = entries[:max_shards]
    out_dir.mkdir(parents=True, exist_ok=True)
    started = time.time()
    skipped = 0
    downloaded = 0
    downloaded_bytes = 0
    failed: list[str] = []
    with ThreadPoolExecutor(max_workers=max(1, workers)) as pool:
        futures = {
            pool.submit(_download_index_shard, index["url"], entry, out_dir): entry
            for entry in entries
        }
        for number, future in enumerate(as_completed(futures), start=1):
            entry = futures[future]
            try:
                result = future.result()
            except Exception as exc:
                failed.append(f"{entry['name']}: {exc}")
                log.warning("spark shard %s failed: %s", entry["name"], exc)
            else:
                if result["status"] == "skipped":
                    skipped += 1
                else:
                    downloaded += 1
                    downloaded_bytes += int(result["bytes"])
            if number % commit_every == 0:
                if commit is not None:
                    commit()
                log.info(
                    "spark download: %s / %s shards, %s new, %s skipped",
                    number,
                    len(entries),
                    downloaded,
                    skipped,
                )
    if commit is not None:
        commit()
    if failed:
        raise FetchError(
            f"{len(failed)} spark shards failed; rerun to resume: {failed[:3]}"
        )
    shards = sorted(out_dir.glob("*.parquet"))
    report = {
        "url": index["url"],
        "shards": len(shards),
        "bytes_extracted": sum(path.stat().st_size for path in shards),
        "indexed_shards": len(entries),
        "downloaded_shards": downloaded,
        "skipped_shards": skipped,
        "bytes_downloaded": downloaded_bytes,
        "max_shards": max_shards,
        "seconds": round(time.time() - started, 2),
        "downloaded_at": iso_z(utc_now()),
    }
    write_json(out_dir / "_spark_meta.json", report)
    return report



def _parse_csv_line(raw_line: bytes) -> list[str]:
    text = raw_line.decode("utf-8", errors="replace").rstrip("\r")
    try:
        return next(csv.reader([text]))
    except (csv.Error, StopIteration):
        return []


def _write_csv_line(writer: csv.writer, raw_line: bytes, counter: dict[str, int]) -> None:
    row = _parse_csv_line(raw_line)
    if row:
        writer.writerow(row)


def extract_canonical_csv(
    url: str,
    out_file: Path,
    *,
    max_rows: int = 0,
    max_decompressed_bytes: int = 0,
    local_path: Path | None = None,
) -> dict[str, Any]:
    """Stream the canonical CSV out of its tar.zst.

    In dev mode only the header plus max_rows rows are kept. The zstd frame is
    read sequentially and abandoned after the limit, so the download stays
    small even though the remote file is ~2 GB compressed.
    """
    out_file.parent.mkdir(parents=True, exist_ok=True)
    started = time.time()
    compressed_read = 0
    decompressed_read = 0
    rows_written = 0
    header_written = False
    should_stop = False

    counter = {"compressed": 0}
    local_handle = None
    if local_path is not None:
        local_handle = local_path.open("rb")
        source_handle = _NonSeekableReader(local_handle)
        reader = _NonSeekableReader(
            zstd.ZstdDecompressor().stream_reader(
                source_handle, read_across_frames=False
            )
        )
        response = None
    else:
        response = _open_url(url)

        class CountingReader(io.RawIOBase):
            def __init__(self, handle):
                self.handle = handle

            def readable(self) -> bool:
                return True

            def seekable(self) -> bool:
                return False

            def readinto(self, buffer) -> int:
                chunk = self.handle.read(len(buffer))
                if not chunk:
                    return 0
                buffer[: len(chunk)] = chunk
                counter["compressed"] += len(chunk)
                return len(chunk)

        reader = _NonSeekableReader(
            zstd.ZstdDecompressor().stream_reader(
                CountingReader(response), read_across_frames=False
            )
        )
    try:
        with tarfile.open(fileobj=reader, mode="r|") as archive:
            for member in archive:
                if not member.isfile() or not member.name.endswith(".csv"):
                    continue
                source = archive.extractfile(member)
                if source is None:
                    continue
                if max_rows == 0 and max_decompressed_bytes == 0:
                    # Full production extraction does not need a Python CSV
                    # parse. Copy the member as bytes and let DuckDB read it.
                    with out_file.open("wb") as handle:
                        shutil.copyfileobj(source, handle, length=8 * 1024 * 1024)
                    rows_written = -1
                    break
                with out_file.open("w", encoding="utf-8", newline="") as handle:
                    writer = csv.writer(handle)
                    pending = b""
                    stop = False
                    while not stop:
                        chunk = source.read(1024 * 1024)
                        if not chunk:
                            if pending:
                                _write_csv_line(writer, pending, counter)
                                header_written = True
                                rows_written += 1
                            break
                        pending += chunk
                        decompressed_read += len(chunk)
                        lines = pending.split(b"\n")
                        pending = lines.pop()
                        for raw_line in lines:
                            if not raw_line.strip():
                                continue
                            row = _parse_csv_line(raw_line)
                            if not row:
                                continue
                            if not header_written:
                                writer.writerow(row)
                                header_written = True
                                continue
                            writer.writerow(row)
                            rows_written += 1
                            if max_rows and rows_written >= max_rows:
                                should_stop = True
                                stop = True
                                break
                            if (
                                max_decompressed_bytes
                                and decompressed_read >= max_decompressed_bytes
                            ):
                                should_stop = True
                                stop = True
                                break
                if should_stop:
                    break
    except (tarfile.ReadError, EOFError, zstd.ZstdError, urllib.error.URLError) as exc:
        if not header_written:
            raise
        log.info("canonical sample stopped early: %s", type(exc).__name__)
    finally:
        if response is not None:
            response.close()
        if local_handle is not None:
            local_handle.close()

    compressed_read = counter["compressed"]
    meta = {
        "url": url,
        "rows": rows_written,
        "bytes_compressed_read": compressed_read,
        "bytes_decompressed": out_file.stat().st_size if out_file.exists() else 0,
        "seconds": round(time.time() - started, 2),
        "downloaded_at": iso_z(utc_now()),
    }
    write_json(out_file.with_suffix(".meta.json"), meta)
    return meta


def extract_recording_json(
    url: str,
    out_file: Path,
    *,
    local_path: Path | None = None,
    max_bytes: int = 0,
) -> dict[str, Any]:
    """Download the small recording JSON dump and extract its JSONL member.

    ``max_bytes`` keeps the smoke sample bounded. A truncated final JSON line
    is ignored by the metadata reader.
    """
    out_file.parent.mkdir(parents=True, exist_ok=True)
    started = time.time()
    if local_path is not None:
        archive = tarfile.open(local_path, mode="r:xz")
        response = None
    else:
        archive, response = _tar_stream(url, "xz")
    extracted = False
    try:
        for member in archive:
            if member.name != "mbdump/recording":
                continue
            source = archive.extractfile(member)
            if source is None:
                continue
            with out_file.open("wb") as handle:
                remaining = max_bytes
                while True:
                    size = 4 * 1024 * 1024
                    if remaining:
                        size = min(size, remaining)
                    chunk = source.read(size)
                    if not chunk:
                        break
                    handle.write(chunk)
                    if remaining:
                        remaining -= len(chunk)
                        if remaining <= 0:
                            break
            extracted = True
            break
    finally:
        archive.close()
        if response is not None:
            response.close()
    if not extracted:
        raise FetchError("mbdump/recording not found in recording JSON dump")
    return {
        "url": url,
        "bytes": out_file.stat().st_size,
        "seconds": round(time.time() - started, 2),
        "downloaded_at": iso_z(utc_now()),
    }


def download_file(url: str, target: Path, *, expected_size: int | None = None) -> dict[str, Any]:
    """Download with HTTP range resume and skip when a complete file exists."""
    target.parent.mkdir(parents=True, exist_ok=True)
    if target.exists() and (expected_size is None or target.stat().st_size == expected_size):
        return {"path": str(target), "bytes": target.stat().st_size, "skipped": True}

    started = time.time()
    existing = target.stat().st_size if target.exists() else 0
    request = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
    if existing:
        request.add_header("Range", f"bytes={existing}-")
    with urllib.request.urlopen(request, timeout=120) as response, target.open("ab") as handle:
        total = expected_size or 0
        written = existing
        last_log = time.time()
        while chunk := response.read(8 * 1024 * 1024):
            handle.write(chunk)
            written += len(chunk)
            if time.time() - last_log > 20:
                pct = f"{written / total * 100:5.1f}%" if total else human_bytes(written)
                log.info("download %s: %s", target.name, pct)
                last_log = time.time()
    return {
        "path": str(target),
        "bytes": target.stat().st_size,
        "seconds": round(time.time() - started, 2),
        "skipped": False,
    }


def fetch_dev(
    sources: DumpSources,
    out_dir: Path,
    *,
    spark_shards: int,
    canonical_rows: int,
    spark_range_bytes: int,
    recording_max_bytes: int = 0,
) -> dict[str, Any]:
    out_dir.mkdir(parents=True, exist_ok=True)
    report: dict[str, Any] = {"sources": sources.to_json(), "mode": "dev"}

    log.info("dev: fetching %s Spark parquet shards", spark_shards)
    report["spark"] = extract_spark_shards(
        sources.listenbrainz_spark_url,
        out_dir / "spark",
        max_shards=spark_shards,
        range_bytes=spark_range_bytes,
    )

    log.info("dev: sampling first %s canonical CSV rows", canonical_rows)
    report["canonical"] = extract_canonical_csv(
        sources.canonical_url,
        out_dir / "mb" / "canonical_sample.csv",
        max_rows=canonical_rows,
    )

    log.info("dev: fetching recording JSON metadata")
    report["recording_json"] = extract_recording_json(
        sources.recording_json_url,
        out_dir / "mb" / "recording.jsonl",
        max_bytes=recording_max_bytes,
    )
    report["finished_at"] = iso_z(utc_now())
    write_json(out_dir / "fetch_report.json", report)
    return report


def fetch_smoke(
    sources: DumpSources,
    out_dir: Path,
    *,
    spark_shards: int = 3,
    spark_range_mb: int = 256,
    canonical_rows: int = 20_000,
    recording_max_bytes: int = 50 * 1024 * 1024,
) -> dict[str, Any]:
    """Small real-data sample for a cheap end-to-end Modal smoke test."""
    report = fetch_dev(
        sources,
        out_dir,
        spark_shards=spark_shards,
        canonical_rows=canonical_rows,
        spark_range_bytes=spark_range_mb * 1024 * 1024,
        recording_max_bytes=recording_max_bytes,
    )
    report["mode"] = "smoke"
    write_json(out_dir / "fetch_report.json", report)
    return report


def fetch_full(
    sources: DumpSources,
    out_dir: Path,
    *,
    max_spark_shards: int = 0,
    with_years: bool = True,
    workers: int = 8,
    commit: Callable[[], None] | None = None,
    commit_every: int = 20,
) -> dict[str, Any]:
    """Production fetch with a resumable tar index and per-file skip checks."""
    out_dir.mkdir(parents=True, exist_ok=True)
    report: dict[str, Any] = {
        "sources": sources.to_json(),
        "mode": "full",
        "started_at": iso_z(utc_now()),
    }
    spark_dir = out_dir / "spark"
    spark_dir.mkdir(parents=True, exist_ok=True)
    index_path = spark_dir / "_spark_index.json"
    index = build_spark_index(
        sources.listenbrainz_spark_url,
        sources.listenbrainz_spark_size or 0,
        index_path,
        commit=commit,
    )
    path_years = sorted(
        {
            match.group(0)
            for entry in index.get("entries", [])
            for match in re.finditer(r"20\d{2}", entry.get("path", ""))
        }
    )
    structure = {
        "dump": sources.listenbrainz_dump,
        "url": sources.listenbrainz_spark_url,
        "total_bytes": sources.listenbrainz_spark_size,
        "members": index.get("members"),
        "parquet_shards": index.get("parquet_shards"),
        "parquet_bytes": index.get("parquet_bytes"),
        "path_years": path_years,
        "indexed_at": index.get("built_at"),
    }
    write_json(out_dir / "dump_structure.json", structure)
    report["structure"] = structure
    log.info(
        "full: %s parquet shards, %s, path years %s",
        f"{index.get('parquet_shards', 0):,}",
        human_bytes(index.get("parquet_bytes", 0)),
        path_years or "none",
    )
    report["spark"] = download_spark_index(
        index_path,
        spark_dir,
        max_shards=max_spark_shards,
        workers=workers,
        commit_every=commit_every,
        commit=commit,
    )

    mb_dir = out_dir / "mb"
    mb_dir.mkdir(parents=True, exist_ok=True)
    canonical_tar = mb_dir / "canonical.tar.zst"
    report["canonical_download"] = download_file(
        sources.canonical_url, canonical_tar, expected_size=sources.canonical_size
    )
    if commit is not None:
        commit()
    canonical_csv = mb_dir / "canonical.csv"
    canonical_marker = mb_dir / "canonical.complete"
    if canonical_csv.exists() and canonical_marker.exists():
        report["canonical"] = {"reused": True, "bytes": canonical_csv.stat().st_size}
    else:
        log.info("full: extracting canonical CSV")
        temporary = mb_dir / "canonical.csv.tmp"
        temporary.unlink(missing_ok=True)
        report["canonical"] = extract_canonical_csv(
            sources.canonical_url,
            temporary,
            local_path=canonical_tar,
        )
        temporary.replace(canonical_csv)
        canonical_marker.write_text(iso_z(utc_now()), encoding="utf-8")
        if commit is not None:
            commit()

    recording_tar = mb_dir / "recording.tar.xz"
    report["recording_download"] = download_file(
        sources.recording_json_url,
        recording_tar,
        expected_size=sources.recording_json_size,
    )
    if commit is not None:
        commit()
    recording_json = mb_dir / "recording.jsonl"
    recording_marker = mb_dir / "recording.complete"
    if recording_json.exists() and recording_marker.exists():
        report["recording_json"] = {"reused": True, "bytes": recording_json.stat().st_size}
    else:
        log.info("full: extracting recording JSON")
        temporary = mb_dir / "recording.jsonl.tmp"
        temporary.unlink(missing_ok=True)
        report["recording_json"] = extract_recording_json(
            sources.recording_json_url,
            temporary,
            local_path=recording_tar,
        )
        temporary.replace(recording_json)
        recording_marker.write_text(iso_z(utc_now()), encoding="utf-8")
        if commit is not None:
            commit()

    if with_years:
        log.info("full: downloading MusicBrainz core + derived dumps for release years")
        report["core"] = download_file(
            sources.musicbrainz_core_url,
            mb_dir / "mbdump.tar.bz2",
            expected_size=sources.musicbrainz_core_size,
        )
        if commit is not None:
            commit()
        report["derived"] = download_file(
            sources.musicbrainz_derived_url,
            mb_dir / "mbdump-derived.tar.bz2",
            expected_size=sources.musicbrainz_derived_size,
        )
        if commit is not None:
            commit()

    report["finished_at"] = iso_z(utc_now())
    write_json(out_dir / "fetch_report.json", report)
    if commit is not None:
        commit()
    return report


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", type=Path, default=Path("build/dev/raw"))
    parser.add_argument("--dev", action="store_true", help="small bounded sample")
    parser.add_argument("--resolve-only", action="store_true", help="print discovered URLs")
    parser.add_argument("--spark-shards", type=int, default=40, help="dev shard count")
    parser.add_argument(
        "--max-spark-shards",
        type=int,
        default=0,
        help="full mode shard cap (0 = the whole tar)",
    )
    parser.add_argument("--canonical-rows", type=int, default=30_000, help="dev CSV rows")
    parser.add_argument(
        "--spark-range-mb",
        type=int,
        default=16,
        help="bytes requested from the remote Spark tar in dev mode",
    )
    parser.add_argument("--with-years", action="store_true", default=True)
    parser.add_argument("--no-years", action="store_false", dest="with_years")
    parser.add_argument("--log-level", default="INFO")
    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    setup_logging(args.log_level)
    client = _client()
    try:
        sources = resolve_sources(client)
    finally:
        client.close()

    if args.resolve_only:
        print(json.dumps(sources.to_json(), indent=2))
        return 0

    if args.dev:
        report = fetch_dev(
            sources,
            args.out,
            spark_shards=args.spark_shards,
            canonical_rows=args.canonical_rows,
            spark_range_bytes=args.spark_range_mb * 1024 * 1024,
        )
    else:
        report = fetch_full(
            sources,
            args.out,
            max_spark_shards=args.max_spark_shards,
            with_years=args.with_years,
        )
    print(json.dumps(report, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
