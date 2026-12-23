#!/usr/bin/env bash
# Copyright (c) Mahmoud Shaheen. All rights reserved.
# Exercises `scripts/test-cost.py` on made-up meter files: a baseline needs runs that agree, ordinary noise and a slower
# machine hold it, and a module that burns CPU, a module that holds memory, a costly new module, and a cost every
# module shares are each named. Findings warn unless the gate is set to fail, and a run nobody measured says so.
# Last, a real process that burns CPU and one that holds memory go through `scripts/proof.py run` and are caught.
set -euo pipefail

repo_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
baseline="$scratch/baseline.txt"

fail() { printf 'FAIL: %s\n' "$1" >&2; [ -f "$scratch/out" ] && cat "$scratch/out" >&2; exit 1; }

# meter <dir> <CPU factor> [module=cpu:mib ...]: one machine's file. M1 to M10 cost 10 to 19 CPU-seconds and 200 MiB
# times the factor; a named module replaces its figures or joins them.
meter() {
  mkdir -p "$1"
  python3 -I - "$@" >"$1/resources.jsonl" <<'PY'
import json, sys
factor = float(sys.argv[2])
cost = {f"M{n}.Tests.Unit": ((9 + n) * factor, 200) for n in range(1, 11)} | {"Small.Tests.Unit": (0.5 * factor, 90)}
for extra in sys.argv[3:]:
    module, figures = extra.split("=")
    cpu, memory = figures.split(":")
    cost[f"{module}.Tests.Unit"] = (float(cpu), int(memory))
print(json.dumps({"stage": "build", "cpu_seconds_by_kind": {"MSBuild node": 900.0}, "peak_memory_mib_by_kind": {"MSBuild node": 4000}}))
print(json.dumps({
    "stage": "unit-tests",
    "cpu_seconds_by_kind": {"test runner": 5.0} | {module: round(cpu, 1) for module, (cpu, _) in cost.items()},
    "peak_memory_mib_by_kind": {"test runner": 150} | {module: memory for module, (_, memory) in cost.items()},
}))
PY
}
# expect <label> <exit> [text the output must contain]; runs the script with the arguments in `args`.
expect() {
  local label="$1" code="$2" needle="${3:-}" rc=0
  env -u GITHUB_ACTIONS -u GITHUB_STEP_SUMMARY python3 -I "$repo_root/scripts/test-cost.py" --baseline "$baseline" "${args[@]}" >"$scratch/out" 2>&1 || rc=$?
  [ "$rc" -eq "$code" ] || fail "$label: exit $rc, expected $code"
  if [ -n "$needle" ] && ! grep -qF -- "$needle" "$scratch/out"; then fail "$label: output lacks '$needle'"; fi
}
# reports_only <label> <count>: the last run named exactly this many problems, so nothing else was dragged in.
reports_only() {
  local count
  count=$(grep -cE 'cost [0-9]|peaked at' "$scratch/out" || true)
  [ "$count" -eq "$2" ] || fail "$1: $count findings, expected $2"
}

meter "$scratch/run1" 1
meter "$scratch/run2" 1.1
meter "$scratch/run3" 0.95
args=(baseline "$scratch/run1" "$scratch/run2")
expect "two runs do not tell the noise" 2 "needs 3 runs"
meter "$scratch/wild" 1 M3=40:200
args=(baseline "$scratch/run1" "$scratch/run2" "$scratch/wild")
expect "runs that disagree write no baseline" 3 "M3.Tests.Unit cost 40.0 CPU-seconds"
[ ! -e "$baseline" ] || fail "a baseline was written from runs that disagree"
args=(baseline "$scratch/run1" "$scratch/run2" "$scratch/run3")
expect "runs that agree write the baseline" 0 "recorded 11 modules from 3 runs"
grep -qxF '11.0 200 M1.Tests.Unit' "$baseline" || fail "the baseline does not hold the highest cost"

check() { args=(check "$scratch/now" --gate fail); }
check
meter "$scratch/now" 1.05
expect "ordinary noise holds" 0 "11 modules hold the baseline"
meter "$scratch/now" 1.3
expect "a slower machine holds" 0

