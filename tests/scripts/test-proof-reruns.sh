#!/usr/bin/env bash
# Copyright (c) Mahmoud Shaheen. All rights reserved.
# Exercises the proof tooling that decides how much a gate re-runs, against a scratch repository: a bundle that
# selected nothing while HEAD changes src/ fails, `proof.py failed` and `make test-failed` re-run a failed integration
# module, the summary names the slowest modules, and `proof.py analyzers-clean` reports analyzer findings.
set -euo pipefail

repo_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT

# Both tools resolve the repository from their own path, so the scratch repository carries copies of them.
mkdir -p "$scratch/scripts"
cp "$repo_root/scripts/proof.py" "$repo_root/scripts/project-graph.py" "$scratch/scripts/"
cd "$scratch"
git init -q
git config user.name 'CI test'
git config user.email 'ci@example.invalid'
git config commit.gpgsign false
git config core.hooksPath /dev/null

fail() { printf 'FAIL: %s\n' "$1" >&2; exit 1; }
pass() { printf 'PASS: %s\n' "$1"; }

# project <path> <package resolved by its lock file> [project reference]
project() {
  local path="$1" package="$2" reference="${3:-}" dir
  dir=$(dirname "$path")
  mkdir -p "$dir"
  {
    printf '<Project Sdk="Microsoft.NET.Sdk">\n  <ItemGroup>\n'
    if [[ -n "$reference" ]]; then printf '    <ProjectReference Include="%s" />\n' "$reference"; fi
    printf '  </ItemGroup>\n</Project>\n'
  } > "$path"
  printf '{"version": 2, "dependencies": {"net11.0": {"%s": {"type": "Direct"}, "Shared.Analyzer": {"type": "Direct"}}}}\n' "$package" > "$dir/packages.lock.json"
}

project src/Kafka/Kafka.csproj Confluent.Kafka
project src/Redis/Redis.csproj StackExchange.Redis
project tests/Kafka.Tests.Unit/Kafka.Tests.Unit.csproj xunit.v3 ../../src/Kafka/Kafka.csproj
project tests/Kafka.Tests.Integration/Kafka.Tests.Integration.csproj xunit.v3 ../../src/Kafka/Kafka.csproj
cat > Directory.Packages.props <<'XML'
<Project>
  <PropertyGroup>
    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
  </PropertyGroup>
  <ItemGroup>
    <PackageVersion Include="Confluent.Kafka" Version="2.16.0" />
    <PackageVersion Include="StackExchange.Redis" Version="2.9.0" />
  </ItemGroup>
  <ItemGroup>
    <GlobalPackageReference Include="Shared.Analyzer" Version="1.0.0" />
  </ItemGroup>
</Project>
XML
git add -A
git commit -qm 'Base'
base=$(git rev-parse HEAD)
git update-ref refs/remotes/origin/main "$base"

# A bundle that selected nothing against the branch's own pushed copy fails while HEAD changes src/ against
# origin/main; against origin/main itself an empty selection is real (a src/ file no project owns) and passes.
printf '// changed\n' >> src/Kafka/Kafka.csproj
git commit -qam 'Change Kafka'
git update-ref refs/remotes/origin/feature HEAD
mkdir -p bundle
printf '{"base": "origin/feature", "changed_projects": []}\n' > bundle/affected.json
: > bundle/stages.jsonl
status=0
python3 scripts/proof.py summarize --dir bundle > /dev/null || status=$?
[[ "$status" -eq 1 ]] || fail "an empty selection against the branch's own copy passed (exit $status)"
grep -q 'affected-selection' bundle/summary.md || fail "summary.md does not name the affected-selection stage"
printf '{"base": "origin/main", "changed_projects": []}\n' > bundle/affected.json
python3 scripts/proof.py summarize --dir bundle > /dev/null || fail "an empty selection against origin/main failed"
printf '{"base": "origin/main", "changed_projects": ["src/Kafka/Kafka.csproj"]}\n' > bundle/affected.json
python3 scripts/proof.py summarize --dir bundle > /dev/null || fail "a bundle that selected the changed project failed"
pass "an empty selection fails only against a base other than origin/main"

