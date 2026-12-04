"""Publish a verified bundle to Hugging Face and squash git history.

The stable channel writes files in the repository root. The beta channel writes
the bundle and its manifest under ``beta/`` so a beta run can never replace a
stable release. A publish is refused unless evaluate.py wrote a passing report.
"""

from __future__ import annotations

import argparse
import json
import logging
import os
import tempfile
from copy import deepcopy
from pathlib import Path
from typing import Any

from huggingface_hub import HfApi, hf_hub_download
from huggingface_hub.errors import EntryNotFoundError, RepositoryNotFoundError

from .utils import iso_z, read_json, setup_logging, sha256_file, utc_now, write_json

log = logging.getLogger("melodybrain.publish")

DATASET_CARD = """---
pretty_name: MelodyBrain
license: cc-by-nc-sa-4.0
tags:
  - music
  - music-recommendation
  - vector-search
  - sqlite
  - usearch
---

# MelodyBrain model bundles

MelodyBrain is an offline-first music discovery engine. This dataset repository
contains the model bundles used by the self-hosted server: SQLite metadata,
USearch vector indexes and a manifest for update checks.

## Bundles

- `melodybrain-mini.tar.zst`: 100,000 track beta model, 64 dimensions, built from
  a recent 6 month listen window.
- `melodybrain-lite.tar.zst`: Lite model, approximately 1 million tracks, 64
  dimensions.
- `melodybrain-deep.tar.zst`: Deep model, approximately 5 million tracks, 128
  dimensions.
- `manifest.json`: current stable bundle versions, sizes and SHA256 checksums.

Beta builds are published under `beta/` with their own `beta/manifest.json`.
Clients that use the stable manifest are not affected by beta builds.

## Inside a bundle

- `brain.sqlite`: artists, tracks, popularity and an FTS5 search index.
- `vectors.usearch`: int8 cosine index keyed by `track_id`.
- `artists.usearch`: int8 cosine index keyed by `artist_id`.
- `bundle_meta.json`: format, dimensions and training metadata.

## Sources and license

The model is trained from public ListenBrainz listening data and MusicBrainz
metadata dumps. The source dumps are published by the MetaBrainz Foundation
under CC BY-NC-SA 4.0. Check the upstream ListenBrainz and MusicBrainz terms
before redistributing derived data.

This dataset is distributed under CC BY-NC-SA 4.0.
"""


def dataset_card() -> str:
    return DATASET_CARD


