#!/usr/bin/env python3
# Copyright (c) Mahmoud Shaheen. All rights reserved.
"""Choose the integration suites the integration workflow runs for one event, split into balanced shards.

- pull_request: the integration projects the change reaches through the transitive project graph. A change to the
  workflow or to this script runs every suite, because the project graph sees neither. A base that is empty or does
  not resolve to a commit runs every suite too.
- schedule (weekly) and workflow_dispatch: every suite.

The messaging suites are left out: messaging-integration.yml runs them, and its drift report needs all of them together.

Exit codes: 0 selection printed; 1 a git or project-graph call failed; 2 usage error.
"""

from __future__ import annotations

import argparse
import json
import math
import subprocess
import sys
from pathlib import Path, PurePosixPath

REPO_ROOT = Path(__file__).resolve().parents[1]
OWN_FILES = frozenset({".github/workflows/integration.yml", "scripts/integration-scope.py"})

# Seconds a suite's module takes on a hosted runner, read from the TRX files a full run uploads; only the slow ones are
# worth listing. A wrong or missing weight unbalances the shards and never drops a suite.
DEFAULT_WEIGHT = 15
# Several modules share a runner, so a shard's tests finish in well under the sum of its weights. Each shard also pays for
# a checkout, a restore, and a build, so a small selection stays on one runner. The cap leaves the account's other
# workflows runners to start on.
SHARD_SECONDS = 420
WEIGHTS = {
    # This suite's own collections fill a runner, so it weighs a whole shard and little joins it in a full run.
    "Headless.Jobs.EntityFramework.SqlServer": SHARD_SECONDS,
    "Headless.Testing.Testcontainers": 216,
    "Headless.Jobs.EntityFramework.PostgreSql": 181,
    "Headless.Caching.Redis": 83,
    "Headless.Tus.S3": 73,
    "Headless.Sequences.SqlServer": 71,
    "Headless.Coordination.SqlServer": 70,
    "Headless.Blobs.S3": 56,
    "Headless.Coordination.Sqlite": 51,
    "Headless.Features.Storage.SqlServer": 51,
    "Headless.Encryption.SqlServer": 48,
    "Headless.Idempotency.ResponseReplay": 48,
    "Headless.Fencing.PostgreSql": 46,
    "Headless.Tus.Azure": 43,
    "Headless.DistributedLocks.Redis": 42,
    "Headless.Coordination.PostgreSql": 39,
    "Headless.Sql.SqlServer": 39,
    "Headless.AuditLog.Storage.PostgreSql": 37,
    "Headless.Idempotency.PostgreSql": 36,
    "Headless.Fencing.SqlServer": 34,
    "Headless.Idempotency.SqlServer": 33,
    "Headless.Storage.SharedSchema": 32,
    "Headless.Coordination.Redis": 31,
    "Headless.DistributedLocks.PostgreSql": 31,
    "Headless.Settings.Storage.SqlServer": 31,
}
MAX_SHARDS = 6


def _run(*command: str) -> str:
    result = subprocess.run(command, cwd=REPO_ROOT, capture_output=True, text=True, check=False)
    if result.returncode != 0:
        raise RuntimeError(f"{' '.join(command)} failed ({result.returncode}): {result.stderr.strip()}")
    return result.stdout


def _messaging_projects() -> set[str]:
    return set(_run(sys.executable, "-I", "scripts/messaging-integration-scope.py", "projects").split())


def _all_projects() -> set[str]:
    return {path.relative_to(REPO_ROOT).as_posix() for path in REPO_ROOT.glob("tests/*.Tests.Integration/*.csproj")}


def _resolves(revision: str) -> bool:
    if not revision:
        return False
    command = ["git", "rev-parse", "--verify", "--quiet", f"{revision}^{{commit}}"]
    return subprocess.run(command, cwd=REPO_ROOT, capture_output=True, check=False).returncode == 0


def _affected(base: str) -> set[str]:
    report = _run(sys.executable, "-I", "scripts/project-graph.py", "affected", "--base", base, "--transitive")
    return set(json.loads(report)["integration_tests"])


def select(event: str, base: str) -> tuple[str, set[str]]:
    if event != "pull_request":
        return f"{event} runs every suite", _all_projects()
    if not _resolves(base):
        return "no base commit to diff against", _all_projects()
    changed = set(_run("git", "diff", "--name-only", f"{base}...HEAD").splitlines())
    if changed & OWN_FILES:
        return "the workflow or its selection changed", _all_projects()
    return f"affected since {base[:12]}", _affected(base)


def weight(project: str) -> int:
    return WEIGHTS.get(PurePosixPath(project).stem.removesuffix(".Tests.Integration"), DEFAULT_WEIGHT)


def partition(projects: set[str]) -> list[dict[str, object]]:
    """Heaviest first, each to the lightest shard so far."""
    if not projects:
        return []
    count = min(MAX_SHARDS, len(projects), math.ceil(sum(map(weight, projects)) / SHARD_SECONDS))
    shards: list[list[str]] = [[] for _ in range(count)]
    for project in sorted(projects, key=lambda item: (-weight(item), item)):
        min(shards, key=lambda shard: sum(map(weight, shard))).append(project)
    return [{"name": str(index), "projects": sorted(shard)} for index, shard in enumerate(shards, start=1)]


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--event", required=True, choices=("pull_request", "schedule", "workflow_dispatch"))
    parser.add_argument("--base", default="", help="commit a pull request diffs against")
    parser.add_argument("--affected-report", type=Path, help="use this affected JSON instead of a selection; for testing")
    args = parser.parse_args(argv)

    try:
        if args.affected_report:
            report = json.loads(args.affected_report.read_text(encoding="utf-8"))
            reason, projects = "affected report", set(report["integration_tests"])
        else:
            reason, projects = select(args.event, args.base)
        projects -= _messaging_projects()
    except RuntimeError as error:
        print(f"ERROR: {error}", file=sys.stderr)
        return 1

    print(f"reason={reason}")
    print(f"count={len(projects)}")
    print(f"shards={json.dumps(partition(projects), separators=(',', ':'))}")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
