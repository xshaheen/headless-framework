#!/usr/bin/env bash
# Copyright (c) Mahmoud Shaheen. All rights reserved.
# Exercises how scripts/project-graph.py selects projects for a change to a build file that project files <Import>:
# it selects the importers and their dependents, not every project. Also exercises a file that a Directory.Build file
# hands to every project below it as an item, such as a banned-API list or the test runner's configuration, and the
# analyzers the root Directory.Build.targets hands to every project that reaches Headless.Checks, and the module generator,
# which only a project that sets GenerateHeadlessAppModule runs. The app map tool, which Headless.Checks packs too, runs
# only in a project that has an AppMap.txt.
# The project files below hold MSBuild properties such as $(MSBuildThisFileDirectory), which the shell must not expand.
# shellcheck disable=SC2016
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

# write_project <path.csproj> <body>
write_project() {
  mkdir -p "$(dirname -- "$1")"
  printf '<Project Sdk="Microsoft.NET.Sdk">\n%s\n</Project>\n' "$2" > "$1"
}

mkdir -p eng
printf '<Project />\n' > eng/Spa.targets
printf '<Project />\n' > eng/Other.targets
write_project src/Headless.Spa/Headless.Spa.csproj '  <Import Project="$(MSBuildThisFileDirectory)..\..\eng\Spa.targets" />'
write_project src/Headless.Relative/Headless.Relative.csproj '  <Import Project="../../eng/Spa.targets" />'
write_project src/Headless.Spa.Consumer/Headless.Spa.Consumer.csproj \
  '  <ItemGroup><ProjectReference Include="..\Headless.Spa\Headless.Spa.csproj" /></ItemGroup>'
write_project src/Headless.Unrelated/Headless.Unrelated.csproj '  <Import Project="$(SomeRoot)/eng/Other.targets" />'
mkdir -p src/Shared/lib tests
printf '<Project>\n%s\n</Project>\n' \
  '  <ItemGroup><Compile Include="$(MSBuildThisFileDirectory)**\*.cs" /></ItemGroup>' > src/Shared/Shared.props
printf 'class Shared;\n' > src/Shared/lib/Shared.cs
write_project src/Headless.Generator/Headless.Generator.csproj '  <Import Project="..\Shared\Shared.props" />'
printf '{}\n' > tests/runner.json
printf 'T:Banned\n' > eng/Banned.txt
printf 'unread\n' > eng/Unread.txt
printf '<Project>\n%s\n</Project>\n' \
  '  <ItemGroup><AdditionalFiles Include="$(MSBuildThisFileDirectory)..\eng\Banned.txt" /></ItemGroup>' > src/Directory.Build.props
printf '<Project>\n%s\n</Project>\n' \
  '  <ItemGroup><Content Include="$(MSBuildThisFileDirectory)runner.json" /></ItemGroup>' > tests/Directory.Build.props
write_project tests/Headless.Spa.Tests.Unit/Headless.Spa.Tests.Unit.csproj ''
write_project src/Headless.Analyzers/Headless.Analyzers.csproj ''
write_project src/Headless.Modules.SourceGenerator/Headless.Modules.SourceGenerator.csproj ''
write_project src/Headless.AppMap.Generator/Headless.AppMap.Generator.csproj ''
carried='OutputItemType="Analyzer" ReferenceOutputAssembly="false" PrivateAssets="all"'
write_project src/Headless.Checks/Headless.Checks.csproj \
  "  <ItemGroup><ProjectReference Include=\"..\\Headless.Analyzers\\Headless.Analyzers.csproj\" $carried /><ProjectReference Include=\"..\\Headless.Modules.SourceGenerator\\Headless.Modules.SourceGenerator.csproj\" $carried /><ProjectReference Include=\"..\\Headless.AppMap.Generator\\Headless.AppMap.Generator.csproj\" ReferenceOutputAssembly=\"false\" PrivateAssets=\"all\" /></ItemGroup>"
write_project src/Headless.Mail/Headless.Mail.csproj \
  '  <ItemGroup><ProjectReference Include="..\Headless.Checks\Headless.Checks.csproj" /></ItemGroup>'
write_project demo/Mail.Module/Mail.Module.csproj \
  '  <PropertyGroup><GenerateHeadlessAppModule>true</GenerateHeadlessAppModule></PropertyGroup><ItemGroup><ProjectReference Include="..\..\src\Headless.Mail\Headless.Mail.csproj" /></ItemGroup>'
write_project demo/Mail.Package/Mail.Package.csproj \
  '  <PropertyGroup><GenerateHeadlessAppModule>internal</GenerateHeadlessAppModule></PropertyGroup><ItemGroup><ProjectReference Include="..\..\src\Headless.Mail\Headless.Mail.csproj" /></ItemGroup>'
write_project demo/Mail.Demo/Mail.Demo.csproj \
  '  <ItemGroup><ProjectReference Include="..\..\src\Headless.Mail\Headless.Mail.csproj" /></ItemGroup>'
