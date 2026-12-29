#!/bin/bash
set -Eeuo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
REPO_ROOT="$(cd -- "$SCRIPT_DIR/.." && pwd -P)"
MANIFEST="$REPO_ROOT/eng/expected-packages.txt"
PROJECTS_ROOT="$REPO_ROOT/src"
PACKAGES_DIR="$REPO_ROOT/artifacts/packages-results"
EXPECTED_VERSION="${EXPECTED_PACKAGE_VERSION:-}"
EXPECTED_REPOSITORY_URL="${EXPECTED_REPOSITORY_URL:-https://github.com/xshaheen/headless-framework.git}"
EXPECTED_REPOSITORY_COMMIT="${EXPECTED_REPOSITORY_COMMIT:-${GITHUB_SHA:-}}"
MODE="full"
NUGET_PREFLIGHT=false
TEMP_DIR=""
TEMP_BASE=""

usage() {
    cat <<'USAGE'
Usage: verify-packages.sh [options]

Options:
  --manifest PATH             Canonical package-ID manifest.
  --projects-root PATH        Root containing packable source projects.
  --packages-dir PATH         Directory containing .nupkg files.
  --expected-version VERSION  Expected NuGet package and SBOM root version.
  --repository-url URL        Expected nuspec repository URL.
  --repository-commit SHA     Expected nuspec repository commit.
  --projects-only             Verify manifest against evaluated projects only.
  --packages-only             Verify package archives only.
  --preflight-nuget           Also fail if any ID/version already exists on NuGet.org.
  -h, --help                  Show this help.
USAGE
}

die() {
    printf 'ERROR: %s\n' "$*" >&2
    exit 3
}

require_value() {
    local -r option="$1"
    local -r count="$2"

    if [[ "$count" -lt 2 ]]; then
        printf 'ERROR: %s requires a value.\n' "$option" >&2
        usage >&2
        exit 2
    fi
}

require_command() {
    local -r command_name="$1"
    command -v "$command_name" >/dev/null 2>&1 || {
        printf 'ERROR: Required command not found: %s\n' "$command_name" >&2
        exit 4
    }
}

cleanup() {
    if [[ -n "$TEMP_DIR" && -d "$TEMP_DIR" && "$TEMP_DIR" == "$TEMP_BASE/"* ]]; then
        rm -rf -- "$TEMP_DIR"
    fi
}

trap cleanup EXIT
trap 'printf "ERROR: Package verification failed at line %s.\n" "$LINENO" >&2' ERR

while [[ "$#" -gt 0 ]]; do
    case "$1" in
        --manifest)
            require_value "$1" "$#"
            MANIFEST="$2"
            shift 2
            ;;
        --projects-root)
            require_value "$1" "$#"
            PROJECTS_ROOT="$2"
            shift 2
            ;;
        --packages-dir)
            require_value "$1" "$#"
            PACKAGES_DIR="$2"
            shift 2
            ;;
        --expected-version)
            require_value "$1" "$#"
            EXPECTED_VERSION="$2"
            shift 2
            ;;
        --repository-url)
            require_value "$1" "$#"
            EXPECTED_REPOSITORY_URL="$2"
            shift 2
            ;;
        --repository-commit)
            require_value "$1" "$#"
            EXPECTED_REPOSITORY_COMMIT="$2"
            shift 2
            ;;
        --projects-only)
            MODE="projects"
            shift
            ;;
        --packages-only)
            MODE="packages"
            shift
            ;;
        --preflight-nuget)
            NUGET_PREFLIGHT=true
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            printf 'ERROR: Unknown option: %s\n' "$1" >&2
            usage >&2
            exit 2
            ;;
    esac
done

[[ -f "$MANIFEST" ]] || die "Package manifest not found: $MANIFEST"

require_command awk
require_command cmp
require_command find
require_command sort
require_command uniq

TEMP_BASE="${TMPDIR:-/tmp}"
TEMP_BASE="${TEMP_BASE%/}"
TEMP_DIR="$(mktemp -d "$TEMP_BASE/headless-package-verification.XXXXXX")"
MANIFEST_IDS="$TEMP_DIR/manifest-ids.txt"
SORTED_MANIFEST_IDS="$TEMP_DIR/manifest-ids.sorted.txt"

awk '
    NF > 0 && $1 !~ /^#/ {
        if (NF != 1) {
            exit 2
        }
        print $1
    }
