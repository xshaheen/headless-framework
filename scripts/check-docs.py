#!/usr/bin/env python3
# Copyright (c) Mahmoud Shaheen. All rights reserved.
"""Check that agents receive every contributor rule, and that every documentation link and copied snippet is current.

Codex joins the AGENTS.md files from the repository root down to the working directory, loads the first 32 KiB, and
drops the rest without a warning, so an oversized file loses its last rules and nobody notices. A broken link or a
renamed heading hides the detail those files route to in the same silent way.

Rules:
  size     The root AGENTS.md stays within ROOT_LIMIT, which leaves room for a nested file, and the root plus every
           AGENTS.md on the path to a nested one stays within CHAIN_LIMIT.
  link     A relative link, or a GitHub link to this repository's main branch, names a file or folder Git knows (so an
           ignored file or a wrong letter case fails here as it would on GitHub), and its #anchor names a heading.
  packed   A relative link from docs/llms/ stays inside it, because that folder ships alone in Headless.Docs.
  snippet  A code block under <!-- snippet: <file>#<region> --> equals that #region of the file, or the whole file when no
           region is named. A block under <!-- packages: <project file> --> holds the packages the project references,
           one name on each line. In the feature card every block but a shell command carries one of the two marks, so
           none goes stale.
  card     The feature card stays within CARD_LIMIT.
  section  A quoted section name in a table of the root AGENTS.md is a heading of docs/contributing/build-and-test.md.

It reads every Markdown file that is tracked, or untracked and not ignored. Code blocks and inline code are skipped.

Exit codes: 0 holds; 3 a rule is broken; 1 git failed.
Standard library only.
"""

from __future__ import annotations

import posixpath
import re
import subprocess
import sys
import textwrap
from functools import cache
from pathlib import Path
from urllib.parse import unquote

ROOT_LIMIT = 25_600
CHAIN_LIMIT = 32_768
SECTIONS_FILE = "docs/contributing/build-and-test.md"
PACKED_DOCS = "docs/llms/"
CARD = "docs/llms/card.md"
# 15,000 tokens. Tokenizers differ, and code and English take more than three bytes a token in each of them, so the size
# divided by three is an upper bound that needs no tokenizer here.
CARD_LIMIT = 45_000

FENCE = re.compile(r"^\s*(?:>\s*)*(?:[-*+]\s+|\d+[.)]\s+)?(`{3,}|~{3,})(.*)$")
INLINE_CODE = re.compile(r"(?<!`)(`+)(?!`)(.+?)(?<!`)\1(?!`)")
INLINE_LINK = re.compile(r"\]\(\s*(?:<([^>]*)>|([^\s()]*(?:\([^\s()]*\)[^\s()]*)*))(?:\s+[\"'(][^)]*)?\s*\)")
REFERENCE_LINK = re.compile(r"^ {0,3}\[[^\]^][^\]]*\]:\s*(?:<([^>]*)>|(\S+))")
HEADING = re.compile(r"^ {0,3}#{1,6}\s+(.*?)(?:\s+#+)?\s*$")
HTML_ANCHOR = re.compile(r"<\w+[^>]*\s(?:id|name)=[\"']([^\"']+)[\"']")
OWN_URL = re.compile(r"^https://github\.com/xshaheen/headless-framework/(?:blob|tree)/main/(.*)$")
MARK = re.compile(r"^<!-- (snippet|packages): ([^\s#]+)(?:#(\S+))? -->$")
UNMARKED_LANGUAGE = "bash"
SCHEME = re.compile(r"^(?:[a-zA-Z][a-zA-Z0-9+.-]*:|//)")


def git_files(root: Path) -> set[str]:
    """Return the files Git tracks or would track, without the ones deleted from the working tree."""
    result = subprocess.run(
        ["git", "-C", str(root), "ls-files", "-z", "--cached", "--others", "--exclude-standard"],
        capture_output=True,
        text=True,
    )
    if result.returncode != 0:
        print(f"[check-docs] git ls-files failed: {result.stderr.strip()}", file=sys.stderr)
        raise SystemExit(1)
    return {path for path in result.stdout.split("\0") if path and (root / path).is_file()}


