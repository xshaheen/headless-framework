#!/usr/bin/env python3
# Copyright (c) Mahmoud Shaheen. All rights reserved.
"""Run verification stages and collect their results into one proof bundle.

An agent's claim that a change works is only as good as the evidence attached to it. This tool
records every stage it runs (command, exit code, duration, CPU time, peak memory, full log) and then
reduces the raw outputs (compiler log, TRX files, analyzer report, Cobertura coverage) into summary.json
for machines and summary.md for the author to condense into a pull request body. Standard library only.

Commands:
  run        Run one stage command, tee its output to <dir>/<name>.log, record its result, and
             exit with the command's status.
  summarize  Write <dir>/summary.json and <dir>/summary.md from what the stages left in <dir>. With
             --coverage-gate, also hold the change to the coverage floors and fail the bundle below them.
  failed     Print the test projects whose modules failed in a bundle (the latest verify, test, or
             integration bundle by default), one per line, and name the other failed stages on stderr.
  analyzers-clean
             Exit 1 when a bundle's analyzer stage reported a visible finding in a changed project.
"""

from __future__ import annotations

import argparse
import ctypes
try:
    import fcntl
except ImportError:  # pragma: no cover - non-POSIX fallback
    fcntl = None
import gzip
import http.client
import json
import os
import re
try:
    import resource
except ImportError:  # pragma: no cover - non-POSIX fallback
    resource = None
import shutil
import socket
import struct
import subprocess
import sys
import threading
import time
import xml.etree.ElementTree as ET
from collections.abc import Iterable
from dataclasses import asdict, dataclass, field
from datetime import datetime, timezone
from pathlib import Path, PurePosixPath
from urllib.parse import quote

REPO_ROOT = Path(__file__).resolve().parents[1]
TRX_NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
# MSBuild canonical diagnostic: path(line,col): warning CODE: message [project]
DIAGNOSTIC = re.compile(
    r"^(?P<file>[^(\s][^(]*)\((?P<line>\d+)(?:,\d+)?\): (?P<severity>warning|error) (?P<id>[A-Za-z]+\d+): (?P<message>.*?)(?: \[(?P<project>[^\]]+)\])?$"
)
MAX_LISTED = 50
# The summary names the slowest modules from here up, so a suite worth splitting or speeding up is visible in every proof.
SLOW_MODULE_SECONDS = 10


@dataclass
class Stage:
    name: str
    command: list[str]
    exit_code: int
    seconds: float
    log: str
    # A skipped stage records exit_code -1 and why it did not run, e.g. tests after a failed build.
    note: str = ""


@dataclass
class TestModule:
    module: str
    passed: int = 0
    failed: int = 0
    skipped: int = 0
    failures: list[dict[str, str]] = field(default_factory=list)
    # Wall-clock time of the run; 0 for a module reused from an earlier bundle, which took no time in this one.
    seconds: float = 0.0


_ROOT_PREFIX = REPO_ROOT.as_posix() + "/"


def relative(path: str) -> str:
    # Tools report absolute paths under the checkout, so a prefix strip is enough; resolving every
    # path costs a filesystem call each, and an analyzer report carries tens of thousands.
    return path.removeprefix(_ROOT_PREFIX)


def _append_line(path: Path, record: dict[str, object]) -> None:
    with path.open("a", encoding="utf-8") as lines:
        if fcntl is not None:
            fcntl.flock(lines.fileno(), fcntl.LOCK_EX)
        try:
            lines.write(json.dumps(record) + "\n")
            lines.flush()
        finally:
            if fcntl is not None:
                fcntl.flock(lines.fileno(), fcntl.LOCK_UN)


def _append_stage(directory: Path, stage: Stage) -> None:
    _append_line(directory / "stages.jsonl", asdict(stage))


# Resource metering. The kernel charges a stage for every child it reaps, however short-lived, so that total is the
# base; sampling adds what it misses: a process that outlived its parent (the compiler server detaches), the memory all
# processes hold at one moment, and the test containers, which run outside the stage's process tree.
RESOURCES = "resources.jsonl"
SAMPLE_SECONDS = 1.0
# A containers sample asks the Docker daemon for each container's statistics, so it runs on every second tick only.
CONTAINER_SAMPLE_TICKS = 2
TESTCONTAINERS_LABEL = "org.testcontainers"
COMPILER_SERVER = "compiler server"
TEST_HOST = re.compile(r"(?:^|[/\s])(?P<module>[\w.-]+\.Tests\.(?:Unit|Integration|Chaos))(?:\.dll|\.exe)?(?=\s|$)")
MIB = 1024 * 1024
# Stages below this much CPU time carry no figures in the summary; resources.jsonl keeps them.
COSTLY_STAGE_CPU_SECONDS = 5


def process_kind(command: str) -> str:
    """What a process does for the stage. A test host is named by its module, so its cost lands on that module."""
    if "VBCSCompiler" in command:
        return COMPILER_SERVER
    if re.search(r"\bcsc(?:\.dll|\.exe)?(?:\s|$)", command):
        return "compiler"
    if "/nodemode:" in command.lower():
        return "MSBuild node"
    if re.search(r"\bdotnet(?:\.exe)?\s+(?:build|msbuild|restore|pack|publish)\b", command):
        return "MSBuild"
    if re.search(r"\bdotnet(?:\.exe)?\s+test\b", command):
        return "test runner"
    host = TEST_HOST.search(command)
    if host:
        return host["module"]
    if re.search(r"(?:^|/)(?:node|pnpm|vite|vitest|esbuild)(?:\s|$)", command):
        return "node"
    return "other"


@dataclass
class ProcessUsage:
    # CPU-seconds of the process itself, and with the children it has reaped.
    own_cpu: float
    tree_cpu: float
    # Memory nothing else accounts for, in bytes: anonymous pages on Linux, the physical footprint on macOS.
    memory: int


class LinuxProcesses:
    """The process table through /proc."""

    def __init__(self) -> None:
        self._tick = os.sysconf("SC_CLK_TCK")

    @staticmethod
    def _stat(pid: int) -> list[str]:
        # The command name may hold spaces and parentheses, so the fields start after its last ")".
        return Path(f"/proc/{pid}/stat").read_text(encoding="utf-8", errors="replace").rsplit(")", 1)[1].split()

    def table(self) -> dict[int, tuple[int, int]]:
        found: dict[int, tuple[int, int]] = {}
        for entry in os.listdir("/proc"):
            if entry.isdigit():
                try:
                    fields = self._stat(int(entry))
                except (OSError, IndexError):
                    continue
                found[int(entry)] = (int(fields[1]), int(fields[19]))
        return found

    def usage(self, pid: int) -> ProcessUsage | None:
        try:
            fields = [int(value) for value in self._stat(pid)[11:15]]
            status = Path(f"/proc/{pid}/status").read_text(encoding="utf-8", errors="replace")
        except (OSError, IndexError, ValueError):
            return None
        anonymous = re.search(r"^RssAnon:\s+(\d+) kB", status, re.MULTILINE)
        own = (fields[0] + fields[1]) / self._tick
        return ProcessUsage(own, own + (fields[2] + fields[3]) / self._tick, int(anonymous[1]) * 1024 if anonymous else 0)

    def command(self, pid: int) -> str:
        try:
            return Path(f"/proc/{pid}/cmdline").read_bytes().replace(b"\0", b" ").decode("utf-8", "replace")
        except OSError:
            return ""


class MacProcesses:
    """The process table through libproc, which answers for the user's own processes without elevated rights."""

    _BSD_INFO = 3
    _BSD_INFO_SIZE = 136
    _RUSAGE_INFO_V1 = 1

    def __init__(self) -> None:
        self._lib = ctypes.CDLL("/usr/lib/libSystem.B.dylib", use_errno=True)
        timebase = (ctypes.c_uint32 * 2)()
        self._lib.mach_timebase_info(timebase)
        # rusage_info counts CPU time in Mach ticks, which are not nanoseconds on Apple silicon.
        self._seconds_per_tick = timebase[0] / timebase[1] / 1e9

    def table(self) -> dict[int, tuple[int, int]]:
        capacity = self._lib.proc_listallpids(None, 0) + 256
        pids = (ctypes.c_int * capacity)()
        count = self._lib.proc_listallpids(pids, ctypes.sizeof(pids))
        found: dict[int, tuple[int, int]] = {}
        info = ctypes.create_string_buffer(self._BSD_INFO_SIZE)
        for pid in pids[: max(count, 0)]:
            if self._lib.proc_pidinfo(pid, self._BSD_INFO, ctypes.c_uint64(0), info, self._BSD_INFO_SIZE) == self._BSD_INFO_SIZE:
                (parent,) = struct.unpack_from("=I", info, 16)
                seconds, micros = struct.unpack_from("=QQ", info, 120)
                found[pid] = (parent, seconds * 1_000_000 + micros)
        return found

    def usage(self, pid: int) -> ProcessUsage | None:
        info = ctypes.create_string_buffer(256)
        if self._lib.proc_pid_rusage(pid, self._RUSAGE_INFO_V1, info) != 0:
            return None
        user, system = struct.unpack_from("=QQ", info, 16)
        (footprint,) = struct.unpack_from("=Q", info, 72)
        child_user, child_system = struct.unpack_from("=QQ", info, 96)
        own = (user + system) * self._seconds_per_tick
        return ProcessUsage(own, own + (child_user + child_system) * self._seconds_per_tick, footprint)

    def command(self, pid: int) -> str:
        # sysctl kern.procargs2: the argument count, the executable path, padding, then the arguments.
        name = (ctypes.c_int * 3)(1, 49, pid)
        size = ctypes.c_size_t(0)
        if self._lib.sysctl(name, 3, None, ctypes.byref(size), None, 0) != 0:
            return ""
        raw = ctypes.create_string_buffer(size.value)
        if self._lib.sysctl(name, 3, raw, ctypes.byref(size), None, 0) != 0 or size.value < 4:
            return ""
        (count,) = struct.unpack_from("=i", raw, 0)
        _, _, arguments = raw.raw[4 : size.value].partition(b"\0")
        return b" ".join(arguments.lstrip(b"\0").split(b"\0")[:count]).decode("utf-8", "replace")


class DockerSocket(http.client.HTTPConnection):
    def __init__(self, path: str) -> None:
        super().__init__("docker", timeout=5)
        self._path = path

    def connect(self) -> None:
        self.sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        self.sock.settimeout(self.timeout)
        self.sock.connect(self._path)