' "$MANIFEST" > "$MANIFEST_IDS" || die "Package manifest must contain exactly one package ID per non-comment line"
[[ -s "$MANIFEST_IDS" ]] || die "Package manifest contains no package IDs: $MANIFEST"
LC_ALL=C sort -u "$MANIFEST_IDS" > "$SORTED_MANIFEST_IDS"
cmp -s "$MANIFEST_IDS" "$SORTED_MANIFEST_IDS" || die "Package manifest must contain sorted, unique IDs"

while IFS= read -r package_id; do
    [[ "$package_id" == Headless.* ]] || die "Package ID must use the Headless.* prefix: $package_id"
done < "$MANIFEST_IDS"

verify_project_manifest() {
    local project
    local project_index=0
    local properties_file
    local is_packable
    local package_id
    local -r evaluated_ids="$TEMP_DIR/evaluated-project-package-ids.txt"
    local -r evaluated_ids_sorted="$TEMP_DIR/evaluated-project-package-ids.sorted.txt"

    require_command dotnet
    [[ -d "$PROJECTS_ROOT" ]] || die "Projects root not found: $PROJECTS_ROOT"

    : > "$evaluated_ids"
    while IFS= read -r project; do
        project_index=$((project_index + 1))
        properties_file="$TEMP_DIR/project-$project_index.json"
        dotnet msbuild "$project" -nologo \
            -getProperty:IsPackable \
            -getProperty:PackageId > "$properties_file"

        is_packable="$(jq -r '.Properties.IsPackable // ""' "$properties_file")"
        if [[ "$is_packable" != "true" ]]; then
            continue
        fi

        package_id="$(jq -r '.Properties.PackageId // ""' "$properties_file")"
        [[ -n "$package_id" ]] || die "Packable project has no evaluated PackageId: $project"
        printf '%s\n' "$package_id" >> "$evaluated_ids"
    done < <(find "$PROJECTS_ROOT" -mindepth 2 -maxdepth 2 -type f -name '*.csproj' -print | LC_ALL=C sort)

    LC_ALL=C sort "$evaluated_ids" > "$evaluated_ids_sorted"
    [[ "$(uniq -d "$evaluated_ids_sorted" | wc -l | tr -d ' ')" -eq 0 ]] || die "Evaluated packable projects contain duplicate package IDs"
    cmp -s "$MANIFEST_IDS" "$evaluated_ids_sorted" || {
        diff -u "$MANIFEST_IDS" "$evaluated_ids_sorted" >&2 || true
        die "Canonical package manifest does not match evaluated packable src projects"
    }

    printf 'Verified %s canonical package IDs against evaluated packable projects.\n' "$(wc -l < "$evaluated_ids" | tr -d ' ')"
}

