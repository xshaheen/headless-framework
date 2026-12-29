#!/usr/bin/env python3
# Copyright (c) Mahmoud Shaheen. All rights reserved.
"""Project-reference graph for the solution: affected-project selection and layering checks.

The make targets that scope builds and tests to a change call this instead of mapping directory
names, because a name match misses every project that depends on the changed one. Standard
library only, so it runs on a bare CI runner and in git hooks without a virtual environment.

Commands:
  affected  Print the projects a change affects (changed projects plus their direct dependents, or
            every transitive dependent with --transitive) and the test projects that cover them.
  ci-scope  Decide how much of the .NET solution a CI run builds and tests: everything, the
            transitively affected set, or nothing. Prints key=value lines for $GITHUB_OUTPUT.
  layering  Check package dependency direction and public namespace names under src/, and exit 3
            on a violation.
  find-project
            Print the project a bare name means, or the test project that holds the tests a filter
            selects, so a make target never needs the .csproj path spelled out.
"""

from __future__ import annotations

import argparse
import difflib
import fnmatch
import functools
import hashlib
import itertools
import json
import os
import re
import shutil
import subprocess
import sys
import xml.etree.ElementTree as ET
from dataclasses import dataclass, field
from pathlib import Path, PurePosixPath

REPO_ROOT = Path(__file__).resolve().parents[1]
PROJECT_ROOTS = ("src", "tests", "demo", "sandboxes", "benchmarks", "test-assets")

# A change to one of these reaches every project, so the affected set becomes the whole graph. A shared build file
# that projects pull in with <Import>, such as eng/DashboardSpa.targets, is not listed: it reaches only its importers,
# which load_graph records as linked inputs.
GLOBAL_FILES = {"global.json", "dotnet-tools.json", "nuget.config"}
# A change to one of these reaches every project in and under its directory.
SCOPED_BUILD_FILES = {"Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", ".editorconfig"}

# The scoped build files whose items reach every project below them.
DIRECTORY_BUILD_FILES = ("Directory.Build.props", "Directory.Build.targets")

# Packages every Abstractions package may reference. Headless.Serializer.Json is foundation by
# decision: Blobs, Features and Settings abstractions expose its JSON options in their contracts.
FOUNDATION_PACKAGES = {
    "Headless.Checks",
    "Headless.Extensions",
    "Headless.Primitives",
    "Headless.Serializer.Json",
}


@dataclass
class Project:
    name: str
    path: PurePosixPath  # repo-relative .csproj path
    references: set[str] = field(default_factory=set)
    # Build-time-only analyzer/generator ProjectReferences (OutputItemType="Analyzer",
    # ReferenceOutputAssembly="false", PrivateAssets="all") affect builds and tests, so they stay in
    # `references`, but add no compile or NuGet dependency to an Abstractions or root package.
    private_analyzer_references: set[str] = field(default_factory=set)
    dependents: set[str] = field(default_factory=set)
    # Files outside the project directory that the project links as items, such as the guides a docs-example
    # test compiles, or imports, such as eng/DashboardSpa.targets. A change to one changes what the project builds
    # or tests, but no directory match finds it. Also what an imported build file links by its own directory, where a
    # wildcard is recorded as the directory it starts from.
    linked_inputs: set[str] = field(default_factory=set)
    # The same for an item whose Include holds a wildcard, as a repository-relative pattern.
    linked_patterns: set[str] = field(default_factory=set)
    # The <RepositoryScans> of a test project: repository-relative patterns of the files its tests only read, such as
    # every Arabic catalog under src/. A change to one can change a test's result but not what the project compiles, so
    # it runs the tests and no analyzer. tests/RepositoryFiles.cs serves a test the files these patterns match.
    scanned_patterns: set[str] = field(default_factory=set)
    # Files that a Directory.Build.props or .targets above the project hands to every project below it as items, such as
    # eng/BannedSymbols.Clocks.txt. No project file names them, and a change to one reaches as far as the build file.
    shared_inputs: set[str] = field(default_factory=set)
    # Explicit <EnableConfigurationSchema>true|false</EnableConfigurationSchema> override in the project file.
    enable_configuration_schema: bool | None = None
    # <GenerateHeadlessAppModule>, with any value: the project runs the module generator.
    generate_app_module: bool = False

    @property
    def directory(self) -> PurePosixPath:
        return self.path.parent

    @property
    def kind(self) -> str:
        top = self.path.parts[0]
        if top == "src":
            return "src"
        if self.name.endswith(".Tests.Unit"):
            return "unit"
        if self.name.endswith(".Tests.Integration"):
            return "integration"
        if self.name.endswith(".Tests.Harness"):
            return "harness"
        return {"tests": "test-other", "demo": "demo", "sandboxes": "demo", "benchmarks": "benchmark"}.get(top, "other")


def git_lines(*args: str) -> list[str]:
    result = subprocess.run(
        ["git", "-c", "core.quotePath=false", *args],
        cwd=REPO_ROOT,
        check=True,
        capture_output=True,
        text=True,
    )
    return [line for line in result.stdout.splitlines() if line]


def read_project_xml(path: Path) -> ET.Element:
    raw = path.read_bytes()
    # One project file is saved as UTF-16; ElementTree honours the BOM when given bytes.
    return ET.fromstring(raw)


def load_graph() -> dict[str, Project]:
    tracked = git_lines("ls-files", "--", *(f"{root}/*.csproj" for root in PROJECT_ROOTS))
    untracked = git_lines("ls-files", "--others", "--exclude-standard", "--", *(f"{root}/*.csproj" for root in PROJECT_ROOTS))
    projects: dict[str, Project] = {}
    for relative in sorted(set(tracked) | set(untracked)):
        path = PurePosixPath(relative)
        projects[relative] = Project(name=path.stem, path=path)

    for key, project in projects.items():
        root = read_project_xml(REPO_ROOT / key)
        for element in root.iter():
            tag = element.tag.rsplit("}", 1)[-1]
            if tag in LINKED_ITEM_TAGS:
                _add_linked_input(project, element.get("Include"))
                continue
            if tag == "RepositoryScans":
                project.scanned_patterns.update(scan for item in (element.text or "").split(";") if (scan := item.strip()))
                continue
            if tag == "Import" and not element.get("Sdk"):
                _add_linked_input(project, _project_relative(element.get("Project")))
                continue
            if tag == "EnableConfigurationSchema" and not element.get("Condition") and element.text:
                val = element.text.strip().lower()
                if val == "true":
                    project.enable_configuration_schema = True
                elif val == "false":
                    project.enable_configuration_schema = False
                continue
            if tag == "GenerateHeadlessAppModule" and element.text:
                project.generate_app_module = bool(element.text.strip())
                continue
            if tag != "ProjectReference":
                continue
            include = element.get("Include")
            if not include or "$(" in include:
                continue
            target = (REPO_ROOT / project.directory / include.replace("\\", "/")).resolve()
            try:
                target_key = target.relative_to(REPO_ROOT).as_posix()
            except ValueError:
                continue
            if target_key in projects:
                project.references.add(target_key)
                projects[target_key].dependents.add(key)
                if _is_private_analyzer_reference(element):
                    project.private_analyzer_references.add(target_key)
    _add_implicit_resources_generator_references(projects)
    _add_implicit_configuration_schema_references(projects)
    _add_nested_probe_references(projects)
    _add_implicit_analyzer_references(projects)
    _add_implicit_app_map_references(projects)
    _add_imported_items(projects)
    _add_shared_inputs(projects)
    # The repository-root pnpm workspace files sit outside every project directory, yet they decide what a member
    # dashboard's SPA build installs, so they select that project and enter its proof's input key.
    for key in NPM_WORKSPACE_PROJECTS:
        if key in projects:
            projects[key].linked_inputs.update(NPM_WORKSPACE_FILES)
    return projects


LINKED_ITEM_TAGS = {"None", "Content", "Compile", "EmbeddedResource", "AdditionalFiles"}
# In a project file both properties name the project's own directory, with a trailing separator, so an import written
# against either resolves like a relative path. Any other property stays unresolved and the import is skipped.
THIS_FILE_DIRECTORY = "$(MSBuildThisFileDirectory)"
PROJECT_DIRECTORY_PROPERTIES = (THIS_FILE_DIRECTORY, "$(MSBuildProjectDirectory)/", "$(MSBuildProjectDirectory)\\")


RESOURCES_GENERATOR = "src/Headless.Generator.Resources/Headless.Generator.Resources.csproj"
ANALYZER_CARRIER = "src/Headless.Checks/Headless.Checks.csproj"
MODULE_GENERATOR = "src/Headless.Modules.SourceGenerator/Headless.Modules.SourceGenerator.csproj"
APP_MAP_TOOL = "src/Headless.AppMap.Generator/Headless.AppMap.Generator.csproj"
# Headless.Checks only packs these two, so a change to one does not reach what references Headless.Checks.
PACKED_ONLY = (MODULE_GENERATOR, APP_MAP_TOOL)
CONFIGURATION_SCHEMA_TARGETS = "eng/ConfigurationSchema.targets"
CONFIGURATION_SCHEMA_GENERATOR = "src/Headless.ConfigurationSchema.Generator/Headless.ConfigurationSchema.Generator.csproj"
CONFIGURATION_SCHEMA_LINKED_FILES = {
    "eng/ConfigurationSchema.targets",
    "eng/ConfigurationSchemaAttribute.cs",
    "eng/ConfigurationSchema.Package.targets",
}


def _add_implicit_resources_generator_references(projects: dict[str, Project]) -> None:
    """Mirror src/Directory.Build.targets, which references the resources generator from every src project that
    has Resources/*.res.json catalogs. No project file names that reference, so without this a generator change
    would select none of the packages it compiles."""
    if RESOURCES_GENERATOR not in projects:
        return
    patterns = ["src/*/Resources/*.res.json"]
    catalogs = git_lines("ls-files", "--", *patterns) + git_lines("ls-files", "--others", "--exclude-standard", "--", *patterns)
    catalog_dirs = {PurePosixPath(path).parent.parent for path in catalogs}
    for key, project in projects.items():
        if key == RESOURCES_GENERATOR or project.kind != "src" or project.directory not in catalog_dirs:
            continue
        project.references.add(RESOURCES_GENERATOR)
        project.private_analyzer_references.add(RESOURCES_GENERATOR)
        projects[RESOURCES_GENERATOR].dependents.add(key)


def _add_implicit_configuration_schema_references(projects: dict[str, Project]) -> None:
    """Mirror src/Directory.Build.targets and eng/ConfigurationSchema.targets for every src project that has
    ConfigurationSchema.json, sets <EnableConfigurationSchema>true</EnableConfigurationSchema>, or explicitly
    imports eng/ConfigurationSchema.targets."""
    if CONFIGURATION_SCHEMA_GENERATOR not in projects:
        return
    patterns = ["src/*/ConfigurationSchema.json"]
    schemas = git_lines("ls-files", "--", *patterns) + git_lines("ls-files", "--others", "--exclude-standard", "--", *patterns)
    schema_dirs = {PurePosixPath(path).parent for path in schemas}
    for key, project in projects.items():
        if key == CONFIGURATION_SCHEMA_GENERATOR:
            continue
        if project.enable_configuration_schema is False:
            continue
        has_schema_file = project.kind == "src" and project.directory in schema_dirs
        has_explicit_import = CONFIGURATION_SCHEMA_TARGETS in project.linked_inputs
        if not (has_schema_file or project.enable_configuration_schema is True or has_explicit_import):
            continue
        project.references.add(CONFIGURATION_SCHEMA_GENERATOR)
        project.private_analyzer_references.add(CONFIGURATION_SCHEMA_GENERATOR)
        project.linked_inputs.update(CONFIGURATION_SCHEMA_LINKED_FILES)
        projects[CONFIGURATION_SCHEMA_GENERATOR].dependents.add(key)


