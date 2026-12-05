"""Resumable four-stage MelodyBrain training pipeline on Modal.

Every stage runs on its own hardware and writes to the persistent
``melodybrain-cache`` volume. A broken local connection cannot lose a stage:
the orchestrator runs inside Modal and the local CLI only submits and polls.

Stages:
    stage_fetch       resolve dumps and download raw data
    stage_prepare     prepare one tier with checkpoints on a preemptible host
    stage_train_eval  train, export and evaluate one tier
    stage_publish     verify evaluate.json and publish to Hugging Face
"""

from __future__ import annotations

import json
import os
import re
import shutil
import time
from pathlib import Path
from typing import Any

import modal

APP_NAME = "melodybrain-trainer"
app = modal.App(APP_NAME)

TRAINER_ROOT = "/root/trainer"
CACHE_ROOT = "/cache"
LOCAL_ROOT = Path(__file__).resolve().parent
HF_SECRET = modal.Secret.from_name("hf-secret")
CACHE = modal.Volume.from_name("melodybrain-cache", create_if_missing=True)
DEFAULT_REPO_ID = "wa-th/melodybrain-models"
DEFAULT_CHANNEL = os.getenv("MELODYBRAIN_CHANNEL", "stable")
EPHEMERAL_DISK_MIB = 524_288  # 512 GiB, used by train/export for local spill


def _build_image(with_gpu: bool = False) -> modal.Image:
    if with_gpu:
        # implicit 0.7.1 ships CUDA 11 kernels. The CUDA 11.8 runtime image
        # provides libcublas, libcurand and libcudart at the expected sonames.
        image = modal.Image.from_registry(
            "nvidia/cuda:11.8.0-runtime-ubuntu22.04",
            add_python="3.11",
        ).apt_install("libgomp1", "libstdc++6", "ca-certificates")
        image = image.pip_install_from_pyproject(
            str(LOCAL_ROOT / "pyproject.toml"), optional_dependencies=["gpu"]
        )
    else:
        image = modal.Image.debian_slim(python_version="3.11").pip_install_from_pyproject(
            str(LOCAL_ROOT / "pyproject.toml")
        )
    image = image.workdir(TRAINER_ROOT)
    return image.add_local_dir(
        str(LOCAL_ROOT),
        remote_path=TRAINER_ROOT,
        ignore=[
            ".venv/**",
            "build/**",
            "__pycache__/**",
            "**/__pycache__/**",
            "*.pyc",
            ".pytest_cache/**",
            ".ruff_cache/**",
            "private/**",
        ],
    )


_BASE_IMAGE = _build_image()
GPU_IMAGE = _build_image(with_gpu=True)


def _dump_id(sources: dict[str, Any]) -> str:
    raw = (
        f"lb-{sources.get('listenbrainz_dump', 'unknown')}"
        f"__mb-{sources.get('musicbrainz_dump', 'unknown')}"
        f"__json-{sources.get('json_dump', 'unknown')}"
    )
    return re.sub(r"[^A-Za-z0-9._-]+", "-", raw).strip("-")


def _json(path: Path) -> dict[str, Any]:
    if not path.exists():
        return {}
    with path.open("r", encoding="utf-8") as handle:
        return json.load(handle)