meter "$scratch/now" 1 M3=30:200
expect "a CPU regression is caught" 3 "M3.Tests.Unit cost 30.0 CPU-seconds; the baseline is 13.2"
reports_only "a CPU regression is caught" 1
meter "$scratch/now" 1 Small=6:90
expect "a cheap module that turned expensive is caught" 3 "Small.Tests.Unit cost 6.0 CPU-seconds"
meter "$scratch/now" 1 M4=13:500
expect "a memory regression is caught" 3 "M4.Tests.Unit peaked at 500 MiB; the baseline is 200 and the limit 350"
reports_only "a memory regression is caught" 1
meter "$scratch/now" 1.6
expect "a cost every module shares is caught" 3 "the median module cost 1.45 times its baseline CPU time"
meter "$scratch/now" 0.5 M5=14:200
expect "modules that got cheaper do not blame the others" 0

meter "$scratch/now" 1 New=30:200
expect "a costly new module is a decision" 3 "New.Tests.Unit has no baseline line and cost 30.0 CPU-seconds"
meter "$scratch/now" 1 New=2:100
expect "a cheap new module needs no line" 0

meter "$scratch/now" 1 M3=30:200
args=(check "$scratch/now")
expect "a finding only warns by default" 0 "say in the pull request what the cost buys"
args=(check "$scratch/nothing-here")
mkdir "$scratch/nothing-here"
expect "a run nobody measured says so" 0 "nothing was compared"
args=(check "$scratch/nothing-here" --gate fail)
expect "a run nobody measured fails the strict gate" 3
printf 'M1.Tests.Unit 5\n' >"$scratch/broken.txt"
args=(--baseline "$scratch/broken.txt" check "$scratch/now")
expect "a broken baseline line is named" 2 "broken.txt:1"

rc=0
GITHUB_ACTIONS=true GITHUB_STEP_SUMMARY="$scratch/summary.md" \
  python3 -I "$repo_root/scripts/test-cost.py" --baseline "$baseline" check "$scratch/now" >"$scratch/out" 2>&1 || rc=$?
[ "$rc" -eq 0 ] || fail "on GitHub Actions: exit $rc"
grep -q '^::warning title=Test cost::M3.Tests.Unit cost 30.0' "$scratch/out" || fail "no annotation on GitHub Actions"
grep -q '^- M3.Tests.Unit cost 30.0' "$scratch/summary.md" || fail "the job summary lacks the finding"

# Real processes. The meter names a test host by the module in its command line, so a copy of this program under a
# module's name is metered as that module.
host="$scratch/Planted.Tests.Unit"
cat >"$host" <<'PY'
import sys, time
burn, hold = float(sys.argv[1]), int(sys.argv[2])
held = bytearray(b"x") * (hold * 1024 * 1024)
started = time.monotonic()
while time.process_time() < burn or time.monotonic() - started < 2.5:
    if time.process_time() >= burn:
        time.sleep(0.05)
PY
# planted <dir> <CPU-seconds> <MiB>: runs the host with the meter on.
planted() { python3 "$repo_root/scripts/proof.py" run --dir "$scratch/$1" --name unit-tests -- python3 -I "$host" "$2" "$3" >"$scratch/$1.log" 2>&1; }
planted steady 0.5 20 & steady=$!
planted burning 6 20 & burning=$!
planted holding 0.5 300 & holding=$!
for run in "$steady" "$burning" "$holding"; do wait "$run" || fail "a planted host did not run"; done
python3 -I - "$scratch/steady/resources.jsonl" >"$baseline" <<'PY'
import json, sys
stage = json.loads(open(sys.argv[1], encoding="utf-8").read())
module = "Planted.Tests.Unit"
print(stage["cpu_seconds_by_kind"][module], stage["peak_memory_mib_by_kind"][module], module)
PY
args=(check "$scratch/steady" --gate fail)
expect "the steady host holds its own baseline" 0
args=(check "$scratch/burning" --gate fail)
expect "a real CPU burn is caught" 3 "Planted.Tests.Unit cost"
reports_only "a real CPU burn is caught" 1
args=(check "$scratch/holding" --gate fail)
expect "a real memory hold is caught" 3 "Planted.Tests.Unit peaked at"
reports_only "a real memory hold is caught" 1

printf 'test-test-cost: ok\n'