# `failed` reads an integration bundle and maps its failed module to the integration project.
proof=artifacts/proof/20990101T000000Z-integration
mkdir -p "$proof/integration-tests"
printf 'tests/Kafka.Tests.Integration/Kafka.Tests.Integration.csproj\n' > "$proof/integration.txt"
printf '{"base": "origin/main", "changed_projects": ["src/Kafka/Kafka.csproj"]}\n' > "$proof/affected.json"
printf '{"name": "integration-tests", "command": [], "exit_code": 1, "seconds": 1.0, "log": "", "note": ""}\n' > "$proof/stages.jsonl"
cat > "$proof/integration-tests/Kafka.Tests.Integration_net11.0_arm64.trx" <<'XML'
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Results>
    <UnitTestResult testName="should_consume" outcome="Failed"><Output><ErrorInfo><Message>broker timed out</Message></ErrorInfo></Output></UnitTestResult>
  </Results>
</TestRun>
XML
python3 scripts/proof.py summarize --dir "$proof" > /dev/null || true
rerun=$(python3 scripts/proof.py failed --root artifacts/proof 2>/dev/null) || fail "failed rejected the integration bundle"
[[ "$rerun" == "tests/Kafka.Tests.Integration/Kafka.Tests.Integration.csproj" ]] || fail "failed selected: ${rerun:-nothing}"
pass "failed re-runs the module that failed in an integration bundle"

# dotnet test merges the TRX files of a run of several modules into one more, which is no module of its own: the totals
# leave it out, and a failure it repeats does not send `failed` looking for a project that does not exist.
mkdir -p "$proof/integration-tests/merged"
cp "$proof/integration-tests/Kafka.Tests.Integration_net11.0_arm64.trx" "$proof/integration-tests/merged/merged-0a1b2c3d.trx"
python3 scripts/proof.py summarize --dir "$proof" > /dev/null || true
[[ "$(python3 -c 'import json, sys; print(json.load(open(sys.argv[1]))["tests"]["failed"])' "$proof/summary.json")" == 1 ]] || fail "the merged TRX counted as a module"
rerun=$(python3 scripts/proof.py failed --root artifacts/proof 2>/dev/null) || fail "failed rejected a bundle with a merged TRX"
[[ "$rerun" == "tests/Kafka.Tests.Integration/Kafka.Tests.Integration.csproj" ]] || fail "failed selected with a merged TRX: ${rerun:-nothing}"
pass "a merged TRX counts as no module"

# dotnet test passes a run of several modules when one of them finds no test, so the bundle fails instead, unless a
# filter may have excluded every test of that module.
empty=artifacts/proof/20980101T000000Z-verify
mkdir -p "$empty/unit-tests"
printf '{"base": "origin/main", "changed_projects": ["src/Kafka/Kafka.csproj"]}\n' > "$empty/affected.json"
printf 'tests/Kafka.Tests.Unit/Kafka.Tests.Unit.csproj\n' > "$empty/unit.txt"
printf '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results /></TestRun>\n' > "$empty/unit-tests/Kafka.Tests.Unit_net11.0_arm64.trx"
unit_stage() { printf '{"name": "unit-tests", "command": ["dotnet", "test", "--solution", "%s/unit.slnf"%s], "exit_code": 0, "seconds": 1.0, "log": "", "note": ""}\n' "$empty" "$1" > "$empty/stages.jsonl"; }
unit_stage ''
if python3 scripts/proof.py summarize --dir "$empty" > /dev/null; then fail "a module that found no test passed"; fi
grep -q 'unreported-modules' "$empty/summary.md" || fail "summary.md does not name the module that found no test"
unit_stage ', "--filter-class", "Other"'
python3 scripts/proof.py summarize --dir "$empty" > /dev/null || fail "a filter that excluded a module's tests failed the bundle"
pass "a module that found no test fails an unfiltered bundle"