verify_package_archives() {
    local -r actual_ids="$TEMP_DIR/actual-package-ids.txt"
    local -r actual_ids_sorted="$TEMP_DIR/actual-package-ids.sorted.txt"
    local -r actual_identities="$TEMP_DIR/actual-package-identities.txt"
    local -r duplicate_identities="$TEMP_DIR/duplicate-package-identities.txt"
    local package_count

    require_command python3

    [[ -d "$PACKAGES_DIR" ]] || die "Packages directory not found: $PACKAGES_DIR"
    [[ -n "$EXPECTED_VERSION" ]] || die "--expected-version is required when verifying package archives"
    [[ -n "$EXPECTED_REPOSITORY_COMMIT" ]] || die "--repository-commit or GITHUB_SHA is required"
    [[ "$EXPECTED_REPOSITORY_COMMIT" =~ ^[0-9a-fA-F]{40,64}$ ]] || die "Expected repository commit is not a full Git SHA"

    # Verify every archive in one Python process instead of forking unzip, python3, and jq per package.
    python3 - \
        "$PACKAGES_DIR" \
        "$EXPECTED_VERSION" \
        "$EXPECTED_REPOSITORY_URL" \
        "$EXPECTED_REPOSITORY_COMMIT" \
        "$actual_ids" \
        "$actual_identities" <<'PY'
import json
import posixpath
import re
import sys
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path


def fail(message: str) -> None:
    print(f"ERROR: {message}", file=sys.stderr)
    raise SystemExit(3)


def verify_sbom(raw: bytes, package_id: str, package_version: str) -> None:
    try:
        doc = json.loads(raw.decode("utf-8"))
    except Exception:
        fail(f"Invalid or mismatched SPDX SBOM for {package_id} {package_version}")

    if not isinstance(doc, dict):
        fail(f"Invalid or mismatched SPDX SBOM for {package_id} {package_version}")
    creation_info = doc.get("creationInfo")
    creators = creation_info.get("creators") if isinstance(creation_info, dict) else None
    packages = doc.get("packages")
    relationships = doc.get("relationships")
    namespace = doc.get("documentNamespace")
    ok = (
        doc.get("spdxVersion") == "SPDX-2.2"
        and doc.get("SPDXID") == "SPDXRef-DOCUMENT"
        and doc.get("dataLicense") == "CC0-1.0"
        and isinstance(namespace, str)
        and len(namespace) > 0
        and isinstance(creators, list)
        and len(creators) > 0
        and isinstance(packages, list)
        and isinstance(relationships, list)
    )
    if ok:
        root_matches = [
            item
            for item in packages
            if isinstance(item, dict)
            and item.get("SPDXID") == "SPDXRef-RootPackage"
            and item.get("name") == package_id
            and item.get("versionInfo") == package_version
        ]
        ok = len(root_matches) == 1
    if not ok:
        fail(f"Invalid or mismatched SPDX SBOM for {package_id} {package_version}")


def verify_guides(zf: zipfile.ZipFile, names: list[str]) -> None:
    """Headless.Docs is read offline from its own folder, so every relative link must land on a packed file."""
    for required in ("docs/llms/index.md", "buildTransitive/Headless.Docs.props"):
        if required not in names:
            fail(f"Headless.Docs lacks {required}")
    if any(name.endswith(".dll") for name in names):
        fail("Headless.Docs must hold no assembly")

    for guide in (name for name in names if name.startswith("docs/llms/") and name.endswith(".md")):
        # Code holds brackets and parentheses that read as links.
        prose = re.sub(r"^(\s*)(`{3,}).*?^\s*\2\s*$|`[^`\n]+`", "", zf.read(guide).decode("utf-8"), flags=re.M | re.S)
        for link in re.findall(r"\]\(\s*([^()\s]+)", prose):
            target = link.split("#")[0].split("?")[0]
            if not target or re.match(r"[a-zA-Z][a-zA-Z0-9+.-]*:|//", target):
                continue
            if posixpath.normpath(posixpath.join(posixpath.dirname(guide), target)) not in names:
                fail(f"Headless.Docs: {guide} links to {link}, which the package does not hold")


packages_dir = Path(sys.argv[1])
expected_version = sys.argv[2]
expected_repo_url = sys.argv[3]
expected_repo_commit = sys.argv[4]
actual_ids_path = Path(sys.argv[5])
actual_identities_path = Path(sys.argv[6])

nupkgs = sorted(p for p in packages_dir.iterdir() if p.is_file() and p.name.endswith(".nupkg"))
if not nupkgs:
    fail(f"No .nupkg files found in {packages_dir}")

ids_out: list[str] = []
identities_out: list[str] = []
exact_dep_version = f"[{expected_version}]"

for package in nupkgs:
    try:
        with zipfile.ZipFile(package, "r") as zf:
            if zf.testzip() is not None:
                fail(f"Corrupt NuGet archive: {package}")
            names = zf.namelist()
            nuspec_entries = [name for name in names if name.endswith(".nuspec")]
            if len(nuspec_entries) != 1:
                fail(f"Package must contain exactly one .nuspec: {package}")
            sbom_entries = [name for name in names if name == "_manifest/spdx_2.2/manifest.spdx.json"]
            if len(sbom_entries) != 1:
                fail(f"Package must contain one embedded SPDX 2.2 manifest: {package}")

            nuspec_bytes = zf.read(nuspec_entries[0])
            sbom_bytes = zf.read("_manifest/spdx_2.2/manifest.spdx.json")
            if nuspec_entries[0] == "Headless.Docs.nuspec":
                verify_guides(zf, names)
    except zipfile.BadZipFile:
        fail(f"Corrupt NuGet archive: {package}")

    try:
        root = ET.fromstring(nuspec_bytes)
    except ET.ParseError:
        fail(f"Corrupt nuspec in NuGet archive: {package}")

    metadata = next((item for item in root.iter() if item.tag.rsplit("}", 1)[-1] == "metadata"), None)
    if metadata is None:
        fail(f"nuspec metadata element is missing: {package}")

    def child_text(name: str) -> str:
        element = next((item for item in metadata if item.tag.rsplit("}", 1)[-1] == name), None)
        return "" if element is None or element.text is None else element.text.strip()

    repository = next((item for item in metadata if item.tag.rsplit("}", 1)[-1] == "repository"), None)
    package_id = child_text("id")
    package_version = child_text("version")
    repository_url = "" if repository is None else repository.attrib.get("url", "").strip()
    repository_commit = "" if repository is None else repository.attrib.get("commit", "").strip()

    if not package_id.startswith("Headless."):
        fail(f"Package ID must use the Headless.* prefix: {package_id}")
    if package_version != expected_version:
        fail(f"Unexpected version for {package_id}: {package_version}")
    if repository_url != expected_repo_url:
        fail(f"Unexpected repository URL for {package_id}")
    if repository_commit != expected_repo_commit:
        fail(f"Unexpected repository commit for {package_id}")

    # Siblings ship together and providers bind their family root's internals, so a Headless dependency must be
    # the exact version this package was built with; an open range lets a consumer mix versions that fail at run time.
    for dependency in metadata.iter():
        if dependency.tag.rsplit("}", 1)[-1] != "dependency":
            continue
        dep_id = dependency.attrib.get("id", "").strip()
        if dep_id.startswith("Headless."):
            dep_version = dependency.attrib.get("version", "").strip()
            if dep_version != exact_dep_version:
                fail(f"{package_id} must depend on {dep_id} at exactly {exact_dep_version}, not {dep_version}")

    verify_sbom(sbom_bytes, package_id, package_version)

    ids_out.append(package_id)
    identities_out.append(f"{package_id}\t{package_version}")

actual_ids_path.write_text("\n".join(ids_out) + "\n", encoding="utf-8")
actual_identities_path.write_text("\n".join(identities_out) + "\n", encoding="utf-8")
PY
    package_count="$(wc -l < "$actual_ids" | tr -d ' ')"

    LC_ALL=C sort "$actual_ids" > "$actual_ids_sorted"
    LC_ALL=C sort "$actual_identities" | uniq -d > "$duplicate_identities"
    [[ ! -s "$duplicate_identities" ]] || {
        printf 'Duplicate package identities:\n' >&2
        cat "$duplicate_identities" >&2
        die "Duplicate package identity/version detected"
    }

    cmp -s "$MANIFEST_IDS" "$actual_ids_sorted" || {
        diff -u "$MANIFEST_IDS" "$actual_ids_sorted" >&2 || true
        die "Produced package IDs do not exactly match the canonical manifest"
    }

    printf 'Verified %s immutable package archive(s) at version %s.\n' "$package_count" "$EXPECTED_VERSION"
}