def _add_implicit_analyzer_references(projects: dict[str, Project]) -> None:
    """Mirror Directory.Build.targets, which hands the analyzers Headless.Checks carries to every project that reaches
    it. No project file names them, so without this a changed rule would select Headless.Checks and none of the projects
    whose build can now fail. The module generator runs only in a project that sets GenerateHeadlessAppModule."""
    if ANALYZER_CARRIER not in projects:
        return
    carried = projects[ANALYZER_CARRIER].private_analyzer_references
    reached = {ANALYZER_CARRIER}
    pending = [ANALYZER_CARRIER]
    while pending:
        key = pending.pop()
        for dependent in projects[key].dependents:
            if dependent not in reached and key not in projects[dependent].private_analyzer_references:
                reached.add(dependent)
                pending.append(dependent)
    for key in reached - {ANALYZER_CARRIER}:
        for analyzer in carried:
            if analyzer == MODULE_GENERATOR and not projects[key].generate_app_module:
                continue
            projects[key].references.add(analyzer)
            projects[key].private_analyzer_references.add(analyzer)
            projects[analyzer].dependents.add(key)


def _add_implicit_app_map_references(projects: dict[str, Project]) -> None:
    """Mirror src/Headless.Checks/buildTransitive/Headless.AppMap.targets, which runs the app map tool in the build of
    every project that has an AppMap.txt. Headless.Checks names the tool only to build and pack it."""
    if APP_MAP_TOOL not in projects:
        return
    if APP_MAP_TOOL in projects[ANALYZER_CARRIER].references:
        projects[ANALYZER_CARRIER].private_analyzer_references.add(APP_MAP_TOOL)
    pattern = ":(glob)**/AppMap.txt"
    maps = git_lines("ls-files", "--", pattern) + git_lines("ls-files", "--others", "--exclude-standard", "--", pattern)
    map_dirs = {PurePosixPath(path).parent for path in maps}
    for key, project in projects.items():
        if project.directory in map_dirs:
            project.references.add(APP_MAP_TOOL)
            project.private_analyzer_references.add(APP_MAP_TOOL)
            projects[APP_MAP_TOOL].dependents.add(key)


def _add_nested_probe_references(projects: dict[str, Project]) -> None:
    """Make a project depend on every project file under its directory.

    A nested project is a probe its host builds or reads at test time, such as a consumer that must fail to compile,
    and the solution never lists it. owning_projects already sends the probe's own files to the host; this edge also
    sends what the probe compiles, so a change to a package a probe references selects the host's tests, and the
    host's proof keys cover the probe's closure."""
    by_directory = projects_by_directory(projects)
    for key, project in projects.items():
        for parent in project.directory.parents:
            for host in by_directory.get(parent.as_posix(), ()):
                projects[host].references.add(key)
                project.dependents.add(host)


def _build_file_items(file: str) -> set[str]:
    """The files a shared build file links as items by its own directory, such as the generator source that
    Headless.SourceGenerators.Shared.props compiles into every generator.

    A wildcard gives the directory it starts from, so a file deleted from there still counts. Conditions and Exclude are
    not evaluated, so a project that opts out of an item is still selected. An item that names its file through another
    property is skipped, as in a project file, and the change stays unmapped."""
    path = REPO_ROOT / file
    items: set[str] = set()
    if not path.is_file():
        return items
    for element in read_project_xml(path).iter():
        if element.tag.rsplit("}", 1)[-1] not in LINKED_ITEM_TAGS:
            continue
        for item in (element.get("Include") or "").split(";"):
            item = item.strip()
            # A bare relative path here resolves against each project's directory, which already owns it.
            if not item.startswith(THIS_FILE_DIRECTORY):
                continue
            relative = item[len(THIS_FILE_DIRECTORY) :].replace("\\", "/")
            if "$(" in relative:
                continue
            fixed = itertools.takewhile(lambda part: "*" not in part and "?" not in part, relative.split("/"))
            target = path.parent.joinpath(*fixed).resolve()
            if target.is_relative_to(REPO_ROOT):
                items.add(target.relative_to(REPO_ROOT).as_posix())
    return items


def _add_imported_items(projects: dict[str, Project]) -> None:
    items = functools.cache(_build_file_items)
    for project in projects.values():
        for file in [file for file in project.linked_inputs if file.endswith((".props", ".targets"))]:
            project.linked_inputs.update(items(file))


def _add_shared_inputs(projects: dict[str, Project]) -> None:
    """Record the items each Directory.Build file links by its own directory, on every project below that file."""
    globs = [f":(glob)**/{name}" for name in DIRECTORY_BUILD_FILES]
    for file in {*git_lines("ls-files", "--", *globs), *git_lines("ls-files", "--others", "--exclude-standard", "--", *globs)}:
        shared = _build_file_items(file)
        scope = PurePosixPath(file).parent
        for project in projects.values():
            if shared and scope in project.path.parents:
                project.shared_inputs.update(shared)


def _is_private_analyzer_reference(element: ET.Element) -> bool:
    def _meta(name: str) -> str:
        val = element.get(name)
        if val is not None:
            return val.strip().lower()
        for child in element:
            if child.tag.rsplit("}", 1)[-1] == name and child.text:
                return child.text.strip().lower()
        return ""

    return (
        _meta("OutputItemType") == "analyzer"
        and _meta("ReferenceOutputAssembly") == "false"
        and _meta("PrivateAssets") == "all"
    )


def _project_relative(path: str | None) -> str | None:
    if path:
        for prefix in PROJECT_DIRECTORY_PROPERTIES:
            if path.startswith(prefix):
                return path[len(prefix) :]
    return path


def _add_linked_input(project: Project, include: str | None) -> None:
    for item in (include or "").split(";"):
        parts = PurePosixPath(item.strip().replace("\\", "/")).parts
        if not parts or "$(" in item:
            continue
        # The path up to the first wildcard resolves like any other; the rest stays a pattern below it.
        fixed = next((index for index, part in enumerate(parts) if "*" in part or "?" in part), len(parts))
        target = (REPO_ROOT / project.directory).joinpath(*parts[:fixed]).resolve()
        try:
            target_key = PurePosixPath(target.relative_to(REPO_ROOT).as_posix())
        except ValueError:
            continue
        if project.directory in target_key.parents:
            continue
        if fixed == len(parts):
            project.linked_inputs.add(target_key.as_posix())
        elif target_key != project.directory:
            project.linked_patterns.add(target_key.joinpath(*parts[fixed:]).as_posix())


@functools.cache
def _pattern_regex(pattern: str) -> "re.Pattern[str]":
    """Match a linked or scanned pattern as MSBuild and git's :(glob) do: ** spans directories, * and ? stay inside one name."""
    *directories, name = pattern.split("/")

    def one_name(part: str) -> str:
        return re.escape(part).replace(r"\*", "[^/]*").replace(r"\?", "[^/]")

    prefix = "".join("(?:[^/]+/)*" if part == "**" else f"{one_name(part)}/" for part in directories)
    return re.compile(prefix + (".*" if name == "**" else one_name(name)))


def matches_any(file: str, patterns: set[str]) -> bool:
    return any(_pattern_regex(pattern).fullmatch(file) for pattern in patterns)


def changed_files(base: str) -> list[str]:
    merge_base = git_lines("merge-base", base, "HEAD")[0]
    # Without --no-renames a file moved to another project lists only its new path, so the project it left, which no
    # longer compiles it, is not selected.
    diff = git_lines("diff", "--no-renames", "--name-only", merge_base)
    untracked = git_lines("ls-files", "--others", "--exclude-standard")
    return sorted(set(diff) | set(untracked))


def projects_by_directory(projects: dict[str, Project]) -> dict[str, list[str]]:
    index: dict[str, list[str]] = {}
    for key, project in projects.items():
        index.setdefault(project.directory.as_posix(), []).append(key)
    return index


def owning_projects(file: str, by_directory: dict[str, list[str]]) -> set[str]:
    """Every project whose directory contains the file; nested probe projects also hit their host."""
    owners: set[str] = set()
    for parent in PurePosixPath(file).parents:
        owners.update(by_directory.get(parent.as_posix(), ()))
    return owners


def _canonical_props(
    xml: str,
) -> tuple[list[tuple[str, tuple[tuple[str, str], ...], str]], dict[str, list[tuple[tuple[str, ...], str]]]] | None:
    """Split a central package file into its version map and everything else, or None when it does not parse.

    A <PackageVersion> that carries only Include and Version goes into the map; every other element, attribute and
    text stays in the returned sequence, so two files with the same sequence differ only in package versions. Each
    map entry keeps the Conditions of its enclosing elements: moving an entry into or out of a conditioned ItemGroup
    changes which projects can resolve the package, so it must read as a change to that package.
    """
    try:
        root = ET.fromstring(xml)
    except ET.ParseError:
        return None
    rest: list[tuple[str, tuple[tuple[str, str], ...], str]] = []
    versions: dict[str, list[tuple[tuple[str, ...], str]]] = {}

    def visit(element: ET.Element, conditions: tuple[str, ...]) -> None:
        attributes = dict(element.attrib)
        if element.tag == "PackageVersion" and set(attributes) == {"Include", "Version"} and not (element.text or "").strip():
            versions.setdefault(attributes["Include"].lower(), []).append((conditions, attributes["Version"]))
            return
        rest.append((element.tag, tuple(sorted(attributes.items())), (element.text or "").strip()))
        inner = (*conditions, attributes["Condition"]) if "Condition" in attributes else conditions
        for child in element:
            visit(child, inner)

    visit(root, ())
    return rest, {package: sorted(entries) for package, entries in versions.items()}


def package_version_changes(base: str, file: str) -> set[str] | None:
    """The package ids whose central version a change adds, removes or moves, or None when it changes anything else.

    A version bump in Directory.Packages.props reaches only the projects that resolve that package, but the file
    also holds properties, conditions and GlobalPackageReference items that reach every project under it. Anything
    besides plain <PackageVersion Include Version> entries keeps the whole-directory selection.
    """
    merge_base = git_lines("merge-base", base, "HEAD")[0]
    old = subprocess.run(["git", "show", f"{merge_base}:{file}"], cwd=REPO_ROOT, capture_output=True, text=True)
    current = REPO_ROOT / file
    if old.returncode != 0 or not current.is_file():
        return None
    before = _canonical_props(old.stdout)
    after = _canonical_props(current.read_text(encoding="utf-8"))
    if before is None or after is None or before[0] != after[0]:
        return None
    old_versions, new_versions = before[1], after[1]
    return {package for package in old_versions.keys() | new_versions.keys() if old_versions.get(package) != new_versions.get(package)}


