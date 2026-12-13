#!/usr/bin/env python3
# Copyright (c) Mahmoud Shaheen. All rights reserved.
"""Fail on any public API change, and on a new or removed package, in the packable projects a branch changed.

Two comparisons, each between packages packed locally from git history (never from a feed, never from a file the
branch can edit):

- trusted class: this branch against its merge base with --base, so unreleased work already on the base does not
  count against the branch;
- release precondition: this branch against the last release tag (the newest bare X.Y.Z tag reachable from HEAD,
  the tags MinVer versions from), so a release cut from this head ships no public API change the owner has not seen.

Each pair of packages goes through the SDK's package-validation task in strict baseline mode (scripts/api-check.proj),
so an added member fails as well as a removed or changed one. A CompatibilitySuppressions.xml, an ApiCompat or NoWarn
property, or a package-validation switch in the branch changes nothing here: the comparison takes none of them.

Baseline packages are cached by commit tree under the repository's common git directory, which every worktree shares
and no commit can write.

Exit codes: 0 pass (or findings under --mode warn), 1 the check could not run, 2 usage, 3 findings, 4 missing tool.
"""

from __future__ import annotations

import argparse
import importlib.util
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
from dataclasses import asdict, dataclass, field
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[1]
COMPARE_PROJECT = REPO_ROOT / "scripts" / "api-check.proj"
RELEASE_TAG = re.compile(r"^\d+\.\d+\.\d+$")
# path(line,col): error CP0002: message [project]. CP rules compare APIs; PKV rules compare the package's assets, such
# as a target framework the package stopped shipping.
DIFFERENCE = re.compile(r": error (?P<id>(?:CP|PKV)\d+): (?P<message>.*?)(?: \[[^\]]*\])?$")
ADDED = re.compile(r"^(?P<what>.*?) exists on (?!\[Baseline\]).* but not on \[Baseline\] .*$")
REMOVED = re.compile(r"^(?P<what>.*?) exists on \[Baseline\] .* but not on .*$")
# Baseline packs differ from the branch's build only in being history: a warning a newer audit or analyzer adds since
# then is not this branch's to fix, and package validation of the old project's own settings is what this check
# replaces. None of these switches changes the compiled public surface.
BASELINE_PACK_ARGS = [
    "-p:TreatWarningsAsErrors=false",
    "-p:MSBuildTreatWarningsAsErrors=false",
    "-p:NuGetAudit=false",
    "-p:EnablePackageValidation=false",
]
KEEP_CACHED_TREES = 20


class CheckError(Exception):
    """The check could not reach a verdict; exit 1 with the message."""


@dataclass
class Finding:
    project: str
    kind: str  # "api", "new package", "removed package"
    details: list[str] = field(default_factory=list)


@dataclass
class Comparison:
    name: str  # "trusted class" or "release precondition"
    against: str  # what the branch was compared with, for the report
    commit: str
    projects: list[str]
    findings: list[Finding] = field(default_factory=list)
    reason: str = ""

    @property
    def result(self) -> str:
        return "fail" if self.findings else "pass"


def git(*args: str, check: bool = True) -> str:
    result = subprocess.run(["git", "-c", "core.quotePath=false", *args], cwd=REPO_ROOT, capture_output=True, text=True)
    if check and result.returncode != 0:
        raise CheckError(f"git {' '.join(args)} failed: {result.stderr.strip()}")
    return result.stdout.strip() if result.returncode == 0 else ""


def resolve_commit(ref: str) -> str:
    sha = git("rev-parse", "--verify", "-q", f"{ref}^{{commit}}", check=False)
    if not sha:
        raise CheckError(f"{ref} does not resolve to a commit. Fetch it, or pass another ref.")
    return sha


def version_key(tag: str) -> tuple[int, ...]:
    return tuple(int(part) for part in tag.split("."))


def last_release_tag() -> str:
    tags = [tag for tag in git("tag", "--merged", "HEAD").splitlines() if RELEASE_TAG.match(tag)]
    if not tags:
        raise CheckError(
            "no release tag (X.Y.Z) is reachable from HEAD, so the release precondition cannot be judged. "
            "A clone without tags fails closed: run `git fetch --tags origin`, then rerun."
        )
    return max(tags, key=version_key)


def load_project_graph():  # noqa: ANN201 - the module is loaded from a file, so it has no importable type
    """scripts/project-graph.py as a module, so the selection matches the gate's own affected set exactly."""
    spec = importlib.util.spec_from_file_location("project_graph", REPO_ROOT / "scripts" / "project-graph.py")
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    # dataclasses resolve a class's module through sys.modules while the module is still executing.
    sys.modules["project_graph"] = module
    spec.loader.exec_module(module)
    return module