printf '# Map\n' > demo/Mail.Demo/AppMap.txt
{
  printf '<Solution>\n'
  find src tests demo -name '*.csproj' -exec printf '  <Project Path="%s" />\n' {} +
  printf '</Solution>\n'
} > headless-framework.slnx
git add -A
git commit -qm 'Base'

fail() { printf 'FAIL: %s\n' "$1" >&2; exit 1; }
list() { printf 'eng/%s\n' "$1" | python3 scripts/project-graph.py affected --base HEAD --files-from - --list "$2" | tr '\n' ' '; }

[ "$(list Spa.targets changed)" = "src/Headless.Relative/Headless.Relative.csproj src/Headless.Spa/Headless.Spa.csproj " ] \
  || fail "an imported build file should select its importers only: $(list Spa.targets changed)"
echo 'PASS: imported build file selects its importers'

[ "$(list Spa.targets affected)" = "src/Headless.Relative/Headless.Relative.csproj src/Headless.Spa.Consumer/Headless.Spa.Consumer.csproj src/Headless.Spa/Headless.Spa.csproj " ] \
  || fail "an imported build file should add the importers' dependents: $(list Spa.targets affected)"
echo 'PASS: imported build file adds the dependents'

# An import through a property the script cannot resolve maps to no project, so the file stays unmapped
# (and CI's scope falls back to a full run) instead of being guessed.
[ -z "$(list Other.targets changed)" ] || fail "an unresolvable import should select nothing: $(list Other.targets changed)"
printf 'eng/Other.targets\n' | python3 scripts/project-graph.py affected --base HEAD --files-from - --list json | grep -q '"eng/Other.targets"' \
  || fail "an unresolvable import should leave the file unmapped"
echo 'PASS: unresolvable import leaves the file unmapped'

report() { printf '%s\n' "$1" | python3 scripts/project-graph.py affected --base HEAD --files-from - --list json; }
changed_by() { printf '%s\n' "$1" | python3 scripts/project-graph.py affected --base HEAD --files-from - --list changed | tr '\n' ' '; }

all_src=$(git ls-files 'src/*.csproj' | sort | tr '\n' ' ')
[ "$(changed_by eng/Banned.txt)" = "$all_src" ] \
  || fail "a file src/Directory.Build.props links should select every src project: $(changed_by eng/Banned.txt)"
# A build-wide trigger, so the analyzers are not narrowed to the projects whose own files changed.
report eng/Banned.txt | python3 -c 'import json, sys; sys.exit(json.load(sys.stdin)["global_triggers"] != ["eng/Banned.txt"])' \
  || fail "a file a Directory.Build file links should count as build-wide"
echo 'PASS: file linked by a Directory.Build file selects every project below it'

[ "$(changed_by tests/runner.json)" = "tests/Headless.Spa.Tests.Unit/Headless.Spa.Tests.Unit.csproj " ] \
  || fail "a file tests/Directory.Build.props links should select the test projects only: $(changed_by tests/runner.json)"
echo 'PASS: the selection stays below the Directory.Build file'

[ "$(changed_by src/Shared/lib/Shared.cs)" = "src/Headless.Generator/Headless.Generator.csproj " ] \
  || fail "a file an imported build file compiles should select the importer: $(changed_by src/Shared/lib/Shared.cs)"
[ "$(changed_by src/Shared/lib/Deleted.cs)" = "src/Headless.Generator/Headless.Generator.csproj " ] \
  || fail "a file deleted from a compiled folder should select the importer: $(changed_by src/Shared/lib/Deleted.cs)"
echo 'PASS: source an imported build file compiles selects the importer'

[ -z "$(changed_by eng/Unread.txt)" ] || fail "a file nothing links should select nothing: $(changed_by eng/Unread.txt)"
echo 'PASS: file nothing links selects nothing'

# A test result is reused by the key of what its module reads, so the shared file must be part of that key.
python3 - <<'PY' || fail "a proof key should cover what a Directory.Build file or an imported build file links"
import importlib.util, sys
spec = importlib.util.spec_from_file_location("graph", "scripts/project-graph.py")
graph = importlib.util.module_from_spec(spec)
sys.modules["graph"] = graph
spec.loader.exec_module(graph)
projects = graph.load_graph()
def covers(key, file):
    paths = graph.closure_input_paths({key}, projects)
    return file in graph.input_blobs(paths, graph.closure_input_patterns({key}, projects))
sys.exit(not (
    covers("tests/Headless.Spa.Tests.Unit/Headless.Spa.Tests.Unit.csproj", "tests/runner.json")
    and covers("src/Headless.Generator/Headless.Generator.csproj", "src/Shared/lib/Shared.cs")
))
PY
echo 'PASS: proof key covers what a shared build file links'

