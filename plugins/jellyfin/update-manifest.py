#!/usr/bin/env python3
"""Update Jellyfin repository manifest files from a built plugin zip.

Computes the MD5 checksum of the zip, builds the release asset URL, and
prepends (or replaces, for the same plugin version) the top entry in the
``versions`` list of every manifest passed on the command line. All
manifests are written with identical bytes taken from the first manifest,
so the site copy and the plugin copy cannot drift apart.

Idempotent: if a manifest already has an entry for the same version with
the same checksum and source URL, its timestamp and changelog are kept,
so rerunning with the same zip produces no diff.

Usage:
    update-manifest.py --zip dist/melodybrain-jellyfin-1.0.0-beta9.zip \
        --tag v1.0.0-beta9 --version 0.9.0.9 \
        --manifest manifest.json --manifest ../../site/plugins/jellyfin/manifest.json
"""

import argparse
import hashlib
import json
import re
import sys
from datetime import datetime, timezone
from pathlib import Path

DEFAULT_IMAGE_URL = (
    "https://brain.melodybridge.app/assets/melodybrain-plugin-icon.png"
)
REPO_SLUG = "warreth/MelodyBrain"
VERSION_RE = re.compile(r"^\d+\.\d+\.\d+\.\d+$")


def md5_of(path: Path) -> str:
    digest = hashlib.md5()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def load_manifest(path: Path):
    data = json.loads(path.read_text(encoding="utf-8"))
    if (
        not isinstance(data, list)
        or not data
        or not isinstance(data[0], dict)
        or not isinstance(data[0].get("versions"), list)
    ):
        raise SystemExit(f"{path}: expected a Jellyfin manifest list with a versions array")
    return data


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--zip", required=True, type=Path, help="Built plugin zip file")
    parser.add_argument("--tag", required=True, help="Git release tag, for example v1.0.0-beta9")
    parser.add_argument("--version", required=True, help="Four part plugin version, for example 0.9.0.9")
    parser.add_argument(
        "--manifest",
        required=True,
        action="append",
        type=Path,
        help="Manifest file to update (repeatable)",
    )
    parser.add_argument("--changelog", help="Changelog text (default is derived from tag and version)")
    args = parser.parse_args()

    if not VERSION_RE.match(args.version):
        parser.error(f"--version must be four numeric parts, got {args.version!r}")
    if not args.zip.is_file():
        parser.error(f"--zip file not found: {args.zip}")

    tag = args.tag if args.tag.startswith("v") else f"v{args.tag}"
    expected_zip = f"melodybrain-jellyfin-{tag[1:]}.zip"
    if args.zip.name != expected_zip:
        parser.error(f"--zip file must be named {expected_zip} for tag {tag}, got {args.zip.name}")

    checksum = md5_of(args.zip)
    source_url = f"https://github.com/{REPO_SLUG}/releases/download/{tag}/{args.zip.name}"
    changelog = args.changelog or f"MelodyBrain {tag}, plugin version {args.version}."
    timestamp = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")

    manifests = [load_manifest(path) for path in args.manifest]
    canonical = manifests[0]
    plugin = canonical[0]
    if not plugin.get("imageUrl"):
        plugin["imageUrl"] = DEFAULT_IMAGE_URL

    existing = next((v for v in plugin["versions"] if v.get("version") == args.version), None)
    if (
        existing is not None
        and existing.get("checksum") == checksum
        and existing.get("sourceUrl") == source_url
    ):
        # Same zip already recorded: keep the original timestamp and text.
        timestamp = existing.get("timestamp", timestamp)
        changelog = existing.get("changelog", changelog)

    entry = {
        "version": args.version,
        "changelog": changelog,
        "targetAbi": "12.0.0.0",
        "sourceUrl": source_url,
        "checksum": checksum,
        "timestamp": timestamp,
    }
    kept = [
        v
        for v in plugin["versions"]
        if v.get("version") != args.version and v.get("sourceUrl") != source_url
    ]
    plugin["versions"] = [entry, *kept]

    payload = json.dumps(canonical, indent=2) + "\n"
    for path in args.manifest:
        path.write_text(payload, encoding="utf-8")

    print(f"Updated {len(args.manifest)} manifest(s): version {args.version}, md5 {checksum}, url {source_url}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