def resolved_packages(project: Project) -> set[str] | None:
    """Every package id the project's lock file resolves, directly or transitively, or None without a lock file."""
    packages = _lock_packages(project.directory.as_posix())
    return set(packages) if packages is not None else None


# Cached because module keys read the same lock files once per test module that compiles them.
@functools.cache
def _lock_packages(directory: str) -> frozenset[str] | None:
    lock = REPO_ROOT / directory / "packages.lock.json"
    if not lock.is_file():
        return None
    data = json.loads(lock.read_text(encoding="utf-8"))
    return frozenset(package.lower() for frameworks in data.get("dependencies", {}).values() for package in frameworks)


# The coverage settings exclude these packages (test helpers shipped as packages), so no suite can report their lines.
# Matches UNMEASURED_ASSEMBLY in scripts/proof.py.
UNMEASURED_PACKAGE = re.compile(r"\.Testing(\.[^.]+)?$")


def select_affected(
    base: str,
    projects: dict[str, Project],
    files: list[str] | None = None,
    *,
    transitive: bool = False,
    narrow_package_versions: bool = False,
    direct_suites: bool = False,
) -> dict[str, object]:
    """The projects a change selects, by category.

    DIRECT_SUITES serves a run that only collects coverage: it keeps the integration suites that reference an edited
    package with an integration project directly, plus that package's own suite, and builds nothing but the suites that
    run. A line only a more distant suite reaches then reads as uncovered. It changes nothing when no such package was
    edited.
    """
    if files is None:
        files = changed_files(base)
    changed: set[str] = set()
    # Projects whose own files changed, as opposed to projects a build-wide file selected wholesale.
    edited: set[str] = set()
    unmapped: list[str] = []
    global_triggers: list[str] = []
    package_versions: dict[str, list[str]] = {}
    by_directory = projects_by_directory(projects)
    by_linked_input: dict[str, set[str]] = {}
    for key, project in projects.items():
        for linked in project.linked_inputs:
            by_linked_input.setdefault(linked, set()).add(key)
    by_shared_input: dict[str, set[str]] = {}
    for key, project in projects.items():
        for shared in project.shared_inputs:
            by_shared_input.setdefault(shared, set()).add(key)
    linking = {key: project.linked_patterns for key, project in projects.items() if project.linked_patterns}
    scanning = {key: project.scanned_patterns for key, project in projects.items() if project.scanned_patterns}
    # Test projects whose tests read a changed file that their build does not compile.
    readers: set[str] = set()

    for file in files:
        path = PurePosixPath(file)
        readers.update(key for key, patterns in scanning.items() if matches_any(file, patterns))
        if file in GLOBAL_FILES:
            global_triggers.append(file)
            changed.update(projects)
            continue
        if path.name in SCOPED_BUILD_FILES:
            scope = path.parent
            hits = {key for key, project in projects.items() if scope == PurePosixPath(".") or scope in project.path.parents}
            packages = package_version_changes(base, file) if narrow_package_versions and path.name == "Directory.Packages.props" else None
            if packages is not None:
                # A project without a lock file cannot say what it resolves, so it stays selected.
                hits = {key for key in hits if (resolved := resolved_packages(projects[key])) is None or resolved & packages}
                package_versions[file] = sorted(packages)
            else:
                global_triggers.append(file)
            changed.update(hits)
            continue
        # An input is a file, or the directory a build file's wildcard starts from.
        inputs = (file, *(parent.as_posix() for parent in path.parents))
        sharing = {key for name in inputs for key in by_shared_input.get(name, ())}
        if sharing:
            global_triggers.append(file)
            changed.update(sharing)
            continue
        owners = owning_projects(file, by_directory) | {key for name in inputs for key in by_linked_input.get(name, ())}
        owners.update(key for key, patterns in linking.items() if matches_any(file, patterns))
        changed.update(owners)
        edited.update(owners)
        # A file no project owns can still reach a build in a way the graph does not see, so a scan does not claim it.
        if not owners:
            unmapped.append(file)

    affected = set(changed)
    if transitive:
        # A gate must see every project that can stop compiling or behave differently, and that includes a
        # dependent's dependents: a changed signature in an Abstractions package breaks the providers' tests too.
        pending = list(changed)
        expanded: set[str] = set()
        while pending:
            key = pending.pop()
            if key in expanded:
                continue
            expanded.add(key)
            affected.update(projects[key].dependents)
            # Every project that runs the module generator or the app map tool already depends on it, so a change to one
            # stops at Headless.Checks instead of reaching each project that references Headless.Checks.
            pending.extend(
                dependent
                for dependent in projects[key].dependents
                if not (key in PACKED_ONLY and dependent == ANALYZER_CARRIER)
            )
    else:
        for key in changed:
            affected.update(projects[key].dependents)

    # A shared harness that scans a changed file cannot run on its own, so its scan reaches every project that
    # references it (transitively through other harnesses) without marking those dependents as changed.
    pending_readers = list(readers)
    while pending_readers:
        for dependent in projects[pending_readers.pop()].dependents:
            if dependent not in readers:
                readers.add(dependent)
                pending_readers.append(dependent)

    # A test project covers the affected set when it is in it, references a member directly, or reads a changed file.
    covering = readers | {
        key
        for key, project in projects.items()
        if project.kind in ("unit", "integration") and (key in affected or project.references & affected)
    }

    def of_kind(keys: set[str], *kinds: str) -> list[str]:
        return sorted(key for key in keys if projects[key].kind in kinds)

    # An edited package that owns a <Package>.Tests.Integration project is one whose coverage only the integration
    # gate can judge, so that gate runs, beside the integration suites, every unit suite that references one of these
    # packages directly. A package's unit tests do not always sit in <Package>.Tests.Unit (Headless.Permissions is
    # tested in Headless.Permissions.Composition.Tests.Unit), and a suite the gate skips leaves the lines it runs
    # reported as uncovered.
    by_name = {project.name: key for key, project in projects.items()}
    integration_packages = sorted(
        key
        for key in edited
        if projects[key].kind == "src"
        and f"{projects[key].name}.Tests.Integration" in by_name
        and not UNMEASURED_PACKAGE.search(projects[key].name)
    )
    integration_unit_tests = sorted(
        {dependent for key in integration_packages for dependent in projects[key].dependents if projects[dependent].kind == "unit"}
    )

    build_projects = of_kind(
        affected | covering, "src", "unit", "integration", "harness", "test-other", "demo", "benchmark"
    )
    integration_tests = of_kind(covering, "integration")
    if direct_suites and integration_packages:
        integration_tests = sorted(
            {by_name[f"{projects[key].name}.Tests.Integration"] for key in integration_packages}
            | {dependent for key in integration_packages for dependent in projects[key].dependents if projects[dependent].kind == "integration"}
        )
        build_projects = sorted({*integration_tests, *integration_unit_tests})

    return {
        "base": base,
        "transitive": transitive,
        "changed_files": len(files),
        "global_triggers": global_triggers,
        "package_version_changes": package_versions,
        "unmapped_files": unmapped,
        "changed_projects": sorted(changed),
        "affected_projects": sorted(affected),
        "build_projects": build_projects,
        "spa": builds_spa(build_projects, projects),
        "unit_tests": of_kind(covering, "unit"),
        "integration_tests": integration_tests,
        "integration_packages": integration_packages,
        "integration_unit_tests": integration_unit_tests,
    }


def solution_projects(solution: Path) -> set[str]:
    root = ET.fromstring(solution.read_bytes())
    return {
        element.get("Path", "").replace("\\", "/")
        for element in root.iter()
        if element.tag.rsplit("}", 1)[-1] == "Project" and element.get("Path")
    }


def write_solution_filter(target: Path, solution: Path, projects: list[str]) -> list[str]:
    """Write a .slnf limited to PROJECTS; returns the projects the solution does not list."""
    listed = solution_projects(solution)
    included = [project for project in projects if project in listed]
    target.parent.mkdir(parents=True, exist_ok=True)
    relative_solution = Path(os.path.relpath(solution, target.parent)).as_posix()
    document = {"solution": {"path": relative_solution, "projects": included}}
    target.write_text(json.dumps(document, indent=2) + "\n", encoding="utf-8")
    return [project for project in projects if project not in listed]


def layering_violations(projects: dict[str, Project]) -> list[str]:
    violations: list[str] = []
    by_name = {project.name: project for project in projects.values()}
    for project in projects.values():
        if project.kind != "src":
            continue
        runtime_reference_names = {
            projects[ref].name for ref in (project.references - project.private_analyzer_references)
        }
        for ref_key in sorted(project.references):
            ref = projects[ref_key]
            if ref.kind != "src":
                violations.append(f"{project.name} -> {ref.name}: a package must not reference a {ref.kind} project")
        if project.name.endswith(".Abstractions"):
            for name in sorted(runtime_reference_names):
                if not name.endswith(".Abstractions") and name not in FOUNDATION_PACKAGES:
                    violations.append(
                        f"{project.name} -> {name}: an Abstractions package may reference only Abstractions or foundation packages"
                    )
        # A family's root package (Headless.X beside Headless.X.Abstractions) composes the family; its providers
        # build on it, so a reference the other way would make every consumer of the root pull a provider in.
        if project.name + ".Abstractions" in by_name:
            family = project.name
            for name in sorted(runtime_reference_names):
                if name.startswith(family + ".") and not name.endswith(".Abstractions") and name in by_name:
                    violations.append(f"{project.name} -> {name}: a family's root package must not reference its own providers")
    return violations


# A public namespace groups types by the scenario that uses them, so a segment that names a kind of
# type makes one scenario need several imports. Namespaces that hold only non-public types are
# implementation detail and exempt.
KIND_SEGMENTS = {
    "Base",
    "Constants",
    "Dtos",
    "Entities",
    "Enums",
    "Exceptions",
    "Extensions",
    "Helpers",
    "Interfaces",
    "Models",
    "Utilities",
    "Utils",
}
# Bucket names say nothing about the scenario either: "Abstractions" or "Core" as a namespace or folder
# only means "the shared stuff", so a reader cannot tell what lives there.
BUCKET_SEGMENTS = {"Abstractions", "Common", "Contracts", "Core", "Misc"}
NAMESPACE_BASELINE = REPO_ROOT / "eng" / "namespace-baseline.txt"
_NAMESPACE = re.compile(r"^namespace\s+([\w.]+)\s*[;{]", re.MULTILINE)
_PUBLIC_TYPE = re.compile(
    r"^\s*public\s+(?:(?:static|sealed|abstract|partial|readonly|ref|unsafe|record)\s+)*"
    r"(?:class|interface|struct|enum|delegate|record)\b",
    re.MULTILINE,
)


