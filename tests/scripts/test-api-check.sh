#!/usr/bin/env bash
# Copyright (c) Mahmoud Shaheen. All rights reserved.
# Exercises scripts/api-check.py against a scratch repository holding one small packable library: a removed, added, or
# suppressed public member fails; a new or removed package fails; a branch with no packable change packs nothing; a
# clone without its release tag fails closed; and unreleased public API on the base fails only the release
# precondition. It packs real packages, so it needs the .NET SDK and takes about a minute.
# The project files below hold MSBuild properties such as $(BundledNETCoreAppTargetFrameworkVersion), which the shell
# must not expand.
# shellcheck disable=SC2016
set -euo pipefail

repo_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
command -v dotnet >/dev/null 2>&1 || { echo 'FAIL: dotnet is not on PATH; this test packs real packages' >&2; exit 4; }
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT

# The scripts resolve the repository from their own path, so the scratch repository carries copies of them.
mkdir -p "$scratch/scripts"
cp "$repo_root/scripts/api-check.py" "$repo_root/scripts/api-check.proj" "$repo_root/scripts/project-graph.py" "$repo_root/scripts/proof.py" "$scratch/scripts/"
cd "$scratch"
git init -q -b main
git config user.name 'CI test'
git config user.email 'ci@example.invalid'
git config commit.gpgsign false
git config core.hooksPath /dev/null
printf 'bin/\nobj/\n' > .gitignore

# The bundled target framework needs no package download, and no global.json pins the SDK the runner has.
write_library() {
  mkdir -p "src/$1"
  printf '<Project Sdk="Microsoft.NET.Sdk">\n  <PropertyGroup>\n    <TargetFramework>net$(BundledNETCoreAppTargetFrameworkVersion)</TargetFramework>\n    <Version>1.0.0</Version>\n%s\n  </PropertyGroup>\n</Project>\n' "${2:-}" > "src/$1/$1.csproj"
}
# write_greeter <public members>
write_greeter() {
  printf 'namespace Proto;\n\npublic class Greeter\n{\n%s\n    internal string Secret() => "s";\n}\n' "$1" > src/Proto.Lib/Greeter.cs
}

write_library Proto.Lib
write_greeter '    public string Hello() => "hi";
    public string Bye() => "bye";'
git add -A
git commit -qm 'Base'
git tag 1.0.0

fail() { printf 'FAIL: %s\n' "$1" >&2; [ -f "$scratch/out.txt" ] && cat "$scratch/out.txt" >&2; exit 1; }
# check <expected exit> [args...]: runs the check against main and keeps its output in out.txt.
check() {
  local expected="$1" code=0
  shift
  python3 scripts/api-check.py --base main --release-scope branch --out-dir "$scratch/run" "$@" > "$scratch/out.txt" 2>&1 || code=$?
  [ "$code" = "$expected" ] || fail "expected exit $expected, got $code"
}
has() { grep -qF -- "$1" "$scratch/out.txt" || fail "output lacks: $1"; }
lacks() { ! grep -qF -- "$1" "$scratch/out.txt" || fail "output should not contain: $1"; }
branch() { git checkout -q main && git checkout -q -B "$1" main; }
reset() { git checkout -q -- . && git clean -qfdx -e .gitignore; }

# A branch that changes no packable project passes without packing anything.
branch docs
printf 'notes\n' > README.md
check 0
has 'trusted class: this branch against its merge base'
has 'no packable project changed'
has 'result: PASS'
[ ! -d "$scratch/run/logs" ] || fail 'a branch with no packable change should pack nothing'
echo 'PASS: no packable change packs nothing'
reset

# Removing a public method fails and names the member.
branch remove
write_greeter '    public string Hello() => "hi";'
check 3
has 'trusted class: this branch against its merge base'
has 'removed: Member '"'"'string Proto.Greeter.Bye()'"'"
has 'result: FAIL'
echo 'PASS: a removed member fails, naming it'