def prose_lines(text: str) -> list[tuple[int, str]]:
    """Return the numbered lines outside fenced code blocks."""
    lines: list[tuple[int, str]] = []
    fence = ""
    for number, line in enumerate(text.splitlines(), 1):
        match = FENCE.match(line)
        if fence:
            # A block closes only on a bare fence of the same character that is at least as long.
            if match and match[1].startswith(fence) and not match[2].strip():
                fence = ""
        elif match and not (match[1][0] == "`" and "`" in match[2]):
            fence = match[1]
        else:
            lines.append((number, line))
    return lines


def code_blocks(text: str) -> list[tuple[int, str, str, str]]:
    """Return the line number, language, content, and preceding line of each fenced code block."""
    lines = text.splitlines()
    outside = {number for number, _ in prose_lines(text)}
    blocks: list[tuple[int, str, str, str]] = []
    number = 1
    while number <= len(lines):
        if number in outside:
            number += 1
            continue
        fence = FENCE.match(lines[number - 1])
        end = number + 1
        while end <= len(lines) and not (
            (close := FENCE.match(lines[end - 1])) and close[1].startswith(fence[1]) and not close[2].strip()
        ):
            end += 1
        content = "\n".join(lines[number : end - 1])
        blocks.append((number, fence[2].strip().split(" ")[0], content, lines[number - 2] if number > 1 else ""))
        number = end + 1
    return blocks


def region_of(text: str, name: str) -> str | None:
    """Return the lines between `#region <name>` and the next `#endregion`, or None when there is no such region."""
    match = re.search(rf"^[ \t]*#region {re.escape(name)}[ \t]*\n(.*?)^[ \t]*#endregion", text, re.MULTILINE | re.DOTALL)
    return textwrap.dedent(match[1]).strip("\n") if match else None


def packages_of(project: str) -> set[str]:
    """Return the packages an application installs for the references of a project file in this repository."""
    names = re.findall(r'<PackageReference\s+Include="([^"]+)"', project)
    paths = re.findall(r'<ProjectReference\s+Include="([^"]+)"', project)
    return {*names, *(posixpath.basename(p)[: -len(".csproj")] for x in paths if "/src/" in (p := x.replace("\\", "/")))}


def slug(heading: str) -> str:
    """Return the anchor GitHub gives a heading."""
    text = re.sub(r"!?\[([^\]]*)\]\([^)]*\)", r"\1", heading)
    return re.sub(r"[^\w\- ]", "", text.strip().lower()).replace(" ", "-")


def check_size(root: Path, files: set[str]) -> list[str]:
    findings: list[str] = []
    sizes = {path: (root / path).stat().st_size for path in files if posixpath.basename(path) == "AGENTS.md"}
    root_size = sizes.get("AGENTS.md", 0)
    if root_size > ROOT_LIMIT:
        findings.append(
            f"AGENTS.md: {root_size:,} bytes, over the {ROOT_LIMIT:,} limit; "
            "move detail that only some tasks need to docs/contributing/ and link it from the task table"
        )
    for path in sorted(sizes):
        folder = posixpath.dirname(path)
        chain = [p for p in sizes if (d := posixpath.dirname(p)) == "" or folder == d or folder.startswith(f"{d}/")]
        total = sum(sizes[p] for p in chain)
        if folder and total > CHAIN_LIMIT:
            findings.append(
                f"{path}: {total:,} bytes with the AGENTS.md files above it, and Codex drops everything "
                f"past {CHAIN_LIMIT:,}; shorten this file or one above it"
            )
    return findings


