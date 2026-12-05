"""Shared helpers for the MelodyBrain trainer."""

from __future__ import annotations

import hashlib
import json
import logging
import os
import re
import unicodedata
from collections.abc import Iterable
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

LOG_FORMAT = "%(asctime)s %(levelname)-7s %(message)s"


def setup_logging(level: str = "INFO") -> None:
    logging.basicConfig(
        level=getattr(logging, level.upper(), logging.INFO),
        format=LOG_FORMAT,
        datefmt="%H:%M:%S",
    )


def utc_now() -> datetime:
    return datetime.now(UTC)


def iso_z(dt: datetime | None = None) -> str:
    value = (dt or utc_now()).astimezone(UTC).replace(microsecond=0)
    return value.isoformat().replace("+00:00", "Z")


def model_version(now: datetime | None = None) -> str:
    return (now or utc_now()).strftime("%Y.%m")


_BRACKET_RE = re.compile(r"[\(\[\{].*?[\)\]\}]", re.UNICODE)
_FEAT_RE = re.compile(r"\b(feat|featuring|ft)\b\.?\s+.*$", re.IGNORECASE)
_REMASTER_RE = re.compile(
    r"\s*[-\u2013\u2014]\s*(?:\d{4}\s+)?(?:digital(?:ly)?\s+)?remaster(?:ed)?(?:\s+\d{4})?\s*$",
    re.IGNORECASE,
)
_NOISE_WORDS = {
    "remaster",
    "remastered",
    "deluxe",
    "edition",
    "explicit",
    "mono",
    "stereo",
    "single",
    "album",
    "version",
}
_DASHES_RE = re.compile(r"[\u2010-\u2015\u2212]")
_APOSTROPHES_RE = re.compile(r"[\u2018\u2019\u02bc`´]")
_PUNCT_RE = re.compile(r"[^a-z0-9]+")


def strip_accents(value: str) -> str:
    normalized = unicodedata.normalize("NFKD", value)
    return "".join(ch for ch in normalized if not unicodedata.combining(ch))


def normalize_text(value: str | None) -> str:
    """Normalize a title or artist for matching and deduplication."""
    if not value:
        return ""
    text = strip_accents(str(value)).lower()
    text = _APOSTROPHES_RE.sub("'", text)
    text = _DASHES_RE.sub("-", text)
    text = _BRACKET_RE.sub(" ", text)
    text = _FEAT_RE.sub(" ", text)
    text = _REMASTER_RE.sub(" ", text)
    text = text.replace("&", " and ")
    text = _PUNCT_RE.sub(" ", text)
    tokens = [token for token in text.split() if token not in _NOISE_WORDS]
    return " ".join(tokens)


def norm_key(artist: str | None, title: str | None) -> str:
    return f"{normalize_text(artist)} {normalize_text(title)}".strip()


def edit_distance(left: str, right: str, max_distance: int = 2) -> int:
    """Bounded Levenshtein distance; returns max_distance + 1 when over budget."""
    if abs(len(left) - len(right)) > max_distance:
        return max_distance + 1
    previous = list(range(len(right) + 1))
    current = [0] * (len(right) + 1)
    for row, left_char in enumerate(left, start=1):
        current[0] = row
        row_minimum = current[0]
        for column, right_char in enumerate(right, start=1):
            cost = 0 if left_char == right_char else 1
            current[column] = min(
                previous[column] + 1,
                current[column - 1] + 1,
                previous[column - 1] + cost,
            )
            row_minimum = min(row_minimum, current[column])
        if row_minimum > max_distance:
            return max_distance + 1
        previous, current = current, previous
    return previous[len(right)]


