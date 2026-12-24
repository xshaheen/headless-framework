#!/usr/bin/env bash
# Copyright (c) Mahmoud Shaheen. All rights reserved.
# Exercises `make prove` against scratch repositories and a stand-in dotnet, so each verdict is checked without a .NET
# build: a test that fails on the base and passes here exits 0, one that also passes on the base exits 3, one that fails
# here exits 1, and a copied test file that does not compile on the base exits 5 with the compiler error instead of
# reading as a failing test.
set -euo pipefail

repo_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT

fail() { printf 'FAIL: %s\n' "$1" >&2; exit 1; }
pass() { printf 'PASS: %s\n' "$1"; }

# The stand-in builds unless a test calls NewApi that src/Lib.cs lacks, and its tests pass once src/Lib.cs says fixed.
# Its compiler error names the physical path, as MSBuild does. It refuses a checkout reached through a symlink, where the
# real build misnames embedded resources and an analyzer that reads its messages from them crashes.
mkdir -p "$scratch/bin"
cat > "$scratch/bin/dotnet" <<'SH'
#!/usr/bin/env bash
set -euo pipefail
compiles() { ! grep -q NewApi tests/Probe/ProbeTests.cs || grep -q NewApi src/Lib.cs; }
case "$1" in
  build)
    [[ "$PWD" == "$(pwd -P)" ]] || { echo "error AD0001: built through a symlink: $PWD"; exit 1; }
    if ! compiles; then
      here=$(pwd -P)
      printf '%s\n' "$here/tests/Probe/ProbeTests.cs(3,5): error CS0117: 'Lib' does not contain a definition for 'NewApi' [$here/tests/Probe/Probe.csproj]" "Build FAILED."
      exit 1
    fi ;;
  test)
    compiles || { echo "error CS0117"; exit 1; }
    grep -q fixed src/Lib.cs || { echo "failed ProbeTests.Holds"; exit 2; } ;;
  *) echo "unexpected dotnet $*" >&2; exit 1 ;;
esac
SH
chmod +x "$scratch/bin/dotnet"

# Every case keeps its base checkout behind a symlink, as macOS's $TMPDIR does (/var -> /private/var).
mkdir "$scratch/cli"
ln -s cli "$scratch/cli-link"

# prove_case <name> <base Lib.cs> <head Lib.cs> <head ProbeTests.cs>: commits the base and the head in a fresh repository,
# runs make prove there, and leaves its exit code in `code` and its output in "$scratch/<name>.out".
prove_case() {
  local name="$1" repo="$scratch/$1"
  mkdir -p "$repo/src" "$repo/tests/Probe"
  git -C "$repo" init -q -b main
  git -C "$repo" config user.name 'CI test'
  git -C "$repo" config user.email 'ci@example.invalid'
  git -C "$repo" config commit.gpgsign false
  git -C "$repo" config core.hooksPath /dev/null
  printf '%s\n' "$2" > "$repo/src/Lib.cs"
  printf '<Project Sdk="Microsoft.NET.Sdk" />\n' > "$repo/tests/Probe/Probe.csproj"
  printf 'class ProbeTests {}\n' > "$repo/tests/Probe/ProbeTests.cs"
  git -C "$repo" add -A
  git -C "$repo" commit -qm base
  git -C "$repo" switch -qc fix
  printf '%s\n' "$3" > "$repo/src/Lib.cs"
  printf '%s\n' "$4" > "$repo/tests/Probe/ProbeTests.cs"
  git -C "$repo" commit -qam fix
  code=0
  make --no-print-directory -C "$repo" -f "$repo_root/Makefile" prove DOTNET="$scratch/bin/dotnet" \
    TEST='*ProbeTests' TEST_PROJECT=tests/Probe/Probe.csproj BASE=main CLI_DIR="$scratch/cli-link/$name" \
    > "$scratch/$name.out" 2>&1 || code=$?
}

# make exits 2 for any failing recipe, so a nonzero verdict is read from the `Error <code>` line make prints:
# `[prove] Error 3` from make 3.81 (macOS), `[<Makefile>:<line>: prove] Error 3` from make 4 (CI).
expect() {
  local name="$1" want="$2" text="$3"
  if [[ "$want" == 0 ]]; then
    [[ "$code" == 0 ]] || { cat "$scratch/$name.out" >&2; fail "$name: exit $code, want 0"; }
  else
    grep -qE "[[ ]prove\] Error $want\$" "$scratch/$name.out" || { cat "$scratch/$name.out" >&2; fail "$name: recipe did not exit $want"; }
  fi
  grep -qF -- "$text" "$scratch/$name.out" || { cat "$scratch/$name.out" >&2; fail "$name: output lacks '$text'"; }
  pass "$name: exit $want"
}

prove_case fails-on-base 'class Lib { /* bug */ }' 'class Lib { /* fixed */ }' 'class ProbeTests { /* regression */ }'
expect fails-on-base 0 'prove: fails on base, passes on head'

prove_case passes-on-base 'class Lib { /* fixed */ }' 'class Lib { /* fixed, reworded */ }' 'class ProbeTests { /* regression */ }'
expect passes-on-base 3 'they do not hold the fix'

prove_case fails-on-head 'class Lib { /* bug */ }' 'class Lib { /* still bug */ }' 'class ProbeTests { /* regression */ }'
expect fails-on-head 1 'the tests fail on head'

prove_case base-build-failure 'class Lib { /* bug */ }' 'class Lib { /* fixed */ void NewApi() {} }' 'class ProbeTests { void Holds() => Lib.NewApi(); }'
expect base-build-failure 5 "tests/Probe/ProbeTests.cs(3,5): error CS0117: 'Lib' does not contain a definition for 'NewApi'"
grep -qF '| build failed |' "$scratch/base-build-failure.out" || fail "base-build-failure: the table does not name the build failure"
grep -qE '^tests/Probe/ProbeTests\.cs\(3,5\): error CS0117' "$scratch/base-build-failure.out" || fail "base-build-failure: the error does not name the repository-relative file"
grep -qF 'fails on base' "$scratch/base-build-failure.out" && fail "base-build-failure: reported as failing on base"
pass "base-build-failure: table says build failed and claims no base failure"

printf 'All prove checks passed.\n'
