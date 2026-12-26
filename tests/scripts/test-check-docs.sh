#!/usr/bin/env bash
# Copyright (c) Mahmoud Shaheen. All rights reserved.
# Exercises `scripts/check-docs.py` in a scratch repository: valid links hold, an oversized root AGENTS.md or nested
# chain fails, and so does a link to a missing file, an ignored file, a wrong letter case, or a missing heading, a
# GitHub link to this repository that no longer resolves, a relative link that leaves the packed docs/llms folder, and a
# task-table section that does not exist; code is skipped.
set -euo pipefail

repo_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
repo="$scratch/repo"

fail() { printf 'FAIL: %s\n' "$1" >&2; [ -f "$scratch/out" ] && cat "$scratch/out" >&2; exit 1; }
# expect <label> <exit> <text the output must contain>
expect() {
  local label="$1" code="$2" needle="$3" rc=0
  python3 -I "$repo/scripts/check-docs.py" >"$scratch/out" 2>&1 || rc=$?
  [ "$rc" -eq "$code" ] || fail "$label: exit $rc, expected $code"
  grep -qF -- "$needle" "$scratch/out" || fail "$label: output lacks '$needle'"
}
# broken <label> <Markdown> <text the output must contain>; checks the Markdown in a page of its own.
broken() {
  printf '%s\n' "$2" >"$repo/docs/page.md"
  expect "$1" 3 "$3"
  grep -qF '1 finding(s)' "$scratch/out" || fail "$1: expected exactly one finding"
  rm "$repo/docs/page.md"
}
pad() { head -c "$1" /dev/zero | tr '\0' 'x'; }

mkdir -p "$repo/scripts" "$repo/docs/contributing" "$repo/src/App/wwwroot"
cp "$repo_root/scripts/check-docs.py" "$repo/scripts/"
git -C "$repo" init -q -b main
printf 'ignored.md\n' >"$repo/.gitignore"
printf 'ignored\n' >"$repo/docs/ignored.md"

cat >"$repo/docs/contributing/build-and-test.md" <<'MD'
# Build reference
## The proof
## Setup
## Setup
## `Use{Provider}` & more_names
MD
cat >"$repo/AGENTS.md" <<'MD'
| Before you | Read |
| --- | --- |
| Read a proof | "The proof" |
MD
cat >"$repo/docs/guide.md" <<'MD'
[file](contributing/build-and-test.md) [folder](contributing) [root](/AGENTS.md) [self](#guide) [web](https://example.com/x)
[repeat](contributing/build-and-test.md#setup-1) [code](contributing/build-and-test.md#useprovider--more_names)
[own](https://github.com/xshaheen/headless-framework/blob/main/docs/guide.md#guide) [line](../scripts/check-docs.py#L3)
[ref][r] `[inline code](missing.md)`

[r]: ../AGENTS.md "title"

````markdown
```
[nested fence](missing.md)
```
[outer fence](missing.md)
````

# Guide
MD
expect "valid links hold" 0 "3 Markdown files hold"

broken "a missing file" '[x](missing.md)' "docs/page.md:1: link to missing.md, but docs/missing.md is not in the repository"
broken "an ignored file" '[x](ignored.md)' "docs/ignored.md is not in the repository"
broken "a wrong letter case" '[x](Guide.md)' "docs/Guide.md is not in the repository"
broken "a missing heading" '[x](guide.md#gone)' "docs/guide.md has no heading #gone"
broken "a missing reference target" '[x]: gone.md' "docs/gone.md is not in the repository"
broken "a stale GitHub link" '[x](https://github.com/xshaheen/headless-framework/blob/main/docs/guide.md#gone)' "docs/guide.md has no heading #gone"

cp "$repo/AGENTS.md" "$scratch/agents"
printf '| Fix a flake | "Flaky tests" |\n' >>"$repo/AGENTS.md"
expect "an unknown section" 3 'AGENTS.md:4: names the section "Flaky tests"'

pad 25600 >"$repo/AGENTS.md"
expect "the root limit itself holds" 0 "hold"
pad 7168 >"$repo/src/App/wwwroot/AGENTS.md"
expect "the chain limit itself holds" 0 "hold"
pad 7169 >"$repo/src/App/wwwroot/AGENTS.md"
expect "an oversized chain" 3 "src/App/wwwroot/AGENTS.md: 32,769 bytes"
rm "$repo/src/App/wwwroot/AGENTS.md"
pad 25601 >"$repo/AGENTS.md"
expect "an oversized root" 3 "AGENTS.md: 25,601 bytes, over the 25,600 limit"

cp "$scratch/agents" "$repo/AGENTS.md"
mkdir -p "$repo/docs/llms"
printf '[x](../guide.md)\n' >"$repo/docs/llms/page.md"
expect "a link out of the packed docs" 3 'docs/llms/page.md:1: link to ../guide.md leaves docs/llms/'
printf '[x](https://github.com/xshaheen/headless-framework/blob/main/docs/guide.md) [y](page.md)\n' >"$repo/docs/llms/page.md"
expect "a public URL out of the packed docs holds" 0 "hold"
rm -r "$repo/docs/llms"
expect "the restored repository holds" 0 "hold"
printf 'PASS: check-docs\n'
