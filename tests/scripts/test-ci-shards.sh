#!/usr/bin/env bash
set -euo pipefail

repo_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT

fail() {
  printf 'FAIL: %s\n' "$1" >&2
  exit 1
}

# 1. Full push run covers every solution project across analyzer shards and every unit project across unit shards
#    with zero duplicates and no non-unit compile job.
full_out="$scratch/full"
full_kv=$(python3 "$repo_root/scripts/project-graph.py" ci-scope --event push --base '' --head HEAD --out-dir "$full_out" --solution headless-framework.slnx 2>/dev/null)

grep -qx 'scope=full' <<<"$full_kv" || fail "full push should report scope=full"
grep -qx 'unit_shards=\[1,2,3,4,5,6\]' <<<"$full_kv" || fail "full push should emit 6 unit shards"
grep -qx 'analyzer_shards=\[1,2,3,4,5,6\]' <<<"$full_kv" || fail "full push should emit 6 analyzer shards"
grep -qx 'non_unit_compile=false' <<<"$full_kv" || fail "full push should not emit separate non-unit compile"

python3 - "$repo_root" "$full_out" <<'PY'
import json, sys, xml.etree.ElementTree as ET
from pathlib import Path

repo = Path(sys.argv[1])
out = Path(sys.argv[2])

# Parse solution project list directly
root = ET.fromstring((repo / "headless-framework.slnx").read_bytes())
slnx_projects = sorted(el.attrib["Path"].replace("\\", "/") for el in root.iter("Project") if "Path" in el.attrib)
slnx_units = sorted(p for p in slnx_projects if Path(p).stem.endswith(".Tests.Unit"))

unit_seen = []
for i in range(1, 7):
    doc = json.loads((out / "shards" / f"unit-shard-{i}.slnf").read_text(encoding="utf-8"))
    projs = doc["solution"]["projects"]
    assert projs, f"unit shard {i} is empty"
    unit_seen.extend(projs)
assert sorted(unit_seen) == slnx_units, f"unit shards mismatch: {len(unit_seen)} vs {len(slnx_units)}"
assert len(unit_seen) == len(set(unit_seen)), "duplicate unit project across shards"

analyzer_seen = []
for i in range(1, 7):
    doc = json.loads((out / "shards" / f"analyzer-shard-{i}.slnf").read_text(encoding="utf-8"))
    names = [line.strip() for line in (out / "shards" / f"analyzer-shard-{i}.names.txt").read_text(encoding="utf-8").splitlines() if line.strip()]
    projs = doc["solution"]["projects"]
    assert projs, f"analyzer shard {i} is empty"
    assert names == [Path(p).stem for p in projs], f"analyzer shard {i} names file mismatch"
    analyzer_seen.extend(projs)
assert sorted(analyzer_seen) == slnx_projects, f"analyzer shards mismatch: {len(analyzer_seen)} vs {len(slnx_projects)}"
assert len(analyzer_seen) == len(set(analyzer_seen)), "duplicate analyzer project across shards"
PY
echo 'PASS: full push shards cover every unit and solution project once'

# 2. Scoped PR touching one leaf project narrows analyzers to changed projects only, keeps unit tests,
#    and verifies synthetic PRs with analyzer/generator edits widen analyzers to all affected projects.
python3 - "$repo_root" "$scratch" <<'PY'
import importlib.util, json, subprocess, sys
from pathlib import Path

repo = Path(sys.argv[1])
scratch = Path(sys.argv[2])

spec = importlib.util.spec_from_file_location("pg", repo / "scripts" / "project-graph.py")
pg = importlib.util.module_from_spec(spec)
sys.modules["pg"] = pg
spec.loader.exec_module(pg)

projects = pg.load_graph()
slnx = repo / "headless-framework.slnx"

