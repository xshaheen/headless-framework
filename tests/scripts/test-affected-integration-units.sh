#!/usr/bin/env bash
# Copyright (c) Mahmoud Shaheen. All rights reserved.
# Exercises which suites scripts/project-graph.py hands the integration gate for an edited package that owns an
# integration project: every unit suite that references the package directly, whatever it is named, and no suite that
# reaches it only through another package; and, with --direct-suites, the same rule for the integration suites.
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
# Reaches Headless.Permissions only through the storage package.
write_project tests/Headless.Permissions.Storage.Tests.Integration/Headless.Permissions.Storage.Tests.Integration.csproj ../../src/Headless.Permissions.Storage/Headless.Permissions.Storage.csproj
# A package whose own suite reaches it through another package, and a second suite that references it directly.
write_project src/Headless.Settings/Headless.Settings.csproj
write_project src/Headless.Settings.Storage/Headless.Settings.Storage.csproj ../Headless.Settings/Headless.Settings.csproj
write_project tests/Headless.Settings.Tests.Integration/Headless.Settings.Tests.Integration.csproj ../../src/Headless.Settings.Storage/Headless.Settings.Storage.csproj
write_project tests/Headless.Host.Tests.Integration/Headless.Host.Tests.Integration.csproj ../../src/Headless.Settings/Headless.Settings.csproj
write_project src/Headless.Testing.Containers/Headless.Testing.Containers.csproj
write_project tests/Headless.Testing.Containers.Tests.Integration/Headless.Testing.Containers.Tests.Integration.csproj ../../src/Headless.Testing.Containers/Headless.Testing.Containers.csproj
# A core package whose relational storage integration suites live under <Package>.Storage.<Provider>.Tests.Integration.
write_project src/Headless.Features/Headless.Features.csproj
write_project src/Headless.Features.Storage.PostgreSql/Headless.Features.Storage.PostgreSql.csproj ../Headless.Features/Headless.Features.csproj
write_project src/Headless.Features.Storage.Sqlite/Headless.Features.Storage.Sqlite.csproj ../Headless.Features/Headless.Features.csproj
write_project tests/Headless.Features.Tests.Harness/Headless.Features.Tests.Harness.csproj ../../src/Headless.Features/Headless.Features.csproj
write_project tests/Headless.Features.Storage.PostgreSql.Tests.Integration/Headless.Features.Storage.PostgreSql.Tests.Integration.csproj ../../src/Headless.Features.Storage.PostgreSql/Headless.Features.Storage.PostgreSql.csproj ../Headless.Features.Tests.Harness/Headless.Features.Tests.Harness.csproj
write_project tests/Headless.Features.Storage.Sqlite.Tests.Integration/Headless.Features.Storage.Sqlite.Tests.Integration.csproj ../../src/Headless.Features.Storage.Sqlite/Headless.Features.Storage.Sqlite.csproj ../Headless.Features.Tests.Harness/Headless.Features.Tests.Harness.csproj
write_project tests/Headless.Features.Core.Tests.Unit/Headless.Features.Core.Tests.Unit.csproj ../../src/Headless.Features/Headless.Features.csproj
git add -A
git commit -qm 'Base'

