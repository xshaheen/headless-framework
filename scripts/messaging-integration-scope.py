#!/usr/bin/env python3
# Copyright (c) Mahmoud Shaheen. All rights reserved.
"""Choose what the messaging integration workflow runs for one event.

The messaging integration suites need Docker, brokers, and minutes per suite, so the required pull-request checks never
run them. messaging-integration.yml runs them beside those checks, and this script decides each run:

- pull_request and push to main: every leg when the change reaches any leg's integration project through the
  transitive project graph, else none. A change to a shared package messaging builds on reaches the legs as surely as
  a change to messaging itself, which a path filter would miss. A run takes every leg rather than the affected ones
  because the drift report can only judge a simulator cell once every real broker behind it has run. No chaos and no
  quarantine check. With --repository, a push whose exact code already passed every leg on its pull request runs none:
  the commit's tree equals the pull request head's, the head holds the commit's parent, and that head has a successful
  run in which every leg succeeded. Anything less, and any GitHub failure, runs every leg.
- schedule (weekly): every leg, chaos at full sizes, and the quarantine check.
- workflow_dispatch: everything, at the requested chaos sizes.

The leg list lives here, once: the Makefile reads it through `projects`, and the workflow takes its matrix from
`select`. A transport and its storage combinations share one leg: each leg pays a fixed checkout, restore, and build
cost that is often longer than a combination suite's tests, so the combinations run after their transport on the same
runner. A leg's projects run in order, each writes its own TRX file named by assembly, and the drift report keys its
results by assembly, so it reads a shared leg as it would separate legs. A base that is empty or does not resolve to a commit (a new branch, history rewritten) selects every leg.

Exit codes: 0 selection printed; 1 the affected-set computation failed; 2 usage error.
"""

from __future__ import annotations

import argparse
import json
import subprocess
import sys
from dataclasses import asdict, dataclass
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[1]
WORKFLOW = "messaging-integration.yml"
# The matrix job's name in that workflow, before the leg's own name.
LEG_JOB_PREFIX = "Messaging integration · "


@dataclass(frozen=True)
class Leg:
    name: str
    projects: tuple[str, ...]
    tz: str = "UTC"


def _integration(*projects: str) -> tuple[str, ...]:
    return tuple(f"tests/{project}.Tests.Integration/{project}.Tests.Integration.csproj" for project in projects)


LEGS: tuple[Leg, ...] = (
    # Runs for its emulator profile; the real-namespace tests need a credential and have their own dispatch workflow.
    Leg("azure-service-bus-emulator", _integration("Headless.Messaging.AzureServiceBus")),
    Leg("aws", _integration("Headless.Messaging.Aws", "Headless.Messaging.AwsPostgreSql")),
    Leg("kafka", _integration("Headless.Messaging.Kafka", "Headless.Messaging.KafkaPostgreSql")),
    Leg("nats", _integration("Headless.Messaging.Nats", "Headless.Messaging.NatsPostgreSql")),
    Leg(
        "rabbitmq",
        _integration(
            "Headless.Messaging.RabbitMq", "Headless.Messaging.RabbitMqPostgreSql", "Headless.Messaging.RabbitMqSqlServer"
        ),
    ),
    Leg("redis", _integration("Headless.Messaging.Redis", "Headless.Messaging.RedisPostgreSql")),
    Leg("storage-postgresql", _integration("Headless.Messaging.Storage.PostgreSql")),
    # Runners are UTC, which hides code that trusts DateTime.Kind or a local offset. Schedules, leases and retry times
    # are stored here, so this suite runs a second time in a DST-observing zone east of UTC.
    Leg("storage-postgresql-cairo", _integration("Headless.Messaging.Storage.PostgreSql"), "Africa/Cairo"),
    # The test harness's reset suite runs against SQL Server and PostgreSQL; it shares the SQL Server leg, whose runner
    # already pulls the larger of the two images.
    Leg("storage-sqlserver", _integration("Headless.Messaging.Storage.SqlServer", "Headless.Messaging.Testing")),
    Leg("entityframework", _integration("Headless.EntityFramework.Messaging")),
)


@dataclass(frozen=True)
class Selection:
    mode: str
    reason: str
    legs: tuple[Leg, ...]
    run_chaos: bool
    chaos_profile: str
    run_quarantine: bool

    def outputs(self) -> dict[str, str]:
        return {
            "mode": self.mode,
            "reason": self.reason,
            "legs": json.dumps([asdict(leg) for leg in self.legs], separators=(",", ":")),
            "run_legs": _flag(bool(self.legs)),
            "run_chaos": _flag(self.run_chaos),
            "chaos_profile": self.chaos_profile,
            "run_quarantine": _flag(self.run_quarantine),
        }


def _flag(value: bool) -> str:
    return "true" if value else "false"


def _resolves(revision: str) -> str | None:
    if not revision:
        return None
    result = subprocess.run(
        ["git", "rev-parse", "--verify", "--quiet", f"{revision}^{{commit}}"],
        cwd=REPO_ROOT,
        capture_output=True,
        text=True,
        check=False,
    )
    return result.stdout.strip() if result.returncode == 0 else None


def _affected_report(base: str) -> dict:
    result = subprocess.run(
        [sys.executable, "-I", str(REPO_ROOT / "scripts" / "project-graph.py"), "affected", "--base", base, "--transitive"],
        cwd=REPO_ROOT,
        capture_output=True,
        text=True,
        check=False,
    )
    if result.returncode != 0:
        raise RuntimeError(f"project-graph.py affected failed ({result.returncode}): {result.stderr.strip()}")
    return json.loads(result.stdout)


class NotProven(Exception):
    """No pull request run proves the pushed code; the message says why."""