printf 'class Rule;\n' > src/Headless.Analyzers/Rule.cs
git add -A
git commit -qm 'Rule'
affected_by() { printf '%s\n' "$1" | python3 scripts/project-graph.py affected --base HEAD --files-from - --list affected | tr '\n' ' '; }
[ "$(affected_by src/Headless.Analyzers/Rule.cs)" = "demo/Mail.Demo/Mail.Demo.csproj demo/Mail.Module/Mail.Module.csproj demo/Mail.Package/Mail.Package.csproj src/Headless.Analyzers/Headless.Analyzers.csproj src/Headless.Checks/Headless.Checks.csproj src/Headless.Mail/Headless.Mail.csproj " ] \
  || fail "a changed rule should select every project that reaches Headless.Checks and no other: $(affected_by src/Headless.Analyzers/Rule.cs)"
echo 'PASS: changed rule selects every project that reaches Headless.Checks'

printf 'class Section;\n' > src/Headless.Modules.SourceGenerator/Section.cs
[ "$(changed_by src/Headless.Modules.SourceGenerator/Section.cs)" = "src/Headless.Modules.SourceGenerator/Headless.Modules.SourceGenerator.csproj " ] \
  || fail "the module generator should own its files: $(changed_by src/Headless.Modules.SourceGenerator/Section.cs)"
[[ "$(affected_by src/Headless.Modules.SourceGenerator/Section.cs)" == *demo/Mail.Module/Mail.Module.csproj* ]] \
  || fail "a changed module generator should select a project that generates a module"
# CI selects dependents of dependents too. Headless.Checks packs the generator and does not run it, so the projects that
# reach Headless.Checks stay out unless something else in the change selects them.
transitively_affected_by() { printf '%s\n' "$@" | python3 scripts/project-graph.py affected --base HEAD --files-from - --transitive --list affected | tr '\n' ' '; }
[ "$(transitively_affected_by src/Headless.Modules.SourceGenerator/Section.cs)" = "demo/Mail.Module/Mail.Module.csproj demo/Mail.Package/Mail.Package.csproj src/Headless.Checks/Headless.Checks.csproj src/Headless.Modules.SourceGenerator/Headless.Modules.SourceGenerator.csproj " ] \
  || fail "a changed module generator should not reach the projects that run no generator: $(transitively_affected_by src/Headless.Modules.SourceGenerator/Section.cs)"
for pair in "src/Headless.Checks/Checks.cs src/Headless.Modules.SourceGenerator/Section.cs" "src/Headless.Analyzers/Rule.cs src/Headless.Modules.SourceGenerator/Section.cs"; do
  read -r -a both <<< "$pair"
  [[ "$(transitively_affected_by "${both[@]}")" == *demo/Mail.Demo/Mail.Demo.csproj*src/Headless.Mail/Headless.Mail.csproj* ]] \
    || fail "a changed generator should not hide what ${both[0]} selects: $(transitively_affected_by "${both[@]}")"
done
rm src/Headless.Modules.SourceGenerator/Section.cs
python3 - <<'PY' || fail "only a project that generates a module should reference the module generator"
import importlib.util, sys
spec = importlib.util.spec_from_file_location("graph", "scripts/project-graph.py")
graph = importlib.util.module_from_spec(spec)
sys.modules["graph"] = graph
spec.loader.exec_module(graph)
generator = "src/Headless.Modules.SourceGenerator/Headless.Modules.SourceGenerator.csproj"
found = {key for key, project in graph.load_graph().items() if generator in project.references}
sys.exit(found != {
    "src/Headless.Checks/Headless.Checks.csproj",
    "demo/Mail.Module/Mail.Module.csproj",
    "demo/Mail.Package/Mail.Package.csproj",
})
PY
echo 'PASS: module generator runs only in a project that generates a module'

printf 'class Text;\n' > src/Headless.AppMap.Generator/Text.cs
[ "$(transitively_affected_by src/Headless.AppMap.Generator/Text.cs)" = "demo/Mail.Demo/Mail.Demo.csproj src/Headless.AppMap.Generator/Headless.AppMap.Generator.csproj src/Headless.Checks/Headless.Checks.csproj " ] \
  || fail "a changed app map tool should select the projects that have a map: $(transitively_affected_by src/Headless.AppMap.Generator/Text.cs)"
rm src/Headless.AppMap.Generator/Text.cs
[ "$(changed_by demo/Mail.Demo/AppMap.txt)" = "demo/Mail.Demo/Mail.Demo.csproj " ] \
  || fail "a changed map should select its host: $(changed_by demo/Mail.Demo/AppMap.txt)"
echo 'PASS: app map tool runs only in a project that has a map'

python3 scripts/project-graph.py affected --base HEAD~1 --out-dir "$scratch/out" > /dev/null
[ ! -s "$scratch/out/changed-names.txt" ] \
  || fail "a changed rule should analyze every built project, not only its own: $(cat "$scratch/out/changed-names.txt")"
echo 'PASS: changed rule is run on every project it selects'