class ContainerMeter:
    """CPU and memory of every test container on the machine while the stage runs.

    Containers belong to the Docker daemon, not to the stage, and nothing in them names the run that uses them. So only
    a stage that says it uses containers counts them, and a concurrent run's containers count there too: a figure to
    compare needs the machine to itself.
    """

    def __init__(self, enabled: bool) -> None:
        host = os.environ.get("DOCKER_HOST", "")
        candidates = [host.removeprefix("unix://")] if host.startswith("unix://") else []
        candidates += ["/var/run/docker.sock", str(Path.home() / ".docker/run/docker.sock"), str(Path.home() / ".orbstack/run/docker.sock")]
        self._path = next((path for path in candidates if enabled and os.path.exists(path)), None)
        self._started_at = time.time()
        self._cpu: dict[str, list[float]] = {}
        self.memory = 0
        self.peak = 0
        self.started: set[str] = set()

    def _get(self, path: str) -> object:
        assert self._path is not None
        connection = DockerSocket(self._path)
        try:
            connection.request("GET", path)
            response = connection.getresponse()
            body = response.read()
            return json.loads(body) if response.status == 200 else None
        finally:
            connection.close()

    def sample(self) -> None:
        if self._path is None:
            return
        try:
            listed = self._get("/containers/json?filters=" + quote(json.dumps({"label": [TESTCONTAINERS_LABEL]})))
            total = 0
            for container in listed if isinstance(listed, list) else []:
                stats = self._get(f"/containers/{container['Id']}/stats?stream=false&one-shot=true")
                if not isinstance(stats, dict):
                    continue
                new = container.get("Created", 0) >= int(self._started_at)
                if new:
                    self.started.add(container["Id"])
                cpu = stats.get("cpu_stats", {}).get("cpu_usage", {}).get("total_usage", 0) / 1e9
                seen = self._cpu.setdefault(container["Id"], [0.0 if new else cpu, cpu])
                seen[1] = max(seen[1], cpu)
                memory = stats.get("memory_stats", {})
                detail = memory.get("stats", {})
                # The page cache and reclaimable slab go back to the machine under pressure; shared memory does not.
                cache = detail.get("file", 0) - detail.get("shmem", 0) + detail.get("slab_reclaimable", 0)
                total += max(memory.get("usage", 0) - cache, 0)
            self.memory = total
            self.peak = max(self.peak, total)
        except (OSError, ValueError, http.client.HTTPException):
            # A daemon that stops answering fails the suites that need it; the meter keeps its last reading.
            return

    def report(self) -> dict[str, object] | None:
        if not self._cpu:
            return None
        return {
            "started": len(self.started),
            "used": len(self._cpu),
            "cpu_seconds": round(sum(last - first for first, last in self._cpu.values()), 1),
            "peak_memory_mib": self.peak // MIB,
        }


