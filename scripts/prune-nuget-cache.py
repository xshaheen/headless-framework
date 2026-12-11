#!/usr/bin/env python3
# Copyright (c) Mahmoud Shaheen. All rights reserved.
"""Prune unreferenced NuGet package versions from the global NuGet cache before CI saves it.

GitHub Actions' restore-keys fallback restores the previous cache and `dotnet restore` adds upgraded
package versions on top of it. Saving the union on every package bump caused `~/.nuget/packages` to
grow past 2.4 GB (nearly exhausting the 10 GB repository cache budget and adding ~50-68s to every
job). Running this script right before `actions/cache/save` removes every `<pkg>/<version>` folder
not referenced by the repository's lock files, restored assets files, or global.json MSBuild SDKs.

Standard library only so it runs on a bare CI runner without a virtual environment.
"""

from __future__ import annotations

import argparse
import json
import os
import shutil
import sys
from pathlib import Path

SKIP_DIRS = {".git", "artifacts", "bin", "node_modules"}


def active_packages(repo_root: Path, include_tools: bool) -> set[tuple[str, str]]:
    """Collect every (package_id_lower, version_lower) actively referenced by the repository."""
    keep: set[tuple[str, str]] = set()

    for root, dirs, files in os.walk(repo_root):
        dirs[:] = [d for d in dirs if d not in SKIP_DIRS]
        root_path = Path(root)
        if "packages.lock.json" in files:
            _collect_lock_file(root_path / "packages.lock.json", keep)
        if "project.assets.json" in files:
            _collect_assets_file(root_path / "project.assets.json", keep)

    global_json = repo_root / "global.json"
    if global_json.is_file():
        data = json.loads(global_json.read_text(encoding="utf-8"))
        for name, version in data.get("msbuild-sdks", {}).items():
            if isinstance(version, str) and version:
                keep.add((name.lower(), version.lower()))

    if include_tools:
        for candidate in (repo_root / "dotnet-tools.json", repo_root / ".config" / "dotnet-tools.json"):
            if candidate.is_file():
                data = json.loads(candidate.read_text(encoding="utf-8"))
                for name, info in data.get("tools", {}).items():
                    version = info.get("version") if isinstance(info, dict) else None
                    if isinstance(version, str) and version:
                        keep.add((name.lower(), version.lower()))

    return keep


def _collect_lock_file(path: Path, keep: set[tuple[str, str]]) -> None:
    data = json.loads(path.read_text(encoding="utf-8"))
    for deps in data.get("dependencies", {}).values():
        if not isinstance(deps, dict):
            continue
        for name, info in deps.items():
            if not isinstance(info, dict):
                continue
            version = info.get("resolved")
            if isinstance(version, str) and version:
                keep.add((name.lower(), version.lower()))


def _collect_assets_file(path: Path, keep: set[tuple[str, str]]) -> None:
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        return
    for key, info in data.get("libraries", {}).items():
        if not isinstance(info, dict) or info.get("type") != "package":
            continue
        if "/" in key:
            name, version = key.split("/", 1)
            keep.add((name.lower(), version.lower()))


def dir_size(path: Path) -> int:
    total = 0
    for root, _, files in os.walk(path):
        for name in files:
            try:
                total += (Path(root) / name).lstat().st_size
            except OSError:
                pass
    return total


def prune_cache(cache_dir: Path, keep: set[tuple[str, str]], dry_run: bool) -> tuple[int, int, int, int]:
    """Delete unreferenced `<pkg>/<version>` directories under `cache_dir`."""
    if not cache_dir.is_dir():
        return (0, 0, 0, 0)

    kept_count = 0
    removed_count = 0
    freed_bytes = 0
    kept_bytes = 0

    for pkg_dir in sorted(cache_dir.iterdir()):
        if not pkg_dir.is_dir():
            continue
        pkg_name = pkg_dir.name.lower()
        remaining_versions = 0
        for ver_dir in sorted(pkg_dir.iterdir()):
            if not ver_dir.is_dir():
                remaining_versions += 1
                continue
            key = (pkg_name, ver_dir.name.lower())
            if key in keep:
                kept_count += 1
                kept_bytes += dir_size(ver_dir)
                remaining_versions += 1
            else:
                removed_count += 1
                freed_bytes += dir_size(ver_dir)
                if not dry_run:
                    shutil.rmtree(ver_dir, ignore_errors=True)
        if remaining_versions == 0 and not dry_run:
            shutil.rmtree(pkg_dir, ignore_errors=True)

    return (kept_count, removed_count, kept_bytes, freed_bytes)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo-root", type=Path, default=Path(__file__).resolve().parents[1])
    parser.add_argument(
        "--cache-dir",
        type=Path,
        default=Path(os.environ.get("NUGET_PACKAGES") or (Path.home() / ".nuget" / "packages")),
    )
    parser.add_argument("--include-tools", action="store_true", help="keep dotnet-tools.json packages as well")
    parser.add_argument("--dry-run", action="store_true", help="report what would be pruned without deleting")
    args = parser.parse_args()

    keep = active_packages(args.repo_root.resolve(), include_tools=args.include_tools)
    if not keep:
        print("[prune-nuget-cache] refused to prune: no active packages discovered", file=sys.stderr)
        return 1

    kept, removed, kept_bytes, freed_bytes = prune_cache(args.cache_dir, keep, dry_run=args.dry_run)
    action = "would remove" if args.dry_run else "removed"
    print(
        f"[prune-nuget-cache] kept {kept} package(s) ({kept_bytes / 1048576:.1f} MB), "
        f"{action} {removed} stale package(s) ({freed_bytes / 1048576:.1f} MB)",
        file=sys.stderr,
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
