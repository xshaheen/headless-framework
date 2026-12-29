#!/usr/bin/env bash
# Copyright (c) Mahmoud Shaheen. All rights reserved.
# Checks which integration suites the integration workflow runs, and that the workflow stays outside the required checks.
set -euo pipefail

repo_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
scope=(python3 -I "$repo_root/scripts/integration-scope.py")

fail() {
  printf 'FAIL: %s\n' "$1" >&2
  exit 1
}

pass() {
  printf 'PASS: %s\n' "$1"
}

# projects <selection file>: every project in the selection's shards, sorted, one per line.
projects() {
  sed -n 's/^shards=//p' "$1" \
    | python3 -I -c 'import json, sys; [print(p) for shard in json.load(sys.stdin) for p in shard["projects"]]' \
    | LC_ALL=C sort
}

"${scope[@]}" --event workflow_dispatch > "$scratch/full.txt"
projects "$scratch/full.txt" > "$scratch/selected.txt"
(cd "$repo_root" && printf '%s\n' tests/*.Tests.Integration/*.csproj) | LC_ALL=C sort > "$scratch/all.txt"
python3 -I "$repo_root/scripts/messaging-integration-scope.py" projects | LC_ALL=C sort > "$scratch/messaging.txt"
LC_ALL=C comm -23 "$scratch/all.txt" "$scratch/messaging.txt" > "$scratch/expected.txt"
diff "$scratch/expected.txt" "$scratch/selected.txt" || fail "a full run must run each suite the messaging workflow does not, once"
pass "a full run and the messaging workflow together run every integration suite"

"${scope[@]}" --event pull_request --base "" > "$scratch/no-base.txt"
projects "$scratch/no-base.txt" | diff "$scratch/selected.txt" - || fail "a pull request with no base must run every suite"
pass "a pull request with no base to diff against runs every suite"

features=tests/Headless.Features.Storage.PostgreSql.Tests.Integration/Headless.Features.Storage.PostgreSql.Tests.Integration.csproj
kafka=tests/Headless.Messaging.Kafka.Tests.Integration/Headless.Messaging.Kafka.Tests.Integration.csproj
printf '{"integration_tests": ["%s", "%s"]}\n' "$features" "$kafka" > "$scratch/affected.json"
"${scope[@]}" --event pull_request --affected-report "$scratch/affected.json" > "$scratch/some.txt"
[[ "$(projects "$scratch/some.txt")" == "$features" ]] || fail "a pull request must run only the affected suites, without the messaging ones"
pass "a pull request runs only the suites it reaches, and leaves the messaging ones to their workflow"

printf '{"integration_tests": ["%s"]}\n' "$kafka" > "$scratch/affected.json"
"${scope[@]}" --event pull_request --affected-report "$scratch/affected.json" > "$scratch/none.txt"
grep -qx 'shards=\[\]' "$scratch/none.txt" || fail "a pull request that reaches no suite must select no shard"
pass "a pull request that reaches no suite runs nothing"

workflow="$repo_root/.github/workflows/integration.yml"
if grep -qF '/integration.yml' "$repo_root/.github/workflows/ci.yml"; then fail "ci.yml must not call the integration workflow"; fi
# pull_request_target would run a fork's code with this repository's token and secrets.
if grep -qE '^[[:space:]]+(pull_request_target|workflow_call|merge_group):' "$workflow"; then fail "the integration workflow has a trigger it must not have"; fi
if grep -qE '^[[:space:]]+[a-z-]+:[[:space:]]*write[[:space:]]*$' "$workflow"; then fail "the integration workflow must not request a write permission"; fi
pass "the workflow is read-only and outside CI status"

# The coverage job builds with BuildDashboardSpa=false, so it must supply wwwroot/dist when its build has a dashboard.
spa() {
  (cd "$repo_root" && printf '%s\n' "$1" | python3 -I scripts/project-graph.py affected --base HEAD --files-from -) \
    | python3 -I -c 'import json, sys; print(json.dumps(json.load(sys.stdin)["spa"]))'
}
[[ "$(spa src/Headless.Dashboard/Headless.Dashboard.csproj)" == true ]] || fail "a dashboard change must ask for the dashboard output"
[[ "$(spa docs/llms/api.md)" == false ]] || fail "a change that builds nothing must not ask for the dashboard output"
job=$(awk '/^  coverage:$/ { found = 1 } /^  status:$/ { found = 0 } found' "$workflow")
[[ "$(grep -cF "needs.scope.outputs.spa == 'true'" <<<"$job")" == 4 ]] || fail "the coverage job must restore or build the dashboards"
pass "the coverage job supplies the dashboards its build embeds"

# The event's base commit can be older than the main the pull request was merged into. Against it, the changed lines also
# hold what other pull requests merged since, and the report measures packages this one never touched.
# shellcheck disable=SC2016 # the workflow's shell expands it
[[ "$(grep -cF 'AFFECTED_BASE="$(git rev-parse HEAD^1)"' "$workflow")" == 2 ]] \
  || fail "the coverage check and the coverage job must diff against the main the pull request was merged into"
pass "the coverage report measures only the pull request's own lines"

# A required check that never reports blocks every pull request, so each status job must run whatever its needs did, and
# must need the suites. The coverage report must not decide the integration status.
for file in integration.yml messaging-integration.yml; do
  job=$(awk '/^  status:$/ { found = 1 } found' "$repo_root/.github/workflows/$file")
  grep -qxF '    if: always()' <<<"$job" || fail "$file: the status job must always report"
  needs=$(grep -E '^    needs:' <<<"$job") || fail "$file: the status job must name the jobs it needs"
  [[ "$needs" == '    needs: [scope, integration'[],]* ]] || fail "$file: the status job must need the scope and the suites"
  [[ "$needs" != *coverage* ]] || fail "$file: the coverage report must not decide the integration status"
done
pass "each integration workflow reports one status on every pull request"
