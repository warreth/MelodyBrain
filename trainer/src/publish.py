"""Publish a verified bundle to Hugging Face and squash git history.

Only called after evaluate.py returned PASS. The manifest is merged with the
remote manifest so publishing a single tier never drops the other tier.
"""

from __future__ import annotations

import argparse
import json
import logging
import os
import tempfile
from pathlib import Path
from typing import Any

from huggingface_hub import HfApi, hf_hub_download
from huggingface_hub.errors import EntryNotFoundError, RepositoryNotFoundError

from .utils import iso_z, read_json, setup_logging, sha256_file, utc_now, write_json

log = logging.getLogger("melodyflow.publish")


def publish(
    export_dir: Path,
    *,
    tier: str,
    repo_id: str,
    token: str | None,
    confirm: bool = False,
) -> dict[str, Any]:
    report_path = export_dir / "export_report.json"
    manifest_path = export_dir / "manifest.json"
    if not report_path.exists() or not manifest_path.exists():
        raise FileNotFoundError("run export.py before publish.py")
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

    plan = {
        "repo_id": repo_id,
        "tier": tier,
        "file": str(tar_path),
        "bytes": tar_path.stat().st_size,
        "sha256": actual,
        "url": local_manifest["models"][tier]["url"],
    }
    if not confirm:
        log.info("dry run; pass --confirm to upload")
        return {**plan, "uploaded": False}

    token = token or os.getenv("HF_TOKEN")
    if not token:
        raise RuntimeError("HF_TOKEN is required for --confirm (Modal secret hf-secret)")
    api = HfApi(token=token)
    api.create_repo(repo_id=repo_id, repo_type="dataset", exist_ok=True)
    log.info("uploading %s (%s)", tar_path.name, plan["bytes"])
    api.upload_file(
        path_or_fileobj=tar_path,
        path_in_repo=tar_path.name,
        repo_id=repo_id,
        repo_type="dataset",
        commit_message=f"model: {tier} {local_manifest['models'][tier]['version']}",
    )

    merged = {"updated_at": iso_z(utc_now()), "models": {}}
    try:
        remote_path = hf_hub_download(
            repo_id=repo_id, filename="manifest.json", repo_type="dataset", token=token
        )
        remote = read_json(Path(remote_path))
        merged["models"].update(remote.get("models", {}))
    except (EntryNotFoundError, RepositoryNotFoundError, FileNotFoundError):
        log.info("no remote manifest yet; creating one")
    merged["models"][tier] = local_manifest["models"][tier]
    merged["updated_at"] = iso_z(utc_now())
    with tempfile.TemporaryDirectory() as tmp:
        manifest_file = Path(tmp) / "manifest.json"
        write_json(manifest_file, merged)
        api.upload_file(
            path_or_fileobj=manifest_file,
            path_in_repo="manifest.json",
            repo_id=repo_id,
            repo_type="dataset",
            commit_message=f"manifest: {tier} {merged['models'][tier]['version']}",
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
    parser.add_argument("--tier", choices=("lite", "deep"), default="lite")
    parser.add_argument("--repo-id", default=os.getenv("HF_REPO_ID", "melodyflow/melodyflow"))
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
    )
    print(json.dumps(result, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
