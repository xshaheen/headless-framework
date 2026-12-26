#!/usr/bin/env python3
# Copyright (c) Mahmoud Shaheen. All rights reserved.
"""Check that agents receive every contributor rule and that every documentation link resolves.

Codex joins the AGENTS.md files from the repository root down to the working directory, loads the first 32 KiB, and
drops the rest without a warning, so an oversized file loses its last rules and nobody notices. A broken link or a
renamed heading hides the detail those files route to in the same silent way.

Rules:
  size     The root AGENTS.md stays within ROOT_LIMIT, which leaves room for a nested file, and the root plus every
           AGENTS.md on the path to a nested one stays within CHAIN_LIMIT.
  link     A relative link, or a GitHub link to this repository's main branch, names a file or folder Git knows (so an
           ignored file or a wrong letter case fails here as it would on GitHub), and its #anchor names a heading.
  packed   A relative link from docs/llms/ stays inside it, because that folder ships alone in Headless.Docs.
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
from functools import cache
from pathlib import Path
from urllib.parse import unquote

ROOT_LIMIT = 25_600
CHAIN_LIMIT = 32_768
SECTIONS_FILE = "docs/contributing/build-and-test.md"
PACKED_DOCS = "docs/llms/"

FENCE = re.compile(r"^\s*(?:>\s*)*(?:[-*+]\s+|\d+[.)]\s+)?(`{3,}|~{3,})(.*)$")
INLINE_CODE = re.compile(r"(?<!`)(`+)(?!`)(.+?)(?<!`)\1(?!`)")
INLINE_LINK = re.compile(r"\]\(\s*(?:<([^>]*)>|([^\s()]*(?:\([^\s()]*\)[^\s()]*)*))(?:\s+[\"'(][^)]*)?\s*\)")
REFERENCE_LINK = re.compile(r"^ {0,3}\[[^\]^][^\]]*\]:\s*(?:<([^>]*)>|(\S+))")
HEADING = re.compile(r"^ {0,3}#{1,6}\s+(.*?)(?:\s+#+)?\s*$")
HTML_ANCHOR = re.compile(r"<\w+[^>]*\s(?:id|name)=[\"']([^\"']+)[\"']")
OWN_URL = re.compile(r"^https://github\.com/xshaheen/headless-framework/(?:blob|tree)/main/(.*)$")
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


def main() -> int:
    root = Path(__file__).resolve().parent.parent
    files = git_files(root)
    findings = check_size(root, files) + check_links(root, files)
    for finding in findings:
        print(finding, file=sys.stderr)
    if findings:
        print(f"[check-docs] {len(findings)} finding(s)", file=sys.stderr)
        return 3
    print(f"[check-docs] {sum(p.endswith('.md') for p in files)} Markdown files hold")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
