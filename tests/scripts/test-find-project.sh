#!/usr/bin/env bash
# Copyright (c) Mahmoud Shaheen. All rights reserved.
# Exercises the project lookup behind PROJECT=, TEST_PROJECT=, and the test filter targets, against a scratch repository
# and a stand-in dotnet: a bare name or a filter resolves to one project, and an ambiguous or unknown one stops with
# exit 2 and the candidates instead of widening the run to the whole solution.
set -euo pipefail

repo_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT

fail() { printf 'FAIL: %s\n' "$1" >&2; exit 1; }
pass() { printf 'PASS: %s\n' "$1"; }

mkdir -p "$scratch/repo/scripts" "$scratch/bin"
cp "$repo_root/Makefile" "$scratch/repo/"
cp "$repo_root/scripts/project-graph.py" "$repo_root/scripts/proof.py" "$repo_root/scripts/resource_usage.py" "$scratch/repo/scripts/"
cat > "$scratch/bin/dotnet" <<'SH2'
#!/usr/bin/env bash
printf '%s\n' "attach=${TESTINGPLATFORM_WAIT_ATTACH_DEBUGGER:-0} $*" >> "$DOTNET_LOG"
SH2
chmod +x "$scratch/bin/dotnet"
export DOTNET_LOG="$scratch/dotnet.log"
cd "$scratch/repo"
git init -q -b main
git config core.hooksPath /dev/null

# project <path>; test_class <project> <namespace> <class> <method>
project() { mkdir -p "$(dirname "$1")/obj"; printf '<Project Sdk="Microsoft.NET.Sdk" />\n' > "$1"; touch "$(dirname "$1")/obj/project.assets.json"; }
test_class() {
  printf 'namespace %s;\n\npublic sealed class %s : TestBase\n{\n    [Fact]\n    public async Task %s() { }\n}\n' "$2" "$3" "$4" > "tests/$1/$3.cs"
}
project src/Headless.Slugs/Headless.Slugs.csproj
project src/Headless.Sms/Headless.Sms.csproj
project tests/Headless.Slugs.Tests.Unit/Headless.Slugs.Tests.Unit.csproj
project tests/Headless.Sms.Tests.Unit/Headless.Sms.Tests.Unit.csproj
project tests/Headless.Sms.Tests.Harness/Headless.Sms.Tests.Harness.csproj
printf 'obj/\nartifacts/\n' > .gitignore
test_class Headless.Slugs.Tests.Unit Tests.Slugs SlugTests should_slugify
test_class Headless.Slugs.Tests.Unit Tests.Slugs SetupTests should_register_slugs
test_class Headless.Sms.Tests.Unit Tests.Sms SetupTests should_register_sms
test_class Headless.Sms.Tests.Harness Tests.Sms SmsConformanceTests should_send
git add -A

slugs=src/Headless.Slugs/Headless.Slugs.csproj
slug_tests=tests/Headless.Slugs.Tests.Unit/Headless.Slugs.Tests.Unit.csproj

# finds <expected path> <find-project args...>; rejects <expected message> <find-project args...>
finds() {
  local want="$1" got; shift
  got=$(python3 scripts/project-graph.py find-project "$@" 2> /dev/null) || fail "find-project $* failed"
  [[ "$got" == "$want" ]] || fail "find-project $*: $got, want $want"
}
rejects() {
  local want="$1" code=0; shift
  python3 scripts/project-graph.py find-project "$@" > "$scratch/out" 2> "$scratch/err" || code=$?
  [[ "$code" == 2 ]] || fail "find-project $*: exit $code, want 2"
  [[ ! -s "$scratch/out" ]] || fail "find-project $* printed a project: $(cat "$scratch/out")"
  grep -qF -- "$want" "$scratch/err" || fail "find-project $*: $(cat "$scratch/err")"
}

for name in Headless.Slugs Slugs headless.slugs src/Headless.Slugs/ "$slugs"; do finds "$slugs" --name "$name"; done
rejects "$slugs" --name Slgs
pass "a project resolves by name, short name, folder, and path, and a typo lists the close names"

