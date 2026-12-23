#!/usr/bin/env python3
# Copyright (c) Mahmoud Shaheen. All rights reserved.
"""Compares what each unit test module cost, in CPU-seconds and peak memory, with eng/test-cost-baseline.txt.

A suite gets expensive one module at a time: a host built per test instead of per class, a data set ten times larger
than the case needs, a poll that spins. Every one of them passes its tests. CI runs the unit modules on identical
machines and `scripts/proof.py run` records each module's cost in resources.jsonl, so a module that costs clearly more
than it did in the baseline's runs is named in the change that made it so.

A module is reported when it passes its limit, and the limits come from measured noise. The baseline holds the highest
cost seen for a module across several runs of the same code:
  CPU     that highest cost x 1.25 + 3 CPU-seconds. One machine can be slower than the last, which raises every module
          alike, so the limit first rises by the run's median ratio to the baseline, up to 1.25 times. It never falls:
          a change that makes most modules cheaper must not make the others look expensive. With too few steady
          modules to tell, the limit takes the whole 1.25.
  memory  the highest peak x 1.25 + 100 MiB. A slower machine does not use more memory, so nothing scales it.
A run whose median ratio passes 1.25 is reported as a whole: something every module shares got more expensive.
A module without a line is reported when it alone passes 10 CPU-seconds or 500 MiB, so a costly new module is a
decision; a cheap one needs no line until the next baseline.

The figures cover the test host processes alone. A build or a container that a test starts is not counted, and a module
loses the CPU time of its last sampling interval.

Commands:
  check     Compare the resources.jsonl files under DIR with the baseline. A finding is a warning by default: make the
            module cheaper, or say in the pull request what the cost buys. `--gate fail` turns it into exit 3.
  baseline  Write the baseline from three or more runs of the same code, one directory each. It first holds every run
            to a baseline made of the others and refuses to write when that reports a module, because limits that the
            same code breaks would be noise; add runs, or find out why the module's cost varies.

Exit codes: 0 holds, or the findings are warnings; 3 a finding with `--gate fail`, or runs that disagree; 2 usage error.
Standard library only.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import sys
from collections.abc import Iterable
from dataclasses import dataclass
from pathlib import Path
from statistics import median

REPO_ROOT = Path(__file__).resolve().parents[1]
BASELINE = REPO_ROOT / "eng" / "test-cost-baseline.txt"
BASELINE_COMMAND = "make test-cost-baseline RUNS='<id> <id> <id>'"
RESOURCES = "resources.jsonl"
UNIT_MODULE = re.compile(r"[\w.-]+\.Tests\.Unit")

NOISE_FACTOR = 1.25
CPU_FLOOR_SECONDS = 3.0
MEMORY_FLOOR_MIB = 100
MACHINE_BAND = 1.25
# The median ratio reads only modules whose own noise is small against their cost, and needs a few of them.
STEADY_CPU_SECONDS = 3.0
STEADY_MODULES = 8
NEW_MODULE_CPU_SECONDS = 10.0
NEW_MODULE_MEMORY_MIB = 500
MINIMUM_RUNS = 3

HEADER = f"""\
# What each unit test module cost at most across several runs of the same code on CI's unit test machines.
# Written by `{BASELINE_COMMAND}` from full runs of main; `scripts/test-cost.py` says how it is used.
# <CPU-seconds> <peak MiB> <module>
"""


@dataclass(frozen=True)
class Cost:
    cpu: float
    memory: int


Costs = dict[str, Cost]


def read_machines(directory: Path) -> tuple[list[Costs], list[str]]:
    """The module costs of each resources.jsonl under `directory`: one file is one machine. Also what went unmeasured."""
    machines: list[Costs] = []
    problems: list[str] = []
    for path in sorted(directory.rglob(RESOURCES)):
        costs: Costs = {}
        # A stage that ran again wrote a second line, and the last one is the run that counts.
        stages = {stage["stage"]: stage for stage in map(json.loads, filter(None, path.read_text(encoding="utf-8").splitlines()))}
        for stage in stages.values():
            if stage.get("error"):
                problems.append(f"the meter stopped early in {path.relative_to(directory)}, stage {stage['stage']}: {stage['error']}")
                continue
            peaks = stage.get("peak_memory_mib_by_kind", {})
            for module, cpu in stage.get("cpu_seconds_by_kind", {}).items():
                if UNIT_MODULE.fullmatch(module):
                    before = costs.get(module, Cost(0.0, 0))
                    costs[module] = Cost(before.cpu + cpu, max(before.memory, peaks.get(module, 0)))
        if costs:
            machines.append(costs)
    if not machines:
        problems.append(f"no {RESOURCES} under {directory} names a unit test module, so nothing was compared")
    return machines, problems


def machine_ratio(costs: Costs, baseline: Costs) -> float | None:
    """How much this machine's steady modules cost against the baseline; None with too few of them to tell."""
    ratios = [cost.cpu / baseline[module].cpu for module, cost in costs.items() if module in baseline and baseline[module].cpu >= STEADY_CPU_SECONDS]
    return median(ratios) if len(ratios) >= STEADY_MODULES else None