preflight_nuget_org() {
    local package_id
    local package_version
    local normalized_version
    local lowercase_id
    local response_file
    local http_code
    local preflight_index=0
    local -r identities_file="$TEMP_DIR/actual-package-identities.txt"

    require_command curl
    require_command jq
    [[ -s "$identities_file" ]] || die "Package identities are unavailable for NuGet.org preflight"

    while IFS=$'\t' read -r package_id package_version; do
        preflight_index=$((preflight_index + 1))
        normalized_version="${package_version%%+*}"
        normalized_version="$(printf '%s' "$normalized_version" | tr '[:upper:]' '[:lower:]')"
        lowercase_id="$(printf '%s' "$package_id" | tr '[:upper:]' '[:lower:]')"
        response_file="$TEMP_DIR/nuget-$preflight_index.json"

        http_code="$(curl --silent --show-error \
            --proto '=https' \
            --tlsv1.2 \
            --connect-timeout 10 \
            --max-time 30 \
            --retry 2 \
            --retry-all-errors \
            --retry-max-time 60 \
            --output "$response_file" \
            --write-out '%{http_code}' \
            "https://api.nuget.org/v3-flatcontainer/$lowercase_id/index.json")" || die "NuGet.org preflight request failed for $package_id"

        case "$http_code" in
            200)
                if jq -e --arg version "$normalized_version" \
                    'any(.versions[]?; ascii_downcase == $version)' "$response_file" >/dev/null; then
                    die "NuGet.org already contains $package_id $package_version"
                fi
                ;;
            404)
                ;;
            *)
                die "NuGet.org preflight returned HTTP $http_code for $package_id"
                ;;
        esac
    done < "$identities_file"

    printf 'NuGet.org preflight confirmed every expected ID/version is unpublished.\n'
}

require_command jq

if [[ "$MODE" != "packages" ]]; then
    verify_project_manifest
fi

if [[ "$MODE" != "projects" ]]; then
    verify_package_archives
fi

if [[ "$NUGET_PREFLIGHT" == true ]]; then
    [[ "$MODE" != "projects" ]] || die "--preflight-nuget cannot be used with --projects-only"
    preflight_nuget_org
fi
