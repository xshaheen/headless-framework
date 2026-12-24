#!/usr/bin/env bash
# Copyright (c) Mahmoud Shaheen. All rights reserved.
# Exercises which unit suites scripts/project-graph.py hands the integration gate for an edited package that owns an
# integration project: every unit suite that references the package directly, whatever it is named, and no suite that
# reaches it only through another package.
set -euo pipefail

repo_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT

# project-graph.py resolves the repository from its own path, so the scratch repository carries a copy of it.
mkdir -p "$scratch/scripts"
cp "$repo_root/scripts/project-graph.py" "$scratch/scripts/project-graph.py"
cd "$scratch"
git init -q
git config user.name 'CI test'
git config user.email 'ci@example.invalid'
git config commit.gpgsign false
git config core.hooksPath /dev/null

# write_project <path.csproj> [referenced .csproj, relative to the project] ...
write_project() {
  local path="$1" reference
  shift
  mkdir -p "$(dirname -- "$path")"
  {
    printf '<Project Sdk="Microsoft.NET.Sdk">\n  <ItemGroup>\n'
    for reference in "$@"; do printf '    <ProjectReference Include="%s" />\n' "$reference"; done
    printf '  </ItemGroup>\n</Project>\n'
  } > "$path"
}

write_project src/Headless.Permissions/Headless.Permissions.csproj
write_project src/Headless.Permissions.Storage/Headless.Permissions.Storage.csproj ../Headless.Permissions/Headless.Permissions.csproj
write_project src/Headless.Caching/Headless.Caching.csproj
write_project src/Headless.Caching.Redis/Headless.Caching.Redis.csproj ../Headless.Caching/Headless.Caching.csproj
write_project tests/Headless.Permissions.Tests.Integration/Headless.Permissions.Tests.Integration.csproj ../../src/Headless.Permissions/Headless.Permissions.csproj
write_project tests/Headless.Permissions.Composition.Tests.Unit/Headless.Permissions.Composition.Tests.Unit.csproj ../../src/Headless.Permissions/Headless.Permissions.csproj
write_project tests/Headless.Features.Tests.Unit/Headless.Features.Tests.Unit.csproj ../../src/Headless.Permissions/Headless.Permissions.csproj
write_project tests/Headless.Permissions.Storage.Tests.Unit/Headless.Permissions.Storage.Tests.Unit.csproj ../../src/Headless.Permissions.Storage/Headless.Permissions.Storage.csproj
write_project tests/Headless.Caching.Redis.Tests.Integration/Headless.Caching.Redis.Tests.Integration.csproj ../../src/Headless.Caching.Redis/Headless.Caching.Redis.csproj
write_project tests/Headless.Caching.Redis.Tests.Unit/Headless.Caching.Redis.Tests.Unit.csproj ../../src/Headless.Caching.Redis/Headless.Caching.Redis.csproj
write_project tests/Headless.Caching.Tests.Unit/Headless.Caching.Tests.Unit.csproj ../../src/Headless.Caching/Headless.Caching.csproj
git add -A
git commit -qm 'Base'

fail() { printf 'FAIL: %s\n' "$1" >&2; exit 1; }
# list <changed file> <report key>: the projects the affected report lists under that key, space-separated.
list() {
  printf '%s\n' "$1" | python3 scripts/project-graph.py affected --base HEAD --files-from - --list json \
    | python3 -c 'import json, sys; print(" ".join(json.load(sys.stdin)[sys.argv[1]]), end=" ")' "$2" | sed 's/^ $//'
}

# Headless.Permissions has no unit project named after it: its suites are Composition and Features. The storage
# package's suite reaches it only through Headless.Permissions.Storage, so it does not run the edited code directly.
want='tests/Headless.Features.Tests.Unit/Headless.Features.Tests.Unit.csproj tests/Headless.Permissions.Composition.Tests.Unit/Headless.Permissions.Composition.Tests.Unit.csproj '
got=$(list src/Headless.Permissions/Permission.cs integration_unit_tests)
[ "$got" = "$want" ] || fail "an edited package should bring every unit suite that references it: $got"
echo 'PASS: unit suites named after another package are selected'

got=$(list src/Headless.Caching.Redis/RedisCache.cs integration_unit_tests)
[ "$got" = 'tests/Headless.Caching.Redis.Tests.Unit/Headless.Caching.Redis.Tests.Unit.csproj ' ] \
  || fail "a package with a same-named unit suite should keep it, and only it: $got"
echo 'PASS: a same-named unit suite is still selected'

# Headless.Caching owns no integration project, so verify-affected judges it and the integration gate adds nothing.
[ -z "$(list src/Headless.Caching/Cache.cs integration_unit_tests)" ] \
  || fail "a package without an integration project should add no unit suite: $(list src/Headless.Caching/Cache.cs integration_unit_tests)"
echo 'PASS: a package without an integration project adds no unit suite'
