#!/usr/bin/env python3
"""Local MelodyBrain training CLI.

Dev run (a few minutes, small real ListenBrainz sample + synthetic anchors):

    uv run python run.py --dev

Production tiers are normally launched through modal_app.py; the same pipeline
can be run locally with --tier lite|deep when the raw dumps are available.
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

from src.pipeline import PipelineFailed, run_pipeline


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dev", action="store_true", help="fast bounded sample run")
    parser.add_argument("--tier", choices=("mini", "lite", "deep"), default="lite")
    parser.add_argument("--out", type=Path, default=None)
    parser.add_argument("--version", default="")
    parser.add_argument("--spark-shards", type=int, default=40)
    parser.add_argument("--spark-range-mb", type=int, default=16)
    parser.add_argument("--canonical-rows", type=int, default=30_000)
    parser.add_argument("--max-spark-shards", type=int, default=150_000)
    parser.add_argument("--target-tracks", type=int, default=0)
    parser.add_argument("--months", type=int, default=0)
    parser.add_argument("--repo-id", default="wa-th/melodybrain-models")
    parser.add_argument("--gpu", action="store_true")
    parser.add_argument("--publish", action="store_true")
    parser.add_argument("--dry-run-publish", action="store_true")
    parser.add_argument("--channel", choices=("stable", "beta"), default="stable")
    parser.add_argument("--keep-raw", action="store_true")
    parser.add_argument("--skip-fetch", action="store_true")
    parser.add_argument("--skip-prepare", action="store_true")
    parser.add_argument("--skip-train", action="store_true")
    parser.add_argument("--skip-export", action="store_true")
    parser.add_argument("--skip-evaluate", action="store_true")
    parser.add_argument("--memory-limit", default="4GB")
    parser.add_argument("--threads", type=int, default=0)
    parser.add_argument("--log-level", default="INFO")
    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    out_dir = args.out or Path("build/dev" if args.dev else f"build/{args.tier}")
    try:
        summary = run_pipeline(
            out_dir,
            tier=args.tier,
            dev=args.dev,
            version=args.version,
            spark_shards=args.spark_shards,
            spark_range_mb=args.spark_range_mb,
            canonical_rows=args.canonical_rows,
            max_spark_shards=args.max_spark_shards,
            target_tracks=args.target_tracks,
            months=args.months,
            skip_fetch=args.skip_fetch,
            skip_prepare=args.skip_prepare,
            skip_train=args.skip_train,
            skip_export=args.skip_export,
            skip_evaluate=args.skip_evaluate,
            publish_bundle=args.publish or args.dry_run_publish,
            dry_run_publish=args.dry_run_publish,
            channel=args.channel,
            keep_raw=args.keep_raw,
            repo_id=args.repo_id,
            gpu=args.gpu,
            threads=args.threads or None,
            memory_limit=args.memory_limit,
            log_level=args.log_level,
        )
    except PipelineFailed as exc:
        print(f"pipeline failed: {exc}", file=sys.stderr)
        return 1
    print(json.dumps(summary, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
