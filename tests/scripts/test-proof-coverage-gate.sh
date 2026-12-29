#!/usr/bin/env bash
# Copyright (c) Mahmoud Shaheen. All rights reserved.
# Exercises the coverage gate in scripts/proof.py against a scratch repository: changed-line floors, the unit floor,
# packages deferred to the integration gate, and a gate skipped because a test stage did not run.
set -euo pipefail

repo_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT

# proof.py resolves the repository from its own path, so the scratch repository carries a copy of it.
mkdir -p "$scratch/scripts" "$scratch/src/Headless.Core" "$scratch/src/Headless.Provider" "$scratch/tests/Headless.Provider.Tests.Integration"
cp "$repo_root/scripts/proof.py" "$scratch/scripts/proof.py"
cd "$scratch"
git init -q
git config user.name 'CI test'
git config user.email 'ci@example.invalid'
git config commit.gpgsign false
git config core.hooksPath /dev/null

printf 'line 1\nline 2\nline 3\nline 4\n' > src/Headless.Core/Core.cs
printf 'line 1\nline 2\n' > src/Headless.Provider/Provider.cs
touch tests/Headless.Provider.Tests.Integration/.keep
git add -A
git commit -qm 'Base'
base=$(git rev-parse HEAD)

# The branch rewrites lines 2-3 of Core.cs and line 2 of Provider.cs.
printf 'line 1\nchanged 2\nchanged 3\nline 4\n' > src/Headless.Core/Core.cs
printf 'line 1\nchanged 2\n' > src/Headless.Provider/Provider.cs

# write_bundle <dir> <core line-rate> <core line 2 hits> <core line 3 hits> <provider line 2 hits> <unit-tests exit code> [branches covered of 2 on core line 2]
write_bundle() {
  local dir="$1" rate="$2" core2="$3" core3="$4" provider2="$5" unit_exit="$6" branches="${7:-2}"
  rm -rf "$dir"
  mkdir -p "$dir/coverage"
  cat > "$dir/affected.json" <<JSON
{"base": "$base", "changed_projects": ["src/Headless.Core/Headless.Core.csproj", "src/Headless.Provider/Headless.Provider.csproj"]}
JSON
  printf '{"name": "unit-tests", "command": [], "exit_code": %s, "seconds": 1.0, "log": "", "note": ""}\n' "$unit_exit" > "$dir/stages.jsonl"
  cat > "$dir/coverage/merged.cobertura.xml" <<XML
<?xml version="1.0"?>
<coverage line-rate="0.5" branch-rate="0.5">
  <packages>
    <package name="Headless.Core" line-rate="$rate" branch-rate="1">
      <classes>
        <class name="Headless.Core.Core" filename="$scratch/src/Headless.Core/Core.cs">
          <lines>
            <line number="2" hits="$core2" branch="True" condition-coverage="$((branches * 50))% ($branches/2)"/>
            <line number="3" hits="$core3" branch="False"/>
          </lines>
        </class>
      </classes>
    </package>
    <package name="Headless.Provider" line-rate="0.1" branch-rate="0">
      <classes>
        <class name="Headless.Provider.Provider" filename="$scratch/src/Headless.Provider/Provider.cs">
          <lines>
            <line number="2" hits="$provider2" branch="False"/>
          </lines>
        </class>
      </classes>
    </package>
  </packages>
</coverage>
XML
}

# expect <label> <expected exit> <scope> [text summary.md must contain] [warn|fail]
expect() {
  local label="$1" expected="$2" scope="$3" needle="${4:-}" mode="${5:-warn}" actual=0
  python3 scripts/proof.py summarize --dir bundle --coverage-gate "$scope" --coverage-gate-mode "$mode" > /dev/null || actual=$?
  if [[ "$actual" != "$expected" ]]; then
    printf 'FAIL: %s: exit %s, expected %s\n' "$label" "$actual" "$expected" >&2
    cat bundle/summary.md >&2
    exit 1
  fi
  if [[ -n "$needle" ]] && ! grep -qF -- "$needle" bundle/summary.md; then
    printf 'FAIL: %s: summary.md lacks "%s"\n' "$label" "$needle" >&2
    cat bundle/summary.md >&2
    exit 1
  fi
  printf 'PASS: %s\n' "$label"
}

