#!/usr/bin/env bash
# Copyright (c) Mahmoud Shaheen. All rights reserved.
# Exercises how scripts/project-graph.py selects a test project for inputs it reaches without a ProjectReference:
# a file outside its directory that it links as an item (a manifest it compares), by path or by wildcard, or declares in
# RepositoryScans (every catalog it scans), and the packages a probe nested in its directory references (a consumer it builds at test time). The
# selections hold locally and in CI's scope. A file moved to another project still selects the project it left.
set -euo pipefail

repo_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT

# project-graph.py resolves the repository from its own path, so the scratch repository carries a copy of it.
mkdir -p "$scratch/scripts"
cp "$repo_root/scripts/project-graph.py" "$scratch/scripts/project-graph.py"
cd "$scratch"
git init -q -b main
git config user.name 'CI test'
git config user.email 'ci@example.invalid'
git config commit.gpgsign false
git config core.hooksPath /dev/null

# write_project <path.csproj> <body>
write_project() {
  mkdir -p "$(dirname -- "$1")"
  printf '<Project Sdk="Microsoft.NET.Sdk">\n%s\n</Project>\n' "$2" > "$1"
}

fence=tests/Headless.Fence.Tests.Unit/Headless.Fence.Tests.Unit.csproj
other=tests/Headless.Other.Tests.Unit/Headless.Other.Tests.Unit.csproj
scan=tests/Headless.Scan.Tests.Unit/Headless.Scan.Tests.Unit.csproj
harness=tests/Headless.Shared.Tests.Harness/Headless.Shared.Tests.Harness.csproj
harness_user=tests/Headless.HarnessUser.Tests.Unit/Headless.HarnessUser.Tests.Unit.csproj
mkdir -p eng
printf 'Headless.Queue\n' > eng/expected-packages.txt
printf 'unrelated\n' > eng/other.txt
write_project src/Headless.Queue/Headless.Queue.csproj ''
write_project src/Headless.Other/Headless.Other.csproj ''
write_project "$fence" '  <ItemGroup><None Include="..\..\eng\expected-packages.txt;..\..\docs\guides\*.md" CopyToOutputDirectory="PreserveNewest" /></ItemGroup>'
# The probe is outside the solution and the host does not reference it: the host's test runs `dotnet build` on it.
write_project tests/Headless.Fence.Tests.Unit/Probes/QueueOnly/QueueOnly.csproj \
  '  <ItemGroup><ProjectReference Include="..\..\..\..\src\Headless.Queue\Headless.Queue.csproj" /></ItemGroup>'
write_project "$other" '  <ItemGroup><ProjectReference Include="..\..\src\Headless.Other\Headless.Other.csproj" /></ItemGroup>'
write_project "$scan" '  <PropertyGroup><RepositoryScans>
    src/**/*.ar*.res.json; src/**/*.props;
    tests/Headless.Q*.Tests.Unit/*.txt
  </RepositoryScans></PropertyGroup>'
write_project "$harness" '  <PropertyGroup><RepositoryScans>src/Headless.Q*/ConfigurationSchema.json</RepositoryScans></PropertyGroup>'
write_project "$harness_user" '  <ItemGroup><ProjectReference Include="..\Headless.Shared.Tests.Harness\Headless.Shared.Tests.Harness.csproj" /></ItemGroup>'
cat > headless-framework.slnx <<XML
<Solution>
  <Project Path="src/Headless.Queue/Headless.Queue.csproj" />
  <Project Path="src/Headless.Other/Headless.Other.csproj" />
  <Project Path="$fence" />
  <Project Path="$other" />
  <Project Path="$scan" />
  <Project Path="$harness" />
  <Project Path="$harness_user" />
</Solution>
XML
echo '// v1' > src/Headless.Queue/Code.cs
echo '{}' > src/Headless.Queue/ConfigurationSchema.json
mkdir -p src/Headless.Queue/Resources
echo '{}' > src/Headless.Queue/Resources/Queue.ar.res.json
seq 1 40 | sed 's|^|// line |' > src/Headless.Other/Moved.cs
git add -A
git commit -qm 'Base'

fail() { printf 'FAIL: %s\n' "$1" >&2; exit 1; }
units() { printf '%s\n' "$1" | python3 scripts/project-graph.py affected --base HEAD --files-from - --list unit | tr '\n' ' '; }
changed() { printf '%s\n' "$1" | python3 scripts/project-graph.py affected --base HEAD --files-from - --list changed; }
# ci_units <changed path>: commits a change to the path on a branch and prints CI's scope and unit-test list for it.
ci_units() {
  git switch -q -C "ci-$2" main
  echo "// $2" >> "$1"
  git commit -qam "change $1"
  rm -rf "$scratch/ci"
  python3 scripts/project-graph.py ci-scope --event pull_request --base main --head HEAD --out-dir "$scratch/ci" 2>/dev/null \
    | grep -E '^(scope|unit_tests)=' | tr '\n' ' '
  printf '%s' "$(cat "$scratch/ci/unit.txt" 2>/dev/null)"
  git switch -q main
}

[ "$(units eng/expected-packages.txt)" = "$fence " ] \
  || fail "a linked manifest should select the test project that links it: $(units eng/expected-packages.txt)"
echo 'PASS: linked manifest selects the test project that links it'

[ "$(units src/Headless.Queue/Code.cs)" = "$fence " ] \
  || fail "a package a nested probe references should select the probe's host: $(units src/Headless.Queue/Code.cs)"