def _write_json(path: Path, value: dict[str, Any]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = path.with_suffix(path.suffix + ".tmp")
    temporary.write_text(json.dumps(value, indent=2, default=str) + "\n", encoding="utf-8")
    temporary.replace(path)


def _du(path: Path) -> int:
    if not path.exists():
        return 0
    total = 0
    for item in path.rglob("*"):
        if item.is_file():
            total += item.stat().st_size
    return total


def _prepared_complete(
    path: Path,
    mode: str = "full",
    months: int | None = None,
) -> bool:
    required = (
        "tracks.parquet",
        "artists.parquet",
        "interactions.parquet",
        "sessions.parquet",
        "sessions.txt",
        "prepare_report.json",
    )
    if not all((path / name).exists() for name in required):
        return False
    report = _json(path / "prepare_report.json")
    if report.get("mode") != mode:
        return False
    if months is not None and report.get("months") != months:
        return False
    return True


def _artifact_complete(path: Path, prepared: Path, smoke: bool = False) -> bool:
    evaluation = _json(path / "evaluate.json")
    report = _json(path / "export_report.json")
    tar = Path(report.get("tar", ""))
    if not evaluation.get("passed") or not tar.exists():
        return False
    if bool(evaluation.get("dev")) != smoke:
        return False
    prepared_report = prepared / "prepare_report.json"
    if prepared_report.exists() and evaluation.get("built_at"):
        return (path / "evaluate.json").stat().st_mtime >= prepared_report.stat().st_mtime
    return True


@app.function(
    image=_BASE_IMAGE,
    cpu=4,
    memory=8_192,
    timeout=4 * 60 * 60,
    volumes={CACHE_ROOT: CACHE},
)
def stage_fetch(tier: str = "smoke", dump_id: str = "") -> dict[str, Any]:
    """Stage 1: resolve sources and fetch raw dumps with per-file resume."""
    from src import fetch
    from src.utils import setup_logging

    setup_logging("INFO")
    sources = fetch.resolve_sources()
    sources_json = sources.to_json()
    resolved_id = dump_id or _dump_id(sources_json)
    if tier == "smoke":
        resolved_id = f"{resolved_id}-smoke"
    raw_dir = Path(CACHE_ROOT) / "raw" / resolved_id
    meta_path = Path(CACHE_ROOT) / "meta" / f"{resolved_id}.json"
    _write_json(meta_path, {"dump_id": resolved_id, "sources": sources_json})
    CACHE.commit()

    if tier == "smoke":
        report = fetch.fetch_smoke(sources, raw_dir)
    elif tier == "full":
        report = fetch.fetch_full(
            sources,
            raw_dir,
            workers=4,
            commit=CACHE.commit,
            commit_every=20,
        )
    else:
        raise ValueError("tier must be 'smoke' or 'full'")

    _write_json(raw_dir / "fetch_report.json", report)
    CACHE.commit()
    return {
        "stage": "fetch",
        "tier": tier,
        "dump_id": resolved_id,
        "raw_dir": str(raw_dir),
        "structure": report.get("structure"),
        "spark": report.get("spark"),
        "report": report,
    }


@app.function(
    image=_BASE_IMAGE,
    cpu=16,
    memory=65_536,
    ephemeral_disk=524_288,
    timeout=6 * 60 * 60,
    retries=5,
    volumes={CACHE_ROOT: CACHE},
)
def stage_prepare(dump_id: str, tier: str = "full", months: int = 0) -> dict[str, Any]:
    """Stage 2: prepare one tier with checkpoints and a preemptible host."""
    from src import prepare
    from src.utils import setup_logging

    setup_logging("INFO")
    raw_dir = Path(CACHE_ROOT) / "raw" / dump_id
    prepared_root = Path(CACHE_ROOT) / "prepared" / dump_id
    prepared_root.mkdir(parents=True, exist_ok=True)
    meta = _json(Path(CACHE_ROOT) / "meta" / f"{dump_id}.json")
    sources = meta.get("sources", {})
    _write_json(prepared_root / "sources.json", sources)
    os.environ["MELODYBRAIN_DUCKDB_TEMP"] = "/tmp/duckdb_tmp"
    os.environ["MELODYBRAIN_APPROX_LISTENERS"] = "1"
    shutil.rmtree("/tmp/duckdb_tmp", ignore_errors=True)
    months = months or (6 if tier == "mini" else 24)

    if tier == "smoke":
        lite_dir = prepared_root / "lite"
        if _prepared_complete(lite_dir, mode="dev"):
            report = _json(lite_dir / "prepare_report.json")
            reused = True
        else:
            report = prepare.prepare(
                raw_dir,
                lite_dir,
                tier="lite",
                dev=True,
                target_tracks=0,
                min_listeners=1,
                memory_limit="8GB",
                threads=8,
                local_db=True,
            )
            reused = False
        CACHE.commit()
        return {
            "stage": "prepare",
            "tier": "smoke",
            "dump_id": dump_id,
            "reused": reused,
            "lite": report,
        }

    if tier == "mini":
        mini_dir = prepared_root / "mini"
        if _prepared_complete(mini_dir, mode="full", months=months):
            report = _json(mini_dir / "prepare_report.json")
            reused = True
        else:
            report = prepare.prepare(
                raw_dir,
                mini_dir,
                tier="mini",
                dev=False,
                target_tracks=100_000,
                min_listeners=2,
                memory_limit="36GB",
                threads=16,
                candidate_limit=250_000,
                months=months,
                local_db=True,
                commit=CACHE.commit,
            )
            reused = False
        CACHE.commit()
        return {
            "stage": "prepare",
            "tier": "mini",
            "dump_id": dump_id,
            "reused": reused,
            "mini": report,
        }

    if tier == "lite":
        lite_dir = prepared_root / "lite"
        if _prepared_complete(lite_dir, mode="full", months=months):
            report = _json(lite_dir / "prepare_report.json")
            reused = True
        else:
            report = prepare.prepare(
                raw_dir,
                lite_dir,
                tier="lite",
                dev=False,
                target_tracks=1_000_000,
                min_listeners=2,
                memory_limit="36GB",
                threads=16,
                candidate_limit=1_500_000,
                months=months,
                local_db=True,
                commit=CACHE.commit,
            )
            reused = False
        CACHE.commit()
        return {
            "stage": "prepare",
            "tier": "lite",
            "dump_id": dump_id,
            "reused": reused,
            "lite": report,
        }

    if tier != "full":
        raise ValueError("tier must be 'smoke', 'mini', 'lite' or 'full'")

    deep_dir = prepared_root / "deep"
    if _prepared_complete(deep_dir, mode="full", months=months):
        deep_report = _json(deep_dir / "prepare_report.json")
        deep_reused = True
    else:
        deep_report = prepare.prepare(
            raw_dir,
            deep_dir,
            tier="deep",
            dev=False,
            target_tracks=5_000_000,
            min_listeners=2,
            memory_limit="36GB",
            threads=16,
            candidate_limit=6_500_000,
            months=months,
            local_db=True,
            commit=CACHE.commit,
        )
        deep_reused = False
        CACHE.commit()

    lite_dir = prepared_root / "lite"
    if _prepared_complete(lite_dir, mode="full", months=months):
        lite_report = _json(lite_dir / "prepare_report.json")
        lite_reused = True
    else:
        lite_report = prepare.derive_lite_from_deep(
            deep_dir,
            lite_dir,
            target_tracks=1_000_000,
            memory_limit="32GB",
            threads=16,
            local_db=True,
        )
        lite_reused = False
        CACHE.commit()

    CACHE.commit()
    return {
        "stage": "prepare",
        "tier": "full",
        "dump_id": dump_id,
        "deep_reused": deep_reused,
        "lite_reused": lite_reused,
        "deep": deep_report,
        "lite": lite_report,
    }

@app.function(
    image=_BASE_IMAGE,
    cpu=2,
    memory=4_096,
    timeout=60 * 60,
    volumes={CACHE_ROOT: CACHE},
)
def stage_cleanup_raw(dump_id: str) -> dict[str, Any]:
    """Remove raw dumps only after Lite prepared and published."""
    from src.utils import setup_logging, sha256_file

    setup_logging("INFO")
    prepared_root = Path(CACHE_ROOT) / "prepared" / dump_id
    artifact_root = Path(CACHE_ROOT) / "artifacts" / dump_id
    mini_ok = _prepared_complete(prepared_root / "mini", mode="full")
    lite_ok = _prepared_complete(prepared_root / "lite", mode="full")
    evaluation = _json(artifact_root / "lite" / "evaluate.json")
    published = _json(artifact_root / "lite" / "publish.json")
    if not lite_ok:
        raise RuntimeError(
            "refusing to delete raw data before the Lite prepare report exists"
        )
    if evaluation.get("passed") is not True or published.get("verified") is not True:
        raise RuntimeError(
            "refusing to delete raw data before Lite is evaluated and published"
        )
    export_report = _json(artifact_root / "lite" / "export_report.json")
    tar_path = Path(export_report.get("tar", ""))
    if (
        published.get("tier") != "lite"
        or not export_report.get("tar")
        or not tar_path.exists()
        or sha256_file(tar_path) != published.get("sha256")
        or published.get("sha256") != export_report.get("sha256")
    ):
        raise RuntimeError(
            "refusing to delete raw data before the local Lite artifact matches publish.json"
        )
    raw_dir = Path(CACHE_ROOT) / "raw" / dump_id
    removed = _du(raw_dir)
    if raw_dir.exists():
        shutil.rmtree(raw_dir)
    CACHE.commit()
    return {
        "stage": "cleanup_raw",
        "dump_id": dump_id,
        "removed_bytes": removed,
        "mini_ready": mini_ok,
        "lite_ready": lite_ok,
        "lite_published": published.get("verified") is True,
    }


@app.function(
    image=GPU_IMAGE,
    gpu="L4",
    cpu=16,
    memory=65_536,
    ephemeral_disk=EPHEMERAL_DISK_MIB,
    timeout=6 * 60 * 60,
    retries=2,
    volumes={CACHE_ROOT: CACHE},
)
def stage_train_eval(
    dump_id: str,
    tier: str = "lite",
    channel: str = "beta",
    smoke: bool = False,
    force: bool = False,
) -> dict[str, Any]:
    """Stage 3: train, export and evaluate one tier on prepared data only."""
    from src import evaluate, export, train
    from src.utils import model_version, setup_logging

    setup_logging("INFO")
    if tier not in {"mini", "lite", "deep"}:
        raise ValueError("tier must be 'mini', 'lite' or 'deep'")
    prepared_dir = Path(CACHE_ROOT) / "prepared" / dump_id / tier
    if not _prepared_complete(prepared_dir, mode="dev" if smoke else "full"):
        raise FileNotFoundError(f"prepared tier is incomplete: {prepared_dir}")
    artifact_dir = Path(CACHE_ROOT) / "artifacts" / dump_id / tier
    model_dir = artifact_dir / "model"
    artifact_dir.mkdir(parents=True, exist_ok=True)
    if force:
        for name in (
            "evaluate.json",
            "evaluation_report.json",
            "export_report.json",
            "manifest.json",
            "publish.json",
        ):
            (artifact_dir / name).unlink(missing_ok=True)
    if _artifact_complete(artifact_dir, prepared_dir, smoke=smoke):
        evaluation = _json(artifact_dir / "evaluate.json")
        return {
            "stage": "train_eval",
            "tier": tier,
            "dump_id": dump_id,
            "reused": True,
            "passed": bool(evaluation.get("passed")),
            "evaluation": evaluation,
            "artifact_dir": str(artifact_dir),
        }

    prepared_report = prepared_dir / "prepare_report.json"
    prepared_mtime = prepared_report.stat().st_mtime if prepared_report.exists() else 0
    model_path = model_dir / "embeddings.npz"
    model_stale = force or not model_path.exists() or model_path.stat().st_mtime < prepared_mtime
    max_sessions = {"mini": 300_000, "lite": 1_000_000, "deep": 10_000_000}[tier]
    if model_stale:
        train_report = train.train(
            prepared_dir,
            model_dir,
            tier=tier,
            dev=smoke,
            use_gpu=True,
            workers=16,
            max_sessions=max_sessions,
        )
        CACHE.commit()
    else:
        train_report = _json(model_dir / "train_report.json")

    sources = _json(Path(CACHE_ROOT) / "prepared" / dump_id / "sources.json")
    export_tmp = Path("/tmp") / f"melodybrain-export-{os.getpid()}-{tier}"
    shutil.rmtree(export_tmp, ignore_errors=True)
    try:
        export.export(
            prepared_dir,
            model_dir,
            export_tmp,
            tier=tier,
            dims=64 if tier in {"mini", "lite"} else 128,
            version=model_version(),
            repo_id=os.getenv("HF_REPO_ID", DEFAULT_REPO_ID),
            dev=smoke,
            channel=channel,
            sources=sources,
        )
        export_report = export.promote_export(export_tmp, artifact_dir, tier)
    finally:
        shutil.rmtree(export_tmp, ignore_errors=True)
    CACHE.commit()
    evaluation = evaluate.evaluate_bundle(
        artifact_dir,
        tier=tier,
        dev=smoke,
        min_anchor_matches=3 if tier == "mini" else 10,
    )
    _write_json(artifact_dir / "evaluation_report.json", evaluation)
    _write_json(artifact_dir / "evaluate.json", evaluation)
    _write_json(
        artifact_dir / "artifact_report.json",
        {
            "dump_id": dump_id,
            "tier": tier,
            "smoke": smoke,
            "train": train_report,
            "export": export_report,
            "evaluation": evaluation,
            "finished_at": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        },
    )
    CACHE.commit()
    return {
        "stage": "train_eval",
        "tier": tier,
        "dump_id": dump_id,
        "reused": False,
        "passed": bool(evaluation.get("passed")),
        "evaluation": evaluation,
        "export": export_report,
        "artifact_dir": str(artifact_dir),
    }


@app.function(
    image=_BASE_IMAGE,
    cpu=2,
    memory=4_096,
    timeout=2 * 60 * 60,
    retries=2,
    volumes={CACHE_ROOT: CACHE},
    secrets=[HF_SECRET],
)
def stage_publish(
    dump_id: str,
    tier: str = "lite",
    channel: str = "beta",
    smoke: bool = False,
) -> dict[str, Any]:
    """Stage 4: publish only after evaluate.json confirms PASS."""
    from huggingface_hub import HfApi, hf_hub_download

    from src import publish
    from src.utils import setup_logging, sha256_file

    setup_logging("INFO")
    artifact_dir = Path(CACHE_ROOT) / "artifacts" / dump_id / tier
    evaluation = _json(artifact_dir / "evaluate.json")
    if evaluation.get("passed") is not True:
        raise RuntimeError("evaluate.json is missing or did not pass; refusing to publish")
    result = publish.publish(
        artifact_dir,
        tier=tier,
        repo_id=os.getenv("HF_REPO_ID", DEFAULT_REPO_ID),
        token=None,
        confirm=True,
        channel=channel,
        prefix="smoke" if smoke else "",
        allow_dev=smoke,
    )
    api = HfApi(token=os.getenv("HF_TOKEN"))
    paths = api.get_paths_info(
        result["repo_id"],
        [result["artifact_path"]],
        repo_type="dataset",
        expand=True,
    )
    if not paths:
        raise RuntimeError(
            f"uploaded artifact is not visible in the dataset: {result['artifact_path']}"
        )
    remote = paths[0]
    remote_sha = getattr(getattr(remote, "lfs", None), "sha256", None)
    if not remote_sha:
        local = Path(
            hf_hub_download(
                result["repo_id"],
                result["artifact_path"],
                repo_type="dataset",
                token=os.getenv("HF_TOKEN"),
            )
        )
        remote_sha = sha256_file(local)
    if remote_sha != result["sha256"] or remote.size != result["bytes"]:
        raise RuntimeError(
            f"remote artifact checksum mismatch: {remote_sha} != {result['sha256']}"
        )
    _write_json(
        artifact_dir / "publish.json",
        {
            "tier": tier,
            "channel": channel,
            "verified": True,
            "repo_id": result["repo_id"],
            "artifact_path": result["artifact_path"],
            "sha256": result["sha256"],
            "remote_sha256": remote_sha,
            "bytes": result["bytes"],
            "url": result["url"],
            "published_at": result["published_at"],
        },
    )
    CACHE.commit()
    return {
        "stage": "publish",
        "dump_id": dump_id,
        "tier": tier,
        "channel": channel,
        "smoke": smoke,
        "verified": True,
        "remote_sha256": remote_sha,
        "publish": result,
    }


@app.function(
    image=_BASE_IMAGE,
    cpu=2,
    memory=4_096,
    timeout=24 * 60 * 60,
    volumes={CACHE_ROOT: CACHE},
)
def run_pipeline_remote(
    tier: str = "smoke",
    channel: str = "beta",
    dump_id: str = "",
) -> dict[str, Any]:
    """Remote orchestrator. A local disconnect cannot interrupt this function."""
    started = time.time()
    results: dict[str, Any] = {"tier": tier, "channel": channel, "stages": {}}
    fetched = stage_fetch.remote(tier="smoke" if tier == "smoke" else "full", dump_id=dump_id)
    resolved_id = fetched["dump_id"]
    results["dump_id"] = resolved_id
    results["stages"]["fetch"] = fetched

    if tier == "smoke":
        prepared = stage_prepare.remote(resolved_id, tier="smoke")
        results["stages"]["prepare"] = prepared
        trained = stage_train_eval.remote(
            resolved_id, tier="lite", channel=channel, smoke=True, force=True
        )
        results["stages"]["train_eval"] = trained
        if trained.get("passed"):
            results["stages"]["publish"] = stage_publish.remote(
                resolved_id, tier="lite", channel=channel, smoke=True
            )
        else:
            results["stages"]["publish"] = {"skipped": "evaluate did not pass"}
        results["seconds"] = round(time.time() - started, 2)
        return results

    if tier != "full":
        raise ValueError("tier must be 'smoke' or 'full'")
    prepared = stage_prepare.remote(resolved_id, tier="full")
    results["stages"]["prepare"] = prepared

    trained: dict[str, Any] = {}
    for model_tier in ("lite", "deep"):
        trained[model_tier] = stage_train_eval.remote(
            resolved_id,
            tier=model_tier,
            channel=channel,
        )
        results["stages"][f"train_eval_{model_tier}"] = trained[model_tier]
    for model_tier in ("lite", "deep"):
        if trained[model_tier].get("passed"):
            results["stages"][f"publish_{model_tier}"] = stage_publish.remote(
                resolved_id,
                tier=model_tier,
                channel=channel,
            )
        else:
            results["stages"][f"publish_{model_tier}"] = {
                "skipped": "evaluate did not pass"
            }
    if results["stages"].get("publish_lite", {}).get("verified"):
        results["stages"]["cleanup"] = stage_cleanup_raw.remote(resolved_id)
    results["seconds"] = round(time.time() - started, 2)
    return results


@app.function(
    image=_BASE_IMAGE,
    cpu=2,
    memory=4_096,
    timeout=24 * 60 * 60,
    schedule=modal.Cron("0 3 2 * *"),
)
def monthly() -> dict[str, Any]:
    """Monthly retrain through the same resumable stages."""
    return run_pipeline_remote.remote(tier="full", channel=DEFAULT_CHANNEL)


@app.local_entrypoint()
def main(tier: str = "smoke", channel: str = "beta", dump_id: str = "") -> None:
    """Submit a detached pipeline run and print its durable call id."""
    call = run_pipeline_remote.spawn(tier=tier, channel=channel, dump_id=dump_id)
    print(
        json.dumps(
            {
                "call_id": call.object_id,
                "dashboard_url": call.get_dashboard_url(),
                "tier": tier,
                "channel": channel,
            },
            indent=2,
        )
    )


@app.local_entrypoint()
def poll(call_id: str) -> None:
    """Check one Modal function call without resubmitting the pipeline."""
    from modal.functions import FunctionCall

    call = FunctionCall.from_id(call_id)
    try:
        result = call.get(timeout=10)
    except TimeoutError:
        print(
            json.dumps(
                {
                    "status": "running",
                    "call_id": call_id,
                    "dashboard_url": call.get_dashboard_url(),
                },
                indent=2,
            )
        )
        return
    print(json.dumps({"status": "finished", "call_id": call_id, "result": result}, indent=2, default=str))