def check_links(root: Path, files: set[str]) -> list[str]:
    known = files | {parent.as_posix() for path in files for parent in Path(path).parents}

    @cache
    def prose(path: str) -> list[tuple[int, str]]:
        return prose_lines((root / path).read_text(encoding="utf-8"))

    @cache
    def headings(path: str) -> list[str]:
        return [match[1] for _, line in prose(path) if (match := HEADING.match(line))]

    @cache
    def anchors(path: str) -> set[str]:
        found: set[str] = set()
        for heading in headings(path):
            base = anchor = slug(heading)
            repeat = 0
            while anchor in found:
                repeat += 1
                anchor = f"{base}-{repeat}"
            found.add(anchor)
        return found.union(*(HTML_ANCHOR.findall(line) for _, line in prose(path)))

    findings: list[str] = []
    for path in sorted(p for p in files if p.endswith(".md")):
        for number, raw in prose(path):
            line = INLINE_CODE.sub("", raw)
            for match in [*INLINE_LINK.finditer(line), *REFERENCE_LINK.finditer(line)]:
                link = match[1] or match[2] or ""
                own = OWN_URL.match(link)
                if not link or (SCHEME.match(link) and not own):
                    continue
                target, _, anchor = (own[1] if own else link).partition("#")
                target = unquote(target.partition("?")[0])
                if own or target.startswith("/"):
                    resolved = posixpath.normpath(target.strip("/") or ".")
                elif target:
                    resolved = posixpath.normpath(posixpath.join(posixpath.dirname(path), target))
                else:
                    resolved = path
                if not own and path.startswith(PACKED_DOCS) and not resolved.startswith(PACKED_DOCS):
                    findings.append(
                        f"{path}:{number}: link to {link} leaves {PACKED_DOCS}, which ships alone in Headless.Docs; "
                        "link the public GitHub URL instead"
                    )
                elif resolved not in known:
                    findings.append(f"{path}:{number}: link to {link}, but {resolved} is not in the repository")
                elif anchor and resolved.endswith(".md") and unquote(anchor) not in anchors(resolved):
                    findings.append(f"{path}:{number}: link to {link}, but {resolved} has no heading #{anchor}")

    if "AGENTS.md" in files:
        sections = set(headings(SECTIONS_FILE)) if SECTIONS_FILE in files else set()
        for number, line in prose("AGENTS.md"):
            if line.startswith("|"):
                for name in re.findall(r'"([^"]+)"', INLINE_CODE.sub("", line)):
                    if name not in sections:
                        findings.append(f'AGENTS.md:{number}: names the section "{name}", which {SECTIONS_FILE} lacks')
    return findings


def check_snippets(root: Path, files: set[str]) -> list[str]:
    findings: list[str] = []
    for path in sorted(p for p in files if p.endswith(".md")):
        text = (root / path).read_text(encoding="utf-8")
        if path != CARD and "<!-- snippet:" not in text and "<!-- packages:" not in text:
            continue
        marks = {number for number, line in prose_lines(text) if MARK.match(line)}
        for number, language, content, before in code_blocks(text):
            mark = MARK.match(before)
            if not mark:
                if path == CARD and language != UNMARKED_LANGUAGE:
                    findings.append(
                        f"{path}:{number}: this {language or 'plain'} block names no source, so nothing keeps it current; copy it "
                        "from the demo and put <!-- snippet: <file>#<region> --> on the line above"
                    )
                continue
            marks.discard(number - 1)
            kind, source, region = mark.groups()
            if source not in files:
                findings.append(f"{path}:{number}: copies {source}, which is not in the repository")
                continue
            code = (root / source).read_text(encoding="utf-8")
            if kind == "packages":
                wanted, listed = packages_of(code), set(content.split())
                changes = [f"add {x}" for x in sorted(wanted - listed)] + [f"remove {x}" for x in sorted(listed - wanted)]
                if changes:
                    findings.append(f"{path}:{number}: does not list what {source} references: {', '.join(changes)}")
                continue
            expected = region_of(code, region) if region else code.strip("\n")
            if expected is None:
                findings.append(f"{path}:{number}: copies {source}#{region}, but that file has no #region {region}")
            elif expected != content:
                findings.append(
                    f"{path}:{number}: differs from {source}{f'#{region}' if region else ''}; copy the code again"
                )
        findings.extend(f"{path}:{number}: this mark is not on the line above a code block" for number in sorted(marks))
    if CARD in files and (size := (root / CARD).stat().st_size) > CARD_LIMIT:
        findings.append(
            f"{CARD}: {size:,} bytes, over the {CARD_LIMIT:,} limit; move what only some features need to its guide and link it"
        )
    return findings


def main() -> int:
    root = Path(__file__).resolve().parent.parent
    files = git_files(root)
    findings = check_size(root, files) + check_links(root, files) + check_snippets(root, files)
    for finding in findings:
        print(finding, file=sys.stderr)
    if findings:
        print(f"[check-docs] {len(findings)} finding(s)", file=sys.stderr)
        return 3
    print(f"[check-docs] {sum(p.endswith('.md') for p in files)} Markdown files hold")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