_ARTIST_PAREN_FEAT_RE = re.compile(
    r"[\(\[\{][^\)\]\}]*\b(?:feat|ft|featuring|with|remix|prod)\b[^\)\]\}]*[\)\]\}]",
    re.IGNORECASE,
)
_ARTIST_FEAT_RE = re.compile(
    r"(?<=\S)\s+\b(?:feat|ft|featuring|with)\b\.?\s+.*$",
    re.IGNORECASE,
)
# Names where the separator is part of the act, not a list of collaborators.
_MULTI_ARTIST_NAMES = {
    "above and beyond",
    "blood sweat and tears",
    "bob marley and the wailers",
    "chase and status",
    "crosby stills and nash",
    "earth wind and fire",
    "echo and the bunnymen",
    "florence and the machine",
    "hall and oates",
    "hootie and the blowfish",
    "kc and the sunshine band",
    "marky mark and the funky bunch",
    "mumford and sons",
    "simon and garfunkel",
    "sly and the family stone",
    "tears for fears",
    "the mamas and the papas",
    "tyler the creator",
}


def primary_artist_key(value: str | None) -> str:
    """Return the normalized lead artist for diversity checks.

    Explicit featuring and with credits are removed. Comma, ampersand and the
    collaboration x separator collapse to the first act, while known band names
    that contain those separators are kept whole.
    """
    if not value:
        return ""
    text = _ARTIST_PAREN_FEAT_RE.sub(" ", str(value))
    text = _ARTIST_FEAT_RE.sub(" ", text)
    normalized = normalize_text(text)
    if normalized in _MULTI_ARTIST_NAMES:
        return normalized
    if "," in text:
        text = text.split(",", 1)[0]
    elif re.search(r"\s+&\s+", text):
        text = re.split(r"\s+&\s+", text, maxsplit=1)[0]
    elif re.search(r"\s+[xX]\s+", text):
        text = re.split(r"\s+[xX]\s+", text, maxsplit=1)[0]
    return normalize_text(text)


def parse_year(value: Any) -> int | None:
    if value is None:
        return None
    if isinstance(value, (int, float)) and not isinstance(value, bool):
        year = int(value)
        return year if 1900 <= year <= 2100 else None
    match = re.search(r"(18|19|20|21)\d{2}", str(value))
    if not match:
        return None
    year = int(match.group(0))
    return year if 1900 <= year <= 2100 else None


def decade_bucket(year: int | None) -> str:
    if not year:
        return "era_unknown"
    return f"era_{(year // 10) * 10}s"


def split_tags(value: str | Iterable[str] | None, limit: int = 5) -> list[str]:
    if value is None:
        return []
    if isinstance(value, str):
        items = value.split(",")
    else:
        items = list(value)
    cleaned: list[str] = []
    seen: set[str] = set()
    for item in items:
        tag = normalize_text(str(item))
        if not tag or tag in seen:
            continue
        seen.add(tag)
        cleaned.append(tag)
        if len(cleaned) >= limit:
            break
    return cleaned


def tags_to_str(tags: Iterable[str] | None) -> str:
    return ",".join(split_tags(tags))


def sha256_file(path: Path, chunk_size: int = 8 * 1024 * 1024) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        while chunk := handle.read(chunk_size):
            digest.update(chunk)
    return digest.hexdigest()


def write_json(path: Path, payload: dict[str, Any]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(payload, indent=2, sort_keys=False) + "\n", encoding="utf-8")


def read_json(path: Path) -> dict[str, Any]:
    return json.loads(path.read_text(encoding="utf-8"))


def human_bytes(value: int | float) -> str:
    size = float(value)
    for unit in ("B", "KiB", "MiB", "GiB", "TiB"):
        if size < 1024 or unit == "TiB":
            return f"{size:.1f} {unit}"
        size /= 1024
    return f"{size:.1f} TiB"


def env_flag(name: str, default: bool = False) -> bool:
    raw = os.getenv(name)
    if raw is None:
        return default
    return raw.strip().lower() in {"1", "true", "yes", "on"}


def cpu_count(default: int = 4) -> int:
    try:
        return max(1, len(os.sched_getaffinity(0)))
    except (AttributeError, OSError):
        return max(1, os.cpu_count() or default)
