#!/usr/bin/env bash
set -euo pipefail

# Read the complete Git diff locally, avoiding the Actions/API changed-file limits.
dotnet=false
dashboards=false
tus=false
documents=()
all_checks() {
  dotnet=true
  dashboards=true
  tus=true
}

case "${GITHUB_EVENT_NAME:-}" in
  pull_request | push)
    changed=$(mktemp)
    trap 'rm -f "$changed"' EXIT
    # A missing base (for example a force push) must run checks, never skip them.
    if [[ -z "${BASE_SHA:-}" ]] || ! git diff --no-renames --name-only -z "$BASE_SHA" "${HEAD_SHA:-HEAD}" -- > "$changed"; then
      all_checks
    else
      while IFS= read -r -d '' path; do
        case "$path" in
          # Only the static checks read these, and the `scripts` job runs those on every change.
          eng/test-discipline-baseline.txt | eng/namespace-baseline.txt) ;;
          docs/* | .github/ISSUE_TEMPLATE/* | .github/*.md) documents+=("$path") ;;
          src/Headless.Dashboard/wwwroot/* | src/Headless.DevInbox.Dashboard/* | src/Headless.Jobs.Dashboard/* | src/Headless.Messaging.Dashboard/* | src/Headless.Notifications.Dashboard/* | src/Headless.RateLimiting.Dashboard/* | src/Headless.Cluster.Dashboard/* | src/Headless.Idempotency.Dashboard/* | src/Headless.Leases.Dashboard/* | src/Headless.Sequences.Dashboard/*)
            dotnet=true
            dashboards=true
            ;;
          demo/Headless.Tus.Demo/frontend/*) tus=true ;;
          src/* | tests/* | test-assets/* | demo/*) dotnet=true ;;
          *)
            # Only root Markdown is documentation; unknown build inputs run everything.
            if [[ "$path" == */* || "$path" != *.md ]]; then
              all_checks
            else
              documents+=("$path")
            fi
            ;;
        esac
      done < "$changed"
      # A unit test may compile a document's examples or check its text; the project files say which ones.
      if [[ "$dotnet" == false && ${#documents[@]} -gt 0 ]]; then
        readers=$(printf '%s\n' "${documents[@]}" \
          | python3 "$(dirname -- "${BASH_SOURCE[0]}")/project-graph.py" affected --base HEAD --files-from - --list build)
        [[ -z "$readers" ]] || dotnet=true
      fi
    fi
    ;;
  *) all_checks ;;
esac

printf 'dotnet=%s\ndashboards=%s\ntus=%s\n' "$dotnet" "$dashboards" "$tus"
