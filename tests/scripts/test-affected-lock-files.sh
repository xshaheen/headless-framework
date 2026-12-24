#!/usr/bin/env bash
# Copyright (c) Mahmoud Shaheen. All rights reserved.
# Checks the graph scripts/project-graph.py reads from the project files against the one NuGet resolved: every project a
# packages.lock.json lists must be reachable from its owner in our graph. The script parses XML and does not evaluate
# MSBuild, so a reference it cannot see (one behind a property, a glob, or a shared build file) would silently drop
# tests from an affected run. NuGet does evaluate MSBuild, and CI's locked restore keeps its lock files current.
set -euo pipefail

repo_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)

python3 -I - "$repo_root/scripts/project-graph.py" <<'PY'
import importlib.util
import json
import sys

spec = importlib.util.spec_from_file_location("project_graph", sys.argv[1])
graph = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = graph
spec.loader.exec_module(graph)


def fail(message):
    sys.exit(f"FAIL: {message}")


projects = graph.load_graph()
resolved = {}
for key, project in projects.items():
    lock = graph.REPO_ROOT / project.directory / "packages.lock.json"
    if lock.is_file():
        frameworks = json.loads(lock.read_text(encoding="utf-8")).get("dependencies", {}).values()
        # NuGet lowercases the project names it lists.
        resolved[key] = {name.lower() for entries in frameworks for name, entry in entries.items() if entry["type"] == "Project"}


def missing_references():
    missing = []
    for key, names in resolved.items():
        reached = {projects[item].name.lower() for item in graph.build_closure([key], projects)}
        missing += [f"{key} -> {name}" for name in sorted(names - reached)]
    return missing


entries = sum(map(len, resolved.values()))
if not entries:
    fail("no packages.lock.json lists a project, so nothing was compared")
if missing := missing_references():
    fail("NuGet resolves project references that scripts/project-graph.py does not see:\n  " + "\n  ".join(missing))
print(f"PASS: the graph reaches all {entries} project entries of {len(resolved)} lock files")

# Hide one real edge, so a comparison that can no longer fail does not pass for a correct graph.
owner, hidden = next(
    (key, reference)
    for key in sorted(resolved)
    for reference in sorted(projects[key].references)
    if projects[reference].name.lower() in resolved[key]
    and reference not in graph.build_closure(list(projects[key].references - {reference}), projects)
)
projects[owner].references.discard(hidden)
if f"{owner} -> {projects[hidden].name.lower()}" not in missing_references():
    fail(f"hiding {owner} -> {hidden} went unnoticed")
print("PASS: a reference missing from the graph is reported")
PY