finds "$slug_tests" --class '*SlugTests'
finds "$slug_tests" --class Tests.Slugs.SlugTests
finds "$slug_tests" --method '*should_slugify'
finds "$slug_tests" --namespace Tests.Slugs
finds "$slug_tests" --query '/Headless.Slugs.Tests.Unit/*/*/*'
finds "$slug_tests" --query '/*/*/SlugTests/*'
finds "$slug_tests" --query '/*/*/*/should_slugify'
finds "$slug_tests" --query '/*/*/?/should_slugify'
finds "$slug_tests" --query '/Headless.Slugs.*/*/SetupTests/*'
finds "$slug_tests" --query '/*/Tests.Slugs/SetupTests/*[Category=Unit]'
pass "a class, method, namespace, or query filter resolves to the project that declares it"

# Both projects declare SetupTests; the namespace or the class in the filter tells them apart.
finds "$slug_tests" --class Tests.Slugs.SetupTests
finds "$slug_tests" --class 'Tests.Slugs.*'
finds "$slug_tests" --method Tests.Slugs.SetupTests.should_register_slugs
finds "$slug_tests" --method 'Tests.Slugs.SetupTests.*'
rejects 'no test class' --class Tests.Wrong.SlugTests
pass "a namespace or class in the filter narrows the lookup"

printf 'namespace Tests.Slugs;\n\n/// so the class stays here\npublic sealed record RecordTests\n{\n    public class InnerTests { }\n    private const string S = "class Quoted";\n}\npublic class BoxTests<T> { }\nfile sealed class HiddenTests { }\npublic class MethodTests\n{\n    // void should_be_commented()\n    private const string M = "async Task should_be_quoted(";\n    private static async Task should_be_private() { }\n    [Fact] public async Task should_share_a_line() { }\n}\n' > tests/Headless.Slugs.Tests.Unit/Shapes.cs
finds "$slug_tests" --class '*RecordTests'
finds "$slug_tests" --class 'Tests.Slugs.RecordTests+InnerTests'
finds "$slug_tests" --class '*BoxTests`1'
for name in stays Quoted HiddenTests; do rejects 'no test class' --class "$name"; done
finds "$slug_tests" --class 'Tests.Slugs.RecordTests+*'
finds "$slug_tests" --method '*should_share_a_line'
for name in should_be_commented should_be_quoted should_be_private; do rejects 'no test method' --method "$name"; done
pass "records, nested, and generic classes resolve; comments, strings, and private declarations do not"

rejects 'TEST_PROJECT=Headless.Sms.Tests.Unit' --class '*SetupTests'
rejects 'only in shared test code' --class SmsConformanceTests
rejects "no test class under tests/ matches 'Missing'" --class Missing
rejects 'cannot tell the test project' --class '*'
rejects 'cannot tell the test project' --query '/Headless.Slugs.Tests.Unit/*/*/*|/Headless.Sms.Tests.Unit/*/*/*'
rejects 'cannot tell the test project' --query '/**/SlugTests/*'
rejects 'no test query' --query '/Headless.Sms.*/*/SlugTests/*'
rejects 'no runnable test project' --query '/Headless.Slugs/*/*/*'
rejects 'no runnable test project' --query '/Headless.Sms.Tests.Harness/*/*/*'
rejects 'cannot tell the test project' --trait Category=Unit
pass "an ambiguous, shared, unknown, or catch-all filter stops with the way to narrow it"

# An untracked test file counts, and a deleted project does not.
test_class Headless.Slugs.Tests.Unit Tests.Slugs BrandNewTests should_be_found
finds "$slug_tests" --class BrandNewTests
rm "$slug_tests"
rejects 'no test class' --class SlugTests
printf '<Project Sdk="Microsoft.NET.Sdk" />\n' > "$slug_tests"
touch tests/Headless.Slugs.Tests.Unit/obj/project.assets.json
pass "the lookup reads the working tree, not the last commit"

run_make() { : > "$DOTNET_LOG"; code=0; make --no-print-directory DOTNET="$scratch/bin/dotnet" "$@" > "$scratch/make.out" 2>&1 || code=$?; }
logged() { grep -qF -- "$1" "$DOTNET_LOG" || { cat "$scratch/make.out" "$DOTNET_LOG" >&2; fail "$2"; }; }

