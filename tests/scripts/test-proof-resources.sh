#!/usr/bin/env bash
# Copyright (c) Mahmoud Shaheen. All rights reserved.
# Exercises the resource meter of `scripts/proof.py run` against loads of a known size: CPU time and simultaneous
# memory of a process tree, a process that outlives its parent, a failing stage, and the figures in the summary.
set -euo pipefail

repo_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
mkdir -p "$scratch/scripts" && cd "$scratch"
# proof.py resolves the repository from its own path, so the scratch repository carries a copy of it.
cp "$repo_root/scripts/proof.py" scripts/proof.py
git init -q . && git -c user.name=t -c user.email=t@example.com commit -q --allow-empty -m init

fail() { printf 'FAIL: %s\n' "$1" >&2; exit 1; }
pass() { printf 'ok: %s\n' "$1"; }

case "$(uname -s)" in
  Linux | Darwin) ;;
  *) echo "test-proof-resources: metering is off on this platform"; exit 0 ;;
esac

# burn.py CPU_SECONDS MIB [CHILDREN]: hold MIB of touched memory and spin, or do so in CHILDREN child processes. A spinning
# process says so after its first CPU-second, so whoever waits for its load does not guess how long a busy machine needs.
cat > burn.py <<'PY'
import subprocess
import sys
import time

seconds, mib, children = float(sys.argv[1]), int(sys.argv[2]), int(sys.argv[3]) if len(sys.argv) > 3 else 0
spawned = [subprocess.Popen([sys.executable, __file__, str(seconds), str(mib)]) for _ in range(children)]
if not children:
    held = bytearray(mib * 1024 * 1024)
    held[::4096] = b"x" * len(held[::4096])
    started = time.process_time()
    while time.process_time() - started < min(1, seconds):
        pass
    print("burned", flush=True)
    while time.process_time() - started < seconds:
        pass
sys.exit(max((child.wait() for child in spawned), default=0))
PY
# The compiler server's shape: started by a build, detached from its output, and still running when the build ends.
cat > detach.py <<'PY'
import subprocess
import sys
import time

