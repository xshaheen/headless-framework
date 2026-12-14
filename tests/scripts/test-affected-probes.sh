#!/usr/bin/env bash
# Copyright (c) Mahmoud Shaheen. All rights reserved.
# Exercises how scripts/project-graph.py selects a test project for inputs it reaches without a ProjectReference:
# a file outside its directory that it links as an item (a manifest it compares), and the packages a probe nested in
# its directory references (a consumer it builds at test time). Both selections hold locally and in CI's scope.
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
mkdir -p eng
printf 'Headless.Queue\n' > eng/expected-packages.txt
printf 'unrelated\n' > eng/other.txt
write_project src/Headless.Queue/Headless.Queue.csproj ''
write_project src/Headless.Other/Headless.Other.csproj ''
write_project "$fence" '  <ItemGroup><None Include="..\..\eng\expected-packages.txt" CopyToOutputDirectory="PreserveNewest" /></ItemGroup>'
# The probe is outside the solution and the host does not reference it: the host's test runs `dotnet build` on it.
write_project tests/Headless.Fence.Tests.Unit/Probes/QueueOnly/QueueOnly.csproj \
  '  <ItemGroup><ProjectReference Include="..\..\..\..\src\Headless.Queue\Headless.Queue.csproj" /></ItemGroup>'
write_project "$other" '  <ItemGroup><ProjectReference Include="..\..\src\Headless.Other\Headless.Other.csproj" /></ItemGroup>'
cat > headless-framework.slnx <<XML
<Solution>
  <Project Path="src/Headless.Queue/Headless.Queue.csproj" />
  <Project Path="src/Headless.Other/Headless.Other.csproj" />
  <Project Path="$fence" />
  <Project Path="$other" />
</Solution>
XML
echo '// v1' > src/Headless.Queue/Code.cs
git add -A
git commit -qm 'Base'

fail() { printf 'FAIL: %s\n' "$1" >&2; exit 1; }
units() { printf '%s\n' "$1" | python3 scripts/project-graph.py affected --base HEAD --files-from - --list unit | tr '\n' ' '; }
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

# CI used to run everything for the manifest, which no project claimed; it now narrows to the project that links it.
[ "$(ci_units eng/expected-packages.txt manifest)" = "scope=affected unit_tests=1 $fence" ] \
  || fail "ci-scope should narrow a manifest change to the fence: $(ci_units eng/expected-packages.txt manifest)"
[ "$(ci_units src/Headless.Queue/Code.cs queue)" = "scope=affected unit_tests=1 $fence" ] \
  || fail "ci-scope should select the fence for a probe's package: $(ci_units src/Headless.Queue/Code.cs queue)"
echo 'PASS: ci-scope selects the fence for the manifest and for a probe package'

# A file outside every project still runs everything in CI.
[ "$(ci_units eng/other.txt unmapped)" = "scope=full unit_tests=all " ] \
  || fail "ci-scope should keep the full run for an unclaimed file: $(ci_units eng/other.txt unmapped)"
echo 'PASS: ci-scope keeps the full run for an unclaimed file'
