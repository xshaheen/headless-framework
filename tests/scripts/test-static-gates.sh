#!/usr/bin/env bash
# Copyright (c) Mahmoud Shaheen. All rights reserved.
# Exercises the local gates that catch what CI rejects before a build, against a scratch repository and a stand-in
# dotnet: check-locks fails on a stale packages.lock.json inside or outside the solution and costs nothing when no
# project file changed, and the format targets and the pre-commit hook cover the MSBuild XML files CSharpier checks.
set -euo pipefail

repo_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT

fail() { printf 'FAIL: %s\n' "$1" >&2; exit 1; }
pass() { printf 'PASS: %s\n' "$1"; }

# A project is drifted when its folder holds a `drift` file. A file is unformatted when it says UGLY.
mkdir -p "$scratch/repo/scripts" "$scratch/bin"
cat > "$scratch/bin/dotnet" <<'SH2'
#!/usr/bin/env bash
set -euo pipefail
printf '%s\n' "$*" >> "$DOTNET_LOG"
case "$1 ${2:-}" in
  "restore "*.slnx)
    while IFS= read -r project; do
      if [ -f "$(dirname "$project")/drift" ]; then echo "error NU1004: $project" >&2; exit 1; fi
    done < <(sed -n 's/.*Path="\([^"]*\)".*/\1/p' "$2") ;;
  "csharpier check") shift 2; bad=$(grep -rl UGLY "$@" || true); [ -z "$bad" ] || { printf '%s\n' "$bad" | sed 's|^\(\./\)*|Error ./|; s|$| - Was not formatted.|'; exit 1; } ;;
  "csharpier format") shift 2; for f in "$@"; do sed 's/UGLY/NEAT/' "$f" > "$f.new"; mv "$f.new" "$f"; done ;;
esac
SH2
chmod +x "$scratch/bin/dotnet"
export DOTNET_LOG="$scratch/dotnet.log"
cp "$repo_root/Makefile" "$scratch/repo/"
cp "$repo_root/scripts/project-graph.py" "$repo_root/scripts/proof.py" "$repo_root/scripts/resource_usage.py" "$scratch/repo/scripts/"
cd "$scratch/repo"
git init -q -b main
git config user.name 'CI test'
git config user.email 'ci@example.invalid'
git config commit.gpgsign false
git config core.hooksPath /dev/null
printf '<Solution>\n  <Project Path="src/A/A.csproj" />\n</Solution>\n' > headless-framework.slnx
for dir in src/A tests/A.Tests.Unit/Probes/P; do
  mkdir -p "$dir"
  printf '<Project />\n' > "$dir/$(basename "$dir").csproj"
  printf '{}\n' > "$dir/packages.lock.json"
done
printf 'drift\nartifacts/\n' > .gitignore
git add -A
git commit -qm base
git update-ref refs/remotes/origin/main HEAD
git switch -qc feature

run_make() { : > "$DOTNET_LOG"; code=0; make --no-print-directory DOTNET="$scratch/bin/dotnet" "$@" > "$scratch/make.out" 2>&1 || code=$?; }
show() { cat "$scratch/make.out" "$DOTNET_LOG" >&2; fail "$1"; }

printf 'class A;\n' > src/A/A.cs
run_make check-locks
[[ "$code" == 0 && ! -s "$DOTNET_LOG" ]] || show "check-locks restored for a change that moves no lock file"
pass "check-locks costs nothing when no project file changed"

