"""Pre-publication sanity check on fixed anchor tracks.

The check is intentionally strict: a model that cannot retrieve ten distinct
artists for a mainstream anchor, or that repeats the same normalized
artist/title in its top-20, is not allowed to be uploaded.
"""

from __future__ import annotations

import argparse
import json
import logging
from pathlib import Path
from typing import Any

from .anchors import ANCHORS
from .query import Bundle
from .utils import setup_logging, write_json

log = logging.getLogger("melodybrain.evaluate")

TIER_TARGETS = {"mini": 100_000, "lite": 1_000_000, "deep": 5_000_000}


def evaluate_bundle(
    bundle_path: Path,
    *,
    tier: str,
    dev: bool,
    min_anchor_matches: int = 10,
    neighbours: int = 20,
) -> dict[str, Any]:
    bundle = Bundle(bundle_path)
    results: list[dict[str, Any]] = []
    try:
        target = TIER_TARGETS[tier]
        track_count = bundle.con.execute("SELECT count(*) FROM tracks").fetchone()[0]
        artist_count = bundle.con.execute("SELECT count(*) FROM artists").fetchone()[0]
        count_ok = dev or track_count >= int(target * 0.9)
        isrc_count = bundle.con.execute(
            "SELECT count(*) FROM tracks WHERE isrc IS NOT NULL AND isrc <> ''"
        ).fetchone()[0]
        tag_count = bundle.con.execute(
            "SELECT count(*) FROM tracks WHERE tags IS NOT NULL AND tags <> ''"
        ).fetchone()[0]
        isrc_coverage = round(isrc_count / max(track_count, 1), 4)
        tag_coverage = round(tag_count / max(track_count, 1), 4)
        coverage_warnings: list[str] = []
        if not dev and isrc_coverage == 0:
            coverage_warnings.append("ISRC coverage is 0%")
        if not dev and tag_coverage < 0.10:
            coverage_warnings.append(
                f"tag coverage is {tag_coverage * 100:.1f}%, below 10%"
            )

        for anchor in ANCHORS:
            seed, method, fallback = bundle.find_track(artist=anchor.artist, title=anchor.title)
            if seed is None:
                results.append(
                    {
                        "anchor": f"{anchor.artist}: {anchor.title}",
                        "genre": anchor.genre,
                        "found": False,
                        "resolution": method,
                    }
                )
                continue
            rows = bundle.recommend(seed, limit=neighbours, max_per_artist=2)
            unique_artists = len({int(row["artist_id"]) for row in rows})
            norm_keys = [row["norm_key"] for row in rows]
            duplicate_norm = len(norm_keys) != len(set(norm_keys))
            same_artist_adjacent = any(
                int(rows[index]["artist_id"]) == int(rows[index - 1]["artist_id"])
                for index in range(1, len(rows))
            )
            passed = (
                len(rows) >= min(20, neighbours)
                and unique_artists >= 10
                and not duplicate_norm
                and not same_artist_adjacent
            )
            results.append(
                {
                    "anchor": f"{anchor.artist}: {anchor.title}",
                    "genre": anchor.genre,
                    "found": True,
                    "resolution": method,
                    "track_id": seed["track_id"],
                    "neighbours": len(rows),
                    "unique_artists": unique_artists,
                    "duplicate_norm": duplicate_norm,
                    "adjacent_artist": same_artist_adjacent,
                    "passed": passed,
                    "top": [
                        {
                            "score": round(float(row["score"]), 4),
                            "artist": row["artist_name"],
                            "title": row["title"],
                            "tags": row["tags"],
                        }
                        for row in rows[:10]
                    ],
                }
            )

        matched = sum(1 for item in results if item["found"])
        failures = [item for item in results if item["found"] and not item["passed"]]
        missing = [item for item in results if not item["found"]]
        passed = (
            count_ok
            and matched >= min_anchor_matches
            and not failures
            and not (not dev and isrc_coverage == 0)
        )
        report = {
            "tier": tier,
            "dev": dev,
            "tracks": track_count,
            "artists": artist_count,
            "count_ok": count_ok,
            "isrc_coverage": isrc_coverage,
            "tag_coverage": tag_coverage,
            "coverage_warnings": coverage_warnings,
            "anchors_total": len(ANCHORS),
            "anchors_matched": matched,
            "anchor_failures": len(failures),
            "missing_anchors": [item["anchor"] for item in missing],
            "passed": passed,
            "results": results,
        }
        return report
    finally:
        bundle.close()


def print_report(report: dict[str, Any]) -> None:
    print(
        f"Bundle: tier={report['tier']} tracks={report['tracks']:,} "
        f"artists={report['artists']:,} dev={report['dev']}"
    )
    print(
        f"Anchors matched: {report['anchors_matched']}/{report['anchors_total']}  "
        f"track-count check: {'ok' if report['count_ok'] else 'FAIL'}"
    )
    print(
        f"Coverage: ISRC {report['isrc_coverage'] * 100:.1f}%  "
        f"tags {report['tag_coverage'] * 100:.1f}%"
    )
    for warning in report["coverage_warnings"]:
        print(f"WARNING: {warning}")
    for result in report["results"]:
        if not result["found"]:
            print(f"\nMISSING: {result['anchor']} ({result['genre']})")
            continue
        status = "ok" if result["passed"] else "FAIL"
        print(
            f"\n[{status}] {result['anchor']} ({result['genre']}) "
            f"track_id={result['track_id']} unique_artists={result['unique_artists']} "
            f"via={result['resolution']}"
        )
        for position, row in enumerate(result["top"], start=1):
            print(
                f"  {position:>2}. {row['score']:.4f}  {row['artist']} - {row['title']} "
                f"[{row['tags'] or '-'}]"
            )
    print()
    print("RESULT:", "PASS" if report["passed"] else "FAIL")
    if report["missing_anchors"]:
        print("Missing anchors:", ", ".join(report["missing_anchors"]))


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bundle", type=Path, default=Path("build/dev/export"))
    parser.add_argument("--tier", choices=sorted(TIER_TARGETS), default="lite")
    parser.add_argument("--dev", action="store_true")
    parser.add_argument("--min-anchor-matches", type=int, default=10)
    parser.add_argument("--json", action="store_true")
    parser.add_argument("--report", type=Path, default=None)
    parser.add_argument("--log-level", default="INFO")
    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    setup_logging(args.log_level)
    report = evaluate_bundle(
        args.bundle,
        tier=args.tier,
        dev=args.dev,
        min_anchor_matches=args.min_anchor_matches,
    )
    if args.report is not None:
        write_json(args.report, report)
    if args.json:
        print(json.dumps(report, indent=2, default=str))
    else:
        print_report(report)
    return 0 if report["passed"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