def changed_src_projects(graph_base: str, files: list[str] | None) -> list[str]:
    """The src/ projects whose public API this change can alter: the projects project-graph.py selects as changed
    (their own files, an imported build file, or a build-wide file changed), plus the direct consumers of a changed
    source generator or analyzer, whose generated code can be public API of the consumer."""
    graph = load_project_graph()
    try:
        projects = graph.load_graph()
        report = graph.select_affected(graph_base, projects, files, narrow_package_versions=True)
    except subprocess.CalledProcessError as error:
        raise CheckError(f"project-graph.py could not select the changed projects: {(error.stderr or '').strip()}") from error
    changed = set(report["changed_projects"])
    generators = {key for key in changed if graph.is_analyzer_or_generator(key)}
    consumers = {dependent for key in generators for dependent in projects[key].dependents}
    return sorted(key for key in changed | consumers if projects[key].kind == "src")


def files_since(commit: str) -> list[str]:
    """Every path that differs between COMMIT and the working tree, untracked files included. Renames read as a
    deletion and an addition, so a moved project counts at its old path as well as its new one."""
    changed = git("diff", "--no-renames", "--name-only", commit).splitlines()
    untracked = git("ls-files", "--others", "--exclude-standard").splitlines()
    return sorted({line for line in changed + untracked if line})


def deleted_src_projects(commit: str) -> list[str]:
    """src/ project files present at COMMIT and gone from the working tree; each may have been a package there."""
    deleted = git("diff", "--no-renames", "--name-only", "--diff-filter=D", commit, "--", "src").splitlines()
    return [line for line in deleted if line.endswith(".csproj")]


def exists_at(commit: str, path: str) -> bool:
    return subprocess.run(["git", "cat-file", "-e", f"{commit}:{path}"], cwd=REPO_ROOT, capture_output=True).returncode == 0


def cache_root() -> Path:
    common = Path(git("rev-parse", "--git-common-dir"))
    if not common.is_absolute():
        common = (REPO_ROOT / common).resolve()
    return common / "headless-api-check"


def cache_name(project: str) -> str:
    return project.replace("/", "__")


def prune_cache(root: Path) -> None:
    if not root.is_dir():
        return
    trees = sorted((p for p in root.iterdir() if p.is_dir()), key=lambda p: p.stat().st_mtime, reverse=True)
    for stale in trees[KEEP_CACHED_TREES:]:
        shutil.rmtree(stale, ignore_errors=True)


class Packer:
    def __init__(self, logs: Path, configuration: str) -> None:
        self.logs = logs
        self.configuration = configuration
        self.cache = cache_root()

    def _pack(self, cwd: Path, project: str, out: Path, extra: list[str], label: str) -> Path | None:
        """Packs PROJECT into OUT and returns the package, or None when the project is not packable."""
        out.mkdir(parents=True, exist_ok=True)
        self.logs.mkdir(parents=True, exist_ok=True)
        log = self.logs / f"pack-{label}-{cache_name(project)}.log"
        command = ["dotnet", "pack", project, "-c", self.configuration, "-o", str(out), "-nologo", "-v:q", *extra]
        with log.open("w", encoding="utf-8") as handle:
            code = subprocess.run(command, cwd=cwd, stdout=handle, stderr=subprocess.STDOUT).returncode
        if code != 0:
            tail = "\n".join(log.read_text(encoding="utf-8", errors="replace").splitlines()[-20:])
            raise CheckError(f"could not pack {project} ({label}); log: {log}\n{tail}")
        packages = [p for p in out.glob("*.nupkg") if not p.name.endswith(".symbols.nupkg")]
        if len(packages) > 1:
            raise CheckError(f"packing {project} ({label}) produced {len(packages)} packages; expected one")
        return packages[0] if packages else None

    def head(self, projects: list[str], built: bool, out_root: Path) -> dict[str, Path | None]:
        """Packs the working tree, uncommitted changes included. BUILT reuses the outputs the gate's build stage just
        wrote, since a pack with other global properties would compile the closure again."""
        extra = ["-p:EnablePackageValidation=false"] + (["--no-build", "--no-restore"] if built else [])
        packages: dict[str, Path | None] = {}
        for project in projects:
            if not (REPO_ROOT / project).is_file():
                packages[project] = None
                continue
            packages[project] = self._pack(REPO_ROOT, project, out_root / cache_name(project), extra, "head")
        return packages

    def at(self, commit: str, projects: list[str], label: str) -> dict[str, Path | None]:
        """Packs PROJECTS as they were at COMMIT in a temporary worktree, reusing packages cached for that tree."""
        folder = self.cache / git("rev-parse", f"{commit}^{{tree}}")
        packages: dict[str, Path | None] = {}
        missing: list[str] = []
        for project in projects:
            cached, absent = folder / f"{cache_name(project)}.nupkg", folder / f"{cache_name(project)}.none"
            if not exists_at(commit, project) or absent.is_file():
                packages[project] = None
            elif cached.is_file():
                packages[project] = cached
            else:
                missing.append(project)
        if not missing:
            return packages

        folder.mkdir(parents=True, exist_ok=True)
        worktree = Path(tempfile.mkdtemp(prefix="headless-api-check-base."))
        git("worktree", "add", "--force", "--detach", str(worktree), commit)
        try:
            for project in missing:
                packed = self._pack(worktree, project, worktree / ".api-check-out" / cache_name(project), BASELINE_PACK_ARGS, label)
                if packed is None:
                    (folder / f"{cache_name(project)}.none").write_text(project + "\n", encoding="utf-8")
                    packages[project] = None
                    continue
                # Copy beside the final name, then rename, so a run in another worktree never reads half a package.
                target = folder / f"{cache_name(project)}.nupkg"
                staging = folder / f".{cache_name(project)}.{os.getpid()}.tmp"
                shutil.copyfile(packed, staging)
                os.replace(staging, target)
                packages[project] = target
        finally:
            git("worktree", "remove", "--force", str(worktree), check=False)
            shutil.rmtree(worktree, ignore_errors=True)
            git("worktree", "prune", check=False)
        prune_cache(self.cache)
        return packages