def publish(
    export_dir: Path,
    *,
    tier: str,
    repo_id: str,
    token: str | None,
    confirm: bool = False,
    channel: str = "stable",
    prefix: str = "",
    allow_dev: bool = False,
) -> dict[str, Any]:
    if channel not in {"stable", "beta"}:
        raise ValueError("channel must be 'stable' or 'beta'")
    report_path = export_dir / "export_report.json"
    manifest_path = export_dir / "manifest.json"
    evaluation_path = export_dir / "evaluation_report.json"
    if not report_path.exists() or not manifest_path.exists():
        raise FileNotFoundError("run export.py before publish.py")
    if not evaluation_path.exists():
        raise FileNotFoundError(
            "evaluation_report.json is missing; run evaluate.py before publishing"
        )

    evaluation = read_json(evaluation_path)
    if evaluation.get("passed") is not True:
        raise RuntimeError("evaluate.py did not pass; refusing to publish")
    if confirm and evaluation.get("dev") and not allow_dev:
        raise RuntimeError("a dev evaluation cannot be confirmed for upload")

    report = read_json(report_path)
    local_manifest = read_json(manifest_path)
    tar_path = Path(report["tar"])
    if not tar_path.exists():
        raise FileNotFoundError(tar_path)
    expected = report["sha256"]
    actual = sha256_file(tar_path)
    if actual != expected:
        raise ValueError(f"Bundle checksum changed: {actual} != {expected}")
    if tier not in local_manifest.get("models", {}):
        raise ValueError(f"Tier {tier} missing from local manifest")

    channel_prefix = "beta/" if channel == "beta" else ""
    extra_prefix = prefix.strip("/")
    if extra_prefix:
        channel_prefix = f"{channel_prefix}{extra_prefix}/"
    artifact_path = f"{channel_prefix}{tar_path.name}"
    remote_manifest_path = f"{channel_prefix}manifest.json"
    entry = deepcopy(local_manifest["models"][tier])
    entry["url"] = (
        f"https://huggingface.co/datasets/{repo_id}/resolve/main/{artifact_path}"
    )

    plan = {
        "repo_id": repo_id,
        "tier": tier,
        "channel": channel,
        "file": str(tar_path),
        "artifact_path": artifact_path,
        "manifest_path": remote_manifest_path,
        "readme_path": "README.md",
        "bytes": tar_path.stat().st_size,
        "sha256": actual,
        "url": entry["url"],
        "evaluation_tracks": evaluation.get("tracks"),
    }
    if not confirm:
        log.info("dry run for channel %s; pass --confirm to upload", channel)
        return {**plan, "uploaded": False}

    token = token or os.getenv("HF_TOKEN")
    if not token:
        raise RuntimeError("HF_TOKEN is required for --confirm (Modal secret hf-secret)")
    api = HfApi(token=token)
    api.create_repo(repo_id=repo_id, repo_type="dataset", exist_ok=True)
    log.info("uploading %s to %s (%s)", tar_path.name, artifact_path, plan["bytes"])
    api.upload_file(
        path_or_fileobj=tar_path,
        path_in_repo=artifact_path,
        repo_id=repo_id,
        repo_type="dataset",
        commit_message=f"model({channel}): {tier} {entry['version']}",
    )

    merged = {"updated_at": iso_z(utc_now()), "models": {}}
    try:
        remote_path = hf_hub_download(
            repo_id=repo_id,
            filename=remote_manifest_path,
            repo_type="dataset",
            token=token,
        )
        remote = read_json(Path(remote_path))
        merged["models"].update(remote.get("models", {}))
    except (EntryNotFoundError, RepositoryNotFoundError, FileNotFoundError):
        log.info("no remote manifest for channel %s yet; creating one", channel)
    merged["models"][tier] = entry
    merged["updated_at"] = iso_z(utc_now())

    with tempfile.TemporaryDirectory() as temporary:
        temporary_dir = Path(temporary)
        readme_file = temporary_dir / "README.md"
        readme_file.write_text(dataset_card(), encoding="utf-8")
        api.upload_file(
            path_or_fileobj=readme_file,
            path_in_repo="README.md",
            repo_id=repo_id,
            repo_type="dataset",
            commit_message="docs: update dataset card",
        )
        manifest_file = temporary_dir / "manifest.json"
        write_json(manifest_file, merged)
        api.upload_file(
            path_or_fileobj=manifest_file,
            path_in_repo=remote_manifest_path,
            repo_id=repo_id,
            repo_type="dataset",
            commit_message=f"manifest({channel}): {tier} {entry['version']}",
        )

    # Keep Git LFS history bounded on monthly retrains.
    try:
        api.super_squash_history(
            repo_id=repo_id,
            repo_type="dataset",
            commit_message="squash monthly model history",
        )
    except Exception as exc:  # pragma: no cover - remote service behaviour
        log.warning("super_squash_history failed (upload is still valid): %s", exc)
    return {**plan, "uploaded": True, "published_at": iso_z(utc_now())}


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--export", type=Path, default=Path("build/dev/export"))
    parser.add_argument("--tier", choices=("mini", "lite", "deep"), default="lite")
    parser.add_argument("--channel", choices=("stable", "beta"), default="stable")
    parser.add_argument("--repo-id", default=os.getenv("HF_REPO_ID", "wa-th/melodybrain-models"))
    parser.add_argument("--confirm", action="store_true", help="actually upload")
    parser.add_argument("--log-level", default="INFO")
    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    setup_logging(args.log_level)
    result = publish(
        args.export,
        tier=args.tier,
        repo_id=args.repo_id,
        token=os.getenv("HF_TOKEN"),
        confirm=args.confirm,
        channel=args.channel,
    )
    print(json.dumps(result, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
