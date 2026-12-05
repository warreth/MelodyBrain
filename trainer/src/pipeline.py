"""One-command pipeline used by the local CLI and Modal entrypoints."""

from __future__ import annotations

import json
import logging
import shutil
import time
from pathlib import Path
from typing import Any

from . import evaluate, export, fetch, prepare, publish, train
from .utils import iso_z, model_version, read_json, setup_logging, utc_now, write_json

log = logging.getLogger("melodybrain.pipeline")


class PipelineFailed(RuntimeError):
    pass


def run_pipeline(
    out_dir: Path,
    *,
    tier: str = "lite",
    dev: bool = False,
    version: str = "",
    spark_shards: int = 40,
    spark_range_mb: int = 16,
    canonical_rows: int = 30_000,
    max_spark_shards: int = 150_000,
    target_tracks: int = 0,
    months: int = 0,
    skip_fetch: bool = False,
    skip_prepare: bool = False,
    skip_train: bool = False,
    skip_export: bool = False,
    skip_evaluate: bool = False,
    publish_bundle: bool = False,
    dry_run_publish: bool = False,
    channel: str = "stable",
    keep_raw: bool = False,
    repo_id: str = "wa-th/melodybrain-models",
    gpu: bool = False,
    threads: int | None = None,
    memory_limit: str = "4GB",
    log_level: str = "INFO",
) -> dict[str, Any]:
    setup_logging(log_level)
    started = time.time()
    out_dir = Path(out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    raw_dir = out_dir / "raw"
    prepared_dir = out_dir / "prepared"
    model_dir = out_dir / "model"
    export_dir = out_dir / "export"
    version = version or model_version()
    if channel not in {"stable", "beta"}:
        raise ValueError("channel must be 'stable' or 'beta'")
    summary: dict[str, Any] = {
        "tier": tier,
        "dev": dev,
        "version": version,
        "channel": channel,
        "out_dir": str(out_dir),
        "started_at": iso_z(utc_now()),
        "stages": {},
    }

    sources: dict[str, Any] = {}
    if not skip_fetch:
        stage = time.time()
        resolved_sources = fetch.resolve_sources()
        if dev:
            report = fetch.fetch_dev(
                resolved_sources,
                raw_dir,
                spark_shards=spark_shards,
                canonical_rows=canonical_rows,
                spark_range_bytes=spark_range_mb * 1024 * 1024,
            )
        else:
            report = fetch.fetch_full(
                resolved_sources,
                raw_dir,
                max_spark_shards=max_spark_shards,
                with_years=True,
            )
        sources = resolved_sources.to_json()
        summary["stages"]["fetch"] = {
            "seconds": round(time.time() - stage, 2),
            "sources": sources,
            "report": report,
        }
        log.info("fetch done in %.1fs", time.time() - stage)
    else:
        summary["stages"]["fetch"] = {"skipped": True}
        fetch_report = raw_dir / "fetch_report.json"
        if fetch_report.exists():
            sources = read_json(fetch_report).get("sources", {})

    if not skip_prepare:
        stage = time.time()
        report = prepare.prepare(
            raw_dir,
            prepared_dir,
            tier=tier,
            dev=dev,
            target_tracks=target_tracks,
            months=months,
            memory_limit=memory_limit,
            threads=threads,
        )
        summary["stages"]["prepare"] = report
        log.info("prepare done in %.1fs", time.time() - stage)
        if not dev and not keep_raw:
            _cleanup_raw(raw_dir)
            log.info("raw dumps removed before training/export")
    else:
        summary["stages"]["prepare"] = {"skipped": True}

    if not skip_train:
        stage = time.time()
        report = train.train(
            prepared_dir,
            model_dir,
            tier=tier,
            dev=dev,
            use_gpu=gpu,
            workers=threads,
        )
        summary["stages"]["train"] = report
        log.info("train done in %.1fs", time.time() - stage)
    else:
        summary["stages"]["train"] = {"skipped": True}

    if not skip_export:
        stage = time.time()
        report = export.export(
            prepared_dir,
            model_dir,
            export_dir,
            tier=tier,
            dims=64 if tier in {"mini", "lite"} else 128,
            version=version,
            repo_id=repo_id,
            dev=dev,
            channel=channel,
            sources=sources,
        )
        summary["stages"]["export"] = report
        log.info("export done in %.1fs", time.time() - stage)
    else:
        summary["stages"]["export"] = {"skipped": True}

    evaluation: dict[str, Any] = {"skipped": True}
    if not skip_evaluate:
        stage = time.time()
        evaluation = evaluate.evaluate_bundle(export_dir, tier=tier, dev=dev)
        summary["stages"]["evaluate"] = evaluation
        summary["evaluation_passed"] = bool(evaluation.get("passed"))
        write_json(export_dir / "evaluation_report.json", evaluation)
        evaluate.print_report(evaluation)
        log.info("evaluate done in %.1fs: %s", time.time() - stage, evaluation.get("passed"))
        if not evaluation.get("passed"):
            raise PipelineFailed("evaluate.py did not pass; bundle will not be published")
    else:
        summary["stages"]["evaluate"] = evaluation

    if publish_bundle or dry_run_publish:
        if not evaluation.get("passed"):
            raise PipelineFailed("refusing to publish without a passing evaluation")
        summary["stages"]["publish"] = publish.publish(
            export_dir,
            tier=tier,
            repo_id=repo_id,
            token=None,
            confirm=not dry_run_publish,
            channel=channel,
        )

    summary["seconds"] = round(time.time() - started, 2)
    summary["finished_at"] = iso_z(utc_now())
    write_json(out_dir / "pipeline_report.json", summary)
    return summary


def _cleanup_raw(raw_dir: Path) -> None:
    """Remove downloaded dumps after prepare has produced prepared artifacts."""
    for child in ("spark", "mb"):
        path = raw_dir / child
        if path.exists():
            shutil.rmtree(path, ignore_errors=True)
    report = raw_dir / "fetch_report.json"
    if report.exists():
        report.unlink()
    try:
        raw_dir.rmdir()
    except OSError:
        pass


def load_summary(path: Path) -> dict[str, Any]:
    return json.loads(path.read_text(encoding="utf-8"))