def classify(message: str, rule: str) -> str:
    if added := ADDED.match(message):
        return f"added: {added.group('what')} ({rule})"
    if removed := REMOVED.match(message):
        return f"removed: {removed.group('what')} ({rule})"
    return f"changed: {message} ({rule})"


def differences(output: str) -> list[str]:
    """Each difference the comparison's MSBuild output names, as `added: ...`, `removed: ...` or `changed: ...`."""
    return sorted({classify(match.group("message"), match.group("id")) for line in output.splitlines() if (match := DIFFERENCE.search(line))})


def compare(package: Path, baseline: Path, log: Path) -> list[str]:
    """Each public API difference between the two packages, as `added: ...`, `removed: ...` or `changed: ...`."""
    command = [
        "dotnet", "msbuild", "-noAutoResponse", "-nologo", "-v:m", str(COMPARE_PROJECT),
        f"-p:Package={package}", f"-p:BaselinePackage={baseline}",
    ]  # fmt: skip
    result = subprocess.run(command, cwd=REPO_ROOT, capture_output=True, text=True)
    output = result.stdout + result.stderr
    log.parent.mkdir(parents=True, exist_ok=True)
    log.write_text(output, encoding="utf-8")
    found = differences(output)
    if result.returncode != 0 and not found:
        raise CheckError(f"the comparison of {package.name} with {baseline.name} failed without naming a difference; log: {log}")
    return found


def judge(comparison: Comparison, head: dict[str, Path | None], base: dict[str, Path | None], logs: Path) -> None:
    for project in comparison.projects:
        mine, theirs = head.get(project), base.get(project)
        if mine and theirs:
            found = compare(mine, theirs, logs / f"compare-{comparison.name.replace(' ', '-')}-{cache_name(project)}.log")
            if found:
                comparison.findings.append(Finding(project, "api", found))
        elif mine:
            why = "absent" if not exists_at(comparison.commit, project) else "not packable"
            comparison.findings.append(Finding(project, "new package", [f"{project} is {why} at {comparison.against}"]))
        elif theirs:
            why = "deleted" if not (REPO_ROOT / project).is_file() else "no longer packable"
            comparison.findings.append(Finding(project, "removed package", [f"{project} is {why} on this branch"]))