# A committed suppression file and every project-side switch leave the finding in place. The suppression names the
# library's real target framework, so package validation run the usual way would honor it.
tfm=$(dotnet msbuild src/Proto.Lib/Proto.Lib.csproj -getProperty:TargetFramework -nologo)
cat > src/Proto.Lib/CompatibilitySuppressions.xml <<XML
<?xml version="1.0" encoding="utf-8"?>
<Suppressions xmlns:xsd="http://www.w3.org/2001/XMLSchema" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
  <Suppression>
    <DiagnosticId>CP0002</DiagnosticId>
    <Target>M:Proto.Greeter.Bye</Target>
    <Left>lib/$tfm/Proto.Lib.dll</Left>
    <Right>lib/$tfm/Proto.Lib.dll</Right>
    <IsBaselineSuppression>true</IsBaselineSuppression>
  </Suppression>
</Suppressions>
XML
write_library Proto.Lib '    <NoWarn>$(NoWarn);CP0002</NoWarn>
    <EnablePackageValidation>false</EnablePackageValidation>
    <ApiCompatSuppressionFile>CompatibilitySuppressions.xml</ApiCompatSuppressionFile>
    <EnableStrictModeForBaselineValidation>false</EnableStrictModeForBaselineValidation>'
git add -A
git commit -qm 'Remove Bye with a suppression'
check 3
has 'removed: Member '"'"'string Proto.Greeter.Bye()'"'"
echo 'PASS: a committed suppression does not pass the check'
reset

# Adding a public method fails too, and names the new member.
branch add
write_greeter '    public string Hello() => "hi";
    public string Bye() => "bye";
    public string Wave(int times) => "wave";'
check 3
has 'added: Member '"'"'string Proto.Greeter.Wave(int)'"'"
echo 'PASS: an added member fails, naming it'

# Warn mode reports the same finding, exits 0, and the gate summary shows it instead of a bare PASS.
check 0 --mode warn
has 'result: WARN'
has 'added: Member '"'"'string Proto.Greeter.Wave(int)'"'"
mkdir -p "$scratch/bundle/api-check"
cp "$scratch/run/api-check.json" "$scratch/bundle/api-check/api-check.json"
printf '{"base": "main", "changed_projects": ["src/Proto.Lib/Proto.Lib.csproj"]}\n' > "$scratch/bundle/affected.json"
printf '{"name": "api-check", "command": [], "exit_code": 0, "seconds": 1.0, "log": "api-check.log", "note": ""}\n' > "$scratch/bundle/stages.jsonl"
python3 scripts/proof.py summarize --dir "$scratch/bundle" > /dev/null
grep -qF '| `api-check` | WARN: 2 public API finding(s)' "$scratch/bundle/summary.md" || { cat "$scratch/bundle/summary.md" >&2; fail 'the summary should show the warn row'; }
grep -qF "Proto.Greeter.Wave(int)" "$scratch/bundle/summary.md" || fail 'the summary should list the added member'
echo 'PASS: warn mode exits 0 and the summary lists the finding'
reset

# A new packable project fails as a new package; a deleted one fails as a removed package.
branch new-package
write_library Proto.Extra
printf 'namespace Proto;\n\npublic static class Extra { }\n' > src/Proto.Extra/Extra.cs
check 3
has 'new package: src/Proto.Extra/Proto.Extra.csproj'
echo 'PASS: a new packable project fails as a new package'
reset
branch remove-package
git rm -rq src/Proto.Lib
check 3
has 'removed package: src/Proto.Lib/Proto.Lib.csproj'
echo 'PASS: a deleted packable project fails as a removed package'
git checkout -q -f main

# A rename reads as the old package removed and the new one added.
branch rename-package
git mv src/Proto.Lib src/Proto.Renamed
git mv src/Proto.Renamed/Proto.Lib.csproj src/Proto.Renamed/Proto.Renamed.csproj
git commit -qm 'Rename the package'
check 3
has 'removed package: src/Proto.Lib/Proto.Lib.csproj'
has 'new package: src/Proto.Renamed/Proto.Renamed.csproj'
echo 'PASS: a renamed package fails as removed and new'
git checkout -q -f main