def find_regressions(costs: Costs, baseline: Costs) -> list[str]:
    ratio = machine_ratio(costs, baseline)
    findings: list[str] = []
    if ratio is not None and ratio > MACHINE_BAND:
        findings.append(f"the median module cost {ratio:.2f} times its baseline CPU time: something every module shares got more expensive, or the machine changed")
    slowdown = MACHINE_BAND if ratio is None else min(max(ratio, 1.0), MACHINE_BAND)
    for module, cost in sorted(costs.items(), key=lambda item: -item[1].cpu):
        known = baseline.get(module)
        if known is None:
            if cost.cpu > NEW_MODULE_CPU_SECONDS or cost.memory > NEW_MODULE_MEMORY_MIB:
                findings.append(f"{module} has no baseline line and cost {cost.cpu:.1f} CPU-seconds and {cost.memory} MiB")
            continue
        cpu_limit = (known.cpu * NOISE_FACTOR + CPU_FLOOR_SECONDS) * slowdown
        if cost.cpu > cpu_limit:
            findings.append(f"{module} cost {cost.cpu:.1f} CPU-seconds; the baseline is {known.cpu:.1f} and the limit here {cpu_limit:.1f}")
        memory_limit = known.memory * NOISE_FACTOR + MEMORY_FLOOR_MIB
        if cost.memory > memory_limit:
            findings.append(f"{module} peaked at {cost.memory} MiB; the baseline is {known.memory} and the limit {memory_limit:.0f}")
    return findings


def highest(runs: Iterable[Costs]) -> Costs:
    merged: Costs = {}
    for costs in runs:
        for module, cost in costs.items():
            before = merged.get(module, cost)
            merged[module] = Cost(max(before.cpu, cost.cpu), max(before.memory, cost.memory))
    return merged


def read_baseline(path: Path) -> Costs:
    baseline: Costs = {}
    for number, line in enumerate(path.read_text(encoding="utf-8").splitlines(), start=1):
        if not line or line.startswith("#"):
            continue
        fields = line.split()
        try:
            cpu, memory, module = fields
            baseline[module] = Cost(float(cpu), int(memory))
        except ValueError:
            raise ValueError(f"{path.name}:{number} is not '<CPU-seconds> <peak MiB> <module>': {line}") from None
    return baseline


def report(findings: list[str], problems: list[str], modules: int, fail: bool) -> None:
    on_actions = os.environ.get("GITHUB_ACTIONS") == "true"
    for text in findings + problems:
        print(f"::{'error' if fail else 'warning'} title=Test cost::{text}" if on_actions else f"[test-cost] {text}")
    if findings:
        print(f"[test-cost] Make it cheaper, or say in the pull request what the cost buys. After the merge, `{BASELINE_COMMAND}` accepts it.")
    elif not problems:
        print(f"[test-cost] {modules} modules hold the baseline")
    summary = os.environ.get("GITHUB_STEP_SUMMARY")
    if summary and findings + problems:
        with open(summary, "a", encoding="utf-8") as file:
            file.write("### Test cost\n\n" + "".join(f"- {text}\n" for text in findings + problems))


def check(directory: Path, baseline_path: Path, fail: bool) -> int:
    machines, problems = read_machines(directory)
    baseline = read_baseline(baseline_path)
    findings = [finding for costs in machines for finding in find_regressions(costs, baseline)]
    report(findings, problems, sum(map(len, machines)), fail)
    return 3 if fail and findings + problems else 0


def write_baseline(directories: list[Path], baseline_path: Path) -> int:
    if len(directories) < MINIMUM_RUNS:
        raise ValueError(f"a baseline needs {MINIMUM_RUNS} runs or more to know the noise; got {len(directories)}")
    runs: list[list[Costs]] = []
    for directory in directories:
        machines, problems = read_machines(directory)
        if problems:
            raise ValueError("; ".join(problems))
        runs.append(machines)
    noise: list[str] = []
    for index, machines in enumerate(runs):
        others = highest(costs for other, run in enumerate(runs) if other != index for costs in run)
        noise += [f"{directories[index]}: {finding}" for costs in machines for finding in find_regressions(costs, others)]
    if noise:
        for text in noise:
            print(f"[test-cost] {text}", file=sys.stderr)
        print("[test-cost] the runs disagree by more than the limits allow, so no baseline was written", file=sys.stderr)
        return 3
    merged = highest(costs for run in runs for costs in run)
    lines = (f"{cost.cpu:.1f} {cost.memory} {module}\n" for module, cost in sorted(merged.items()))
    baseline_path.write_text(HEADER + "".join(lines), encoding="utf-8")
    print(f"[test-cost] recorded {len(merged)} modules from {len(runs)} runs; each run holds the limits the others set")
    return 0


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--baseline", type=Path, default=BASELINE, help="the baseline file (default: %(default)s)")
    commands = parser.add_subparsers(dest="command", required=True)
    check_parser = commands.add_parser("check", help="compare a run with the baseline")
    check_parser.add_argument("directory", type=Path, metavar="DIR")
    check_parser.add_argument("--gate", choices=("warn", "fail"), default="warn")
    baseline_parser = commands.add_parser("baseline", help="write the baseline from several runs")
    baseline_parser.add_argument("directories", type=Path, metavar="DIR", nargs="+")
    args = parser.parse_args(argv)
    try:
        if args.command == "check":
            return check(args.directory, args.baseline, args.gate == "fail")
        return write_baseline(args.directories, args.baseline)
    except (OSError, ValueError) as error:
        print(f"[test-cost] {error}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