child = subprocess.Popen([sys.executable, "burn.py", "6", "64", *sys.argv[1:]], start_new_session=True, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
child.stdout.readline()
time.sleep(0.5)
PY
# An MSBuild node's shape: the parent exits without waiting for its child, and the child follows at once.
cat > follow.py <<'PY'
import os
import subprocess
import sys
import time

if len(sys.argv) > 1:
    parent = os.getppid()
    while time.process_time() < 3:
        pass
    print("burned", flush=True)
    while os.getppid() == parent:
        time.sleep(0.01)
else:
    child = subprocess.Popen([sys.executable, __file__, "child"], stdout=subprocess.PIPE)
    child.stdout.readline()
    # The meter samples every second; one sample has to see the child's whole load.
    time.sleep(1.5)
PY

run=artifacts/proof/20990101T000000Z-verify
field() { python3 -c 'import json,sys
row = next(r for r in map(json.loads, open(sys.argv[1])) if r["stage"] == sys.argv[2])
print(row.get(sys.argv[3], ""))' "$run/resources.jsonl" "$1" "$2"; }
between() { python3 -c 'import sys; v, low, high = map(float, sys.argv[1:]); sys.exit(not low <= v <= high)' "$1" "$2" "$3"; }

# Two children burn 3 CPU-seconds each and hold 200 MiB each at the same time. The upper bounds leave room for three
# interpreter starts on a loaded runner; a meter that counted a child twice would land above them.
python3 scripts/proof.py run --dir "$run" --name tree -- python3 burn.py 3 200 2
cpu=$(field tree cpu_seconds); memory=$(field tree peak_memory_mib)
between "$cpu" 6 9 || fail "the tree burned 6 CPU-seconds, the meter says $cpu"
between "$memory" 400 520 || fail "the tree held 400 MiB, the meter says $memory"
pass "a process tree's CPU time and simultaneous memory are counted once ($cpu CPU-s, $memory MiB)"

# The detached process never reports to the stage's command, so only sampling can see it.
python3 scripts/proof.py run --dir "$run" --name detached -- python3 detach.py
cpu=$(field detached cpu_seconds)
between "$cpu" 1 6 || fail "a process that outlived the stage burned over 1 CPU-second, the meter says $cpu"
pass "a process that outlives its parent is counted ($cpu CPU-s)"

# The detached process may have children of its own, alive with it when the stage ends.
python3 scripts/proof.py run --dir "$run" --name family -- python3 detach.py 1
cpu=$(field family cpu_seconds)
between "$cpu" 1 6 || fail "the child of a process that outlived the stage burned over 1 CPU-second, the meter says $cpu"
pass "the children of a process that outlives its parent are counted ($cpu CPU-s)"

# Parent and child vanish between two samples and nobody reaps the child, whether they are the whole stage or part of it.
python3 scripts/proof.py run --dir "$run" --name follow -- python3 follow.py
python3 scripts/proof.py run --dir "$run" --name follow-inner -- bash -c 'python3 follow.py; sleep 2; :'
for stage in follow follow-inner; do
  cpu=$(field "$stage" cpu_seconds)
  between "$cpu" 2 4 || fail "$stage: a child nobody reaped burned 3 CPU-seconds, the meter says $cpu"
done
pass "a child that leaves with its parent, unreaped, is counted"

# The same disappearance with every child reaped must not count anything twice. The last `:` keeps bash from replacing
# itself with sleep, which on macOS would drop the time of the children it has reaped.
python3 scripts/proof.py run --dir "$run" --name reaped-inner -- bash -c 'python3 burn.py 3 10 2; sleep 2; :'
cpu=$(field reaped-inner cpu_seconds)
between "$cpu" 6 9 || fail "reaped children burned 6 CPU-seconds, the meter says $cpu"
pass "a child that leaves with its parent, reaped, is counted once ($cpu CPU-s)"

# A stage keeps its exit code, and a stage without --containers reports none, whatever runs on the machine.
status=0
python3 scripts/proof.py run --dir "$run" --name failing -- bash -c 'exit 7' || status=$?
[[ "$status" == 7 ]] || fail "a failing stage exited $status, not 7"
[[ -n "$(field failing cpu_seconds)" ]] || fail "a failing stage has no figures"
[[ -z "$(field failing containers)" ]] || fail "a stage without --containers counted containers"
pass "a failing stage keeps its exit code and its figures"

python3 scripts/proof.py summarize --dir "$run" > /dev/null && fail "a bundle with a failed stage passed"
# shellcheck disable=SC2016 # Markdown code spans, not command substitution
grep -qE '^\| `tree` \| PASS · [0-9.]+s · [0-9.]+ CPU-s · [0-9]+ MiB peak \|$' "$run/summary.md" || { cat "$run/summary.md" >&2; fail "the stage row has no figures"; }
# shellcheck disable=SC2016 # Markdown code spans, not command substitution
grep -qE '^\| `failing` \| FAIL \(7\)( · [0-9.]+s)? \|$' "$run/summary.md" || { cat "$run/summary.md" >&2; fail "a cheap stage carries figures"; }
# shellcheck disable=SC2016 # Markdown code spans, not command substitution
grep -qE '^Resources: [0-9.]+ CPU-seconds; memory peaked at [0-9]+ MiB in `tree`\.$' "$run/summary.md" || { cat "$run/summary.md" >&2; fail "the summary has no totals"; }
pass "the summary carries the figures of a stage worth reading, and the totals"

# A bundle written before metering, or on a platform without it, still summarizes.
rm "$run/resources.jsonl"
python3 scripts/proof.py summarize --dir "$run" > /dev/null || true
grep -q '^Resources:' "$run/summary.md" && fail "a bundle without figures claims some"
pass "a bundle without figures still summarizes"

# Kinds decide which module a cost lands on, so a wrapper or a runner must not be taken for the test host.
python3 - <<'PY' || fail "a process was classified wrongly"
import importlib.util
import sys

spec = importlib.util.spec_from_file_location("proof", "scripts/proof.py")
proof = importlib.util.module_from_spec(spec)
sys.modules["proof"] = proof
spec.loader.exec_module(proof)
cases = {
    "/usr/share/dotnet/dotnet exec /sdk/Roslyn/bincore/VBCSCompiler.dll -pipename:x": "compiler server",
    "/usr/share/dotnet/dotnet /sdk/MSBuild.dll /nologo /nodemode:1 /nodeReuse:false": "MSBuild node",
    "dotnet build tests/A.Tests.Unit/A.Tests.Unit.csproj": "MSBuild",
    "dotnet test --solution unit.slnf --results-directory out/A.Tests.Unit": "test runner",
    "/repo/tests/A.B.Tests.Unit/bin/Release/net10.0/A.B.Tests.Unit --server dotnettestcli": "A.B.Tests.Unit",
    "/usr/share/dotnet/dotnet exec /repo/bin/A.Tests.Integration.dll --timeout 15m": "A.Tests.Integration",
    "node /repo/node_modules/vitest/vitest.mjs run": "node",
    "git status": "other",
}
wrong = {command: proof.process_kind(command) for command, kind in cases.items() if proof.process_kind(command) != kind}
print(wrong, file=sys.stderr) if wrong else None
sys.exit(bool(wrong))
PY
pass "each process lands on its own kind"

echo "test-proof-resources: all cases passed"
