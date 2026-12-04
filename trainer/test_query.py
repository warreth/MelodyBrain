#!/usr/bin/env python3
"""Look up a track in an exported MelodyBrain bundle and print its neighbours.

Examples:
    uv run python test_query.py --bundle build/dev/export "One More Time" \\
        --artist "Daft Punk"
    uv run python test_query.py --bundle build/dev/export/melodybrain-lite.tar.zst \\
        --artist "Radiohead" --title "Creep" --top 10
    uv run python test_query.py --bundle build/dev/export --mbid <recording-mbid>
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Any

from src.query import Bundle


def _format_row(index: int, row: dict[str, Any]) -> str:
    tags = row.get("tags") or "-"
    year = row.get("release_year")
    year_text = f" ({year})" if year else ""
    return (
        f"{index:>2}. {row['score']:.4f}  {row['artist_name']} - {row['title']}"
        f"{year_text}  [tags: {tags}]"
    )


def _print_result(bundle: Bundle, seed: dict[str, Any] | None, method: str, fallback: dict[str, Any] | None, rows: list[dict[str, Any]]) -> None:
    if seed:
        print(f"Seed: {seed['artist_name']} - {seed['title']} (track_id={seed['track_id']}, via {method})")
        print(f"      mbid={seed.get('recording_mbid')} isrc={seed.get('isrc')} tags={seed.get('tags')}")
    elif fallback:
        artist = fallback["artist"]
        print(f"Artist fallback: {artist['name']} (artist_id={artist['artist_id']})")
    print()
    if not rows:
        print("No neighbours found.")
        return
    for position, row in enumerate(rows, start=1):
        print(_format_row(position, row))


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("query", nargs="?", help="free-text title or artist")
    parser.add_argument("--query", dest="query_opt", help="free-text title or artist (alias for the positional)")
    parser.add_argument("--bundle", "--model", dest="bundle", type=Path, default=Path("build/dev/export"))
    parser.add_argument("--artist")
    parser.add_argument("--title")
    parser.add_argument("--mbid")
    parser.add_argument("--isrc")
    parser.add_argument("--top", type=int, default=10)
    parser.add_argument("--max-per-artist", type=int, default=2)
    parser.add_argument("--json", action="store_true", help="print machine-readable JSON")
    args = parser.parse_args(argv)

    bundle = Bundle(args.bundle)
    try:
        seed, method, fallback = bundle.find_track(
            query=args.query_opt or args.query,
            artist=args.artist,
            title=args.title,
            mbid=args.mbid,
            isrc=args.isrc,
        )
        if seed is None and fallback is None:
            print("Could not resolve that track or artist in the bundle.", file=sys.stderr)
            return 2
        rows = bundle.recommend(
            seed,
            vector=fallback["vector"] if fallback else None,
            limit=args.top,
            max_per_artist=args.max_per_artist,
        )
        if args.json:
            print(
                json.dumps(
                    {
                        "seed": seed,
                        "resolution": method,
                        "artist_fallback": fallback["artist"] if fallback else None,
                        "neighbours": rows,
                    },
                    indent=2,
                    default=str,
                )
            )
        else:
            _print_result(bundle, seed, method, fallback, rows)
        return 0 if rows else 2
    finally:
        bundle.close()


if __name__ == "__main__":
    raise SystemExit(main())