fail() { printf 'FAIL: %s\n' "$1" >&2; exit 1; }
# list <changed file> <report key> [flag...]: the projects the affected report lists under that key, space-separated.
list() {
  local file="$1" key="$2"
  shift 2
  printf '%s\n' "$file" | python3 scripts/project-graph.py affected --base HEAD --files-from - --list json "$@" \
    | python3 -c 'import json, sys; print(" ".join(json.load(sys.stdin)[sys.argv[1]]), end=" ")' "$key" | sed 's/^ $//'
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

# suites <name>...: the paths of those test projects in report order, as list prints them.
suites() { local name; for name in "$@"; do printf 'tests/%s/%s.csproj ' "$name" "$name"; done; }

permissions=src/Headless.Permissions/Permission.cs
[ "$(list $permissions integration_tests)" = "$(suites Headless.Permissions.Storage.Tests.Integration Headless.Permissions.Tests.Integration)" ] \
  || fail "the default selection should keep every covering integration suite: $(list $permissions integration_tests)"
[ "$(list $permissions integration_tests --direct-suites)" = "$(suites Headless.Permissions.Tests.Integration)" ] \
  || fail "--direct-suites should drop a suite that reaches the package through another: $(list $permissions integration_tests --direct-suites)"
want=$(suites Headless.Features.Tests.Unit Headless.Permissions.Composition.Tests.Unit Headless.Permissions.Tests.Integration)
[ "$(list $permissions build_projects --direct-suites)" = "$want" ] \
  || fail "--direct-suites should build only the suites that run: $(list $permissions build_projects --direct-suites)"
echo 'PASS: --direct-suites keeps and builds only the suites that reference the edited package'

got=$(list src/Headless.Settings/Setting.cs integration_tests --direct-suites)
[ "$got" = "$(suites Headless.Host.Tests.Integration Headless.Settings.Tests.Integration)" ] \
  || fail "--direct-suites should keep a package's own suite even when it reaches the package indirectly: $got"
echo "PASS: --direct-suites keeps the edited package's own suite"

for key in integration_tests build_projects; do
  [ "$(list src/Headless.Caching/Cache.cs $key --direct-suites)" = "$(list src/Headless.Caching/Cache.cs $key)" ] \
    || fail "--direct-suites should change nothing when no edited package owns an integration project ($key)"
done
echo 'PASS: --direct-suites changes nothing without a package to judge'

# Coverage never measures a test-helper package, so the coverage job has nothing to report for one.
[ -z "$(list src/Headless.Testing.Containers/Container.cs integration_packages)" ] || fail 'a test-helper package should not ask for coverage'
[ -n "$(list src/Headless.Testing.Containers/Container.cs integration_tests)" ] || fail 'a test-helper package should still select its suites'
graph_pattern=$(sed -n 's/^UNMEASURED_PACKAGE = //p' "$repo_root/scripts/project-graph.py")
[ -n "$graph_pattern" ] && [ "$graph_pattern" = "$(sed -n 's/^UNMEASURED_ASSEMBLY = //p' "$repo_root/scripts/proof.py")" ] \
  || fail 'project-graph.py and proof.py disagree on which packages coverage leaves out'
graph_providers=$(sed -n 's/^RELATIONAL_STORAGE_PROVIDERS = //p' "$repo_root/scripts/project-graph.py")
[ -n "$graph_providers" ] && [ "$graph_providers" = "$(sed -n 's/^RELATIONAL_STORAGE_PROVIDERS = //p' "$repo_root/scripts/proof.py")" ] \
  || fail 'project-graph.py and proof.py disagree on relational storage provider suites'
echo 'PASS: a test-helper package selects its suites without coverage'

# A core package whose integration suites live under <Package>.Storage.<Provider>.Tests.Integration is integration-covered.
features=src/Headless.Features/Feature.cs
[ "$(list $features integration_packages)" = 'src/Headless.Features/Headless.Features.csproj ' ] \
  || fail "a package with Storage.<Provider>.Tests.Integration suites should be in integration_packages: $(list $features integration_packages)"
[ "$(list $features integration_unit_tests)" = 'tests/Headless.Features.Core.Tests.Unit/Headless.Features.Core.Tests.Unit.csproj ' ] \
  || fail "a package with Storage.<Provider>.Tests.Integration suites should select its direct unit suites: $(list $features integration_unit_tests)"
[ "$(list $features integration_tests --direct-suites)" = "$(suites Headless.Features.Storage.PostgreSql.Tests.Integration Headless.Features.Storage.Sqlite.Tests.Integration)" ] \
  || fail "--direct-suites should keep Storage.<Provider>.Tests.Integration suites: $(list $features integration_tests --direct-suites)"
echo 'PASS: a package with per-engine Storage.<Provider>.Tests.Integration suites is covered by the integration gate'
