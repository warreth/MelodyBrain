"""Modal app for the MelodyBrain training pipeline.

Cron: monthly on the 2nd at 03:00 UTC, train Lite and Deep, run the mandatory
evaluate.py gate and publish only when the gate passes.

The local entrypoint supports a dev run, a single production tier and a dry-run
publish on either channel.
"""

from __future__ import annotations

import json
import os
from pathlib import Path

import modal

APP_NAME = "melodybrain-trainer"
app = modal.App(APP_NAME)

TRAINER_ROOT = "/root/trainer"
CACHE_ROOT = "/cache"
LOCAL_ROOT = Path(__file__).resolve().parent
HF_SECRET = modal.Secret.from_name("hf-secret")
CACHE = modal.Volume.from_name("melodybrain-cache", create_if_missing=True)


def _build_image(with_gpu: bool = False) -> modal.Image:
    image = modal.Image.debian_slim(python_version="3.11").pip_install_from_pyproject(
        str(LOCAL_ROOT / "pyproject.toml")
    )
    if with_gpu:
        image = image.pip_install_from_pyproject(
            str(LOCAL_ROOT / "pyproject.toml"), optional_dependencies=["gpu"]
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

DEFAULT_SHARDS = {
    "lite": int(os.getenv("MELODYBRAIN_LITE_SHARDS", "500")),
    "deep": int(os.getenv("MELODYBRAIN_DEEP_SHARDS", "500")),
}
EPHEMERAL_DISK_MIB = 524_288  # Modal maximum, 512 GiB
DEFAULT_CHANNEL = os.getenv("MELODYBRAIN_CHANNEL", "stable")


@app.function(
    image=_BASE_IMAGE,
    cpu=8,
    memory=16_384,
    timeout=3_600,
    volumes={CACHE_ROOT: CACHE},
)
def train_dev(publish: bool = False, channel: str = "stable") -> dict:
    from src.pipeline import run_pipeline

    return run_pipeline(
        Path(CACHE_ROOT) / "build" / "dev",
        tier="lite",
        dev=True,
        memory_limit="12GB",
        publish_bundle=publish,
        channel=channel,
        repo_id=os.getenv("HF_REPO_ID", "wa-th/melodybrain-models"),
        log_level="INFO",
    )


@app.function(
    image=GPU_IMAGE,
    gpu="L4",
    cpu=8,
    memory=65_536,
    ephemeral_disk=EPHEMERAL_DISK_MIB,
    timeout=12 * 60 * 60,
    volumes={CACHE_ROOT: CACHE},
    secrets=[HF_SECRET],
)
def train_tier(
    tier: str = "lite",
    publish: bool = True,
    channel: str = "stable",
    dry_run_publish: bool = False,
) -> dict:
    """Train one production tier on its own 512 GiB ephemeral disk."""
    os.environ.setdefault("MELODYBRAIN_APPROX_LISTENERS", "1")
    os.environ.setdefault("MELODYBRAIN_DUCKDB_TEMP", "/tmp/melodybrain-duckdb")
    from src.pipeline import run_pipeline

    out_dir = Path(CACHE_ROOT) / "build" / tier
    return run_pipeline(
        out_dir,
        tier=tier,
        dev=False,
        max_spark_shards=DEFAULT_SHARDS.get(tier, 150_000),
        publish_bundle=publish or dry_run_publish,
        dry_run_publish=dry_run_publish,
        channel=channel,
        repo_id=os.getenv("HF_REPO_ID", "wa-th/melodybrain-models"),
        gpu=True,
        # DuckDB spills to the ephemeral disk. This leaves headroom for polars,
        # NumPy, gensim and the sparse ALS matrix in the 64 GB host.
        memory_limit="32GB",
        log_level="INFO",
    )


@app.function(
    image=_BASE_IMAGE,
    cpu=2,
    memory=4_096,
    timeout=24 * 60 * 60,
    volumes={CACHE_ROOT: CACHE},
    secrets=[HF_SECRET],
    schedule=modal.Cron("0 3 2 * *"),
)
def monthly() -> dict:
    """Monthly retrain. A tier that fails evaluate.py is not published."""
    results = {}
    for tier in ("lite", "deep"):
        try:
            results[tier] = train_tier.remote(
                tier=tier, publish=True, channel=DEFAULT_CHANNEL)
        except Exception as exc:  # pragma: no cover - remote orchestration
            results[tier] = {"error": repr(exc)}
    return results


@app.local_entrypoint()
def main(
    dev: bool = True,
    tier: str = "lite",
    publish: bool = False,
    dry_run_publish: bool = False,
    channel: str = "stable",
    max_spark_shards: int = 0,
) -> None:
    if dev:
        from src.pipeline import run_pipeline

        summary = run_pipeline(
            Path("build/dev"),
            tier="lite",
            dev=True,
            publish_bundle=publish or dry_run_publish,
            dry_run_publish=dry_run_publish,
            channel=channel,
            log_level="INFO",
        )
        print(json.dumps(summary, indent=2, default=str))
        return

    if max_spark_shards:
        # A one-off run with a custom shard cap; the scheduled job uses defaults.
        from src.pipeline import run_pipeline

        summary = run_pipeline(
            Path("build") / tier,
            tier=tier,
            dev=False,
            max_spark_shards=max_spark_shards,
            publish_bundle=publish or dry_run_publish,
            dry_run_publish=dry_run_publish,
            channel=channel,
            repo_id=os.getenv("HF_REPO_ID", "wa-th/melodybrain-models"),
            gpu=True,
            memory_limit="32GB",
            log_level="INFO",
        )
        print(json.dumps(summary, indent=2, default=str))
        return

    print(json.dumps(
        train_tier.remote(
            tier=tier,
            publish=publish,
            channel=channel,
            dry_run_publish=dry_run_publish,
        ),
        indent=2,
        default=str,
    ))


@app.function(
    image=_BASE_IMAGE,
    cpu=8,
    memory=8_192,
    timeout=3_600,
    volumes={CACHE_ROOT: CACHE},
)
def copy_cache(src: str, dst: str) -> dict:
    """Copy a directory inside the cache volume server-side (one-off ops helper)."""
    import shutil
    from pathlib import Path

    source = Path(CACHE_ROOT) / src
    target = Path(CACHE_ROOT) / dst
    target.mkdir(parents=True, exist_ok=True)
    files = copied = 0
    total = 0
    for path in sorted(source.iterdir()):
        if not path.is_file():
            continue
        files += 1
        destination = target / path.name
        if destination.exists() and destination.stat().st_size == path.stat().st_size:
            continue
        shutil.copy2(path, destination)
        copied += 1
        total += destination.stat().st_size
    CACHE.commit()
    return {"source": str(source), "target": str(target), "files": files, "copied": copied, "bytes": total}