# test-failed builds the failed modules once through one solution filter and runs them together.
cp "$repo_root/Makefile" .
printf '<Solution>\n  <Project Path="tests/Kafka.Tests.Unit/Kafka.Tests.Unit.csproj" />\n  <Project Path="tests/Kafka.Tests.Integration/Kafka.Tests.Integration.csproj" />\n</Solution>\n' > headless-framework.slnx
mkdir -p bin
# shellcheck disable=SC2016 # the stand-in expands these when it runs
printf '#!/usr/bin/env bash\nprintf "%%s\\n" "$*" >> "$DOTNET_LOG"\n[[ "$1" != test ]] || exit "${TEST_EXIT:-0}"\n' > bin/dotnet
chmod +x bin/dotnet
export DOTNET_LOG="$scratch/dotnet.log"
make --no-print-directory test-failed DOTNET="$scratch/bin/dotnet" > failed.out 2>&1 || { cat failed.out >&2; fail "test-failed failed although the modules pass"; }
[[ "$(grep -c '^build ' "$DOTNET_LOG")" == 1 && "$(grep -c '^test ' "$DOTNET_LOG")" == 1 ]] || { cat "$DOTNET_LOG" >&2; fail "test-failed did not build once and test once"; }
grep -q 'Kafka.Tests.Integration.csproj' artifacts/test-failed/failed.slnf || fail "the failed module is not in the filter"
if grep -q 'Kafka.Tests.Unit.csproj' artifacts/test-failed/failed.slnf; then fail "a module that did not fail is in the filter"; fi
if TEST_EXIT=2 make --no-print-directory test-failed DOTNET="$scratch/bin/dotnet" > failed.out 2>&1; then fail "test-failed passed although a module still fails"; fi
# A failed project that left the solution must stop the run, because a filter without it passes without its tests.
cp headless-framework.slnx "$scratch/solution"
printf '<Solution>\n  <Project Path="tests/Kafka.Tests.Unit/Kafka.Tests.Unit.csproj" />\n</Solution>\n' > headless-framework.slnx
if make --no-print-directory test-failed DOTNET="$scratch/bin/dotnet" > failed.out 2>&1; then fail "test-failed passed with the failed module missing from the solution"; fi
cp "$scratch/solution" headless-framework.slnx
pass "test-failed builds and runs only the failed modules, in one run"

# The summary names the slowest modules that ran here; a reused module took no time in this run.
timed=artifacts/proof/20990101T000001Z-verify
mkdir -p "$timed/unit-tests" "$timed/reused-tests"
printf '{"base": "origin/main", "changed_projects": ["src/Kafka/Kafka.csproj"]}\n' > "$timed/affected.json"
: > "$timed/stages.jsonl"
trx() { printf '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Times start="2026-01-01T00:00:00.0000000Z" finish="2026-01-01T00:0%s.5000000Z" /><Results><UnitTestResult testName="t" outcome="Passed" /></Results></TestRun>\n' "$1"; }
trx 1:05 > "$timed/unit-tests/Slow.Tests.Unit_net11.0_arm64.trx"
trx 0:02 > "$timed/unit-tests/Fast.Tests.Unit_net11.0_arm64.trx"
trx 5:00 > "$timed/reused-tests/Reused.Tests.Unit_net11.0_arm64.trx"
python3 scripts/proof.py summarize --dir "$timed" > /dev/null || fail "the timed bundle failed"
# shellcheck disable=SC2016 # Markdown code spans, not command substitution
grep -qF 'Slowest test modules: `Slow.Tests.Unit` 65.5s.' "$timed/summary.md" || { cat "$timed/summary.md" >&2; fail "the summary does not name the slowest module that ran"; }
pass "the summary names the slowest modules that ran"

# analyzers-clean fails on a visible finding in a changed project and passes without one.
mkdir -p "$proof/analyzers"
printf '[{"FilePath": "%s/src/Kafka/Consumer.cs", "FileChanges": [{"LineNumber": 3, "DiagnosticId": "CA2000", "FormatDescription": "warning CA2000: Dispose objects"}]}]\n' "$(pwd -P)" > "$proof/analyzers/format-report.json"
if python3 scripts/proof.py analyzers-clean --dir "$proof" 2> /dev/null; then fail "analyzers-clean passed with a finding"; fi
printf '[]\n' > "$proof/analyzers/format-report.json"
python3 scripts/proof.py analyzers-clean --dir "$proof" || fail "analyzers-clean failed without a finding"
pass "analyzers-clean reports a finding in a changed project"