def _git(*arguments: str) -> str:
    result = subprocess.run(["git", *arguments], cwd=REPO_ROOT, capture_output=True, text=True, check=False)
    if result.returncode != 0:
        raise NotProven(f"git {' '.join(arguments)} failed: {result.stderr.strip()}")
    return result.stdout.strip()


def _api(gh: str, path: str) -> Any:
    try:
        result = subprocess.run([gh, "api", path], capture_output=True, text=True, timeout=30, check=False)
    except (OSError, subprocess.TimeoutExpired) as error:
        raise NotProven(f"gh api {path}: {error}") from error
    if result.returncode != 0:
        raise NotProven(f"gh api {path} exited {result.returncode}: {result.stderr.strip()}")
    try:
        return json.loads(result.stdout)
    except json.JSONDecodeError as error:
        raise NotProven(f"gh api {path} returned invalid JSON") from error


def _passed_on_pull_request(gh: str, repository: str, commit: str) -> str:
    """Names the pull request run that passed every leg on exactly COMMIT's code, or raises NotProven.

    A pull request run tests its head merged with main as main was then. That merge is COMMIT's code only when the head
    already held COMMIT's parent, so main had nothing to add, and the two trees are equal.
    """
    sha, tree, parent = (_git("rev-parse", "--verify", f"{commit}{suffix}") for suffix in ("^{commit}", "^{tree}", "^1"))
    merged = [
        pull
        for pull in _api(gh, f"repos/{repository}/commits/{sha}/pulls")
        if pull["merge_commit_sha"] == sha and pull["base"]["ref"] == "main"
    ]
    if len(merged) != 1:
        raise NotProven(f"{len(merged)} pull requests merged as {sha[:12]}")
    number, head = merged[0]["number"], merged[0]["head"]["sha"]
    if _api(gh, f"repos/{repository}/git/commits/{head}")["tree"]["sha"] != tree:
        raise NotProven(f"#{number} merged code that differs from its head")
    if _api(gh, f"repos/{repository}/compare/{parent}...{head}?per_page=1")["behind_by"] != 0:
        raise NotProven(f"#{number} was behind main when it merged")
    runs = _api(gh, f"repos/{repository}/actions/workflows/{WORKFLOW}/runs?event=pull_request&head_sha={head}&status=success")
    for run in runs["workflow_runs"]:
        jobs = _api(gh, f"repos/{repository}/actions/runs/{run['id']}/jobs?per_page=100")["jobs"]
        passed = {job["name"] for job in jobs if job["conclusion"] == "success"}
        # A run that selected no leg succeeds too, and proves nothing.
        if all(f"{LEG_JOB_PREFIX}{leg.name}" in passed for leg in LEGS):
            return f"#{number} already passed every leg on this code: {run['html_url']}"
    raise NotProven(f"no run of #{number} passed every leg on its last commit")


def select(
    event: str, base: str, chaos_profile: str, affected: dict | None, repository: str = "", gh: str = "gh"
) -> Selection:
    """Decides the run. `affected` is the transitive affected report against `base`; a change event computes it when absent."""
    if event == "workflow_dispatch":
        return Selection("full", "dispatched", LEGS, True, chaos_profile or "full", True)

    if event == "schedule":
        return Selection("full", "weekly full run", LEGS, True, "full", True)

    # pull_request or push
    base_commit = _resolves(base)
    if base_commit is None:
        return Selection("legs", "no base commit to diff against", LEGS, False, "smoke", False)
    if affected is None:
        affected = _affected_report(base_commit)
    tests = set(affected.get("integration_tests", []))
    reached = [leg.name for leg in LEGS if any(project in tests for project in leg.projects)]
    if not reached:
        return Selection("none", f"no messaging suite affected since {base_commit[:12]}", (), False, "smoke", False)
    if event == "push" and repository:
        try:
            return Selection("proven", _passed_on_pull_request(gh, repository, "HEAD"), (), False, "smoke", False)
        except (NotProven, KeyError, TypeError) as error:
            # A KeyError or TypeError is an answer of an unexpected shape, which proves nothing either.
            print(f"[messaging-scope] running every leg: {error or type(error).__name__}", file=sys.stderr)
    return Selection("legs", f"affected since {base_commit[:12]}: {', '.join(reached)}", LEGS, False, "smoke", False)


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("projects", help="print each distinct leg project, one per line")
    chooser = commands.add_parser("select", help="print the run's selection as key=value lines for $GITHUB_OUTPUT")
    chooser.add_argument("--event", required=True, choices=("pull_request", "push", "schedule", "workflow_dispatch"))
    chooser.add_argument(
        "--base", default="", help="commit a change event diffs against: the pull request's base, or the push's previous head"
    )
    chooser.add_argument("--chaos-profile", default="", choices=("", "full", "smoke"))
    chooser.add_argument(
        "--affected-report",
        type=Path,
        help="use this transitive affected JSON instead of computing it; for testing the selection",
    )
    chooser.add_argument(
        "--repository", default="", help="owner/name whose pull request runs can prove a push; empty never skips a push"
    )
    chooser.add_argument("--gh", default="gh", help="the GitHub CLI to query it with (default: gh)")
    args = parser.parse_args(argv)

    if args.command == "projects":
        for project in dict.fromkeys(project for leg in LEGS for project in leg.projects):
            print(project)
        return 0

    affected = json.loads(args.affected_report.read_text(encoding="utf-8")) if args.affected_report else None
    try:
        selection = select(args.event, args.base, args.chaos_profile, affected, args.repository, args.gh)
    except RuntimeError as error:
        print(f"ERROR: {error}", file=sys.stderr)
        return 1

    for key, value in selection.outputs().items():
        print(f"{key}={value}")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