write_bundle bundle 0.9 1 1 0 0
# shellcheck disable=SC2016 # The backticks are literal Markdown in summary.md, not a command substitution.
expect "unit gate passes when unit tests cover the changed lines and the package floor" 0 unit 'Held to the changed-line floor by `make test-affected-integration`, not here: `Headless.Provider`'
if ! grep -qF -- 'Coverage: PASS (100.0% line, 100.0% branch)' bundle/summary.md; then
  printf 'FAIL: summary line does not expose the coverage result\n' >&2
  cat bundle/summary.md >&2
  exit 1
fi

write_bundle bundle 0.9 1 0 1 0
expect "unit gate warns, and keeps the proof passing, on an uncovered changed line" 0 unit "uncovered: src/Headless.Core/Core.cs: 3"

write_bundle bundle 0.9 1 0 1 0
expect "unit gate fails the proof on an uncovered changed line when strict" 1 unit "| \`coverage-gate\` | FAIL (packages without an integration project" fail
# shellcheck disable=SC2016 # The backticks are literal Markdown, not command substitution.
if ! grep -qE -- '^\| `make verify-affected` \| \*\*FAIL\*\* on .*Coverage: FAIL' bundle/summary.md; then
  printf 'FAIL: failed proof does not open its table with the verdict and coverage result\n' >&2
  cat bundle/summary.md >&2
  exit 1
fi

write_bundle bundle 0.5 1 1 1 0
expect "unit gate warns below the unit floor" 0 unit "Headless.Core: unit line coverage 50.0% is under the 60% floor"

write_bundle bundle 0.9 1 1 0 0 1
expect "unit gate warns below the changed-branch floor" 0 unit "changed-branch coverage 50.0% (1/2) is under the 70% floor"

write_bundle bundle 0.9 1 1 0 0
expect "integration gate holds a package with an integration project to its changed lines" 0 integration "uncovered: src/Headless.Provider/Provider.cs: 2"

write_bundle bundle 0.9 1 0 1 0
expect "integration gate passes on covered package lines and leaves the unit-gated package alone" 0 integration "Changed lines: 100.0% (1/1"
if ! grep -qF -- 'Headless.Provider: 1 changed lines, 100.0% line, no changed branches' bundle/summary.md; then
  printf 'FAIL: assembly without changed branches is reported as measured coverage\n' >&2
  cat bundle/summary.md >&2
  exit 1
fi

write_bundle bundle 0.9 0 0 0 -1
expect "gate is skipped, not failed, when a test stage did not run" 0 unit "| \`coverage-gate\` | SKIPPED (packages without an integration project"

git add src/Headless.Core/Core.cs src/Headless.Provider/Provider.cs
git commit -qm 'Current source becomes the comparison base'
base=$(git rev-parse HEAD)
write_bundle bundle 0.9 1 1 1 0
expect "zero changed lines are not reported as 100 percent coverage" 0 unit "Changed lines: not applicable (0 executable changed lines)"
if ! grep -qE -- 'Coverage: PASS \|$' bundle/summary.md; then
  printf 'FAIL: zero changed lines or branches are reported as measured coverage in the summary line\n' >&2
  cat bundle/summary.md >&2
  exit 1
fi

write_bundle bundle 0.9 1 1 0 0
expect "no gate without --coverage-gate" 0 none

# The author reads the summary as one Check | Result table, so it opens with that table's header and verdict row,
# and carries no heading or collapsible of its own.
# shellcheck disable=SC2016 # The backticks are literal Markdown, not command substitution.
if [[ "$(head -2 bundle/summary.md)" != $'| Check | Result |\n| --- | --- |' ]] \
  || ! sed -n 3p bundle/summary.md | grep -qE -- '^\| `make verify-affected` \| \*\*PASS\*\* on .* · Tests: 0 passed, 0 failed, 0 skipped · Compiler diagnostics: 0 · Analyzer findings: 0 \|$' \
  || grep -qF -- '<details' bundle/summary.md \
  || grep -qE -- '^#' bundle/summary.md; then
  printf 'FAIL: summary does not open with one Check | Result table and its verdict row\n' >&2
  cat bundle/summary.md >&2
  exit 1
fi
# shellcheck disable=SC2016 # The backticks are literal Markdown, not command substitution.
if ! grep -qF -- '| `unit-tests` | PASS · 1.0s |' bundle/summary.md; then
  printf 'FAIL: stage results are not formatted consistently\n' >&2
  cat bundle/summary.md >&2
  exit 1