class ResourceMeter(threading.Thread):
    """Samples one stage's process tree and the test containers until `finish`."""

    def __init__(self, processes: LinuxProcesses | MacProcesses, containers: bool) -> None:
        super().__init__(name="resource-meter", daemon=True)
        self._processes = processes
        self._containers = ContainerMeter(containers)
        self._reaped_before = self._reaped()
        self._stop_sampling = threading.Event()
        self._root = 0
        self._known: dict[tuple[int, int], tuple[str, ProcessUsage]] = {}
        self._parents: dict[tuple[int, int], tuple[int, int]] = {}
        self._alive: set[tuple[int, int]] = set()
        self._orphans: set[tuple[int, int]] = set()
        # What vanished with the stage's command, settled once the command has been waited for.
        self._left_with_root: list[tuple[int, int]] = []
        self._unreaped_cpu = 0.0
        self._peak: dict[str, int] = {}
        self._peak_total = 0
        self._peak_containers = 0
        self._peak_by_kind: dict[str, int] = {}
        self._error = ""
        # A compiler server that an earlier build left running compiles for this stage outside its process tree.
        self._servers = {
            (pid, start): usage.own_cpu
            for pid, (_, start) in processes.table().items()
            if "VBCSCompiler" in processes.command(pid) and (usage := processes.usage(pid)) is not None
        }

    @staticmethod
    def create(containers: bool) -> ResourceMeter | None:
        """The platform's meter, or None where neither reader works: a stage runs unmetered rather than not at all."""
        try:
            if sys.platform == "linux":
                return ResourceMeter(LinuxProcesses(), containers)
            if sys.platform == "darwin":
                return ResourceMeter(MacProcesses(), containers)
        except (OSError, AttributeError) as error:
            print(f"[proof] resource metering is off: {error}", file=sys.stderr)
        return None

    @staticmethod
    def _reaped() -> float:
        usage = resource.getrusage(resource.RUSAGE_CHILDREN)
        return usage.ru_utime + usage.ru_stime

    def watch(self, root: int) -> None:
        self._root = root
        self.start()

    def run(self) -> None:
        tick = 0
        try:
            while True:
                self._sample()
                if tick % CONTAINER_SAMPLE_TICKS == 0:
                    self._containers.sample()
                tick += 1
                if self._stop_sampling.wait(SAMPLE_SECONDS):
                    return
        except Exception as error:  # noqa: BLE001 - the meter only observes; its defect must not fail the stage it watches
            self._error = f"{type(error).__name__}: {error}"

    def _sample(self) -> None:
        table = self._processes.table()
        children: dict[int, list[int]] = {}
        for pid, (parent, _) in table.items():
            children.setdefault(parent, []).append(pid)
        live = {pid for pid, (_, start) in table.items() if (pid, start) in self._known}
        if self._root in table:
            live.add(self._root)
        pending = list(live)
        while pending:
            for child in children.get(pending.pop(), ()):
                if child not in live:
                    live.add(child)
                    pending.append(child)
        by_kind: dict[str, int] = {}
        before = {key: self._known[key][1] for key in self._alive}
        alive: set[tuple[int, int]] = set()
        for pid in live:
            parent, start = table[pid]
            usage = self._processes.usage(pid)
            if usage is None:
                continue
            key = (pid, start)
            command = self._processes.command(pid)
            kind = process_kind(command) if command else self._known.get(key, ("other", usage))[0]
            self._known[key] = (kind, usage)
            self._parents.setdefault(key, (parent, table.get(parent, (0, 0))[1]))
            alive.add(key)
            if pid != self._root and parent not in live:
                self._orphans.add(key)
            by_kind[kind] = by_kind.get(kind, 0) + usage.memory
        self._alive = alive
        self._settle_vanished(before)
        for kind, memory in by_kind.items():
            self._peak[kind] = max(self._peak.get(kind, 0), memory)
        total = sum(by_kind.values()) + self._containers.memory
        if total > self._peak_total:
            self._peak_total, self._peak_by_kind, self._peak_containers = total, by_kind, self._containers.memory

    def _settle_vanished(self, before: dict[tuple[int, int], ProcessUsage]) -> None:
        vanished: dict[tuple[int, int] | None, list[tuple[int, int]]] = {}
        for key in before.keys() - self._alive:
            ancestor: tuple[int, int] | None = key
            while ancestor is not None and ancestor not in self._alive:
                if ancestor[0] == self._root:
                    self._left_with_root.append(key)
                    break
                ancestor = None if ancestor in self._orphans else self._parents.get(ancestor)
            else:
                vanished.setdefault(ancestor, []).append(key)
        for ancestor, keys in vanished.items():
            reaped = 0.0
            if ancestor is not None:
                now, then = self._known[ancestor][1], before.get(ancestor)
                reaped = now.tree_cpu - now.own_cpu - (then.tree_cpu - then.own_cpu if then else 0.0)
            children = [key for key in keys if self._parents[key] == ancestor]
            # An orphan's time is in the total already, whether it is alive or gone.
            self._settle(set(keys) - set(children) - self._orphans, reaped - self._tree_cpu(children))

    def _settle(self, keys: set[tuple[int, int]], reaped: float) -> None:
        """Counts those of `keys` that nobody reaped, given the CPU time reaped on their behalf.

        MSBuild exits without waiting for its nodes or the compiler server, so parent and children can vanish between two
        samples: too late to be seen as orphans, and with their CPU time charged to nobody. The time their closest
        surviving ancestor reaped in that interval tells whether it holds theirs.
        """
        for cpu in sorted((self._known[key][1].tree_cpu for key in keys), reverse=True):
            # The kernel rounds each process's time down to a clock tick, so a reaped process may look slightly short.
            if cpu <= reaped + 0.1:
                reaped -= cpu
            else:
                self._unreaped_cpu += cpu

    def _tree_cpu(self, keys: Iterable[tuple[int, int]]) -> float:
        return sum(self._known[key][1].tree_cpu for key in keys)

    def finish(self) -> dict[str, object]:
        """The stage's totals. Call it once the stage's command has been waited for."""
        self._stop_sampling.set()
        self.join()
        if not self._error:
            # Whatever outlived the command has lost its parent by now, so this sample is what counts its CPU time.
            self._containers.sample()
            self._sample()
        reaped = self._reaped() - self._reaped_before
        root = {key for key in self._left_with_root if key[0] == self._root}
        self._settle(set(self._left_with_root) - root, reaped - self._tree_cpu(root))
        # A process still alive has been reaped by nobody, even when its parent is one of the stage's own processes. After
        # an error the last sample is old, so what it saw alive may have been reaped since.
        cpu = reaped + self._unreaped_cpu + self._tree_cpu(self._orphans if self._error else self._orphans | self._alive)
        containers = self._containers.report()
        by_kind: dict[str, float] = {}
        for kind, usage in self._known.values():
            by_kind[kind] = by_kind.get(kind, 0.0) + usage.own_cpu
        table = self._processes.table()
        shared = 0.0
        for (pid, start), before in self._servers.items():
            usage = self._processes.usage(pid) if table.get(pid, (0, 0))[1] == start else None
            shared += max(usage.own_cpu - before, 0.0) if usage else 0.0
        report: dict[str, object] = {
            "cpu_seconds": round(cpu + (float(str(containers["cpu_seconds"])) if containers else 0.0), 1),
            "peak_memory_mib": self._peak_total // MIB,
            "processes_sampled": len(self._known),
            # A process shorter than the sampling interval has no kind, so these add up to less than the total.
            "cpu_seconds_by_kind": {kind: round(value, 1) for kind, value in sorted(by_kind.items(), key=lambda kv: -kv[1]) if value >= 0.05},
            "memory_mib_at_peak": {kind: value // MIB for kind, value in sorted(self._peak_by_kind.items(), key=lambda kv: -kv[1]) if value >= MIB}
            | ({"containers": self._peak_containers // MIB} if self._peak_containers else {}),
            "peak_memory_mib_by_kind": {kind: value // MIB for kind, value in sorted(self._peak.items(), key=lambda kv: -kv[1]) if value >= MIB},
        }
        if containers:
            report["containers"] = containers
        if shared >= 0.1:
            report["uncounted_compiler_server_cpu_seconds"] = round(shared, 1)
        if self._error:
            report["error"] = self._error
        return report


def read_resources(directory: Path) -> dict[str, dict[str, object]]:
    path = directory / RESOURCES
    lines = path.read_text(encoding="utf-8").splitlines() if path.exists() else []
    return {row["stage"]: row for row in map(json.loads, filter(None, lines))}


def run_stage(directory: Path, name: str, command: list[str], containers: bool = False) -> int:
    directory.mkdir(parents=True, exist_ok=True)
    log_path = directory / f"{name}.log"
    meter = ResourceMeter.create(containers)
    started = time.monotonic()
    with log_path.open("w", encoding="utf-8") as log:
        process = subprocess.Popen(command, cwd=REPO_ROOT, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        if meter is not None:
            meter.watch(process.pid)
        assert process.stdout is not None
        for line in process.stdout:
            sys.stdout.write(line)
            log.write(line)
        exit_code = process.wait()
    stage = Stage(name, command, exit_code, round(time.monotonic() - started, 1), log_path.name)
    _append_stage(directory, stage)
    if meter is not None:
        _append_line(directory / RESOURCES, {"stage": name} | meter.finish())
    return exit_code


def skip_stage(directory: Path, name: str, reason: str) -> int:
    directory.mkdir(parents=True, exist_ok=True)
    print(f"[proof] {name} skipped: {reason}")
    stage = Stage(name, [], -1, 0.0, "", reason)
    _append_stage(directory, stage)
    return 0


def read_stages(directory: Path) -> list[Stage]:
    path = directory / "stages.jsonl"
    if not path.exists():
        return []
    return [Stage(**json.loads(line)) for line in path.read_text(encoding="utf-8").splitlines() if line]


def compiler_diagnostics(directory: Path) -> list[dict[str, str]]:
    seen: set[tuple[str, ...]] = set()
    diagnostics: list[dict[str, str]] = []
    for log in sorted(directory.glob("*.log")):
        for line in log.read_text(encoding="utf-8", errors="replace").splitlines():
            match = DIAGNOSTIC.match(line.strip())
            if not match:
                continue
            key = (match["file"], match["line"], match["id"])
            if key in seen:
                continue
            seen.add(key)
            diagnostics.append(
                {
                    "severity": match["severity"],
                    "id": match["id"],
                    "file": relative(match["file"]),
                    "line": match["line"],
                    "message": match["message"],
                }
            )
    return diagnostics


def analyzer_findings(directory: Path, project_dirs: list[str]) -> list[dict[str, str]]:
    """Findings in the analyzed projects only: `dotnet format` also reports on referenced projects."""
    findings: list[dict[str, str]] = []
    for report in sorted(directory.rglob("format-report.json")):
        for document in json.loads(report.read_text(encoding="utf-8")):
            for change in document.get("FileChanges", []):
                description: str = change.get("FormatDescription", "")
                severity, _, message = description.partition(" ")
                if severity == "hidden":
                    continue
                file = relative(document.get("FilePath", ""))
                if project_dirs and not file.startswith(tuple(project_dirs)):
                    continue
                findings.append(
                    {
                        "severity": severity,
                        "id": change.get("DiagnosticId", ""),
                        "file": file,
                        "line": str(change.get("LineNumber", "")),
                        "message": message.split(": ", 1)[-1],
                    }
                )
    return findings


def trx_seconds(root: ET.Element) -> float:
    times = root.find("t:Times", TRX_NS)
    if times is None:
        return 0.0
    try:
        # Before Python 3.11 datetime reads neither a seventh fractional digit nor a trailing Z, and TRX files have both.
        start, finish = (
            datetime.fromisoformat(re.sub(r"(\.\d{6})\d+", r"\1", times.get(name, "")).replace("Z", "+00:00"))
            for name in ("start", "finish")
        )
        return round(max((finish - start).total_seconds(), 0.0), 1)
    except (ValueError, TypeError):
        return 0.0


def test_modules(directory: Path) -> list[TestModule]:
    modules: list[TestModule] = []
    for trx in sorted(directory.rglob("*.trx")):
        root = ET.parse(trx).getroot()
        module = TestModule(module=re.sub(r"_net[\d.]+_\w+$", "", trx.stem))
        if trx.parent.name != REUSED_TESTS:
            module.seconds = trx_seconds(root)
        for result in root.iterfind(".//t:Results/t:UnitTestResult", TRX_NS):
            outcome = result.get("outcome", "")
            if outcome == "Passed":
                module.passed += 1
            elif outcome in ("Failed", "Error", "Timeout", "Aborted"):
                module.failed += 1
                message = result.findtext(".//t:ErrorInfo/t:Message", default="", namespaces=TRX_NS).strip()
                module.failures.append({"test": result.get("testName", ""), "message": message.splitlines()[0] if message else outcome})
            else:
                module.skipped += 1
        modules.append(module)
    return modules


def merged_coverage(directory: Path) -> ET.Element | None:
    # Parsed once per summary: on a whole-solution integration run the merged report is tens of megabytes.
    merged = directory / "coverage" / "merged.cobertura.xml"
    return ET.parse(merged).getroot() if merged.exists() else None


def coverage(report: ET.Element | None, assemblies: set[str]) -> list[dict[str, object]]:
    if report is None:
        return []
    rows: list[dict[str, object]] = []
    for package in report.iterfind(".//package"):
        name = package.get("name", "")
        if assemblies and name not in assemblies:
            continue
        rows.append(
            {
                "assembly": name,
                "line": round(float(package.get("line-rate", 0)) * 100, 1),
                "branch": round(float(package.get("branch-rate", 0)) * 100, 1),
            }
        )
    return sorted(rows, key=lambda row: str(row["assembly"]))


class GitFailure(Exception):
    """A git command failed where the caller cannot read an empty answer as "nothing"."""


def git(*args: str, strict: bool = False) -> str:
    done = subprocess.run(["git", *args], cwd=REPO_ROOT, capture_output=True, text=True, check=False)
    if strict and done.returncode != 0:
        raise GitFailure(f"git {' '.join(args)}: {done.stderr.strip() or f'exit {done.returncode}'}")
    return done.stdout.strip()


COVERAGE_NOT_NEEDED = 3


def _project_assembly_name(project_rel: str) -> str:
    """Resolve <AssemblyName> from a .csproj when set, else fall back to the project file stem."""
    path = REPO_ROOT / project_rel
    try:
        root = ET.fromstring(path.read_text(encoding="utf-8"))
    except (OSError, ET.ParseError):
        return path.stem
    for elem in root.iter():
        if elem.tag.rsplit("}", 1)[-1] == "AssemblyName" and elem.text and elem.text.strip():
            name = elem.text.strip()
            if "$(" not in name:
                return name
    return path.stem


def write_coverage_settings(directory: Path, base_settings: Path, out_path: Path) -> int:
    """Write a runsettings file scoped to the changed src/ assemblies, preserving all base exclusions.

    Falls back to copying base_settings verbatim whenever changed src/ files sit outside the changed
    src/ project folders (for example shared source included by multiple projects) or no measured src/
    project changed.
    """
    out_path.parent.mkdir(parents=True, exist_ok=True)
    affected_path = directory / "affected.json"
    if not affected_path.is_file() or not base_settings.is_file():
        shutil.copyfile(base_settings, out_path)
        return 0
    try:
        affected = json.loads(affected_path.read_text(encoding="utf-8"))
        projects = affected.get("changed_projects") or []
        base = affected.get("base") or ""
        src_projects = [
            p for p in projects
            if isinstance(p, str) and p.startswith("src/") and not UNMEASURED_ASSEMBLY.search(Path(p).stem)
        ]
        if not src_projects or not base:
            shutil.copyfile(base_settings, out_path)
            return 0
        project_dirs = tuple(f"{Path(p).parent.as_posix().rstrip('/')}/" for p in src_projects)
        sources = changed_source_lines(base, strict=True)
        for source in sources:
            parts = Path(source).parts
            if UNMEASURED_ASSEMBLY.search(parts[1] if len(parts) > 2 else ""):
                continue
            if not source.startswith(project_dirs):
                shutil.copyfile(base_settings, out_path)
                return 0
        assemblies = sorted({_project_assembly_name(p) for p in src_projects})
        tree = ET.parse(base_settings)
        root = tree.getroot()
        code_cov = root.find(".//CodeCoverage")
        if code_cov is None:
            shutil.copyfile(base_settings, out_path)
            return 0
        module_paths = code_cov.find("ModulePaths")
        if module_paths is None:
            module_paths = ET.SubElement(code_cov, "ModulePaths")
        existing_include = module_paths.find("Include")
        if existing_include is not None:
            module_paths.remove(existing_include)
        include = ET.Element("Include")
        for asm in assemblies:
            item = ET.SubElement(include, "ModulePath")
            item.text = rf".*{re.escape(asm)}\.dll$"
        module_paths.insert(0, include)
        tree.write(out_path, encoding="utf-8", xml_declaration=False)
    except (OSError, ValueError, ET.ParseError, GitFailure):
        shutil.copyfile(base_settings, out_path)
    return 0


def coverage_needed(directory: Path) -> int:
    """Exit 0 when a coverage report could say something about this change, 3 when it could not.

    A report answers for the changed src/ projects the settings measure (their rows in the summary and the unit floor)
    and for every changed src/ C# line outside the unmeasured packages (the changed-line floors). The second half reads
    the same lines the gate judges, so source no project owns in the graph, such as the folder several generators
    compile as shared source, still gets its report. A change that edits neither (test projects, the test-helper
    packages, build files that select no src/ project) has no floor a report could hold it to, so the gate that asks
    collects none. With no changed src/ project the summary used to list the coverage of every assembly the selected
    tests loaded; that list judged nothing and goes with the report.

    "Not needed" is 3 and not 1, so that a failure of this command stops the gate instead of turning coverage off. A
    bundle this cannot read, a missing base, and a failed git call are all such failures: each would otherwise leave
    the changed lines empty and read as "not needed".
    """
    path = directory / "affected.json"
    if not path.is_file():
        print(f"[proof] {path} is missing, so the change cannot be read", file=sys.stderr)
        return 1
    try:
        affected = json.loads(path.read_text(encoding="utf-8"))
    except json.JSONDecodeError as error:
        print(f"[proof] {path} is not JSON, so the change cannot be read: {error}", file=sys.stderr)
        return 1
    projects = affected.get("changed_projects") if isinstance(affected, dict) else None
    base = affected.get("base") if isinstance(affected, dict) else None
    if not isinstance(projects, list) or not all(isinstance(project, str) for project in projects):
        print(f"[proof] {path} has no changed_projects list, so the change cannot be read", file=sys.stderr)
        return 1
    if not isinstance(base, str) or not base:
        print(f"[proof] {path} names no base, so the changed lines cannot be read", file=sys.stderr)
        return 1
    if any(project.startswith("src/") and not UNMEASURED_ASSEMBLY.search(Path(project).stem) for project in projects):
        return 0
    try:
        sources = changed_source_lines(base, strict=True)
    except GitFailure as error:
        print(f"[proof] the changed lines cannot be read: {error}", file=sys.stderr)
        return 1
    for source in sources:
        parts = Path(source).parts
        if not UNMEASURED_ASSEMBLY.search(parts[1] if len(parts) > 2 else ""):
            return 0
    print("[proof] coverage not collected: the change edits no src/ code the coverage settings measure", file=sys.stderr)
    return COVERAGE_NOT_NEEDED


DEFAULT_FLOORS = {"unit": 60.0, "line": 80.0, "branch": 70.0}
TARGET_BY_SUFFIX = {"verify": "make verify-affected", "test": "make test-affected", "integration": "make test-affected-integration", "build": "make build-affected"}
HUNK = re.compile(r"^@@ -\d+(?:,\d+)? \+(?P<start>\d+)(?:,(?P<count>\d+))? @@")
CONDITION = re.compile(r"\((?P<covered>\d+)/(?P<total>\d+)\)")
# The coverage settings exclude these assemblies (test helpers shipped as packages), so no run ever measures them.
UNMEASURED_ASSEMBLY = re.compile(r"\.Testing(\.[^.]+)?$")


@dataclass
class LineHit:
    covered: bool = False
    branches_covered: int = 0
    branches: int = 0


def changed_source_lines(base: str | None, strict: bool = False) -> dict[str, set[int]]:
    """Lines this side adds or changes in src/ C# files, including uncommitted and untracked work.

    Diffing the merge base rather than BASE itself keeps commits upstream has, and this branch does not, out of the set.
    A caller that would act on an empty answer passes strict, so a base that does not resolve or a failed git call
    raises GitFailure instead of looking like a change with no lines.
    """
    if not base:
        return {}
    merge_base = git("merge-base", "HEAD", base, strict=strict)
    if not merge_base:
        return {}
    changed: dict[str, set[int]] = {}
    current: str | None = None
    for line in git("diff", "--unified=0", "--no-color", "--no-ext-diff", "--diff-filter=AMR", merge_base, "--", "src/*.cs", strict=strict).splitlines():
        if line.startswith("+++ "):
            target = line[4:]
            current = target[2:] if target.startswith("b/") else None
            continue
        match = HUNK.match(line)
        if match and current:
            start, count = int(match["start"]), int(match["count"] or 1)
            changed.setdefault(current, set()).update(range(start, start + count))
    for path in git("ls-files", "--others", "--exclude-standard", "--", "src/*.cs", strict=strict).splitlines():
        line_count = len((REPO_ROOT / path).read_text(encoding="utf-8", errors="replace").splitlines())
        changed[path] = set(range(1, line_count + 1))
    return {path: lines for path, lines in changed.items() if lines}


def line_hits(report: ET.Element | None) -> tuple[dict[str, dict[int, LineHit]], dict[str, str]]:
    """Per-file line hits from a merged Cobertura report, plus each file's assembly.

    A file can appear in several classes (partial and nested types), so hits merge across them: a line is covered when
    any class covered it, and its branch count is the best any class reported.
    """
    hits: dict[str, dict[int, LineHit]] = {}
    assemblies: dict[str, str] = {}
    if report is None:
        return hits, assemblies
    for package in report.iterfind(".//package"):
        assembly = package.get("name", "")
        for cls in package.iterfind("classes/class"):
            file = relative(cls.get("filename", "").replace("\\", "/"))
            if file.startswith("/"):
                # A checkout reached through a symlink (macOS /var is /private/var) reports one form of the path and
                # resolves to the other.
                file = relative(Path(file).resolve().as_posix())
            assemblies.setdefault(file, assembly)
            by_line = hits.setdefault(file, {})
            for element in cls.iterfind("lines/line"):
                hit = by_line.setdefault(int(element.get("number", "0")), LineHit())
                hit.covered = hit.covered or int(element.get("hits", "0")) > 0
                condition = CONDITION.search(element.get("condition-coverage", ""))
                if element.get("branch", "").lower() == "true" and condition:
                    hit.branches_covered = max(hit.branches_covered, int(condition["covered"]))
                    hit.branches = max(hit.branches, int(condition["total"]))
    return hits, assemblies


def has_integration_project(assembly: str) -> bool:
    # A package that talks to a broker, a database, or an HTTP host owns a tests/<Package>.Tests.Integration project;
    # that is the repository's marker for "needs an external dependency", so its coverage counts integration runs.
    return (REPO_ROOT / "tests" / f"{assembly}.Tests.Integration").is_dir()


def percent(covered: int, total: int) -> float:
    return round(covered * 100 / total, 1) if total else 100.0


def compress(lines: list[int]) -> str:
    """Render sorted line numbers as ranges, e.g. 3-5, 9."""
    ranges: list[str] = []
    start = previous = lines[0]
    for number in lines[1:] + [-1]:
        if number == previous + 1:
            previous = number
            continue
        ranges.append(f"{start}-{previous}" if previous != start else str(start))
        start = previous = number
    return ", ".join(ranges)


def coverage_gate(
    report: ET.Element | None,
    scope: str,
    base: str | None,
    changed_assemblies: set[str],
    coverage_rows: list[dict[str, object]],
    floors: dict[str, float],
    tests_skipped: bool,
    strict: bool = False,
) -> tuple[Stage | None, dict[str, object] | None]:
    """Hold the change to the coverage floors.

    The floors are comply-or-explain: a miss is reported as `warn` and leaves the proof passing, so the author either
    adds the tests or explains the miss in the PR. `strict` turns a miss into a failed proof instead.

    `unit` (verify-affected) checks what unit tests alone can reach: the unit floor of every changed package without an
    integration project, and the changed lines in those packages. `integration` (test-affected-integration) checks the
    changed lines of packages that own an integration project against merged unit and integration coverage. A package
    with an integration project is never held to a unit-only figure: its real behavior sits behind the broker or
    database its integration suite starts.
    """
    if scope == "none":
        return None, None
    if tests_skipped:
        stage = Stage("coverage-gate", [], -1, 0.0, "", "a test stage did not run, so coverage is incomplete")
        return stage, {"scope": scope, "result": "skipped", "reasons": [stage.note]}

    hits, file_assembly = line_hits(report)
    measured = {str(row["assembly"]): float(row["line"]) for row in coverage_rows}
    reasons: list[str] = []
    deferred: list[str] = []
    changed_lines = changed_source_lines(base)

    def assembly_of(path: str) -> str:
        parts = Path(path).parts
        return file_assembly.get(path) or (parts[1] if len(parts) > 2 else "")

    # The unit floor binds the packages whose source this branch edits. A project selected only because a build-wide
    # file changed answers for nothing it did, so it is not held to a floor here.
    edited = {assembly_of(path) for path in changed_lines} & changed_assemblies

    unit_floor: list[dict[str, object]] = []
    if scope == "unit":
        for assembly in sorted(edited):
            if has_integration_project(assembly) or UNMEASURED_ASSEMBLY.search(assembly):
                continue
            line = measured.get(assembly)
            ok = line is not None and line >= floors["unit"]
            unit_floor.append({"assembly": assembly, "line": line, "floor": floors["unit"], "pass": ok})
            if not ok:
                reasons.append(
                    f"{assembly}: unit line coverage {line}% is under the {floors['unit']:g}% floor"
                    if line is not None
                    else f"{assembly}: no unit test loads it, so its unit coverage is 0%"
                )

    by_assembly: dict[str, dict[str, int]] = {}
    uncovered: list[str] = []
    unmeasured_files: list[str] = []
    for path, lines in sorted(changed_lines.items()):
        assembly = assembly_of(path)
        if UNMEASURED_ASSEMBLY.search(assembly):
            continue
        if has_integration_project(assembly) != (scope == "integration"):
            # Each gate judges its own half: verify-affected the packages unit tests can reach, the integration gate
            # the packages that own an integration project.
            if scope == "unit" and assembly not in deferred:
                deferred.append(assembly)
            continue
        file_hits = hits.get(path)
        if file_hits is None:
            # Coverage lists only executable lines; a file it never saw has none measured, such as an interface or a
            # file in a package no test loads (the unit floor reports the latter).
            unmeasured_files.append(path)
            continue
        totals = by_assembly.setdefault(assembly, {"lines": 0, "covered": 0, "branches": 0, "branches_covered": 0})
        missed: list[int] = []
        for number in sorted(lines):
            hit = file_hits.get(number)
            if hit is None:
                continue
            totals["lines"] += 1
            totals["covered"] += int(hit.covered)
            totals["branches"] += hit.branches
            totals["branches_covered"] += hit.branches_covered
            if not hit.covered:
                missed.append(number)
        if missed:
            uncovered.append(f"{path}: {compress(missed)}")

    lines_total = sum(t["lines"] for t in by_assembly.values())
    lines_covered = sum(t["covered"] for t in by_assembly.values())
    branches_total = sum(t["branches"] for t in by_assembly.values())
    branches_covered = sum(t["branches_covered"] for t in by_assembly.values())
    line_rate = percent(lines_covered, lines_total)
    branch_rate = percent(branches_covered, branches_total)
    if line_rate < floors["line"]:
        reasons.append(f"changed-line coverage {line_rate}% ({lines_covered}/{lines_total}) is under the {floors['line']:g}% floor")
    if branch_rate < floors["branch"]:
        reasons.append(
            f"changed-branch coverage {branch_rate}% ({branches_covered}/{branches_total}) is under the {floors['branch']:g}% floor"
        )

    report: dict[str, object] = {
        "scope": scope,
        "result": ("fail" if strict else "warn") if reasons else "pass",
        "reasons": reasons,
        "floors": floors,
        "changed_lines": {"line": line_rate, "covered": lines_covered, "total": lines_total},
        "changed_branches": {"branch": branch_rate, "covered": branches_covered, "total": branches_total},
        "by_assembly": [
            {
                "assembly": name,
                "line": percent(t["covered"], t["lines"]),
                "branch": percent(t["branches_covered"], t["branches"]),
                "branches": t["branches"],
                "lines": t["lines"],
            }
            for name, t in sorted(by_assembly.items())
            if t["lines"]
        ],
        "unit_floor": unit_floor,
        "uncovered": uncovered,
        "unmeasured_files": unmeasured_files,
        "deferred_to_integration": deferred,
    }
    stage = Stage("coverage-gate", [], 3 if reasons and strict else 0, 0.0, "", "; ".join(reasons))
    return stage, report


# The branch every pull request merges into; the empty-selection check measures the change against it.
DEFAULT_BRANCH = "origin/main"


def empty_selection_stage(affected: dict) -> Stage | None:
    """Fail a bundle that selected no project while HEAD changes src/ against the default branch.

    A base that resolves to the branch's own pushed copy leaves only the unpushed edits to select, so a gate
    once passed with zero tests on a branch full of source changes. The selection, not the tests, was wrong.
    """
    if not affected or affected.get("changed_projects"):
        return None
    # Against the default branch itself an empty selection is real: a src/ edit no project owns, or a version bump
    # no lock file resolves. Only a different base can hide the branch's own changes.
    base = git("rev-parse", "--verify", "-q", f"{affected.get('base')}^{{commit}}")
    if not base or base == git("rev-parse", "--verify", "-q", f"{DEFAULT_BRANCH}^{{commit}}"):
        return None
    merge_base = git("merge-base", DEFAULT_BRANCH, "HEAD")
    if not merge_base:
        return None
    source = [line for line in git("diff", "--name-only", merge_base, "--", "src").splitlines() if line]
    if not source:
        return None
    note = (
        f"no project selected against base {affected.get('base')}, but HEAD changes {len(source)} file(s) under src/ "
        f"against {DEFAULT_BRANCH}; re-run with AFFECTED_BASE={DEFAULT_BRANCH} (a stacked branch whose own commits "
        "change no src/ can ignore this)"
    )
    return Stage("affected-selection", [], 1, 0.0, "", note)


def summarize(
    directory: Path,
    gate_scope: str = "none",
    floors: dict[str, float] | None = None,
    strict: bool = False,
    input_key: str = "",
) -> int:
    stages = read_stages(directory)
    affected_path = directory / "affected.json"
    affected = json.loads(affected_path.read_text(encoding="utf-8")) if affected_path.exists() else {}
    changed_assemblies = {Path(p).stem for p in affected.get("changed_projects", []) if p.startswith("src/")}

    diagnostics = compiler_diagnostics(directory)
    findings = analyzer_findings(directory, [str(Path(p).parent) + "/" for p in affected.get("changed_projects", [])])
    modules = test_modules(directory)
    report = merged_coverage(directory)
    coverage_rows = coverage(report, changed_assemblies)
    # `dotnet format --verify-no-changes` exits 2 for hidden-severity findings too, which the gate
    # ignores, so the analyzers stage passes or fails on its visible findings instead.
    for stage in stages:
        if stage.name == "analyzers" and stage.exit_code in (0, 2):
            stage.exit_code = 2 if findings else 0
    # A suite skipped because every one of its modules reused an earlier pass still contributes their coverage.
    tests_skipped = any(
        stage.name in TEST_SUITES and stage.exit_code < 0 and not stage.note.startswith(REUSED_SKIP_PREFIX) for stage in stages
    )
    gate_stage, gate = coverage_gate(
        report,
        gate_scope,
        affected.get("base"),
        changed_assemblies,
        coverage_rows,
        floors or DEFAULT_FLOORS,
        tests_skipped,
        strict,
    )
    if gate_stage is not None:
        stages.append(gate_stage)
    selection_stage = empty_selection_stage(affected)
    if selection_stage is not None:
        stages.append(selection_stage)
    failed_stages = [stage.name for stage in stages if stage.exit_code > 0]
    write_module_results(directory, modules)
    reused_modules = read_json(directory / REUSED_MODULES)

    summary = {
        "generated_at": datetime.now(timezone.utc).isoformat(timespec="seconds"),
        "commit": git("rev-parse", "HEAD"),
        "dirty": bool(git("status", "--porcelain")),
        "base": affected.get("base"),
        "verdict": "fail" if failed_stages else "pass",
        "stages": [asdict(stage) for stage in stages],
        "resources": read_resources(directory),
        "affected": {key: affected.get(key, []) for key in ("changed_projects", "unit_tests", "integration_tests", "global_triggers", "unmapped_files")}
        | {"package_version_changes": affected.get("package_version_changes", {})},
        "tests": {
            "passed": sum(m.passed for m in modules),
            "failed": sum(m.failed for m in modules),
            "skipped": sum(m.skipped for m in modules),
            "modules": [asdict(m) for m in modules],
        },
        "compiler_diagnostics": diagnostics,
        "analyzer_findings": findings,
        "coverage": coverage_rows,
        "coverage_gate": gate,
        "target": TARGET_BY_SUFFIX.get(directory.name.rsplit("-", 1)[-1], "make verify-affected"),
        "integration_ran": any(stage.name == "integration-tests" and stage.exit_code >= 0 for stage in stages)
        or any(project in reused_modules for project in affected.get("integration_tests", [])),
        "reused_modules": reused_modules,
        "input_key": input_key,
    }
    (directory / "summary.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    (directory / "summary.md").write_text(render_markdown(summary), encoding="utf-8")
    print((directory / "summary.md").read_text(encoding="utf-8"))
    return 1 if failed_stages else 0


def cell(text: str) -> str:
    # A pipe in a stage note or a path would end the table cell early.
    return text.replace("|", "\\|").replace("\n", " ")


def render_markdown(summary: dict) -> str:
    """One `| Check | Result |` table, so the PR adds its own rows to it instead of starting another table.

    The author reads it locally and states the result in the PR's Test section by behavior, never pasting it, so it
    carries no heading or <details> of its own. The first row is the target's verdict and totals; each stage follows
    it, and lists that would not fit a cell sit under the table.
    """
    tests = summary["tests"]
    gate = summary.get("coverage_gate")
    target = summary.get("target", "make verify-affected")
    dirty = " with uncommitted changes" if summary["dirty"] else ""
    verdict = (
        f"**{summary['verdict'].upper()}** on `{summary['commit'][:12]}`{dirty} against `{summary['base']}` · "
        f"Tests: {tests['passed']:,} passed, {tests['failed']:,} failed, {tests['skipped']:,} skipped · "
        f"Compiler diagnostics: {len(summary['compiler_diagnostics']):,} · "
        f"Analyzer findings: {len(summary['analyzer_findings']):,}{render_gate_summary(gate)}"
    )
    reused_modules = summary.get("reused_modules") or {}
    resources = summary.get("resources") or {}
    lines = ["| Check | Result |", "| --- | --- |", f"| `{target}` | {verdict} |"]
    for stage in summary["stages"]:
        exit_code = stage["exit_code"]
        if stage["name"] == "coverage-gate" and gate:
            result = render_gate_result(gate)
        elif exit_code < 0:
            result = f"SKIPPED: {stage.get('note', '')}"
        else:
            result = "PASS" if exit_code == 0 else f"FAIL ({exit_code})"
        # A computed or skipped stage takes no time, so a "0.0s" would only add noise to its row.
        seconds = f" · {stage['seconds']}s" if stage["seconds"] else ""
        lines.append(f"| `{stage['name']}` | {cell(result)}{seconds}{render_stage_resources(resources.get(stage['name']))} |")
    if summary["coverage"]:
        source = "unit and integration tests" if summary.get("integration_ran") else "unit tests"
        rows = "; ".join(f"{row['assembly']} {row['line']}% line, {row['branch']}% branch" for row in summary["coverage"])
        lines.append(f"| Coverage of changed assemblies ({source}) | {cell(rows)} |")

    lines.append("")
    reused = summary.get("reused_from")
    if reused:
        lines += [
            f"Reused: commit `{reused['commit'][:12]}` proved the same inputs on {reused['generated_at']} "
            f"(input key `{summary['input_key'][:12]}`), so no stage ran again for this commit.",
            "",
        ]
    if reused_modules:
        origins = sorted({str(origin['commit'])[:12] for origin in reused_modules.values()})
        names = ", ".join(f"`{PurePosixPath(project).stem}`" for project in sorted(reused_modules))
        lines += [
            f"Reused {len(reused_modules)} test module(s) whose inputs match an earlier pass on commit "
            f"{', '.join(f'`{c}`' for c in origins)}; their results count above and they did not run again: {names}.",
            "",
        ]
    affected = summary["affected"]
    lines.append(
        f"Changed projects: {len(affected['changed_projects'])}. "
        f"Unit-test projects: {len(affected['unit_tests'])}. "
        f"Integration-test projects{'' if summary.get('integration_ran') else ' (not run here)'}: {len(affected['integration_tests'])}."
    )
    if affected["global_triggers"]:
        lines.append(f"Build-wide files changed: {', '.join(f'`{f}`' for f in affected['global_triggers'])}.")
    for file, packages in affected.get("package_version_changes", {}).items():
        lines.append(f"Package versions changed in `{file}`; selected by lock file: {', '.join(f'`{p}`' for p in packages)}.")

    slowest = sorted((m for m in tests["modules"] if m.get("seconds", 0) >= SLOW_MODULE_SECONDS), key=lambda m: -m["seconds"])[:3]
    if slowest:
        names = ", ".join(f"`{m['module']}` {m['seconds']}s" for m in slowest)
        lines.append(f"Slowest test modules: {names}.")
    lines += render_resources(resources)

    noteworthy = [m for m in tests["modules"] if m["failed"] or m["skipped"]]
    if noteworthy:
        clean = len(tests["modules"]) - len(noteworthy)
        lines += ["", "Test modules with failures or skips:", ""]
        lines += [f"- `{m['module']}`: {m['passed']} passed, {m['failed']} failed, {m['skipped']} skipped" for m in noteworthy]
        if clean:
            lines.append(f"- {clean} other module{'s' if clean != 1 else ''} passed with no skips.")
    failures = [(m["module"], f) for m in tests["modules"] for f in m["failures"]]
    if failures:
        lines += ["", "Failed tests:", ""]
        for module, failure in failures[:MAX_LISTED]:
            lines.append(f"- `{module}` `{failure['test']}`: {failure['message']}")

    for title, key in (("Compiler diagnostics", "compiler_diagnostics"), ("Analyzer findings", "analyzer_findings")):
        items = summary[key]
        if not items:
            continue
        by_id: dict[str, int] = {}
        for item in items:
            by_id[item["id"]] = by_id.get(item["id"], 0) + 1
        rules = ", ".join(f"`{rule}` x{count}" for rule, count in sorted(by_id.items(), key=lambda kv: -kv[1]))
        lines += ["", f"{title} ({len(items)}): {rules}", ""]
        for item in items[:MAX_LISTED]:
            lines.append(f"- {item['severity']} `{item['id']}` {item['file']}:{item['line']} {item['message']}")
        if len(items) > MAX_LISTED:
            lines.append(f"- ... {len(items) - MAX_LISTED} more in summary.json")

    lines += render_gate(gate)
    return "\n".join(lines) + "\n"


def render_stage_resources(usage: dict | None) -> str:
    # A format or lock check costs a second or two; its figures would bury the stages worth reading.
    if not usage or usage["cpu_seconds"] < COSTLY_STAGE_CPU_SECONDS:
        return ""
    return f" · {usage['cpu_seconds']:,} CPU-s · {usage['peak_memory_mib']:,} MiB peak"


def render_resources(resources: dict) -> list[str]:
    """The run's CPU time and highest memory, and the test modules that cost the most CPU time."""
    if sum(usage["cpu_seconds"] for usage in resources.values()) < COSTLY_STAGE_CPU_SECONDS:
        return []
    highest = max(resources.values(), key=lambda usage: usage["peak_memory_mib"])
    total = round(sum(usage["cpu_seconds"] for usage in resources.values()), 1)
    lines = [f"Resources: {total:,} CPU-seconds; memory peaked at {highest['peak_memory_mib']:,} MiB in `{highest['stage']}`."]
    modules = {
        kind: cpu
        for usage in resources.values()
        for kind, cpu in usage["cpu_seconds_by_kind"].items()
        if TEST_HOST.fullmatch(kind)
    }
    costliest = sorted(modules.items(), key=lambda kv: -kv[1])[:3]
    if costliest:
        lines.append(f"Costliest test modules: {', '.join(f'`{module}` {cpu:,} CPU-s' for module, cpu in costliest)}.")
    containers = [usage["containers"] for usage in resources.values() if usage.get("containers")]
    if containers:
        lines.append(
            f"Test containers: {sum(c['started'] for c in containers)} started, "
            f"{round(sum(c['cpu_seconds'] for c in containers), 1):,} CPU-seconds, {max(c['peak_memory_mib'] for c in containers):,} MiB at their peak."
        )
    uncounted = round(sum(usage.get("uncounted_compiler_server_cpu_seconds", 0.0) for usage in resources.values()), 1)
    if uncounted:
        lines.append(f"Not counted: {uncounted:,} CPU-seconds in a compiler server that an earlier build had left running.")
    failed = [stage for stage, usage in resources.items() if usage.get("error")]
    if failed:
        lines.append(f"Metering stopped early in: {', '.join(f'`{stage}`' for stage in failed)}; its figures are too low.")
    return lines


def render_gate_summary(gate: dict | None) -> str:
    if not gate:
        return ""
    if gate["result"] == "skipped":
        return " · Coverage: SKIPPED"
    metrics = []
    if gate["changed_lines"]["total"]:
        metrics.append(f"{gate['changed_lines']['line']}% line")
    if gate["changed_branches"]["total"]:
        metrics.append(f"{gate['changed_branches']['branch']}% branch")
    suffix = f" ({', '.join(metrics)})" if metrics else ""
    return f" · Coverage: {gate['result'].upper()}{suffix}"


def render_gate_result(gate: dict) -> str:
    """The coverage-gate row: its verdict, the changed-line and changed-branch figures, and each assembly's share."""
    scope = (
        "packages without an integration project, unit tests"
        if gate["scope"] == "unit"
        else "packages with an integration project, unit and integration tests merged"
    )
    if gate["result"] == "skipped":
        return f"SKIPPED ({scope}): {'; '.join(gate['reasons'])}"
    floors = gate["floors"]
    changed, branches = gate["changed_lines"], gate["changed_branches"]
    changed_text = (
        f"Changed lines: {changed['line']}% ({changed['covered']}/{changed['total']}, floor {floors['line']:g}%)"
        if changed["total"]
        else "Changed lines: not applicable (0 executable changed lines)"
    )
    branch_text = (
        f"Changed branches: {branches['branch']}% ({branches['covered']}/{branches['total']}, floor {floors['branch']:g}%)"
        if branches["total"]
        else "Changed branches: not applicable (0 changed branches)"
    )
    parts = [f"{gate['result'].upper()} ({scope})", changed_text, branch_text]
    parts += [
        f"{row['assembly']}: {row['lines']} changed lines, {row['line']}% line, "
        f"{str(row['branch']) + '% branch' if row.get('branches') else 'no changed branches'}"
        for row in gate["by_assembly"]
    ]
    return " · ".join(parts)


def render_gate(gate: dict | None) -> list[str]:
    """What the coverage-gate row cannot hold: the unit floor, deferred packages, reasons, and uncovered lines."""
    if not gate or gate["result"] == "skipped":
        return []
    lines: list[str] = []
    floors = gate["floors"]
    if gate["unit_floor"]:
        lines += ["", f"Unit floor ({floors['unit']:g}% line, packages without an integration project):", ""]
        lines += [f"- {row['assembly']}: {row['line'] if row['line'] is not None else 'not loaded'}% {'PASS' if row['pass'] else 'FAIL'}" for row in gate["unit_floor"]]
    if gate["deferred_to_integration"]:
        lines += ["", "Held to the changed-line floor by `make test-affected-integration`, not here: " + ", ".join(f"`{name}`" for name in gate["deferred_to_integration"]) + "."]
    detail = [f"- **{reason}**" for reason in gate["reasons"]]
    if gate["result"] == "warn":
        detail.append(
            "- Add the tests, or explain each miss in a sentence of the PR description "
            "(AGENTS.md: glue code, integration-only behavior, an unreachable branch, or test cost above the risk)."
        )
    detail += [f"- uncovered: {entry}" for entry in gate["uncovered"][:MAX_LISTED]]
    if len(gate["uncovered"]) > MAX_LISTED:
        detail.append(f"- ... {len(gate['uncovered']) - MAX_LISTED} more files in summary.json")
    if detail:
        lines += ["", f"Coverage gate: {gate['result'].upper()}", ""] + detail
    return lines


# What to run to repeat a failed non-test stage on its own; the module rerun covers only unit-tests.
STAGE_RERUN = {
    "format": "make format-check-changed (make format-changed writes the fix)",
    "locks": "make check-locks (make restore writes the fix)",
    "test-discipline": "make test-discipline (its message names each file, rule, and fix)",
    "restore": "make restore, then make build-affected",
    "build": "make build-affected",
    "analyzers": "make quality-analyzers-affected",
    "coverage-merge": "make verify-affected",
    "affected-selection": "make verify-affected AFFECTED_BASE=origin/main",
    "coverage-gate": "add tests for the uncovered changed lines summary.md lists, then make verify-affected (or make test-affected-integration for a package with an integration project)",
}


def analyzers_clean(directory: Path) -> int:
    affected_path = directory / "affected.json"
    affected = json.loads(affected_path.read_text(encoding="utf-8")) if affected_path.exists() else {}
    findings = analyzer_findings(directory, [str(Path(p).parent) + "/" for p in affected.get("changed_projects", [])])
    for finding in findings[:20]:
        print(f"[proof] {finding['severity']} {finding['id']} {finding['file']}:{finding['line']} {finding['message']}", file=sys.stderr)
    return 1 if findings else 0


def reuse_bundle(directory: Path, root: Path, key: str) -> int:
    """Write DIRECTORY's summary from the newest passing bundle of its kind that proved the same input key.

    Exit 1 when none did, so the target runs its stages. Only a pass is reused: a failure can be a flaky test, and
    re-running it is how the author finds out. The summary names the commit that ran the stages, so a PR that cites a
    reused proof still says where the evidence came from.
    """
    if not key:
        return 1
    kind = directory.name.rsplit("-", 1)[-1]
    for bundle in sorted(root.glob(f"*-{kind}"), reverse=True):
        path = bundle / "summary.json"
        if bundle.resolve() == directory.resolve() or not path.is_file():
            continue
        try:
            earlier = json.loads(path.read_text(encoding="utf-8"))
        except json.JSONDecodeError:
            continue
        if earlier.get("input_key") != key or earlier.get("verdict") != "pass":
            continue
        affected_path = directory / "affected.json"
        affected = json.loads(affected_path.read_text(encoding="utf-8")) if affected_path.exists() else {}
        # A reuse of a reuse still points at the run that executed the stages.
        origin = earlier.get("reused_from") or {"bundle": relative(str(bundle)), "commit": earlier["commit"], "generated_at": earlier["generated_at"]}
        summary = earlier | {
            "generated_at": datetime.now(timezone.utc).isoformat(timespec="seconds"),
            "commit": git("rev-parse", "HEAD"),
            "dirty": bool(git("status", "--porcelain")),
            "base": affected.get("base", earlier.get("base")),
            "reused_from": origin,
        }
        directory.mkdir(parents=True, exist_ok=True)
        (directory / "summary.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
        (directory / "summary.md").write_text(render_markdown(summary), encoding="utf-8")
        print(f"[proof] reused {origin['bundle']}: commit {origin['commit'][:12]} proved the same inputs", file=sys.stderr)
        return 0
    return 1


# Per-module reuse. A bundle that ran `project-graph.py module-keys` records, per test module, the key of the inputs its
# result depends on, whether it passed, its TRX, and its gzipped Cobertura report. A later run skips a module whose key
# matches an earlier pass, so a review fix in one package reruns only the modules that compile that package.
MODULE_KEYS = "module-keys.json"
# The skip reason the Makefile records when every module of a suite reused an earlier pass.
REUSED_SKIP_PREFIX = "reused:"
MODULE_RESULTS = "module-results.json"
REUSED_MODULES = "reused.json"
REUSED_TESTS = "reused-tests"
REUSED_COVERAGE = "coverage-reused"
MODULE_COVERAGE = Path("coverage") / "modules"
TEST_SUITES = ("unit-tests", "integration-tests")
COVERAGE_FILE = re.compile(r"[0-9a-f-]{36}\.cobertura\.xml")


def trx_module(trx: Path) -> str:
    return re.sub(r"_net[\d.]+_\w+$", "", trx.stem)


def read_json(path: Path) -> dict:
    return json.loads(path.read_text(encoding="utf-8")) if path.is_file() else {}


def keep_module_coverage(directory: Path) -> int:
    """Gzip each keyed module's root Cobertura report into coverage/modules/ before the merge stage deletes it.

    MTP names a module's report by a GUID; the module's TRX names that file, which is how the report finds its module.
    """
    keys = read_json(directory / MODULE_KEYS)
    if not keys:
        return 0
    wanted = {PurePosixPath(project).stem for project in keys}
    target = directory / MODULE_COVERAGE
    for suite in TEST_SUITES:
        for trx in sorted((directory / suite).glob("*.trx")):
            module = trx_module(trx)
            match = COVERAGE_FILE.search(trx.read_text(encoding="utf-8", errors="replace"))
            report = directory / suite / match.group(0) if match else None
            if module not in wanted or report is None or not report.is_file():
                continue
            target.mkdir(parents=True, exist_ok=True)
            with report.open("rb") as source, gzip.open(target / f"{module}.cobertura.xml.gz", "wb") as sink:
                shutil.copyfileobj(source, sink)
    return 0


def write_module_results(directory: Path, modules: list[TestModule]) -> None:
    """Record each keyed module's outcome, so a later run can reuse a pass. A module with no TRX crashed or never ran,
    and a later run must run it again."""
    keys = read_json(directory / MODULE_KEYS)
    if not keys:
        return
    reused = read_json(directory / REUSED_MODULES)
    by_name = {module.module: module for module in modules}
    trx_by_name = {trx_module(trx): trx for trx in directory.rglob("*.trx")}
    origin = {"bundle": relative(str(directory)), "commit": git("rev-parse", "HEAD"), "generated_at": datetime.now(timezone.utc).isoformat(timespec="seconds")}
    results: dict[str, dict[str, object]] = {}
    for project, key in keys.items():
        name = PurePosixPath(project).stem
        module = by_name.get(name)
        trx = trx_by_name.get(name)
        if module is None or trx is None:
            continue
        coverage_file = directory / MODULE_COVERAGE / f"{name}.cobertura.xml.gz"
        results[project] = {
            "key": key,
            # A module whose every test skipped (the Service Bus suites without a connection string) proved nothing,
            # so it is recorded as skipped and never reused: the next run may have the setting that makes it run.
            "outcome": "fail" if module.failed else ("pass" if module.passed else "skipped"),
            "trx": trx.relative_to(directory).as_posix(),
            "coverage": coverage_file.relative_to(directory).as_posix() if coverage_file.is_file() else "",
            # A reuse of a reuse still points at the run that executed the module.
            "origin": reused.get(project, origin),
        }
    (directory / MODULE_RESULTS).write_text(json.dumps(results, indent=2, sort_keys=True) + "\n", encoding="utf-8")


def reuse_modules(directory: Path, root: Path, needs_coverage: bool) -> int:
    """Skip each selected module whose key matches a module that passed in an earlier bundle of the same gate.

    Copies the earlier TRX and coverage into this bundle, records reused.json, and rewrites the unit, integration, and
    integration-unit lists and filters to the modules left to run. Only a pass is reused, even from a bundle that failed
    overall: a failure can be a flaky test, and running it again is how the author finds out.
    """
    keys = read_json(directory / MODULE_KEYS)
    if not keys:
        return 0
    kind = directory.name.rsplit("-", 1)[-1]
    earlier = [bundle for bundle in sorted(root.glob(f"*-{kind}"), reverse=True) if bundle.resolve() != directory.resolve()]
    reused: dict[str, dict[str, object]] = {}
    for project, key in sorted(keys.items()):
        for bundle in earlier:
            result = read_json(bundle / MODULE_RESULTS).get(project)
            if not result or result.get("key") != key or result.get("outcome") != "pass":
                continue
            trx = bundle / str(result["trx"])
            coverage_gz = bundle / str(result["coverage"]) if result.get("coverage") else None
            if not trx.is_file() or (needs_coverage and (coverage_gz is None or not coverage_gz.is_file())):
                continue
            name = PurePosixPath(project).stem
            (directory / REUSED_TESTS).mkdir(parents=True, exist_ok=True)
            shutil.copyfile(trx, directory / REUSED_TESTS / trx.name)
            if needs_coverage and coverage_gz is not None:
                (directory / MODULE_COVERAGE).mkdir(parents=True, exist_ok=True)
                shutil.copyfile(coverage_gz, directory / MODULE_COVERAGE / coverage_gz.name)
                (directory / REUSED_COVERAGE).mkdir(parents=True, exist_ok=True)
                with gzip.open(coverage_gz, "rb") as source, (directory / REUSED_COVERAGE / f"{name}.cobertura.xml").open("wb") as sink:
                    shutil.copyfileobj(source, sink)
            reused[project] = dict(result["origin"])  # type: ignore[arg-type]
            break
    if not reused:
        return 0
    (directory / REUSED_MODULES).write_text(json.dumps(reused, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    for listing in ("unit", "integration", "integration-unit"):
        txt = directory / f"{listing}.txt"
        if not txt.is_file():
            continue
        remaining = [line for line in txt.read_text(encoding="utf-8").split() if line not in reused]
        skipped = [line for line in txt.read_text(encoding="utf-8").split() if line in reused]
        # The suite stage reads this to tell "every module reused" from "nothing was selected".
        (directory / f"{listing}.reused.txt").write_text("".join(f"{line}\n" for line in skipped), encoding="utf-8")
        txt.write_text("".join(f"{line}\n" for line in remaining), encoding="utf-8")
        slnf = directory / f"{listing}.slnf"
        if slnf.is_file():
            document = json.loads(slnf.read_text(encoding="utf-8"))
            document["solution"]["projects"] = [p for p in document["solution"]["projects"] if p not in reused]
            slnf.write_text(json.dumps(document, indent=2) + "\n", encoding="utf-8")
    commits = sorted({str(origin["commit"])[:12] for origin in reused.values()})
    print(f"[proof] reused {len(reused)} of {len(keys)} test module(s) whose inputs match an earlier pass (commit {', '.join(commits)})", file=sys.stderr)
    return 0


def latest_bundle(root: Path) -> Path | None:
    # Bundle names start with a UTC timestamp, so name order is run order.
    bundles = sorted(
        path
        for path in root.glob("*")
        if path.name.endswith(("-verify", "-test", "-integration")) and (path / "summary.json").is_file()
    )
    return bundles[-1] if bundles else None


def failed_projects(bundle: Path | None, root: Path) -> int:
    """A narrow fix proves itself on the modules that failed; the full gate runs once at the end."""
    if bundle is None:
        bundle = latest_bundle(root)
        if bundle is None:
            print(
                f"[proof] no verify-affected, test-affected, or test-affected-integration bundle under {root}. Run: make verify-affected",
                file=sys.stderr,
            )
            return 1
    summary = json.loads((bundle / "summary.json").read_text(encoding="utf-8"))
    # An integration bundle runs integration-unit.txt and integration.txt; the others run unit.txt.
    by_module: dict[str, str] = {}
    for listing in ("unit.txt", "integration-unit.txt", "integration.txt"):
        path = bundle / listing
        if path.exists():
            by_module.update({Path(line).stem: line for line in path.read_text(encoding="utf-8").split()})
    projects: list[str] = []
    for module in summary["tests"]["modules"]:
        if not module["failed"]:
            continue
        name = module["module"]
        project = by_module.get(name, f"tests/{name}/{name}.csproj")
        if not (REPO_ROOT / project).is_file():
            print(f"[proof] {name} failed, but no test project was found for it at {project}", file=sys.stderr)
            return 1
        projects.append(project)

    stages = {stage["name"]: stage["exit_code"] for stage in summary["stages"]}
    test_stages = ("unit-tests", "integration-tests")
    others = [name for name, code in stages.items() if code > 0 and name not in test_stages]
    print(f"[proof] {bundle}: verdict {summary['verdict']}, {len(projects)} failed test module(s)", file=sys.stderr)
    for name in others:
        rerun = STAGE_RERUN.get(name, f"make {name}-test" if name.startswith("dashboard-") else "make verify-affected")
        print(f"[proof]   stage {name} failed; re-run it with: {rerun}", file=sys.stderr)
    crashed = [name for name in test_stages if stages.get(name, 0) > 0]
    if crashed and not projects:
        # A module that crashed or timed out leaves no failed result to select.
        for name in crashed:
            print(f"[proof]   {name} failed without a failed test result (crash or timeout); read {name}.log", file=sys.stderr)
        return 1
    if not projects:
        if not others:
            print("[proof]   nothing failed; nothing to re-run", file=sys.stderr)
        return 1 if others else 0
    print("\n".join(projects))
    return 0


BUNDLE_NAME = re.compile(r"^\d{8}T\d{6}Z-(?P<kind>[a-z][a-z0-9-]*)$")


def prune_bundles(root: Path, keep: int, starting: Path | None) -> int:
    """Keep the newest `keep` bundles of each kind, counting the run about to start, and delete the older ones.

    Every proof target writes a new bundle and nothing else removed one, so a long-lived worktree piled up tens of
    gigabytes of results nobody reads again. Only directories named like a bundle are touched.
    """
    if keep <= 0 or not root.is_dir():
        return 0
    by_kind: dict[str, list[Path]] = {}
    for path in root.iterdir():
        match = BUNDLE_NAME.match(path.name)
        if match and path.is_dir() and (starting is None or path.name != starting.name):
            by_kind.setdefault(match["kind"], []).append(path)
    starting_kind = BUNDLE_NAME.match(starting.name)["kind"] if starting and BUNDLE_NAME.match(starting.name) else None
    removed = 0
    for kind, bundles in by_kind.items():
        # Bundle names start with a UTC timestamp, so name order is run order.
        allowed = keep - 1 if kind == starting_kind else keep
        for stale in sorted(bundles, reverse=True)[allowed:]:
            shutil.rmtree(stale, ignore_errors=True)
            removed += 1
    if removed:
        print(f"[proof] removed {removed} older proof bundle(s) under {root}; PROOF_KEEP={keep} per kind", file=sys.stderr)
    return 0


# SARIF levels the compiler writes, by the dotnet format severity they match; "none" is hidden and never reported.
SARIF_SEVERITY = {"error": "error", "warning": "warning", "note": "info"}
SEVERITY_RANK = {"hidden": 0, "info": 1, "warn": 2, "warning": 2, "error": 3}
# A log written by the compile that produced the assembly lands within moments of it; a later compile that ran
# without the log (a plain `make build`) leaves the assembly newer than this.
ERROR_LOG_SLACK_SECONDS = 5.0


def build_error_logs(project: Path, configuration: str) -> list[Path] | None:
    """The compiler logs of the project's last compile, or None when any is missing or older than its assembly."""
    logs = sorted((project.parent / "obj" / configuration).glob("*/analyzers.sarif"))
    if not logs:
        return None
    for log in logs:
        assemblies = [path.stat().st_mtime for path in log.parent.glob("*.dll")]
        if not assemblies or max(assemblies) - log.stat().st_mtime > ERROR_LOG_SLACK_SECONDS:
            return None
    return logs


def error_log_findings(logs: list[Path], severity: str, diagnostics: set[str]) -> list[dict[str, object]]:
    """Unsuppressed results of the given compiler logs, shaped like dotnet format's report so summarize reads both."""
    floor = SEVERITY_RANK.get(severity, 0)
    documents: dict[str, list[dict[str, object]]] = {}
    seen: set[tuple[str, int, int, str]] = set()
    for log in logs:
        for run in json.loads(log.read_text(encoding="utf-8")).get("runs", []):
            for result in run.get("results", []):
                level = SARIF_SEVERITY.get(result.get("level", "warning"))
                rule = result.get("ruleId", "")
                # Compiler diagnostics (CS*) are the build stage's to report; this stage reports analyzers only.
                if level is None or result.get("suppressions") or SEVERITY_RANK[level] < floor or rule.startswith("CS"):
                    continue
                if diagnostics and rule not in diagnostics:
                    continue
                locations = result.get("locations") or [{}]
                physical = locations[0].get("physicalLocation", {})
                uri = physical.get("artifactLocation", {}).get("uri", "")
                file = uri.removeprefix("file://")
                region = physical.get("region", {})
                line, column = int(region.get("startLine", 0)), int(region.get("startColumn", 0))
                if (file, line, column, rule) in seen:
                    continue
                seen.add((file, line, column, rule))
                message = result.get("message", {}).get("text", "")
                documents.setdefault(file, []).append(
                    {"LineNumber": line, "CharNumber": column, "DiagnosticId": rule, "FormatDescription": f"{level} {rule}: {message}"}
                )
    return [{"FilePath": file, "FileChanges": changes} for file, changes in sorted(documents.items())]


def analyze_changed(run: Path, configuration: str, severity: str, diagnostics: list[str], fallback: list[str]) -> int:
    """Report the changed projects' analyzer findings from their build's compiler logs.

    The build stage already ran every analyzer on these projects, so reading its logs replaces a second compile
    under dotnet format. A project whose logs are missing or older than its assembly (built outside the proof
    targets since) is analyzed with the fallback command instead. Exits 2 on any finding, as dotnet format does.
    """
    projects = [REPO_ROOT / line for line in (run / "changed.txt").read_text(encoding="utf-8").split()]
    wanted = {rule for item in diagnostics for rule in item.replace(",", " ").split()}
    findings: list[dict[str, object]] = []
    stale: list[Path] = []
    for project in projects:
        logs = build_error_logs(project, configuration)
        if logs is None:
            stale.append(project)
        else:
            findings.extend(error_log_findings(logs, severity, wanted))
    report_dir = run / "analyzers" / "build"
    report_dir.mkdir(parents=True, exist_ok=True)
    (report_dir / "format-report.json").write_text(json.dumps(findings, indent=1), encoding="utf-8")
    print(f"[analyzers] {len(projects) - len(stale)} project(s) read from the build's compiler logs", file=sys.stderr)
    worst = 2 if any(document["FileChanges"] for document in findings) else 0
    for index, project in enumerate(stale, start=1):
        print(f"[analyzers] {project.relative_to(REPO_ROOT)}: no current compiler log; running dotnet format analyzers", file=sys.stderr)
        command = [*fallback, str(project), "--report", str(run / "analyzers" / f"fallback-{index}")]
        worst = max(worst, subprocess.run(command, cwd=REPO_ROOT, check=False).returncode)
    return worst


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    run = commands.add_parser("run", help="run and record one stage")
    run.add_argument("--dir", required=True, type=Path)
    run.add_argument("--name", required=True)
    run.add_argument("--containers", action="store_true", help="also meter the machine's test containers while the stage runs")
    run.add_argument("stage_command", nargs=argparse.REMAINDER, help="command after --")
    skip = commands.add_parser("skip", help="record a stage that did not run, and why")
    skip.add_argument("--dir", required=True, type=Path)
    skip.add_argument("--name", required=True)
    skip.add_argument("--reason", required=True)
    summary = commands.add_parser("summarize", help="write summary.json and summary.md")
    summary.add_argument("--dir", required=True, type=Path)
    summary.add_argument(
        "--coverage-gate",
        choices=("none", "unit", "integration"),
        default="none",
        help="hold the change to the coverage floors: packages without an integration project on unit tests (unit), or packages with one on merged unit and integration coverage (integration)",
    )
    summary.add_argument("--unit-floor", type=float, default=DEFAULT_FLOORS["unit"], help="assembly line %% from unit tests")
    summary.add_argument("--line-floor", type=float, default=DEFAULT_FLOORS["line"], help="changed-line coverage %%")
    summary.add_argument("--branch-floor", type=float, default=DEFAULT_FLOORS["branch"], help="changed-branch coverage %%")
    summary.add_argument(
        "--coverage-gate-mode",
        choices=("warn", "fail"),
        default="warn",
        help="warn: report a miss and keep the proof passing (comply or explain); fail: a miss fails the proof",
    )
    summary.add_argument("--input-key", default="", help="the bundle's `project-graph.py input-key`, recorded so a later run can reuse it")
    reuse = commands.add_parser("reuse", help="write DIR's summary from an earlier passing bundle with the same input key; exit 1 when none")
    reuse.add_argument("--dir", required=True, type=Path)
    reuse.add_argument("--root", type=Path, default=REPO_ROOT / "artifacts" / "proof", help="where the bundles live")
    reuse.add_argument("--key", required=True)
    reuse_mods = commands.add_parser("reuse-modules", help="skip each module whose module key matches an earlier pass; rewrite the unit and integration lists to the rest")
    reuse_mods.add_argument("--dir", required=True, type=Path)
    reuse_mods.add_argument("--root", type=Path, default=REPO_ROOT / "artifacts" / "proof", help="where the bundles live")
    reuse_mods.add_argument("--coverage", choices=("true", "false"), default="false", help="true: reuse only modules whose earlier run kept coverage")
    needed = commands.add_parser("coverage-needed", help="exit 3 when the change edits no src/ code the coverage settings measure, so a report could judge nothing")
    needed.add_argument("--dir", required=True, type=Path)
    cov_settings = commands.add_parser("coverage-settings", help="write a runsettings file scoped to the changed src/ assemblies")
    cov_settings.add_argument("--dir", required=True, type=Path)
    cov_settings.add_argument("--base-settings", required=True, type=Path)
    cov_settings.add_argument("--out", required=True, type=Path)
    keep = commands.add_parser("keep-coverage", help="gzip each keyed module's Cobertura report into coverage/modules/ before the merge deletes it")
    keep.add_argument("--dir", required=True, type=Path)
    clean = commands.add_parser("analyzers-clean", help="exit 1 when the bundle's analyzer stage reported a visible finding")
    clean.add_argument("--dir", required=True, type=Path)
    failed = commands.add_parser("failed", help="print the test projects that failed in a bundle")
    failed.add_argument("--dir", type=Path, help="bundle to read (default: the latest -verify, -test, or -integration bundle under --root)")
    failed.add_argument("--root", type=Path, default=REPO_ROOT / "artifacts" / "proof", help="where the bundles live")
    prune = commands.add_parser("prune", help="delete all but the newest bundles of each kind")
    prune.add_argument("--root", type=Path, default=REPO_ROOT / "artifacts" / "proof", help="where the bundles live")
    prune.add_argument("--keep", type=int, required=True, help="bundles to keep per kind, counting --starting; 0 keeps all")
    prune.add_argument("--starting", type=Path, help="the bundle about to be written; it counts toward its kind's quota")
    analyzers = commands.add_parser("analyzers", help="report the changed projects' analyzer findings from their build's compiler logs")
    analyzers.add_argument("--dir", required=True, type=Path)
    analyzers.add_argument("--configuration", required=True)
    analyzers.add_argument("--severity", default="hidden", help="lowest severity reported: hidden, info, warn or error")
    analyzers.add_argument("--diagnostics", nargs="*", default=[], help="report only these diagnostic ids")
    analyzers.add_argument("fallback", nargs=argparse.REMAINDER, help="after --: the dotnet format analyzers command a project without a current log runs")
    args = parser.parse_args()

    if args.command == "run":
        command = args.stage_command[1:] if args.stage_command[:1] == ["--"] else args.stage_command
        if not command:
            parser.error("run needs a command after --")
        return run_stage(args.dir, args.name, command, args.containers)
    if args.command == "skip":
        return skip_stage(args.dir, args.name, args.reason)
    if args.command == "analyzers":
        fallback = args.fallback[1:] if args.fallback[:1] == ["--"] else args.fallback
        if not fallback:
            parser.error("analyzers needs the fallback command after --")
        return analyze_changed(args.dir, args.configuration, args.severity, args.diagnostics, fallback)
    if args.command == "prune":
        return prune_bundles(args.root, args.keep, args.starting)
    if args.command == "failed":
        return failed_projects(args.dir, args.root)
    if args.command == "analyzers-clean":
        return analyzers_clean(args.dir)
    if args.command == "reuse-modules":
        return reuse_modules(args.dir, args.root, args.coverage == "true")
    if args.command == "keep-coverage":
        return keep_module_coverage(args.dir)
    if args.command == "coverage-needed":
        return coverage_needed(args.dir)
    if args.command == "coverage-settings":
        return write_coverage_settings(args.dir, args.base_settings, args.out)
    if args.command == "reuse":
        return reuse_bundle(args.dir, args.root, args.key)
    floors = {"unit": args.unit_floor, "line": args.line_floor, "branch": args.branch_floor}
    return summarize(args.dir, args.coverage_gate, floors, args.coverage_gate_mode == "fail", args.input_key)


if __name__ == "__main__":
    sys.exit(main())