# Verify ordinary PR on Headless.Checks: analyzers only own Headless.Checks, not all 500+ dependents.
orig_diff = pg.diff_files
try:
    pg.diff_files = lambda base, head: ["src/Headless.Checks/Ensure.cs"]
    out_pr = scratch / "pr-checks"
    res = pg.ci_scope("pull_request", "abc", "def", out_pr, "headless-framework.slnx", projects)
    assert res["scope"] == "affected", res
    assert res["analyzer_shards"] == "[1]", res
    names = [l.strip() for l in (out_pr / "shards" / "analyzer-shard-1.names.txt").read_text().splitlines() if l.strip()]
    assert names == ["Headless.Checks"], f"expected only Headless.Checks analyzed, got {names}"
    assert res["unit_shards"] == "[1,2,3,4,5,6]", f"expected 6 unit shards for Headless.Checks, got {res['unit_shards']}"
    assert res["non_unit_compile"] == "true", "expected non-unit compile for unaffected integration/demo dependents"
    non_unit = json.loads((out_pr / "shards" / "non-unit.slnf").read_text())["solution"]["projects"]
    assert all(not p.startswith("benchmarks/") for p in non_unit), "benchmarks should be deferred off ordinary PRs"

    # Verify PR editing an analyzer project widens analysis to every affected project.
    pg.diff_files = lambda base, head: ["src/Headless.UnitOfWork.Analyzers/Dummy.cs"]
    out_ana = scratch / "pr-analyzer"
    res_ana = pg.ci_scope("pull_request", "abc", "def", out_ana, "headless-framework.slnx", projects)
    assert res_ana["scope"] == "affected", res_ana
    ana_names = []
    for idx in json.loads(res_ana["analyzer_shards"]):
        ana_names.extend(l.strip() for l in (out_ana / "shards" / f"analyzer-shard-{idx}.names.txt").read_text().splitlines() if l.strip())
    assert len(ana_names) > 1, f"expected analyzer edit to widen analyzer targets, got {ana_names}"

    # Verify docs-only PR emits empty shards.
    pg.diff_files = lambda base, head: ["README.md"]
    out_docs = scratch / "pr-docs"
    res_docs = pg.ci_scope("pull_request", "abc", "def", out_docs, "headless-framework.slnx", projects)
    assert res_docs["scope"] == "empty", res_docs
    assert res_docs["unit_shards"] == "[]", res_docs
    assert res_docs["analyzer_shards"] == "[]", res_docs
    assert res_docs["non_unit_compile"] == "false", res_docs

    # A baseline only the static checks read leaves the scope to the files beside it; any other eng/ file is build-wide.
    pg.diff_files = lambda base, head: ["src/Headless.Checks/Ensure.cs", "eng/test-discipline-baseline.txt", "eng/namespace-baseline.txt"]
    res_baseline = pg.ci_scope("pull_request", "abc", "def", scratch / "pr-baseline", "headless-framework.slnx", projects)
    assert res_baseline == {**res, "solution": res_baseline["solution"], "unit_solution": res_baseline["unit_solution"]}, res_baseline
    pg.diff_files = lambda base, head: ["src/Headless.Checks/Ensure.cs", "eng/unknown.txt"]
    res_eng = pg.ci_scope("pull_request", "abc", "def", scratch / "pr-eng", "headless-framework.slnx", projects)
    assert res_eng["scope"] == "full", res_eng
finally:
    pg.diff_files = orig_diff
PY
echo 'PASS: scoped PR sharding narrows analyzers, widens on analyzer edits, and skips docs-only PRs and static-check baselines'

# 3. solution-filter --include-prefix and pack-batches cover every src project exactly once with BuildInParallel="false".
src_slnf="$scratch/src.slnf"
python3 "$repo_root/scripts/project-graph.py" solution-filter --include-prefix src/ --out "$src_slnf" --solution headless-framework.slnx
pack_dir="$scratch/pack-batches"
python3 "$repo_root/scripts/project-graph.py" pack-batches --batches 4 --out-dir "$pack_dir"

python3 - "$repo_root" "$src_slnf" "$pack_dir" <<'PY'
import json, sys, xml.etree.ElementTree as ET
from pathlib import Path

repo = Path(sys.argv[1])
src_slnf = Path(sys.argv[2])
pack_dir = Path(sys.argv[3])

expected_src = sorted(str(p.relative_to(repo).as_posix()) for p in (repo / "src").glob("*/*.csproj"))
doc = json.loads(src_slnf.read_text(encoding="utf-8"))
assert doc["solution"]["projects"] == expected_src, f"src.slnf mismatch: {len(doc['solution']['projects'])} vs {len(expected_src)}"

batch_files = sorted(pack_dir.glob("batch-*.proj"))
assert len(batch_files) == 4, f"expected 4 batch files, got {len(batch_files)}"
seen = []
for batch in batch_files:
    root = ET.fromstring(batch.read_text(encoding="utf-8"))
    msbuild_nodes = [el for el in root.iter("MSBuild")]
    assert len(msbuild_nodes) == 1 and msbuild_nodes[0].attrib.get("BuildInParallel") == "false", (
        f"{batch.name} must keep BuildInParallel=false"
    )
    for item in root.iter("PackProject"):
        seen.append(str(Path(item.attrib["Include"]).relative_to(repo.resolve()).as_posix()))
assert sorted(seen) == expected_src, f"pack batches mismatch: {len(seen)} vs {len(expected_src)}"
assert len(seen) == len(set(seen)), "duplicate project across pack batches"
PY
echo 'PASS: src solution-filter and single-node pack batches cover every src project once'