fi
if [[ "$(grep -c '^| --- ' bundle/summary.md)" -ne 1 ]] || grep -qE '^(Compiler diagnostics|Analyzer findings)' bundle/summary.md; then
  printf 'FAIL: summary renders a second table or empty sections\n' >&2
  cat bundle/summary.md >&2
  exit 1
fi

# A report says something only about src/ code the coverage settings measure: a changed project, or a changed line
# outside the test-helper packages. A change to test projects and the test-helper packages gets no row and no floor
# from one, so the gate that asks collects none and still reports its verdict. "Not needed" is exit 3, so a failure of
# the question itself never reads as that answer.
write_bundle bundle 0.9 1 1 1 0
if ! python3 scripts/proof.py coverage-needed --dir bundle 2> /dev/null; then
  printf 'FAIL: coverage is not collected for a change to a measured src/ project\n' >&2
  exit 1
fi
printf 'PASS: coverage is collected when a changed src/ project is measured\n'

mkdir -p src/Headless.Testing
printf 'line 1\nline 2\n' > src/Headless.Testing/Helper.cs
git add src/Headless.Testing/Helper.cs
git commit -qm 'Test helper'
base=$(git rev-parse HEAD)
printf 'line 1\nchanged 2\n' > src/Headless.Testing/Helper.cs
rm -rf bundle
mkdir -p bundle
cat > bundle/affected.json <<JSON
{"base": "$base", "changed_projects": ["src/Headless.Testing/Headless.Testing.csproj", "src/Headless.Testing.Testcontainers/Headless.Testing.Testcontainers.csproj", "tests/Headless.Core.Tests.Unit/Headless.Core.Tests.Unit.csproj"]}
JSON
printf '{"name": "unit-tests", "command": [], "exit_code": 0, "seconds": 1.0, "log": "", "note": ""}\n' > bundle/stages.jsonl
needed=0
python3 scripts/proof.py coverage-needed --dir bundle 2> /dev/null || needed=$?
if [[ "$needed" != 3 ]]; then
  printf 'FAIL: coverage-needed exits %s, expected 3, for a change to test projects and test-helper packages\n' "$needed" >&2
  exit 1
fi
printf 'PASS: coverage is not collected when the change edits no measured src/ code\n'
python3 scripts/proof.py skip --dir bundle --name coverage-merge --reason 'the change edits no src/ code the coverage settings measure, so no report was collected'
expect "gate passes without a report when the change edits no measured src/ code" 0 unit "Changed lines: not applicable (0 executable changed lines)"
# shellcheck disable=SC2016 # The backticks are literal Markdown, not command substitution.
if ! grep -qF -- '| `coverage-merge` | SKIPPED: the change edits no src/ code the coverage settings measure' bundle/summary.md \
  || ! grep -qF -- '| `coverage-gate` | PASS' bundle/summary.md; then
  printf 'FAIL: an uncollected report is not named in the summary, or the gate did not pass\n' >&2
  cat bundle/summary.md >&2
  exit 1
fi

# Source no project owns in the graph, such as a folder several projects compile as shared source, is still judged by
# the changed-line floors, so a change to it collects a report even when the only changed project is a test project.
mkdir -p src/Headless.Generators.Shared
printf 'line 1\nline 2\n' > src/Headless.Generators.Shared/Shared.cs
git add src/Headless.Generators.Shared/Shared.cs
git commit -qm 'Shared source'
base=$(git rev-parse HEAD)
printf 'line 1\nchanged 2\n' > src/Headless.Generators.Shared/Shared.cs
cat > bundle/affected.json <<JSON
{"base": "$base", "changed_projects": ["tests/Headless.Core.Tests.Unit/Headless.Core.Tests.Unit.csproj"]}
JSON
if ! python3 scripts/proof.py coverage-needed --dir bundle 2> /dev/null; then
  printf 'FAIL: coverage is not collected for a changed src/ line that no changed project owns\n' >&2
  exit 1
fi
printf 'PASS: coverage is collected for a changed src/ line that no changed project owns\n'