def public_kind_namespaces() -> set[str]:
    """Namespaces under src/ that declare a public type and name a kind of type after the family root."""
    found: set[str] = set()
    for path in sorted((REPO_ROOT / "src").rglob("*.cs")):
        if {"obj", "bin"} & set(path.parts):
            continue
        text = path.read_text(encoding="utf-8-sig", errors="replace")
        match = _NAMESPACE.search(text)
        if not match or not _PUBLIC_TYPE.search(text):
            continue
        namespace = match.group(1)
        # Segment 0 is "Headless"; every later one, the family name included, must name a scenario.
        if namespace.startswith("Headless.") and (KIND_SEGMENTS | BUCKET_SEGMENTS) & set(namespace.split(".")[1:]):
            found.add(namespace)
    return found


def namespace_violations() -> list[str]:
    """Kind-named public namespaces, ratcheted against a baseline that may only shrink."""
    baseline = set()
    if NAMESPACE_BASELINE.exists():
        for line in NAMESPACE_BASELINE.read_text(encoding="utf-8").splitlines():
            line = line.strip()
            if line and not line.startswith("#"):
                baseline.add(line)
    found = public_kind_namespaces()
    violations = [
        f"{namespace}: a public namespace must not be named after a kind of type or a bucket ({', '.join(sorted(KIND_SEGMENTS | BUCKET_SEGMENTS))})"
        for namespace in sorted(found - baseline)
    ]
    violations += [
        f"{namespace}: no longer exists; remove it from {NAMESPACE_BASELINE.relative_to(REPO_ROOT)}"
        for namespace in sorted(baseline - found)
    ]
    return violations


# Folders do not shape namespaces here, so they exist only to help a reader find code: a folder names the
# feature or area its files serve. A folder named after a kind of type scatters one feature across several
# folders, the same failure the kind-named namespace rule prevents.
KIND_FOLDERS = KIND_SEGMENTS | BUCKET_SEGMENTS
MAX_FOLDER_DEPTH = 2


def folder_violations() -> list[str]:
    """Source folders under src/<package>/ that are named after a kind of type or nest too deep."""
    kind: set[str] = set()
    deep: set[str] = set()
    for path in sorted((REPO_ROOT / "src").rglob("*.cs")):
        relative = path.relative_to(REPO_ROOT / "src")
        folders = relative.parts[1:-1]
        if {"obj", "bin"} & set(folders):
            continue
        for depth, folder in enumerate(folders, start=1):
            if folder in KIND_FOLDERS:
                kind.add("src/" + "/".join(relative.parts[: depth + 1]))
        if len(folders) > MAX_FOLDER_DEPTH:
            deep.add("src/" + "/".join(relative.parts[:-1]))
    violations = [
        f"{folder}: a source folder must name a feature or area, not a kind of type ({', '.join(sorted(KIND_FOLDERS))})"
        for folder in sorted(kind)
    ]
    violations += [
        f"{folder}: source folders may nest at most {MAX_FOLDER_DEPTH} levels below the package root"
        for folder in sorted(deep)
    ]
    return violations


# Paths that only document the project. CI already skips the .NET jobs for a change made only of these
# (scripts/ci-changes.sh), so they never widen the scope; any other path outside a project does.
def is_documentation(file: str) -> bool:
    path = PurePosixPath(file)
    if file.startswith(("docs/", ".github/ISSUE_TEMPLATE/")):
        return True
    return path.suffix == ".md" and path.parent.as_posix() in (".", ".github")


SPA_PROJECTS = (
    "src/Headless.Dashboard/Headless.Dashboard.csproj",
    "src/Headless.DevInbox.Dashboard/Headless.DevInbox.Dashboard.csproj",
    "src/Headless.Jobs.Dashboard/Headless.Jobs.Dashboard.csproj",
    "src/Headless.Messaging.Dashboard/Headless.Messaging.Dashboard.csproj",
    "src/Headless.Notifications.Dashboard/Headless.Notifications.Dashboard.csproj",
    "src/Headless.RateLimiting.Dashboard/Headless.RateLimiting.Dashboard.csproj",
    "src/Headless.Cluster.Dashboard/Headless.Cluster.Dashboard.csproj",
    "src/Headless.Idempotency.Dashboard/Headless.Idempotency.Dashboard.csproj",
    "src/Headless.Leases.Dashboard/Headless.Leases.Dashboard.csproj",
    "src/Headless.Sequences.Dashboard/Headless.Sequences.Dashboard.csproj",
)
# The dashboard projects whose front end is a member of the repository-root pnpm workspace, and that workspace's files.
NPM_WORKSPACE_PROJECTS = (
    "src/Headless.Dashboard/Headless.Dashboard.csproj",
    "src/Headless.DevInbox.Dashboard/Headless.DevInbox.Dashboard.csproj",
    "src/Headless.Jobs.Dashboard/Headless.Jobs.Dashboard.csproj",
    "src/Headless.Messaging.Dashboard/Headless.Messaging.Dashboard.csproj",
    "src/Headless.Notifications.Dashboard/Headless.Notifications.Dashboard.csproj",
    "src/Headless.RateLimiting.Dashboard/Headless.RateLimiting.Dashboard.csproj",
    "src/Headless.Cluster.Dashboard/Headless.Cluster.Dashboard.csproj",
    "src/Headless.Idempotency.Dashboard/Headless.Idempotency.Dashboard.csproj",
    "src/Headless.Leases.Dashboard/Headless.Leases.Dashboard.csproj",
    "src/Headless.Sequences.Dashboard/Headless.Sequences.Dashboard.csproj",
)
NPM_WORKSPACE_FILES = ("package.json", "pnpm-workspace.yaml", "pnpm-lock.yaml", ".npmrc")


def builds_spa(build: list[str], projects: dict[str, Project]) -> bool:
    """Whether building `build` compiles a dashboard, which needs its SPA output on disk.

    MSBuild builds every project a filtered project references, in the filter or not, so a dashboard that only a
    test project references (the docs-example tests reference both) is still compiled.
    """
    seen: set[str] = set()
    pending = list(build)
    while pending:
        key = pending.pop()
        if key in seen or key not in projects:
            continue
        seen.add(key)
        pending.extend(projects[key].references)
    return bool(seen & set(SPA_PROJECTS))


def diff_files(base: str, head: str) -> list[str] | None:
    """Paths changed between the merge base of BASE and HEAD, or None when the history cannot answer."""
    if not base or set(base) == {"0"}:
        return None
    try:
        merge_base = git_lines("merge-base", base, head)[0]
        result = subprocess.run(
            ["git", "-c", "core.quotePath=false", "diff", "--no-renames", "--name-only", "-z", merge_base, head, "--"],
            cwd=REPO_ROOT,
            check=True,
            capture_output=True,
        )
    except (subprocess.CalledProcessError, IndexError):
        return None
    return sorted({item for item in result.stdout.decode("utf-8").split("\0") if item})


