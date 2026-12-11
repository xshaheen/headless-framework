#!/usr/bin/env bash
set -euo pipefail

repo_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT

fail() {
  printf 'FAIL: %s\n' "$1" >&2
  exit 1
}

fake_repo="$scratch/repo"
fake_cache="$scratch/nuget"
mkdir -p "$fake_repo/src/A/obj" "$fake_cache/foo.bar/1.0.0" "$fake_cache/foo.bar/0.9.0" \
  "$fake_cache/headless.net.sdk/0.10.0" "$fake_cache/headless.net.sdk/0.9.0" \
  "$fake_cache/from.assets/2.0.0" "$fake_cache/stale.only/3.0.0" "$fake_cache/csharpier/1.3.0"

cat > "$fake_repo/src/A/packages.lock.json" <<'JSON'
{
  "version": 1,
  "dependencies": {
    "net10.0": {
      "Foo.Bar": { "type": "Direct", "resolved": "1.0.0" }
    }
  }
}
JSON

cat > "$fake_repo/src/A/obj/project.assets.json" <<'JSON'
{
  "libraries": {
    "From.Assets/2.0.0": { "type": "package" },
    "LocalProject/1.0.0": { "type": "project" }
  }
}
JSON

cat > "$fake_repo/global.json" <<'JSON'
{
  "msbuild-sdks": {
    "Headless.NET.Sdk": "0.10.0"
  }
}
JSON

cat > "$fake_repo/dotnet-tools.json" <<'JSON'
{
  "tools": {
    "csharpier": { "version": "1.3.0" }
  }
}
JSON

for dir in \
  "$fake_cache/foo.bar/1.0.0" \
  "$fake_cache/foo.bar/0.9.0" \
  "$fake_cache/headless.net.sdk/0.10.0" \
  "$fake_cache/headless.net.sdk/0.9.0" \
  "$fake_cache/from.assets/2.0.0" \
  "$fake_cache/stale.only/3.0.0" \
  "$fake_cache/csharpier/1.3.0"; do
  printf 'payload' > "$dir/file.bin"
done

# Dry-run leaves everything untouched.
python3 "$repo_root/scripts/prune-nuget-cache.py" --repo-root "$fake_repo" --cache-dir "$fake_cache" --dry-run 2>/dev/null
[[ -d "$fake_cache/stale.only/3.0.0" ]] || fail "dry-run must not delete directories"

# Real prune removes stale versions and tool packages by default while keeping lock/assets/sdk packages.
python3 "$repo_root/scripts/prune-nuget-cache.py" --repo-root "$fake_repo" --cache-dir "$fake_cache" 2>/dev/null
[[ -d "$fake_cache/foo.bar/1.0.0" ]] || fail "active lockfile package must be kept"
[[ ! -d "$fake_cache/foo.bar/0.9.0" ]] || fail "stale lockfile version must be removed"
[[ -d "$fake_cache/headless.net.sdk/0.10.0" ]] || fail "active msbuild-sdk must be kept"
[[ ! -d "$fake_cache/headless.net.sdk/0.9.0" ]] || fail "stale msbuild-sdk must be removed"
[[ -d "$fake_cache/from.assets/2.0.0" ]] || fail "package from project.assets.json must be kept"
[[ ! -d "$fake_cache/stale.only" ]] || fail "empty stale package folder must be removed"
[[ ! -d "$fake_cache/csharpier" ]] || fail "tool package should be pruned when --include-tools is omitted"

echo 'PASS: prune-nuget-cache keeps active lock/assets/sdk packages and removes stale versions'