printf '<Project><!-- edited --></Project>\n' > src/A/A.csproj
run_make check-locks
[[ "$code" == 0 ]] || show "check-locks failed on matching lock files"
[[ "$(grep -c '^restore .*--locked-mode --force' "$DOTNET_LOG")" == 1 ]] || show "check-locks did not run one locked restore"
touch src/A/drift
run_make check-locks
[[ "$code" != 0 ]] || show "check-locks passed a stale lock file"
grep -q 'run make restore' "$scratch/make.out" || show "check-locks does not name the fix"
rm src/A/drift; touch tests/A.Tests.Unit/Probes/P/drift
run_make check-locks
[[ "$code" != 0 ]] || show "check-locks passed a stale lock file outside the solution"
grep -q 'NU1004: .*tests/A.Tests.Unit/Probes/P/P.csproj' "$scratch/make.out" || show "check-locks does not name the project outside the solution"
touch src/A/drift
for gate in lint-affected verify-affected; do
  run_make "$gate"
  [[ "$code" != 0 ]] || show "$gate passed a stale lock file"
  grep -q 'NU1004' "$scratch/make.out" artifacts/proof/*/locks.log 2> /dev/null || show "$gate did not check the lock files"
  unlocked=$(grep '^restore ' "$DOTNET_LOG" | grep -v -- '--locked-mode' || true)
  if [[ -n "$unlocked" ]]; then show "$gate ran a restore that can rewrite a lock file"; fi
done
rm src/A/drift tests/A.Tests.Unit/Probes/P/drift
git checkout -q -- src/A/A.csproj
for file in global.json NuGet.config src/A/packages.lock.json Directory.Packages.props eng.targets; do
  cp "$file" "$scratch/saved" 2> /dev/null || rm -f "$scratch/saved"
  printf '<Project />\n' > "$file"
  run_make check-locks
  [[ "$code" == 0 && -s "$DOTNET_LOG" ]] || show "a change to $file did not check the lock files"
  if [[ -f "$scratch/saved" ]]; then cp "$scratch/saved" "$file"; else rm "$file"; fi
done
pass "check-locks fails on a stale lock file inside and outside the solution"

printf '<Project>UGLY</Project>\n' > src/A/A.csproj
run_make format-check-changed
[[ "$code" != 0 ]] || show "format-check-changed passed an unformatted project file"
run_make format-changed
[[ "$code" == 0 ]] || show "format-changed failed"
grep -q NEAT src/A/A.csproj || show "format-changed did not format the project file"
run_make format-check-changed
[[ "$code" == 0 ]] || show "format-check-changed failed after format-changed"
printf '<Project>UGLY</Project>\n' > src/A/A.csproj
git add src/A/A.csproj
run_make hook-pre-commit
[[ "$(git show :src/A/A.csproj)" == *NEAT* ]] || show "the pre-commit hook did not format and re-stage the project file"
pass "the format targets and the pre-commit hook cover project files"

for file in Directory.Build.props eng.targets headless-framework.slnx; do
  cp "$file" "$scratch/saved" 2> /dev/null || rm -f "$scratch/saved"
  printf '<Project>UGLY</Project>\n' > "$file"
  run_make format-check-changed
  [[ "$code" != 0 ]] || show "format-check-changed passed an unformatted $file"
  if [[ -f "$scratch/saved" ]]; then cp "$scratch/saved" "$file"; else rm "$file"; fi
done
pass "the format check covers props, targets, and solution files"

# `make status` compares this value with the one `make up` recorded: equal for equal trees, different after any edit.
# shellcheck disable=SC2016 # make expands the macro
printf 'include Makefile\nprint-rev:\n\t@($(worktree_rev))\n' > "$scratch/rev.mk"
rev() { make --no-print-directory -f "$scratch/rev.mk" print-rev; }
git add -A; git commit -qm clean
[[ "$(rev)" == "$(git rev-parse HEAD)" ]] || fail "a clean tree is not its commit"
objects=$(git count-objects)
printf 'class Edited;\n' > src/A/A.cs
edited=$(rev)
[[ "$edited" == "$(git rev-parse HEAD)+"* && "$(rev)" == "$edited" ]] || fail "an uncommitted edit has no stable revision"
printf 'class EditedAgain;\n' > src/A/A.cs
again=$(rev)
[[ "$again" != "$edited" ]] || fail "a second edit kept the revision"
[[ "$(git count-objects)" == "$objects" ]] || fail "reading the revision wrote to the repository"
mv .git/index "$scratch/index"
[[ "$(rev)" == "$again" ]] || fail "a missing index changed the revision"
mv "$scratch/index" .git/index
pass "an uncommitted edit changes the revision a running sandbox is compared with"