echo 'PASS: package a nested probe references selects the host'

[ "$(units tests/Headless.Fence.Tests.Unit/Probes/QueueOnly/Program.cs)" = "$fence " ] \
  || fail "a probe's own file should select its host: $(units tests/Headless.Fence.Tests.Unit/Probes/QueueOnly/Program.cs)"
echo 'PASS: probe file selects the host'

[ "$(units src/Headless.Other/Code.cs)" = "$other " ] \
  || fail "an unrelated package should not select the fence: $(units src/Headless.Other/Code.cs)"
echo 'PASS: unrelated package leaves the fence out'

# ** spans any number of directories, none included; * stays inside one name; a new file matches like a changed one.
for catalog in src/Headless.Other/Other.ar.res.json src/Headless.Other/Resources/Deep/Other.ar-EG.res.json; do
  [ "$(units "$catalog")" = "$other $scan " ] || fail "a file a scan matches should select the project: $(units "$catalog")"
done
[ "$(units src/Headless.Other/Other.en.res.json)" = "$other " ] \
  || fail "a file no pattern matches should not select the scan: $(units src/Headless.Other/Other.en.res.json)"
[ "$(units tests/Headless.Quota.Tests.Unit/list.txt)" = "$scan " ] \
  || fail "a wildcard in a directory name should match: $(units tests/Headless.Quota.Tests.Unit/list.txt)"
[ -z "$(units tests/Headless.Quota.Tests.Unit/Deep/list.txt)" ] \
  || fail "a single * should not cross a directory: $(units tests/Headless.Quota.Tests.Unit/Deep/list.txt)"
# A build file selects the projects below it, and a test elsewhere that scans it still runs.
[ "$(units src/Headless.Other/Directory.Build.props)" = "$other $scan " ] \
  || fail "a scanned build file should select the scan: $(units src/Headless.Other/Directory.Build.props)"
# The scan changes what the tests see, not what they compile, so the project is not one to analyze.
[ "$(changed src/Headless.Other/Other.ar.res.json)" = src/Headless.Other/Headless.Other.csproj ] \
  || fail "a scanned file should not count as a change to the project that scans it"
# A harness cannot run on its own, so its scan selects the test suites that reference it without marking them changed.
[ "$(units src/Headless.Queue/ConfigurationSchema.json)" = "$fence $harness_user " ] \
  || fail "a harness scan should select test projects that reference the harness: $(units src/Headless.Queue/ConfigurationSchema.json)"
[ "$(changed src/Headless.Queue/ConfigurationSchema.json)" = src/Headless.Queue/Headless.Queue.csproj ] \
  || fail "a harness scan should not mark the harness or its suites as changed: $(changed src/Headless.Queue/ConfigurationSchema.json)"
echo 'PASS: declared scan selects the project that scans the file'

# A wildcard item is part of what the project builds, so unlike a scan it counts as a change to the project.
[ "$(changed docs/guides/new.md)" = "$fence" ] || fail "a file a wildcard item matches should change the project: $(changed docs/guides/new.md)"
[ -z "$(changed docs/guides/deep/new.md)" ] || fail "a single * in an item should not cross a directory: $(changed docs/guides/deep/new.md)"
echo 'PASS: wildcard item selects the project that links the file'

git switch -q -C move main
git mv src/Headless.Other/Moved.cs src/Headless.Queue/Moved.cs
git commit -qm 'Move a file to another project'
moved=$(python3 scripts/project-graph.py affected --base main --list changed | tr '\n' ' ')
git switch -q main
[ "$moved" = 'src/Headless.Other/Headless.Other.csproj src/Headless.Queue/Headless.Queue.csproj ' ] \
  || fail "a moved file should select the project it left and the one it joined: $moved"
echo 'PASS: moved file selects the project it left'

# CI used to run everything for the manifest, which no project claimed; it now narrows to the project that links it.
[ "$(ci_units eng/expected-packages.txt manifest)" = "scope=affected unit_tests=1 $fence" ] \
  || fail "ci-scope should narrow a manifest change to the fence: $(ci_units eng/expected-packages.txt manifest)"
[ "$(ci_units src/Headless.Queue/Code.cs queue)" = "scope=affected unit_tests=1 $fence" ] \
  || fail "ci-scope should select the fence for a probe's package: $(ci_units src/Headless.Queue/Code.cs queue)"
echo 'PASS: ci-scope selects the fence for the manifest and for a probe package'

[ "$(ci_units src/Headless.Queue/Resources/Queue.ar.res.json catalog)" = "scope=affected unit_tests=2 $fence
$scan" ] || fail "ci-scope should select the scan for a catalog: $(ci_units src/Headless.Queue/Resources/Queue.ar.res.json catalog)"
[ "$(ci_units src/Headless.Queue/ConfigurationSchema.json harness-scan)" = "scope=affected unit_tests=2 $fence
$harness_user" ] || fail "ci-scope should select test suites referencing a scanning harness: $(ci_units src/Headless.Queue/ConfigurationSchema.json harness-scan)"
echo 'PASS: ci-scope selects the project that scans the file'

# A file outside every project still runs everything in CI.
[ "$(ci_units eng/other.txt unmapped)" = "scope=full unit_tests=all " ] \
  || fail "ci-scope should keep the full run for an unclaimed file: $(ci_units eng/other.txt unmapped)"
echo 'PASS: ci-scope keeps the full run for an unclaimed file'