run_make test-class CLASS='*SlugTests'
[[ "$code" == 0 ]] || { cat "$scratch/make.out" >&2; fail "test-class exit $code"; }
logged "test --project $slug_tests" "test-class did not run the project that holds the class"
run_make test-class CLASS='*SetupTests'
[[ "$code" != 0 && ! -s "$DOTNET_LOG" ]] || fail "an ambiguous class still started dotnet"
run_make test-class CLASS='*SetupTests' TEST_PROJECT=Sms.Tests.Unit
[[ "$code" == 0 ]] || fail "test-class with TEST_PROJECT exit $code"
logged 'test --project tests/Headless.Sms.Tests.Unit/Headless.Sms.Tests.Unit.csproj' "TEST_PROJECT did not pick the project by name"
run_make test-method METHOD='*should_slugify'
logged "--filter-method *should_slugify" "test-method did not pass its filter"
run_make test-namespace NAMESPACE=Tests.Slugs
logged "--filter-namespace Tests.Slugs" "test-namespace did not pass its filter"
run_make test-trait TRAIT=Category=Unit
[[ "$code" != 0 && ! -s "$DOTNET_LOG" ]] || fail "test-trait without TEST_PROJECT started dotnet"
run_make build-project PROJECT=Slugs
[[ "$code" == 0 ]] || fail "build-project exit $code"
logged "build $slugs" "build-project did not resolve PROJECT"
run_make build-project PROJECT=Slgs
[[ "$code" != 0 && ! -s "$DOTNET_LOG" ]] || fail "an unknown PROJECT still started dotnet"
code=0
PROJECT=junk make -n help > /dev/null 2>&1 || code=$?
[[ "$code" == 0 ]] || fail "an environment variable named PROJECT broke make"
pass "the make targets run the resolved project and never start dotnet for an unresolved one"

# A filter is data: the shell must not run a backtick, drop a quote, or split on a space.
run_make test-class CLASS='*BoxTests`1'
logged '--filter-class *BoxTests`1' "a generic class name did not reach the runner"
run_make test-query QUERY='/*/*/SlugTests/*[DisplayName="a (b)"]'
logged '--filter-query /*/*/SlugTests/*[DisplayName="a (b)"]' "a quoted query did not reach the runner intact"
run_make test-class CLASS="*Foo\`touch $scratch/ran\`Bar'" TEST_PROJECT=Slugs.Tests.Unit
[[ ! -e "$scratch/ran" ]] || fail "a filter ran as a command"
logged "--filter-class *Foo\`touch $scratch/ran\`Bar'" "a filter with shell characters did not reach the runner intact"
run_make test-class CLASS=-foo
[[ "$code" != 0 && ! -s "$DOTNET_LOG" ]] || fail "a filter that starts with a dash started dotnet"
grep -q 'cannot tell the test project' "$scratch/make.out" || fail "a filter that starts with a dash was read as an option"
pass "a filter reaches the test runner unchanged"

run_make test-class CLASS='*SlugTests' ATTACH=true
logged "attach=1 run --project $slug_tests" "ATTACH=true did not run the module waiting for a debugger"
logged "--filter-class *SlugTests" "ATTACH=true dropped the filter"
pass "ATTACH=true runs the test module waiting for a debugger"

# A failed restore leaves assets with no package in them, which dotnet test misreports, so the project counts as stale.
printf '{\n  "version": 2,\n  "dgSpecHash": "x",\n  "success": false,\n  "logs": []\n}\n' > tests/Headless.Slugs.Tests.Unit/obj/project.nuget.cache
run_make test-class CLASS='*SlugTests'
logged "restore $slug_tests" "a project whose last restore failed was not restored"
run_make test-class CLASS='*SlugTests' AUTO_RESTORE=false
[[ "$code" != 0 && ! -s "$DOTNET_LOG" ]] || fail "AUTO_RESTORE=false ran the tests over a failed restore"
grep -q 'the last restore of .* failed' "$scratch/make.out" || fail "AUTO_RESTORE=false does not name the failed restore"
pass "a failed restore is repaired or named instead of trusted"