# With only test projects changed, the summary once listed every assembly the selected tests loaded. That list held no
# floor, so such a change collects nothing too. The shared-source edit above is committed first: it is not this change.
git add src/Headless.Generators.Shared/Shared.cs
git commit -qm 'Shared source becomes the comparison base'
base=$(git rev-parse HEAD)
cat > bundle/affected.json <<JSON
{"base": "$base", "changed_projects": ["tests/Headless.Core.Tests.Unit/Headless.Core.Tests.Unit.csproj"]}
JSON
needed=0
python3 scripts/proof.py coverage-needed --dir bundle 2> /dev/null || needed=$?
if [[ "$needed" != 3 ]]; then
  printf 'FAIL: coverage-needed exits %s, expected 3, for a change to test projects alone\n' "$needed" >&2
  exit 1
fi
printf 'PASS: coverage is not collected when the change edits test projects alone\n'

# Anything the question cannot read is an error, never "not needed": the gate stops instead of dropping coverage. Each
# of these would otherwise leave the changed lines empty and pass a change with its lines unjudged.
# expect_unreadable <label> <affected.json content, or empty for no file>
expect_unreadable() {
  local label="$1" content="$2" needed=0
  rm -f bundle/affected.json
  if [[ -n "$content" ]]; then
    printf '%s\n' "$content" > bundle/affected.json
  fi
  python3 scripts/proof.py coverage-needed --dir bundle 2> /dev/null || needed=$?
  if [[ "$needed" == 0 || "$needed" == 3 ]]; then
    printf 'FAIL: coverage-needed exits %s for %s, expected an error\n' "$needed" "$label" >&2
    exit 1
  fi
  printf 'PASS: coverage-needed fails, and does not answer, for %s\n' "$label"
}
tests='"tests/Headless.Core.Tests.Unit/Headless.Core.Tests.Unit.csproj"'
expect_unreadable "a bundle with no affected.json" ""
expect_unreadable "an affected.json that is not JSON" "{"
expect_unreadable "an affected.json with no changed_projects" "{\"base\": \"$base\"}"
expect_unreadable "a changed_projects that is not a list" "{\"base\": \"$base\", \"changed_projects\": $tests}"
expect_unreadable "an affected.json with no base" "{\"changed_projects\": [$tests]}"
expect_unreadable "an empty base" "{\"base\": \"\", \"changed_projects\": [$tests]}"
expect_unreadable "a base git cannot resolve" "{\"base\": \"0000000000000000000000000000000000000001\", \"changed_projects\": [$tests]}"

# A core package whose integration suites live under tests/<Package>.Storage.<Provider>.Tests.Integration is deferred
# from the unit gate and held to changed-line coverage by the integration gate.
mkdir -p src/Headless.StorageCore tests/Headless.StorageCore.Storage.Sqlite.Tests.Integration
printf 'line 1\nline 2\n' > src/Headless.StorageCore/Repo.cs
touch tests/Headless.StorageCore.Storage.Sqlite.Tests.Integration/.keep
git add src/Headless.StorageCore/Repo.cs tests/Headless.StorageCore.Storage.Sqlite.Tests.Integration/.keep
git commit -qm 'Storage core package'
base=$(git rev-parse HEAD)
printf 'line 1\nchanged 2\n' > src/Headless.StorageCore/Repo.cs
rm -rf bundle
mkdir -p bundle/coverage
cat > bundle/affected.json <<JSON
{"base": "$base", "changed_projects": ["src/Headless.StorageCore/Headless.StorageCore.csproj"]}
JSON
printf '{"name": "unit-tests", "command": [], "exit_code": 0, "seconds": 1.0, "log": "", "note": ""}\n' > bundle/stages.jsonl
cat > bundle/coverage/merged.cobertura.xml <<XML
<?xml version="1.0"?>
<coverage line-rate="0.5" branch-rate="1">
  <packages>
    <package name="Headless.StorageCore" line-rate="0.2" branch-rate="1">
      <classes>
        <class name="Headless.StorageCore.Repo" filename="$scratch/src/Headless.StorageCore/Repo.cs">
          <lines>
            <line number="2" hits="0" branch="False"/>
          </lines>
        </class>
      </classes>
    </package>
  </packages>
</coverage>
XML
# shellcheck disable=SC2016 # The backticks are literal Markdown in summary.md, not a command substitution.
expect "unit gate defers a package with Storage.<Provider>.Tests.Integration suites" 0 unit 'Held to the changed-line floor by `make test-affected-integration`, not here: `Headless.StorageCore`'
expect "integration gate holds a package with Storage.<Provider>.Tests.Integration suites to its changed lines" 0 integration "uncovered: src/Headless.StorageCore/Repo.cs: 2"