def render(comparisons: list[Comparison], mode: str) -> list[str]:
    lines: list[str] = []
    for comparison in comparisons:
        scope = f"{len(comparison.projects)} project(s)" if comparison.projects else "no packable project changed"
        lines.append(f"[api-check] {comparison.name}: this branch against {comparison.against} ({scope}): {comparison.result.upper()}")
        if comparison.reason:
            lines.append(f"[api-check]   reason: {comparison.reason}")
        for finding in comparison.findings:
            lines.append(f"[api-check]   {finding.kind}: {finding.project}")
            lines += [f"[api-check]     {detail}" for detail in finding.details]
    if not any(c.findings for c in comparisons):
        lines.append("[api-check] result: PASS (no public API change, new package, or removed package)")
    else:
        verdict = "WARN" if mode == "warn" else "FAIL"
        lines.append(f"[api-check] result: {verdict} ({'; '.join(f'{c.name}: {c.result}' for c in comparisons)})")
    lines.append("[api-check] the check compares assembly API and the package set only; a changed default or behavior passes it.")
    return lines


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--base", default="origin/main", help="the branch's base; the trusted class compares with the merge base")
    parser.add_argument("--tag", help="the release tag to compare with (default: the newest X.Y.Z tag reachable from HEAD)")
    parser.add_argument(
        "--release-scope",
        choices=("branch", "all"),
        default="all",
        help="branch: the release comparison covers the projects this branch changed; all: every project changed since the tag",
    )
    parser.add_argument("--head-built", action="store_true", help="pack the working tree's existing build outputs (--no-build)")
    parser.add_argument("--configuration", default="Release")
    parser.add_argument("--mode", choices=("fail", "warn"), default="fail", help="warn: report findings and exit 0")
    parser.add_argument(
        "--out-dir",
        type=Path,
        default=REPO_ROOT / "artifacts" / "api-check",
        help="write api-check.json, the head packages, and the pack and compare logs here, replacing an earlier run's (default: artifacts/api-check)",
    )
    parser.add_argument("--list-projects", action="store_true", help="print the projects each comparison would pack, then exit")
    args = parser.parse_args()
    if args.head_built and args.release_scope == "all":
        parser.error("--head-built packs only what the gate built, so it needs --release-scope branch")

    for tool in ("git", "dotnet"):
        if shutil.which(tool) is None:
            print(f"[api-check] {tool} is not on PATH", file=sys.stderr)
            return 4

    out_dir: Path = args.out_dir
    out_dir.mkdir(parents=True, exist_ok=True)
    # Clear only what this check writes, so a mistaken --out-dir never loses anything else.
    for stale in ("head", "logs"):
        shutil.rmtree(out_dir / stale, ignore_errors=True)
    (out_dir / "api-check.json").unlink(missing_ok=True)
    logs = out_dir / "logs"
    try:
        base_commit = resolve_commit(args.base)
        merge_base = git("merge-base", base_commit, "HEAD")
        tag = args.tag or last_release_tag()
        tag_commit = resolve_commit(tag)

        trusted_projects = sorted(set(changed_src_projects(args.base, None)) | set(deleted_src_projects(merge_base)))
        if args.release_scope == "branch":
            release_projects = trusted_projects
        else:
            release_projects = sorted(set(changed_src_projects(tag, files_since(tag_commit))) | set(deleted_src_projects(tag_commit)))

        trusted = Comparison("trusted class", f"its merge base {merge_base[:12]} with {args.base}", merge_base, trusted_projects)
        release = Comparison("release precondition", f"the last release tag {tag} ({tag_commit[:12]})", tag_commit, release_projects)
        if args.list_projects:
            for comparison in (trusted, release):
                print(f"{comparison.name}: " + " ".join(comparison.projects))
            return 0

        packer = Packer(logs, args.configuration)
        head_projects = sorted(set(trusted_projects) | set(release_projects))
        head = packer.head(head_projects, args.head_built, out_dir / "head") if head_projects else {}
        if trusted_projects:
            judge(trusted, head, packer.at(merge_base, trusted_projects, "merge-base"), logs)
        if release_projects:
            judge(release, head, packer.at(tag_commit, release_projects, "release-tag"), logs)
    except CheckError as error:
        print(f"[api-check] ERROR: {error}", file=sys.stderr)
        return 1

    if trusted.findings:
        trusted.reason = "this branch changes public API or the package set; a change outside the trusted class needs the owner"
    if release.findings:
        release.reason = (
            f"the base holds unreleased public API changes since {tag} that this branch did not make; release them with the owner first"
            if not trusted.findings
            else f"public API differs from {tag}, including this branch's own changes"
        )

    comparisons = [trusted, release]
    print("\n".join(render(comparisons, args.mode)))
    failed = any(c.findings for c in comparisons)
    report = {
        "result": args.mode if failed else "pass",
        "mode": args.mode,
        "comparisons": [asdict(c) | {"result": c.result} for c in comparisons],
    }
    (out_dir / "api-check.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    return 3 if failed and args.mode == "fail" else 0


if __name__ == "__main__":
    sys.exit(main())