def write_category_files(out_dir: Path, report: dict[str, object], solution: Path) -> None:
    out_dir.mkdir(parents=True, exist_ok=True)
    (out_dir / "affected.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    for category, key in CATEGORIES.items():
        if category == "affected":
            continue
        items: list[str] = report[key]  # type: ignore[assignment]
        missing = write_solution_filter(out_dir / f"{category}.slnf", solution, items)
        # The list matches its filter. A project outside the solution, such as a probe a test compiles on purpose
        # to watch it fail, is never built by the gate, so a stage that reads the list must not analyze it either.
        listed = [item for item in items if item not in missing]
        (out_dir / f"{category}.txt").write_text("".join(f"{item}\n" for item in listed), encoding="utf-8")
        for project in missing:
            print(f"[affected] not in {solution.name}, left out of {category}.slnf and {category}.txt: {project}", file=sys.stderr)
    # Emit project names for HeadlessAnalyzeProjectsFile (Headless.NET.Sdk 0.11.0+) on non-global changes
    # so unchanged ProjectReference dependencies skip redundant Roslyn analyzer passes during proof builds. A changed
    # rule can report in any project it reaches, so then the list stays empty and every built project is analyzed.
    changed_path = out_dir / "changed.txt"
    changed_listed = [line for line in changed_path.read_text(encoding="utf-8").splitlines() if line] if changed_path.is_file() else []
    analyze_all = report.get("global_triggers") or any(is_analyzer_or_generator(p) for p in changed_listed)
    narrowed_names = [] if analyze_all else sorted({PurePosixPath(p).stem for p in changed_listed})
    (out_dir / "changed-names.txt").write_text("".join(f"{name}\n" for name in narrowed_names), encoding="utf-8")


# Measured CI unit-test module wall times (seconds on 4-vCPU runners) used to balance unit shards
# and order heaviest modules first inside each shard's .slnf so stragglers start at t=0.
CI_UNIT_WEIGHTS: dict[str, float] = {
    "Headless.Jobs.Composition.Tests.Unit": 65.0,
    "Headless.Messaging.Dashboard.Tests.Unit": 57.0,
    "Headless.OpenApi.Tests.Unit": 34.0,
    "Headless.Api.Composition.Tests.Unit": 33.0,
    "Headless.Messaging.Kafka.Tests.Unit": 32.0,
    "Headless.Messaging.PackageReference.Tests.Unit": 28.0,
    "Headless.Docs.Examples.Tests.Unit": 26.0,
    "Headless.Dashboard.Tests.Unit": 21.0,
    "Headless.PushNotifications.Firebase.Tests.Unit": 17.0,
    "Headless.Messaging.Tests.Unit": 16.0,
    "Headless.Generator.Primitives.Tests.Unit": 16.0,
    "Headless.Payments.Paymob.CashOut.Tests.Unit": 12.0,
    "Headless.Cloudflare.AspNetCore.Tests.Unit": 11.0,
    "Headless.Imaging.NetVips.Tests.Unit": 11.0,
    "Headless.Testing.Tests.Unit": 10.0,
    "Headless.Tus.Tests.Unit": 9.0,
    "Headless.Api.Conformance.Host.Tests.Unit": 9.0,
    "Headless.Sitemaps.Tests.Unit": 8.0,
    "Headless.Messaging.Testing.Tests.Unit": 8.0,
    "Headless.Hosting.Tests.Unit": 8.0,
    "Headless.Caching.Tests.Unit": 7.0,
    "Headless.Payments.Paymob.CashIn.Tests.Unit": 7.0,
    "Headless.Idempotency.InMemory.Tests.Unit": 7.0,
    "Headless.Modules.SourceGenerator.Tests.Unit": 7.0,
    "Headless.Fencing.InMemory.Tests.Unit": 7.0,
}
DEFAULT_UNIT_WEIGHT = 2.5


def project_domain(project: str) -> str:
    parts = PurePosixPath(project).stem.split(".")
    return parts[1] if len(parts) > 1 else parts[0]


def project_source_kb(project: str) -> float:
    """Total kilobytes of C# source under a project directory, used to balance compile/analyzer shards."""
    directory = (REPO_ROOT / project).parent
    if not directory.is_dir():
        return 1.0
    total = 0
    for root, dirs, files in os.walk(directory):
        dirs[:] = [d for d in dirs if d not in ("bin", "obj", "node_modules")]
        for name in files:
            if name.endswith(".cs"):
                try:
                    total += (Path(root) / name).stat().st_size
                except OSError:
                    pass
    return max(1.0, total / 1024.0)


def is_analyzer_or_generator(project: str) -> bool:
    stem = PurePosixPath(project).stem
    return stem.endswith((".Analyzers", ".SourceGenerator")) or stem.startswith("Headless.Generator.")


def unit_shard_count(count: int) -> int:
    if count <= 0:
        return 0
    if count <= 15:
        return 1
    if count <= 35:
        return 2
    if count <= 60:
        return 3
    if count <= 90:
        return 4
    if count <= 125:
        return 5
    return 6


def analyzer_shard_count(count: int) -> int:
    if count <= 0:
        return 0
    if count <= 45:
        return 1
    if count <= 100:
        return 2
    if count <= 180:
        return 3
    if count <= 280:
        return 4
    if count <= 400:
        return 5
    return 6


def partition_unit_shards(unit_projects: list[str], listed: set[str]) -> list[list[str]]:
    """Partition unit test projects into balanced, heaviest-first shards with domain affinity."""
    candidates = [p for p in unit_projects if p in listed]
    shard_count = unit_shard_count(len(candidates))
    if shard_count == 0:
        return []
    ranked = sorted(candidates, key=lambda p: (-CI_UNIT_WEIGHTS.get(PurePosixPath(p).stem, DEFAULT_UNIT_WEIGHT), p))
    shards: list[list[str]] = [[] for _ in range(shard_count)]
    weights = [0.0] * shard_count
    domains: list[set[str]] = [set() for _ in range(shard_count)]

    for project in ranked:
        weight = CI_UNIT_WEIGHTS.get(PurePosixPath(project).stem, DEFAULT_UNIT_WEIGHT)
        domain = project_domain(project)
        min_weight = min(weights)
        affinity = [i for i in range(shard_count) if domain in domains[i] and weights[i] <= min_weight + 12.0]
        if affinity:
            target = min(affinity, key=lambda i: (weights[i], len(shards[i]), i))
        else:
            target = min(range(shard_count), key=lambda i: (weights[i], len(shards[i]), i))
        shards[target].append(project)
        weights[target] += weight
        domains[target].add(domain)

    return [shard for shard in shards if shard]


def partition_analyzer_shards(
    target_projects: list[str], listed: set[str], projects: dict[str, Project]
) -> list[list[str]]:
    """Partition projects into domain-clustered analyzer shards balanced by owned C# KB + closure size."""
    candidates = sorted(p for p in target_projects if p in listed)
    shard_count = analyzer_shard_count(len(candidates))
    if shard_count == 0:
        return []
    if shard_count == 1:
        return [candidates]

    kb_by_project = {project: project_source_kb(project) for project in candidates}
    closure_by_project = {project: build_closure([project], projects) for project in candidates}
    total_kb = sum(kb_by_project.values())
    max_chunk_kb = max(100.0, (total_kb / shard_count) * 0.70)

    by_domain: dict[str, list[str]] = {}
    for project in candidates:
        by_domain.setdefault(project_domain(project), []).append(project)

    chunks: list[tuple[float, set[str], list[str]]] = []
    for _, items in sorted(by_domain.items()):
        dom_kb = sum(kb_by_project[p] for p in items)
        if dom_kb <= max_chunk_kb:
            chunks.append((dom_kb, build_closure(items, projects), items))
        else:
            # Keep giant high-fanout projects grouped together so their shared closure compiles once.
            ordered = sorted(items, key=lambda p: (-len(closure_by_project[p]), -kb_by_project[p], p))
            current: list[str] = []
            current_kb = 0.0
            for project in ordered:
                p_kb = kb_by_project[project]
                if current and current_kb + p_kb > max_chunk_kb:
                    chunks.append((current_kb, build_closure(current, projects), current))
                    current = []
                    current_kb = 0.0
                current.append(project)
                current_kb += p_kb
            if current:
                chunks.append((current_kb, build_closure(current, projects), current))

    # Each transitive dependency adds non-analyzer compile overhead; weight closure size beside owned KB.
    closure_weight = 45.0
    shards: list[list[str]] = [[] for _ in range(shard_count)]
    shard_kb = [0.0] * shard_count
    shard_closures: list[set[str]] = [set() for _ in range(shard_count)]
    for chunk_kb, chunk_closure, chunk in sorted(
        chunks, key=lambda c: (-(c[0] + closure_weight * len(c[1])), c[2][0])
    ):
        target = min(
            range(shard_count),
            key=lambda i: ((shard_kb[i] + chunk_kb) + closure_weight * len(shard_closures[i] | chunk_closure), i),
        )
        shards[target].extend(chunk)
        shard_kb[target] += chunk_kb
        shard_closures[target] |= chunk_closure

    return [sorted(shard) for shard in shards if shard]


def _write_env(path: Path, values: dict[str, str]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    lines = [f"{key}={value}\n" for key, value in values.items()]
    path.write_text("".join(lines), encoding="utf-8")


def _write_ci_shards(
    out_dir: Path,
    solution_path: Path,
    projects: dict[str, Project],
    unit_targets: list[str],
    analyzer_targets: list[str],
    changed_projects: set[str],
    non_unit_targets: list[str],
) -> dict[str, str]:
    listed = solution_projects(solution_path) if solution_path.is_file() else set(projects)
    shards_dir = out_dir / "shards"
    shards_dir.mkdir(parents=True, exist_ok=True)

    unit_shards = partition_unit_shards(unit_targets, listed)
    for idx, shard in enumerate(unit_shards, start=1):
        slnf = shards_dir / f"unit-shard-{idx}.slnf"
        if solution_path.is_file():
            write_solution_filter(slnf, solution_path, shard)
        _write_env(
            shards_dir / f"unit-shard-{idx}.meta.env",
            {
                "SHARD_SOLUTION": slnf.as_posix(),
                "SHARD_SPA": "true" if builds_spa(shard, projects) else "false",
                "SHARD_PROJECTS": str(len(shard)),
            },
        )

    analyzer_shards = partition_analyzer_shards(analyzer_targets, listed, projects)
    for idx, shard in enumerate(analyzer_shards, start=1):
        slnf = shards_dir / f"analyzer-shard-{idx}.slnf"
        names_file = shards_dir / f"analyzer-shard-{idx}.names.txt"
        changed_file = shards_dir / f"analyzer-shard-{idx}.changed.txt"
        if solution_path.is_file():
            write_solution_filter(slnf, solution_path, shard)
        names_file.write_text("".join(f"{PurePosixPath(p).stem}\n" for p in shard), encoding="utf-8")
        shard_changed = sorted(p for p in shard if p in changed_projects)
        changed_file.write_text("".join(f"{p}\n" for p in shard_changed), encoding="utf-8")
        _write_env(
            shards_dir / f"analyzer-shard-{idx}.meta.env",
            {
                "SHARD_SOLUTION": slnf.as_posix(),
                "SHARD_NAMES_FILE": names_file.as_posix(),
                "SHARD_CHANGED_FILE": changed_file.as_posix(),
                "SHARD_HAS_CHANGED": "true" if shard_changed else "false",
                "SHARD_SPA": "true" if builds_spa(shard, projects) else "false",
                "SHARD_PROJECTS": str(len(shard)),
            },
        )

    non_unit_listed = sorted(p for p in non_unit_targets if p in listed)
    if non_unit_listed:
        non_unit_slnf = shards_dir / "non-unit.slnf"
        if solution_path.is_file():
            write_solution_filter(non_unit_slnf, solution_path, non_unit_listed)
        _write_env(
            shards_dir / "non-unit.meta.env",
            {
                "SHARD_SOLUTION": non_unit_slnf.as_posix(),
                "SHARD_SPA": "true" if builds_spa(non_unit_listed, projects) else "false",
                "SHARD_PROJECTS": str(len(non_unit_listed)),
            },
        )

    return {
        "unit_shards": json.dumps(list(range(1, len(unit_shards) + 1)), separators=(",", ":")),
        "analyzer_shards": json.dumps(list(range(1, len(analyzer_shards) + 1)), separators=(",", ":")),
        "non_unit_compile": "true" if non_unit_listed else "false",
    }


def ci_scope(event: str, base: str, head: str, out_dir: Path, solution: str, projects: dict[str, Project]) -> dict[str, str]:
    """Choose the CI scope. Only a pull request narrows it; pushes, releases and dispatches build everything.

    The narrowed scope is the transitive affected set, so a pull request gate never misses a project that the
    change breaks through a chain of references. Anything the project graph cannot attribute to a project, such
    as a workflow, a script, the Makefile, a build-wide props file or package versions, runs everything. The two
    baselines are the exception: only the static checks read them, and CI runs those on every change.
    """
    solution_path = REPO_ROOT / solution

    def fall_back(reason: str, pr_changed: set[str] | None = None) -> dict[str, str]:
        print(f"[ci-scope] full run: {reason}", file=sys.stderr)
        all_listed = sorted(solution_projects(solution_path)) if solution_path.is_file() else sorted(projects)
        all_units = sorted(p for p in all_listed if p in projects and projects[p].kind == "unit")
        shard_outputs = _write_ci_shards(
            out_dir,
            solution_path,
            projects,
            unit_targets=all_units,
            analyzer_targets=all_listed,
            changed_projects=pr_changed or set(),
            # Full analyzer shards compile every project in the solution, so no separate non-unit compile job is needed.
            non_unit_targets=[],
        )
        return {
            "scope": "full",
            "solution": solution,
            "unit_solution": "",
            "build_projects": "all",
            "unit_tests": "all",
            "spa": "true",
            **shard_outputs,
        }

    if event != "pull_request":
        return fall_back(f"event {event or '(none)'} always builds the whole solution")
    files = diff_files(base, head)
    if files is None:
        return fall_back(f"cannot diff {base or '(no base)'}..{head}")
    report = select_affected(base, projects, files, transitive=True)
    changed: list[str] = report["changed_projects"]  # type: ignore[assignment]
    triggers: list[str] = report["global_triggers"]  # type: ignore[assignment]
    if triggers:
        return fall_back("build-wide file changed: " + ", ".join(triggers), pr_changed=set(changed))
    outside = [
        file
        for file in report["unmapped_files"]  # type: ignore[union-attr]
        if not is_documentation(file) and file not in STATIC_CHECK_BASELINES
    ]
    if outside:
        return fall_back(
            "path outside every project: " + ", ".join(outside[:10]) + (" ..." if len(outside) > 10 else ""),
            pr_changed=set(changed),
        )

    build: list[str] = report["build_projects"]  # type: ignore[assignment]
    unit: list[str] = report["unit_tests"]  # type: ignore[assignment]
    write_category_files(out_dir, report, solution_path)

    # On ordinary PRs, Roslyn analyzers run on changed projects (matching local `make verify-affected`),
    # while unit shards + compile-non-unit still compile every transitive dependent with compiler warnings
    # as errors. Editing an analyzer or source generator widens analysis to every affected project.
    analyzer_targets = build if any(is_analyzer_or_generator(p) for p in changed) else changed
    covered = build_closure(unit, projects) | build_closure(analyzer_targets, projects)
    # Benchmarks are deferred off ordinary PRs; full runs (main push, release, global triggers) still compile
    # and analyze every benchmark via the full analyzer shards.
    non_unit = [
        p
        for p in build
        if p not in covered and p in projects and projects[p].kind != "benchmark"
    ]
    shard_outputs = _write_ci_shards(
        out_dir,
        solution_path,
        projects,
        unit_targets=unit,
        analyzer_targets=analyzer_targets,
        changed_projects=set(changed),
        non_unit_targets=non_unit,
    )
    print(
        f"[ci-scope] affected run: {len(changed)} changed, {len(build)} to build, "
        f"{len(unit)} unit-test project(s), {len(analyzer_targets)} analyzed, {len(non_unit)} non-unit compile",
        file=sys.stderr,
    )
    return {
        "scope": "affected" if build else "empty",
        "solution": (out_dir / "build.slnf").as_posix() if build else "",
        "unit_solution": (out_dir / "unit.slnf").as_posix() if unit else "",
        "build_projects": str(len(build)),
        "unit_tests": str(len(unit)),
        "spa": "true" if builds_spa(build, projects) else "false",
        **shard_outputs,
    }


CATEGORIES = {
    "changed": "changed_projects",
    "affected": "affected_projects",
    "build": "build_projects",
    "unit": "unit_tests",
    "integration": "integration_tests",
    "integration-packages": "integration_packages",
    "integration-unit": "integration_unit_tests",
}


# Inputs every proof stage reads whatever the selection: the build-wide files and the shared build files under eng/.
# The gate's own code (Makefile, scripts/) is not hashed. Most changes to it only speed a gate up or reword its output,
# and hashing it made every such merge to main invalidate every open branch's proof. A tooling change that can turn a
# verdict bumps PROOF_GATE_VERSION in the Makefile instead, which salts every key.
INPUT_KEY_REPO_PATHS = ("eng", *sorted(GLOBAL_FILES))
SOLUTION_FILE = "headless-framework.slnx"
TEST_DISCIPLINE_BASELINE = "eng/test-discipline-baseline.txt"
# No build and no test reads these: check-layering and test-discipline do.
STATIC_CHECK_BASELINES = {"eng/namespace-baseline.txt", TEST_DISCIPLINE_BASELINE}
# Read only by check-layering, which no proof runs, or keyed per entry by digest_shared_inputs, so another branch's
# entry in them leaves this proof valid. eng/expected-packages.txt stays in the key: a unit test compares the messaging
# rows of that manifest with a project file, so its pass depends on the manifest.
INPUT_KEY_EXCLUDED_FILES = STATIC_CHECK_BASELINES


def build_closure(starts: list[str], projects: dict[str, Project]) -> set[str]:
    """Every project in STARTS plus its ProjectReference closure."""
    pending = [item for item in starts if item in projects]
    closure: set[str] = set()
    while pending:
        key = pending.pop()
        if key not in closure:
            closure.add(key)
            pending.extend(projects[key].references)
    return closure


def closure_input_paths(closure: set[str], projects: dict[str, Project]) -> set[str]:
    """The repository paths a build of CLOSURE reads: each project's directory, its linked and shared inputs, the
    scoped build files above it, and the repository-wide inputs."""
    paths = set(INPUT_KEY_REPO_PATHS)
    for key in closure:
        project = projects[key]
        paths.add(project.directory.as_posix())
        paths.update(project.linked_inputs)
        paths.update(project.shared_inputs)
        for parent in project.directory.parents:
            paths.update((parent / name).as_posix() for name in SCOPED_BUILD_FILES)
    return paths


def closure_input_patterns(closure: set[str], projects: dict[str, Project]) -> set[str]:
    """The wildcard items and scans of CLOSURE, whose files its build or tests read beside closure_input_paths."""
    return {pattern for key in closure for pattern in projects[key].linked_patterns | projects[key].scanned_patterns}


def input_blobs(paths: set[str], patterns: set[str]) -> dict[str, str]:
    """file_blobs for a key: drops the files digest_shared_inputs hashes per entry, and every central package file,
    which digest_shared_inputs hashes narrowed to the packages the closure resolves."""
    return {
        file: blob
        for file, blob in file_blobs(paths, patterns).items()
        if file not in INPUT_KEY_EXCLUDED_FILES and PurePosixPath(file).name != "Directory.Packages.props"
    }


@functools.cache
def _solution_entries() -> frozenset[str]:
    return frozenset(solution_projects(REPO_ROOT / SOLUTION_FILE)) if (REPO_ROOT / SOLUTION_FILE).is_file() else frozenset()


@functools.cache
def _baseline_entries() -> tuple[str, ...]:
    path = REPO_ROOT / TEST_DISCIPLINE_BASELINE
    if not path.is_file():
        return ()
    return tuple(line for line in path.read_text(encoding="utf-8").splitlines() if line.strip() and not line.startswith("#"))


@functools.cache
def _central_packages(file: str) -> tuple[str, str, dict[str, list[tuple[tuple[str, ...], str]]] | None]:
    """A central package file's content hash, everything but its plain version entries, and its version map; the last
    two are empty and None when the file does not parse, so the caller keys on the whole file."""
    raw = (REPO_ROOT / file).read_bytes()
    parsed = _canonical_props(raw.decode("utf-8", errors="replace"))
    if parsed is None:
        return hashlib.sha256(raw).hexdigest(), "", None
    return hashlib.sha256(raw).hexdigest(), json.dumps(parsed[0]), parsed[1]


def digest_shared_inputs(digest: "hashlib._Hash", closure: set[str], projects: dict[str, Project]) -> None:
    """Hash the parts of the repository-wide files that reach CLOSURE.

    The solution counts only for its entries of closure projects: a project added elsewhere builds nothing here. The
    test-discipline baseline counts only for files under a closure project. A central package file counts whole for
    everything but its plain <PackageVersion> entries, and for those only the packages a closure project's lock file
    resolves; a closure project under it without a lock file keeps the whole file, because nothing says what it uses.
    A version bump another branch needs therefore leaves this proof valid, as it already leaves `affected` alone.
    """
    entries = _solution_entries()
    for key in sorted(closure):
        if key in entries:
            digest.update(f"solution\0{key}\n".encode())
    directories = tuple(f"{projects[key].directory.as_posix()}/" for key in closure)
    for line in _baseline_entries():
        path = line.split(" ", 2)[-1]
        if path.startswith(directories):
            digest.update(f"baseline\0{line}\n".encode())
    props = sorted(
        {
            (parent / "Directory.Packages.props").as_posix()
            for key in closure
            for parent in projects[key].directory.parents
            if (REPO_ROOT / parent / "Directory.Packages.props").is_file()
        }
    )
    for file in props:
        whole, rest, versions = _central_packages(file)
        scope = PurePosixPath(file).parent
        resolved: set[str] | None = set()
        for key in closure:
            if scope == PurePosixPath(".") or scope in projects[key].path.parents:
                packages = resolved_packages(projects[key])
                if packages is None:
                    resolved = None
                    break
                resolved.update(packages)
        if versions is None or resolved is None:
            digest.update(f"props\0{file}\0{whole}\n".encode())
            continue
        narrowed = {package: versions[package] for package in sorted(resolved & versions.keys())}
        digest.update(f"props\0{file}\0{rest}\0{json.dumps(narrowed, sort_keys=True)}\n".encode())


def file_blobs(paths: set[str], patterns: set[str] | None = None) -> dict[str, str]:
    """Map every tracked or untracked-but-not-ignored file under PATHS, or matching one of PATTERNS, to its content
    hash, or to "deleted" for a tracked file missing from the worktree: its absence is part of what a proof proved."""
    specs = [*(f":(literal){path}" for path in paths), *(f":(glob){pattern}" for pattern in patterns or ())]
    files = sorted(set(git_lines("ls-files", "--cached", "--others", "--exclude-standard", "--", *specs)))
    present = [file for file in files if (REPO_ROOT / file).is_file()]
    blobs = (
        subprocess.run(
            ["git", "hash-object", "--stdin-paths"],
            cwd=REPO_ROOT,
            input="".join(f"{file}\n" for file in present),
            check=True,
            capture_output=True,
            text=True,
        ).stdout.split()
        if present
        else []
    )
    result = dict.fromkeys(files, "deleted")
    result.update(zip(present, blobs, strict=True))
    return result


def digest_files(digest: "hashlib._Hash", blobs: dict[str, str]) -> None:
    for file in sorted(blobs):
        digest.update(f"{file}\0{blobs[file]}\n".encode())


def is_test_setting(name: str) -> bool:
    """Whether an environment variable configures what the test fixtures run.

    Fixtures read HEADLESS_* variables (the SQL Server image, container sharing, the Service Bus connection string and
    emulator EULA, conformance drills) and *_SEED oracle seeds. A run with the Service Bus string unset skips those
    tests and still passes, so a key without the setting would let it stand in for a run that executes them. Names
    ending in _DIR or _REPORT only say where a run writes its output, and would defeat every reuse.
    """
    return (name.startswith("HEADLESS_") or name.endswith("_SEED")) and not name.endswith(("_DIR", "_REPORT"))


def digest_test_settings(digest: "hashlib._Hash") -> None:
    # Values are hashed here, never passed on a command line or printed: one of them is a connection string.
    for name in sorted(filter(is_test_setting, os.environ)):
        digest.update(f"env\0{name}\0{os.environ[name]}\n".encode())


LOCK_INPUTS = ("*.csproj", "*.props", "*.targets", "*packages.lock.json", "global.json", "*[nN]u[gG]et.[cC]onfig")


def input_key(out_dir: Path, projects: dict[str, Project], salt: str, lock_files: bool = False) -> str:
    """Hash what a proof of the selection in OUT_DIR depends on, so an equal key proves the same thing.

    The key covers the content of every file in the build closure (each selected project, its ProjectReference
    closure, and the files they link), the scoped build files above them, the repository-wide inputs, the branch's
    patch against the merge base (the changed-line coverage gate reads it), and the selection itself. A rebase onto a
    main that touched none of those, or an amend that changed only the message, yields the same key. LOCK_FILES adds
    every project and lock file of the repository when the branch changes one, because the lock check restores them all.
    """
    affected = json.loads((out_dir / "affected.json").read_text(encoding="utf-8"))
    starts = [
        item
        for category in ("build_projects", "unit_tests", "integration_tests", "integration_unit_tests")
        for item in affected.get(category, [])
    ]
    closure = build_closure(starts, projects)
    blobs = input_blobs(closure_input_paths(closure, projects), closure_input_patterns(closure, projects))
    digest = hashlib.sha256()
    digest.update(salt.encode())
    selection = {key: value for key, value in affected.items() if key != "base"}
    digest.update(json.dumps(selection, sort_keys=True).encode())
    digest_files(digest, blobs)
    digest_shared_inputs(digest, closure, projects)
    digest_test_settings(digest)
    merge_base = git_lines("merge-base", affected["base"], "HEAD")[0]
    patch = subprocess.run(
        ["git", "diff", "--no-color", "--no-ext-diff", "-U0", merge_base],
        cwd=REPO_ROOT,
        check=True,
        capture_output=True,
    ).stdout
    digest.update(patch)
    if lock_files:
        untracked = git_lines("ls-files", "--others", "--exclude-standard", "--", *LOCK_INPUTS)
        if untracked or git_lines("diff", "--name-only", merge_base, "--", *LOCK_INPUTS):
            digest_files(digest, file_blobs({*untracked, *git_lines("ls-files", "--", *LOCK_INPUTS)}))
    return digest.hexdigest()


TESTCONTAINERS_PROJECT = "Headless.Testing.Testcontainers"
TESTCONTAINERS_USE = re.compile(r"^\s*using\s+(?:DotNet\.)?Testcontainers\b", re.MULTILINE)


def docker_projects(out_dir: Path, projects: dict[str, Project]) -> list[str]:
    """The selected integration-test projects that start a container, so need a reachable Docker daemon.

    A project needs Docker when its ProjectReference closure includes the shared Testcontainers fixtures, or when a
    project in that closure uses a Testcontainers type itself (the SSH and Service Bus emulator fixtures do). SQLite,
    in-memory, file-system and remote-service suites need none, and a change that selects only them runs without
    Docker.
    """
    selected = [line for line in (out_dir / "integration.txt").read_text(encoding="utf-8").split() if line in projects]
    needing: list[str] = []
    for project in selected:
        closure = build_closure([project], projects)
        if any(projects[key].name == TESTCONTAINERS_PROJECT for key in closure) or any(
            TESTCONTAINERS_USE.search(source.read_text(encoding="utf-8", errors="replace"))
            for key in closure
            if projects[key].kind != "src"
            for source in (REPO_ROOT / projects[key].directory).rglob("*.cs")
            if not {"bin", "obj"} & set(source.relative_to(REPO_ROOT / projects[key].directory).parts)
        ):
            needing.append(project)
    return needing


# Every test module a gate may run: verify-affected runs unit_tests, test-affected-integration the integration lists.
MODULE_KEY_CATEGORIES = ("unit_tests", "integration_tests", "integration_unit_tests")


def module_keys(out_dir: Path, projects: dict[str, Project], salt: str) -> dict[str, str]:
    """Hash, per selected test module, the inputs its own pass or fail depends on.

    Unlike input_key, a module key leaves out the branch's patch and the rest of the selection: a module compiles and
    runs only its ProjectReference closure, so a review fix in another package leaves its key, and an earlier pass of
    it, valid. The changed-line coverage gate, which does read the patch, is computed fresh on every run.
    """
    affected = json.loads((out_dir / "affected.json").read_text(encoding="utf-8"))
    modules = sorted({m for c in MODULE_KEY_CATEGORIES for m in affected.get(c, []) if m in projects})
    closures = {module: build_closure([module], projects) for module in modules}
    paths_by_module = {module: closure_input_paths(closures[module], projects) for module in modules}
    patterns_by_module = {module: closure_input_patterns(closures[module], projects) for module in modules}
    blobs = input_blobs(set().union(*paths_by_module.values()), set().union(*patterns_by_module.values())) if modules else {}
    keys: dict[str, str] = {}
    for module, paths in paths_by_module.items():
        owned = {
            file: blob
            for file, blob in blobs.items()
            if file in paths
            or any(parent.as_posix() in paths for parent in PurePosixPath(file).parents)
            or matches_any(file, patterns_by_module[module])
        }
        digest = hashlib.sha256()
        digest.update(f"{salt}\0{module}\n".encode())
        digest_files(digest, owned)
        digest_shared_inputs(digest, closures[module], projects)
        digest_test_settings(digest)
        keys[module] = digest.hexdigest()
    return keys


RUNNABLE_TEST_SUFFIXES = (".Tests.Unit", ".Tests.Integration", ".Tests.Chaos")
MAX_CANDIDATES = 15


def _fail_lookup(message: str, candidates: list[str]) -> int:
    print(f"ERROR: {message}", file=sys.stderr)
    for candidate in candidates[:MAX_CANDIDATES]:
        print(f"         {candidate}", file=sys.stderr)
    if len(candidates) > MAX_CANDIDATES:
        print(f"         ... and {len(candidates) - MAX_CANDIDATES} more", file=sys.stderr)
    return 2


def find_project_by_name(name: str) -> int:
    """Print the .csproj a bare project name or project folder means; exit 2 with the closest names when none does."""
    stem = PurePosixPath(name.rstrip("/")).name.removesuffix(".csproj")
    paths = [
        path
        for path in git_lines("ls-files", "--cached", "--others", "--exclude-standard", "--", "*.csproj")
        if (REPO_ROOT / path).is_file()
    ]
    by_stem: dict[str, list[str]] = {}
    for path in paths:
        by_stem.setdefault(PurePosixPath(path).stem.lower(), []).append(path)
    matches = by_stem.get(stem.lower()) or by_stem.get(f"headless.{stem}".lower()) or []
    if len(matches) == 1:
        print(matches[0])
        return 0
    if matches:
        return _fail_lookup(f"'{name}' names {len(matches)} projects; pass one path:", matches)
    # A short name is compared with its Headless. prefix, as the exact match above is.
    full = stem.lower() if stem.lower().startswith("headless.") else f"headless.{stem.lower()}"
    close = difflib.get_close_matches(full, by_stem, n=5, cutoff=0.6)
    return _fail_lookup(f"no project is named '{name}'." + (" Close names:" if close else ""), [by_stem[key][0] for key in close])


# A type or method declared at the start of a line, so a comment or a string that says "class X" is no match. `file` and
# `private` declarations are left out: a test runner never sees them.
TYPE_DECLARATION = re.compile(
    r"^\s*(?:\[[^\]]*\]\s*)?(?:(?:public|internal|protected|sealed|abstract|static|partial|unsafe|new)\s+)*(?:class|record(?:\s+class)?)\s+(\w+)",
    re.MULTILINE,
)
METHOD_DECLARATION = re.compile(
    r"^\s*(?:\[[^\]]*\]\s*)*(?:(?:public|internal|protected|static|virtual|override|sealed|abstract|async|unsafe|new)\s+)*"
    r"(?:void|Task|ValueTask)\s+(\w+)\s*(?:<[^>]*>)?\("
)
NAMESPACE_DECLARATION = re.compile(r"^\s*namespace\s+([\w.]+)", re.MULTILINE)


def _grep_tests(expression: str) -> list[tuple[str, str]]:
    result = subprocess.run(
        ["git", "grep", "--untracked", "-HE", "--full-name", "--null", "-e", expression, "--", "tests/*.cs"],
        cwd=REPO_ROOT,
        capture_output=True,
        text=True,
        check=False,
    )
    if result.returncode > 1:
        raise SystemExit(f"git grep failed: {result.stderr.strip()}")
    return [(file, text) for file, _, text in (line.partition("\0") for line in result.stdout.splitlines())]


def _files_declaring(kind: str, pattern: str) -> set[str]:
    """The test sources that declare what PATTERN names, its namespace and class qualifiers included."""
    if kind == "namespace":
        matches = ((file, NAMESPACE_DECLARATION.search(text)) for file, text in _grep_tests(r"^[[:space:]]*namespace[[:space:]]"))
        return {file for file, match in matches if match and fnmatch.fnmatchcase(match.group(1), pattern)}
    # Runners write a nested class as Outer+Inner and a generic one as Name`1; the source declares only Inner and Name.
    pattern = re.sub(r"`\d+", "", pattern).replace("+", ".")
    qualifier, _, name = pattern.rpartition(".")
    literal = max(re.split(r"[*?]", name), key=len)
    if not literal:
        if not re.search(r"\w", qualifier):
            return set()
        if kind == "method":
            return _files_declaring("class", qualifier)
        # `Name.*` is every class of a namespace; `Outer+*` is every class nested in one.
        found = _files_declaring("namespace", qualifier) | _files_declaring("namespace", f"{qualifier}.*")
        return found or _files_declaring("class", qualifier)
    declaration, keyword = (TYPE_DECLARATION, "class|record") if kind == "class" else (METHOD_DECLARATION, "void|Task")
    files: set[str] = set()
    for file, text in _grep_tests(rf"({keyword})[[:space:]]+[[:alnum:]_]*{literal}"):
        match = declaration.search(text)
        if not match or not fnmatch.fnmatchcase(match.group(1), name):
            continue
        if re.search(r"\w", qualifier):
            source = (REPO_ROOT / file).read_text(encoding="utf-8", errors="replace")
            namespaces = NAMESPACE_DECLARATION.findall(source) or [""]
            types = TYPE_DECLARATION.findall(source)
            owners = [*types, *(f"{outer}.{inner}" for outer in types for inner in types if outer != inner)]
            if kind == "class":
                owners.append("")
            scopes = [f".{namespace}.{owner}".rstrip(".") for namespace in namespaces for owner in owners]
            if not any(fnmatch.fnmatchcase(scope, f"*.{qualifier}") for scope in scopes):
                continue
        files.add(file)
    return files


def _test_projects_of(files: set[str]) -> tuple[list[str], list[str]]:
    """The runnable test projects that hold FILES, and the shared ones."""
    folders = {PurePosixPath(file).parts[1] for file in files}
    projects = sorted(f"tests/{name}/{name}.csproj" for name in folders if (REPO_ROOT / f"tests/{name}/{name}.csproj").is_file())
    runnable = [path for path in projects if PurePosixPath(path).stem.endswith(RUNNABLE_TEST_SUFFIXES)]
    return runnable, [path for path in projects if path not in runnable]


def find_test_project(kind: str, pattern: str) -> int:
    """Print the one test project whose tests PATTERN selects; exit 2 naming the candidates when it is not one."""
    unknown = f"cannot tell the test project from {kind} filter '{pattern}'; add TEST_PROJECT=<name>."
    assembly = "*"
    if kind == "query":
        # /<assembly>/<namespace>/<class>/<method>[<property>=<value>]. A query that combines segments with |, &, or !,
        # or spans them with **, can select several projects, so it needs the project named.
        path = re.sub(r"\[[^\]]*\]", "", pattern)
        if re.search(r"[^\w./*?+`]|\*\*", path):
            return _fail_lookup(unknown, [])
        assembly, namespace, type_name, method = [segment or "*" for segment in [*path.strip("/").split("/"), "", "", "", ""][:4]]
        wanted = [(k, v) for k, v in (("namespace", namespace), ("class", type_name), ("method", method)) if re.search(r"\w", v)]
        if re.fullmatch(r"[\w.]+", assembly):
            project = f"tests/{assembly}/{assembly}.csproj"
            if not assembly.endswith(RUNNABLE_TEST_SUFFIXES) or not (REPO_ROOT / project).is_file():
                return _fail_lookup(f"'{assembly}' in the query names no runnable test project.", [])
            print(project)
            return 0
        if not wanted:
            return _fail_lookup(unknown, [])
        # A class can inherit the method from shared test code, so the method narrows only a query without a class.
        if any(k == "class" for k, _ in wanted):
            wanted = [(k, v) for k, v in wanted if k != "method"]
        files = set.intersection(*(_files_declaring(k, v) for k, v in wanted))
    elif kind == "trait" or not re.search(r"\w", pattern) or re.search(r"[^\w.*?+`]", pattern):
        return _fail_lookup(unknown, [])
    else:
        files = _files_declaring(kind, pattern)
    runnable, shared = _test_projects_of({file for file in files if fnmatch.fnmatchcase(PurePosixPath(file).parts[1], assembly)})
    if len(runnable) == 1:
        print(f"[test] {kind} '{pattern}' is in {PurePosixPath(runnable[0]).stem}", file=sys.stderr)
        print(runnable[0])
        return 0
    if runnable:
        names = [f"TEST_PROJECT={PurePosixPath(path).stem}" for path in runnable]
        return _fail_lookup(f"{kind} filter '{pattern}' matches tests in {len(runnable)} projects; add one of:", names)
    if shared:
        names = [PurePosixPath(path).stem for path in shared]
        return _fail_lookup(f"{kind} '{pattern}' is declared only in shared test code; add TEST_PROJECT=<a project that runs it>:", names)
    return _fail_lookup(f"no test {kind} under tests/ matches '{pattern}'; check the name, or add TEST_PROJECT=<name>.", [])


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)

    docker_parser = commands.add_parser(
        "docker-projects", help="print the selected integration-test projects in DIR that start a container"
    )
    docker_parser.add_argument("--dir", required=True, type=Path, help="a directory `affected --out-dir` wrote")

    key_parser = commands.add_parser(
        "input-key", help="print a hash of every input a proof of the selection in DIR depends on"
    )
    key_parser.add_argument("--dir", required=True, type=Path, help="a directory `affected --out-dir` wrote")
    key_parser.add_argument("--salt", default="", help="settings that change what the proof checks, such as the gate and its options")
    key_parser.add_argument(
        "--lock-files", action="store_true", help="the proof checks the lock files: hash every one when the branch changes a project or lock file"
    )

    module_keys_parser = commands.add_parser(
        "module-keys",
        help="write DIR/module-keys.json: per integration and integration-unit test module, a hash of the inputs its own result depends on",
    )
    module_keys_parser.add_argument("--dir", required=True, type=Path, help="a directory `affected --out-dir` wrote")
    module_keys_parser.add_argument("--salt", default="", help="settings that change what a module run checks")

    affected = commands.add_parser("affected", help="list projects affected by changes since BASE")
    affected.add_argument("--base", required=True, help="git ref to diff against (merge-base with HEAD)")
    affected.add_argument(
        "--files-from",
        metavar="FILE",
        help="read changed paths from FILE ('-' for stdin) instead of diffing against BASE",
    )
    affected.add_argument(
        "--slnf",
        metavar="PATH",
        help="also write a solution filter for the --list category (not json) to PATH",
    )
    affected.add_argument("--solution", default="headless-framework.slnx", help="solution the filter points at")
    affected.add_argument(
        "--out-dir",
        metavar="DIR",
        help="write affected.json plus <category>.txt and <category>.slnf for build, changed, unit and integration to DIR",
    )
    affected.add_argument(
        "--list",
        choices=("json", "changed", "affected", "build", "unit", "integration"),
        default="json",
        help="print one category as newline-separated paths instead of the JSON report",
    )
    affected.add_argument(
        "--transitive",
        action="store_true",
        help="select every transitive dependent of a changed project, not only its direct dependents",
    )
    affected.add_argument(
        "--direct-suites",
        action="store_true",
        help="for a coverage-only run: keep the integration suites that reference an edited package with an integration "
        "project directly, and build only the suites that run",
    )

    scope = commands.add_parser("ci-scope", help="choose the CI build and test scope; prints key=value lines")
    scope.add_argument("--event", default="", help="GitHub event name; only pull_request narrows the scope")
    scope.add_argument("--base", default="", help="base commit of the change; empty or all zeros runs everything")
    scope.add_argument("--head", default="HEAD", help="head commit of the change")
    scope.add_argument("--out-dir", required=True, metavar="DIR", help="where the solution filters and project lists go")
    scope.add_argument("--solution", default="headless-framework.slnx", help="solution the filters point at")

    commands.add_parser("layering", help="check package dependency direction and public namespace names under src/")

    find = commands.add_parser("find-project", help="print the project a name or a test filter means; exit 2 when it is not exactly one")
    find_by = find.add_mutually_exclusive_group(required=True)
    find_by.add_argument("--name", help="a project name, with or without the Headless. prefix, or its folder")
    for kind in ("class", "method", "namespace", "query", "trait"):
        find_by.add_argument(f"--{kind}", dest=f"test_{kind}", metavar="PATTERN", help=f"an MTP --filter-{kind} pattern")

    solution_filter = commands.add_parser(
        "solution-filter",
        help="write a solution filter of solution projects filtered by prefix or suffix",
    )
    solution_filter.add_argument("--out", required=True, metavar="PATH", help="where to write the .slnf")
    solution_filter.add_argument(
        "--include-prefix",
        action="append",
        default=[],
        metavar="PREFIX",
        help="keep only projects starting with PREFIX; repeatable",
    )
    solution_filter.add_argument(
        "--exclude-suffix", action="append", default=[], metavar="SUFFIX", help="leave out projects named *SUFFIX; repeatable"
    )
    solution_filter.add_argument("--project", action="append", default=[], metavar="PATH", help="keep only this project; repeatable")
    solution_filter.add_argument("--solution", default="headless-framework.slnx", help="solution the filter points at")

    pack_batches = commands.add_parser(
        "pack-batches",
        help="write round-robin single-node MSBuild pack traversal batches for src/*/*.csproj",
    )
    pack_batches.add_argument("--batches", type=int, required=True, help="number of batch .proj files to generate")
    pack_batches.add_argument("--out-dir", required=True, metavar="DIR", help="directory where batch-*.proj files are written")

    args = parser.parse_args()

    if args.command == "find-project":
        if args.name is not None:
            return find_project_by_name(args.name)
        for kind in ("class", "method", "namespace", "query", "trait"):
            pattern = getattr(args, f"test_{kind}")
            if pattern is not None:
                return find_test_project(kind, pattern)

    if args.command == "solution-filter":
        solution = REPO_ROOT / args.solution
        include_prefixes = tuple(args.include_prefix)
        exclude_suffixes = tuple(args.exclude_suffix)
        # An absent project would leave an empty or smaller filter, and a run over it would pass without its tests.
        absent = sorted(set(args.project) - set(solution_projects(solution)))
        if absent:
            raise SystemExit(f"not in {args.solution}: {', '.join(absent)}")
        kept = sorted(
            project
            for project in solution_projects(solution)
            if (not include_prefixes or project.startswith(include_prefixes))
            and (not args.project or project in args.project)
            and not PurePosixPath(project).stem.endswith(exclude_suffixes)
        )
        write_solution_filter(Path(args.out), solution, kept)
        return 0

    if args.command == "pack-batches":
        if args.batches < 1:
            raise SystemExit("--batches must be at least 1")
        out_dir = Path(args.out_dir)
        out_dir.mkdir(parents=True, exist_ok=True)
        src_projects = sorted((REPO_ROOT / "src").glob("*/*.csproj"))
        bucket_count = min(args.batches, max(1, len(src_projects)))
        buckets: list[list[Path]] = [[] for _ in range(bucket_count)]
        for index, project in enumerate(src_projects):
            buckets[index % bucket_count].append(project)
        for index, bucket in enumerate(buckets, start=1):
            if not bucket:
                continue
            lines = ["<Project>", "  <ItemGroup>"]
            for project in bucket:
                escaped = (
                    str(project.resolve())
                    .replace("&", "&amp;")
                    .replace("<", "&lt;")
                    .replace(">", "&gt;")
                    .replace('"', "&quot;")
                )
                lines.append(f'    <PackProject Include="{escaped}" />')
            lines.extend(
                [
                    "  </ItemGroup>",
                    '  <Target Name="Pack">',
                    '    <MSBuild Projects="@(PackProject)" Targets="Pack" BuildInParallel="false" />',
                    "  </Target>",
                    "</Project>",
                ]
            )
            (out_dir / f"batch-{index:02d}.proj").write_text("\n".join(lines) + "\n", encoding="utf-8")
        return 0

    projects = load_graph()

    if args.command == "docker-projects":
        for project in docker_projects(args.dir, projects):
            print(project)
        return 0

    if args.command == "input-key":
        print(input_key(args.dir, projects, args.salt, args.lock_files))
        return 0

    if args.command == "module-keys":
        keys = module_keys(args.dir, projects, args.salt)
        (args.dir / "module-keys.json").write_text(json.dumps(keys, indent=2, sort_keys=True) + "\n", encoding="utf-8")
        return 0

    if args.command == "layering":
        violations = layering_violations(projects) + namespace_violations() + folder_violations()
        for violation in violations:
            print(violation)
        print(f"[layering] {len(violations)} violation(s) across {sum(p.kind == 'src' for p in projects.values())} src projects", file=sys.stderr)
        return 3 if violations else 0

    if args.command == "ci-scope":
        out_dir = Path(args.out_dir)
        if out_dir.exists():
            shutil.rmtree(out_dir)
        for key, value in ci_scope(args.event, args.base, args.head, out_dir, args.solution, projects).items():
            print(f"{key}={value}")
        return 0

    files = None
    if args.files_from:
        stream = sys.stdin if args.files_from == "-" else open(args.files_from, encoding="utf-8")
        with stream:
            files = sorted({line.strip() for line in stream if line.strip()})
    # Local gates narrow a version-only central package change to the projects that resolve those packages; CI's
    # ci-scope keeps the full run for any build-wide file.
    report = select_affected(
        args.base,
        projects,
        files,
        transitive=args.transitive,
        narrow_package_versions=True,
        direct_suites=args.direct_suites,
    )
    if args.out_dir:
        write_category_files(Path(args.out_dir), report, REPO_ROOT / args.solution)
        print(
            f"[affected] vs {args.base}: {len(report['changed_projects'])} changed, "  # type: ignore[arg-type]
            f"{len(report['build_projects'])} to build, {len(report['unit_tests'])} unit-test and "  # type: ignore[arg-type]
            f"{len(report['integration_tests'])} integration-test project(s)",  # type: ignore[arg-type]
            file=sys.stderr,
        )
        for label, key in (("build-wide file changed", "global_triggers"), ("not in any project", "unmapped_files")):
            for item in report[key]:  # type: ignore[union-attr]
                print(f"[affected]   {label}: {item}", file=sys.stderr)
        for file, packages in report["package_version_changes"].items():  # type: ignore[union-attr]
            print(f"[affected]   package versions changed in {file}, selected by lock file: {', '.join(packages)}", file=sys.stderr)
        return 0
    if args.list == "json":
        try:
            sys.stdout.write(json.dumps(report, indent=2) + "\n")
            sys.stdout.flush()
        except BrokenPipeError:
            pass
    else:
        items = report[CATEGORIES[args.list]]  # type: ignore[assignment]
        for item in items:
            print(item)
        if args.slnf:
            missing = write_solution_filter(Path(args.slnf), REPO_ROOT / args.solution, items)
            for project in missing:
                print(f"[affected] not in {args.solution}, skipped from the filter: {project}", file=sys.stderr)
    return 0


if __name__ == "__main__":
    sys.exit(main())