# A package-validation rule (PKV), such as a target framework the package stopped shipping, is a finding, not a
# failure to compare. The parser is checked on the task's own message shape, since dropping a framework needs a
# second targeting pack this test cannot count on.
python3 - <<'PY_CHECK'
import importlib.util
spec = importlib.util.spec_from_file_location("api_check", "scripts/api-check.py")
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)
output = (
    "/x/scripts/api-check.proj(26,5): error PKV006: The target framework 'net9.0' is no longer supported in the "
    "latest version. [/x/scripts/api-check.proj]\n"
    "/x/scripts/api-check.proj(26,5): error : API breaking changes found.\n"
)
found = module.differences(output)
assert found == ["changed: The target framework 'net9.0' is no longer supported in the latest version. (PKV006)"], found
PY_CHECK
echo 'PASS: a package-validation (PKV) error reads as a finding'

# A changed source generator selects the packages that consume it, since its output can be their public API.
branch generator
write_library Headless.Generator.Demo
printf 'namespace Demo;\n\npublic static class Marker { }\n' > src/Headless.Generator.Demo/Marker.cs
write_library Proto.Consumer
printf '<Project Sdk="Microsoft.NET.Sdk">\n  <PropertyGroup>\n    <TargetFramework>net$(BundledNETCoreAppTargetFrameworkVersion)</TargetFramework>\n  </PropertyGroup>\n  <ItemGroup>\n    <ProjectReference Include="../Headless.Generator.Demo/Headless.Generator.Demo.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" PrivateAssets="all" />\n  </ItemGroup>\n</Project>\n' > src/Proto.Consumer/Proto.Consumer.csproj
git add -A
git commit -qm 'Add a generator and its consumer'
git checkout -q -B generator-change
printf 'namespace Demo;\n\npublic static class Marker { public const int Version = 2; }\n' > src/Headless.Generator.Demo/Marker.cs
python3 scripts/api-check.py --base generator --release-scope branch --list-projects > "$scratch/out.txt" 2>&1 || fail 'listing the projects should succeed'
has 'trusted class: src/Headless.Generator.Demo/Headless.Generator.Demo.csproj src/Proto.Consumer/Proto.Consumer.csproj'
echo 'PASS: a changed generator selects its consumers'
git checkout -q -f main

# A clone without the release tag fails closed with a hint to fetch tags.
branch no-tag
write_greeter '    public string Hello() => "hello";
    public string Bye() => "bye";'
git tag -d 1.0.0 > /dev/null
check 1
has 'git fetch --tags origin'
git tag 1.0.0 main
echo 'PASS: a missing release tag fails closed'
reset

# The base already holds an unreleased removal; this branch changes only a method body. The trusted class passes and
# the release precondition fails, saying the change is not this branch's.
git checkout -q main
write_greeter '    public string Hello() => "hi";'
git commit -qam 'Remove Bye on main after the release'
branch internal-fix
write_greeter '    public string Hello() => "hello";'
check 3
has 'trusted class: this branch against its merge base'
grep -qE 'trusted class: .*: PASS$' "$scratch/out.txt" || fail 'the trusted class should pass'
grep -qE 'release precondition: this branch against the last release tag 1.0.0 .*: FAIL$' "$scratch/out.txt" || fail 'the release precondition should fail'
has 'the base holds unreleased public API changes since 1.0.0 that this branch did not make'
has 'removed: Member '"'"'string Proto.Greeter.Bye()'"'"
echo 'PASS: unreleased removal on the base fails only the release precondition'

# The release scope `all` reaches it too from a branch that touches no packable project at all.
reset
branch docs-after-removal
printf 'notes\n' > README.md
code=0
python3 scripts/api-check.py --base main --release-scope all --out-dir "$scratch/run" > "$scratch/out.txt" 2>&1 || code=$?
[ "$code" = 3 ] || fail "expected exit 3 for the release scope all, got $code"
grep -qE 'trusted class: .*no packable project changed\): PASS$' "$scratch/out.txt" || fail 'the trusted class should pass with nothing to pack'
has 'the base holds unreleased public API changes since 1.0.0'
echo 'PASS: the release scope all sees unreleased changes outside the branch'
lacks 'ERROR'
