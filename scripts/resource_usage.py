"""CPU time and simultaneous memory of a command, of what it leaves running, and of the test containers it uses.

Standard library only, Linux and macOS, Python 3.9 or later. Several repositories carry this file unchanged, and its
test compares it with the digest of the released text: change it where it is maintained, then copy both files again.

- CPU is what the kernel charged each command and every descendant it waited for (`wait4`), plus the last reading of
  each descendant that outlived its parent or still runs at the end: a compiler server detaches, so no `wait4` ever
  returns its time. A process that ends together with its parent, as MSBuild's workers do, is waited for by nobody
  either, so when a sample misses both, what the parent above them did not collect is charged. A process that was
  orphaned and ended between two samples is missed.
- Memory is the sum, at one instant, of what each live process holds that no other process can supply: anonymous,
  shared-anonymous and swapped pages split by their number of mappings on Linux (PSS), and `phys_footprint` on macOS.
  Clean file pages are left out on both, because the kernel drops them under pressure and several processes map the
  same ones, so adding up RSS would count a shared runtime once per process.
- Peaks of stages that run at the same time do not add up to the peak of the whole, so a run measures itself. It also
  counts what an earlier stage left running, found by the RUN_MARKER it inherited. macOS hides the environment of its
  own binaries (/bin, /usr/bin), so a detached one counts only in the run that saw it under its parent.
- Test containers run under the Docker daemon, outside the tree. A run that asks for them is charged a shared server
  while one of its own processes holds the Headless lease on it. No lease names the owner of any other container, so a
  run is charged each one started since the run began, whoever started it. Two runs that use one server at the same
  time are each charged all of it, so compare runs only on an idle machine. A server older than the run is charged
  from the first sample on, and a container that is removed takes along what it spent after the last one.
- The C# compiler server serves every checkout of the user. The run that started it is charged for it. A server
  started elsewhere mixes other checkouts' work into its counters, so its CPU is reported beside the total, never
  inside it.
"""

from __future__ import annotations

import ctypes
import ctypes.util
import json
import os
import socket
import struct
import subprocess
import sys
import threading
import time
from collections.abc import Callable, Iterable, Iterator
from contextlib import contextmanager
from dataclasses import dataclass, field, replace

SAMPLE_SECONDS = 0.5
# Several stages of one gate each run a sampler, so the interval grows until this one takes at most this share of a core.
SAMPLING_SHARE = 0.04
# An exact read walks a process's page tables: 100 ms for 3 GB, which stretched the interval to seconds and missed the
# peak. The kernel's counters cost a five-hundredth of that, so they carry the last exact read until a process grew or
# shrank by this much. A process that shares more than this much of its memory is also read again without such a change.
REREAD_CHANGE = 0.1
RUN_MARKER = "RESOURCE_USAGE_RUN"
CONTAINER_LABEL = "org.testcontainers=true"
SHARED_LABEL = "org.headless.testing.shared"
SESSION_LABEL = "org.testcontainers.session-id"
# A volume each test process keeps while it uses a shared server: `SharedTestContainers` in Headless.Testing.Testcontainers.
LEASE_LABEL = "org.headless.testing.shared.lease"
LEASE_PID_LABEL = "org.headless.testing.shared.pid"
COMPILER_SERVER = "VBCSCompiler"
TOP_HOLDERS = 12

Identity = tuple[int, int]


@dataclass(frozen=True)
class Process:
    pid: int
    parent: int
    started: int
    # Its own time and that of the children it has waited for.
    cpu_seconds: float
    name: str
    own_cpu_seconds: float = 0.0
    # It ended, and its parent has yet to wait for it.
    zombie: bool = False

    @property
    def identity(self) -> Identity:
        # A pid alone can be reused during a long run.
        return self.pid, self.started

    @property
    def collected(self) -> float:
        return self.cpu_seconds - self.own_cpu_seconds


class LinuxProcesses:
    _tick = os.sysconf("SC_CLK_TCK") if hasattr(os, "sysconf") else 100

    def snapshot(self) -> dict[int, Process]:
        found: dict[int, Process] = {}
        for entry in os.listdir("/proc"):
            if not entry.isdigit():
                continue
            try:
                with open(f"/proc/{entry}/stat", encoding="utf-8", errors="replace") as stat:
                    text = stat.read()
            except OSError:
                continue
            # The name is in parentheses and may itself hold spaces or parentheses.
            opened, closed = text.index("("), text.rindex(")")
            fields = text[closed + 2 :].split()
            pid = int(entry)
            # utime and stime, then the same for children already waited for.
            own, collected = (sum(map(int, fields[at : at + 2])) / self._tick for at in (11, 13))
            found[pid] = Process(pid, int(fields[1]), int(fields[19]), own + collected, text[opened + 1 : closed], own, fields[0] == "Z")
        return found

    def bound(self, pid: int) -> int:
        """At least `memory`, from counters: it counts a page once per mapping, and reads no page table."""
        try:
            with open(f"/proc/{pid}/status", encoding="utf-8", errors="replace") as status:
                lines = status.read().splitlines()
        except OSError:
            return 0
        return 1024 * sum(int(line.split()[1]) for line in lines if line.startswith(("RssAnon:", "RssShmem:", "VmSwap:")))

    def memory(self, pid: int) -> int:
        try:
            with open(f"/proc/{pid}/smaps_rollup", encoding="utf-8") as rollup:
                lines = rollup.read().splitlines()[1:]
        except OSError:
            return 0
        values = {line.split(":")[0]: int(line.split()[1]) for line in lines}
        return 1024 * sum(values.get(key, 0) for key in ("Pss_Anon", "Pss_Shmem", "SwapPss"))

    def carries(self, pid: int, marker: bytes) -> bool:
        return marker in self._read(pid, "environ")

    def command(self, pid: int) -> str:
        return self._read(pid, "cmdline").replace(b"\0", b" ").decode(errors="replace").strip()

    @staticmethod
    def _read(pid: int, name: str) -> bytes:
        try:
            with open(f"/proc/{pid}/{name}", "rb") as file:
                return file.read()
        except OSError:
            return b""


class _BsdInfo(ctypes.Structure):
    _fields_ = [
        ("flags", ctypes.c_uint32), ("status", ctypes.c_uint32), ("xstatus", ctypes.c_uint32),
        ("pid", ctypes.c_uint32), ("ppid", ctypes.c_uint32), ("uid", ctypes.c_uint32),
        ("gid", ctypes.c_uint32), ("ruid", ctypes.c_uint32), ("rgid", ctypes.c_uint32),
        ("svuid", ctypes.c_uint32), ("svgid", ctypes.c_uint32), ("reserved", ctypes.c_uint32),
        ("comm", ctypes.c_char * 16), ("name", ctypes.c_char * 32), ("nfiles", ctypes.c_uint32),
        ("pgid", ctypes.c_uint32), ("pjobc", ctypes.c_uint32), ("tdev", ctypes.c_uint32),
        ("tpgid", ctypes.c_uint32), ("nice", ctypes.c_int32), ("start_sec", ctypes.c_uint64),
        ("start_usec", ctypes.c_uint64),
    ]  # fmt: skip


class _ResourceInfo(ctypes.Structure):
    # rusage_info_v1 of <sys/resource.h>: every field is 64 bits after the 16-byte UUID.
    _fields_ = [
        ("uuid", ctypes.c_uint8 * 16),
        *(
            (name, ctypes.c_uint64)
            for name in (
                "user_time", "system_time", "pkg_idle_wkups", "interrupt_wkups", "pageins", "wired_size",
                "resident_size", "phys_footprint", "proc_start", "proc_exit", "child_user_time",
                "child_system_time", "child_pkg_idle_wkups", "child_interrupt_wkups", "child_pageins",
                "child_elapsed",
            )
        ),
    ]  # fmt: skip


class MacProcesses:
    _PIDTBSDINFO = 3
    _RUSAGE_V1 = 1
    _CTL_KERN, _KERN_PROCARGS2 = 1, 49
    _ARGUMENT_BYTES = 1 << 20

    def __init__(self) -> None:
        self._lib = ctypes.CDLL(ctypes.util.find_library("proc") or "/usr/lib/libproc.dylib", use_errno=True)

        class Timebase(ctypes.Structure):
            _fields_ = [("numer", ctypes.c_uint32), ("denom", ctypes.c_uint32)]

        base = Timebase()
        self._system = ctypes.CDLL(ctypes.util.find_library("System") or "/usr/lib/libSystem.dylib")
        self._system.mach_timebase_info(ctypes.byref(base))
        # The kernel reports these times in Mach ticks, which are nanoseconds on Intel only.
        self._seconds = base.numer / base.denom / 1e9
        # The last snapshot, each process with its start as `proc_pid_rusage` gives it.
        self._last: dict[int, tuple[int, Process]] = {}

    def _usage(self, pid: int) -> _ResourceInfo | None:
        usage = _ResourceInfo()
        return usage if self._lib.proc_pid_rusage(pid, self._RUSAGE_V1, ctypes.byref(usage)) == 0 else None

    def snapshot(self) -> dict[int, Process]:
        count = self._lib.proc_listallpids(None, 0)
        pids = (ctypes.c_int32 * (count + 64))()
        count = self._lib.proc_listallpids(pids, ctypes.sizeof(pids))
        found: dict[int, Process] = {}
        last, self._last = self._last, {}
        for pid in pids[: max(count, 0)]:
            info = _BsdInfo()
            size = ctypes.sizeof(info)
            lives = self._lib.proc_pidinfo(pid, self._PIDTBSDINFO, ctypes.c_uint64(0), ctypes.byref(info), size) == size
            usage = self._usage(pid)
            own = (usage.user_time + usage.system_time) * self._seconds if usage else 0.0
            collected = (usage.child_user_time + usage.child_system_time) * self._seconds if usage else 0.0
            if lives:
                name = (info.name or info.comm).decode(errors="replace")
                found[pid] = Process(pid, info.ppid, info.start_sec * 1_000_000 + info.start_usec, own + collected, name, own)
            elif usage and pid in last and last[pid][0] == usage.proc_start:
                # It ended and awaits its parent: the kernel still tells its time, and nothing else.
                found[pid] = replace(last[pid][1], cpu_seconds=own + collected, own_cpu_seconds=own, zombie=True)
            else:
                continue
            if usage:
                self._last[pid] = usage.proc_start, found[pid]
        return found

    def memory(self, pid: int) -> int:
        usage = self._usage(pid)
        return usage.phys_footprint if usage else 0

    # The kernel keeps the footprint as one counter, so the exact value is already the cheap one.
    bound = memory

    def carries(self, pid: int, marker: bytes) -> bool:
        return marker in self._arguments(pid)

    def command(self, pid: int) -> str:
        # The number of arguments, the program's path, NUL padding, then the arguments and the environment.
        raw = self._arguments(pid)
        if len(raw) < 4:
            return ""
        _, _, rest = raw[4:].partition(b"\0")
        arguments = rest.lstrip(b"\0").split(b"\0")[: struct.unpack("i", raw[:4])[0]]
        return b" ".join(arguments).decode(errors="replace")

    def _arguments(self, pid: int) -> bytes:
        name = (ctypes.c_int * 3)(self._CTL_KERN, self._KERN_PROCARGS2, pid)
        buffer = ctypes.create_string_buffer(self._ARGUMENT_BYTES)
        size = ctypes.c_size_t(self._ARGUMENT_BYTES)
        if self._system.sysctl(name, 3, buffer, ctypes.byref(size), None, ctypes.c_size_t(0)) != 0:
            return b""
        return buffer.raw[: size.value]


@dataclass(frozen=True)
class Container:
    image: str
    memory_bytes: int
    cpu_seconds: float
    # The processes that use it; None when no lease tells.
    users: frozenset[int] | None = None
    # When it was created, in seconds since the epoch, on the Docker host's clock.
    created: int = 0


class Containers:
    """Memory now and CPU so far of each running test container, by id; nothing when no daemon answers."""

    def __init__(self) -> None:
        self._socket = self._find_socket()
        # Why the last reading failed. A later one makes up for it, because a container's CPU only ever adds up.
        self.unread = ""

    @staticmethod
    def _find_socket() -> str | None:
        host = os.environ.get("DOCKER_HOST", "")
        if not host:
            try:
                command = ["docker", "context", "inspect", "--format", "{{.Endpoints.docker.Host}}"]
                host = subprocess.run(command, capture_output=True, text=True, check=False, timeout=10).stdout.strip()
            except (OSError, subprocess.TimeoutExpired):
                return None
        return host.removeprefix("unix://") if host.startswith("unix://") else None

    def _get(self, path: str) -> object:
        """One request over the daemon's socket."""
        # Imported here because it takes 35 ms, and most stages use no container.
        import http.client

        assert self._socket is not None
        connection = http.client.HTTPConnection("localhost")
        connection.sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        try:
            connection.sock.settimeout(5)
            connection.sock.connect(self._socket)
            connection.request("GET", path, headers={"Connection": "close"})
            reply = connection.getresponse()
            return json.loads(reply.read()) if reply.status == 200 else None
        except http.client.HTTPException as error:
            raise OSError(f"unreadable answer: {error!r}") from error
        finally:
            connection.close()

    def _labelled(self, path: str, label: str) -> object:
        filters = json.dumps({"label": [label]}).replace('"', "%22").replace(" ", "")
        return self._get(f"{path}?filters={filters}")

    def _users(self) -> dict[str, set[int]]:
        """The processes that use each shared server, by its name, and each Testcontainers session, by its id."""
        users: dict[str, set[int]] = {}
        listed = self._labelled("/volumes", LEASE_LABEL)
        for volume in (listed.get("Volumes") if isinstance(listed, dict) else None) or []:
            labels = volume["Labels"]
            if (pid := labels.get(LEASE_PID_LABEL, "")).isdigit():
                for used in filter(None, (labels[LEASE_LABEL], labels.get(SESSION_LABEL))):
                    users.setdefault(used, set()).add(int(pid))
        return users

    def snapshot(self) -> dict[str, Container]:
        if self._socket is None:
            return {}
        found: dict[str, Container] = {}
        try:
            listed = self._labelled("/containers/json", CONTAINER_LABEL)
            # Read after the containers: a process takes its lease before it starts the server.
            users = self._users()
            for container in listed if isinstance(listed, list) else []:
                stats = self._get(f"/containers/{container['Id']}/stats?stream=false&one-shot=true")
                # One that is stopping answers with either part empty.
                if not isinstance(stats, dict) or not (memory := stats.get("memory_stats")) or not (spent := (stats.get("cpu_stats") or {}).get("cpu_usage")):
                    continue
                # Page cache is reclaimable, as clean file pages are for a process.
                detail = memory.get("stats") or {}
                held = memory.get("usage", 0) - detail.get("inactive_file", 0) - detail.get("active_file", 0)
                cpu = spent["total_usage"] / 1e9
                labels = container["Labels"]
                shared = labels.get(SHARED_LABEL) == "true"
                using = users.get(container["Names"][0].lstrip("/"), set()) if shared else users.get(labels.get(SESSION_LABEL))
                found[container["Id"]] = Container(container["Image"].rsplit("/", 1)[-1], max(held, 0), cpu, None if using is None else frozenset(using), container["Created"])
        except (FileNotFoundError, ConnectionRefusedError):
            # No daemon runs, so there is no container either.
            self.unread = ""
        except (OSError, ValueError, KeyError) as error:
            self.unread = f"test containers not read: {type(error).__name__}: {error}"
        else:
            self.unread = ""
        return found


@dataclass
class Usage:
    """What one stage, or one whole run, cost."""

    cpu_seconds: float = 0.0
    container_cpu_seconds: float = 0.0
    peak_memory_bytes: int = 0
    # The most the command's processes held without the containers, which other runs may share: the figure to hold
    # against a limit. It can come from another instant than the peak above.
    peak_process_bytes: int = 0
    # The largest holders at the peak, so a high number names its cause.
    peak_holders: list[tuple[str, int]] = field(default_factory=list)
    # Each process's own time by name, largest first, from the samples: a process shorter than the interval between two
    # has none here, so these add up to less than `cpu_seconds`.
    cpu_by_name: list[tuple[str, float]] = field(default_factory=list)
    # The most the processes of each name held at one moment, whenever that was, so a name counts even when it was small
    # at the peak of the whole. It costs no exact read, so pages shared after a fork can count twice.
    peak_by_name: dict[str, int] = field(default_factory=dict)
    # How many processes the samples saw, how many containers the run used, and how many of those started during it.
    processes: int = 0
    containers: int = 0
    containers_started: int = 0
    # The longest time nothing was read: a peak shorter than this may be missing.
    longest_gap_seconds: float = 0.0
    # What a compiler server this run did not start spent meanwhile, part of it possibly on this run's builds.
    other_compiler_cpu_seconds: float = 0.0
    # Why the numbers are not to be trusted; empty when the measurement held.
    error: str = ""

    def exceeded_by(self, processes: int, containers: int) -> bool:
        """Whether a sample that held this much sets either peak."""
        return processes > self.peak_process_bytes or processes + containers > self.peak_memory_bytes


class Scope:
    """The processes one stage started, or with a marker every process of the run, and the containers it used."""

    def __init__(self, monitor: Monitor, *, containers: bool, marker: bytes) -> None:
        self._monitor = monitor
        self.containers = containers
        self.marker = marker
        self.usage = Usage()
        self._roots: set[int] = set()
        # Every process ever seen in the scope, as last read.
        self._members: dict[Identity, Process] = {}
        self._detached: set[Identity] = set()
        self._alive: set[Identity] = set()
        # Those of the last two samples: a lease is read just before the processes, so its owner may be gone from the last.
        self._recent: set[int] = set()
        # The last sample by the process each tree hangs from, to notice what nobody waited for.
        self._trees: dict[Identity, dict[Identity, Process]] = {}
        # What `wait4` said of each command since that sample.
        self._finished: dict[int, float] = {}
        self._uncollected = 0.0
        self._other_compilers: dict[Identity, Process] = {}
        # What was already spent when the scope opened, by processes and containers of an earlier stage or run.
        self._before: dict[Identity, Process] = {}
        self._container_spent: dict[str, float] = {}
        self._containers_used: dict[str, bool] = {}
        self._opened = int(time.time())
        self._sampled = time.monotonic()

    def watch(self, process: subprocess.Popen) -> None:
        """Count PROCESS and everything it starts."""
        self._monitor.watch(self, process.pid)

    def wait(self, process: subprocess.Popen) -> int:
        """`process.wait()` that also keeps what the kernel charged the command and every descendant it waited for."""
        return self._monitor.wait(self, process)

    def ended(self, pid: int, cpu_seconds: float) -> None:
        """The same for a caller that waited for the command itself, with what the kernel charged it."""
        self._monitor.ended(self, pid, cpu_seconds)

    def add_root(self, pid: int) -> None:
        self._roots.add(pid)
        # A sample may have met it or its child by the marker first, as a process nobody waits for. Its caller does.
        self._detached -= {identity for identity in self._alive if pid in (identity[0], self._members[identity].parent)}

    def finish_root(self, pid: int, cpu_seconds: float) -> None:
        self._roots.discard(pid)
        self._finished[pid] = cpu_seconds
        self.usage.cpu_seconds += cpu_seconds

    def begin(self, table: dict[int, Process], children: dict[int, list[int]]) -> None:
        self._before = {process.identity: process for process in table.values()}
        self.observe(table, children)

    def observe(self, table: dict[int, Process], children: dict[int, list[int]]) -> list[Process]:
        pending = [pid for pid, started in self._members if pid in table and table[pid].started == started]
        pending += [pid for pid in self._roots if pid in table]
        if self.marker:
            pending += [process.pid for process in table.values() if self._monitor.carries(process, self.marker)]
        seen: set[int] = set()
        while pending:
            pid = pending.pop()
            if pid not in seen:
                seen.add(pid)
                pending.extend(children.get(pid, ()))
        if self.marker:
            for process in table.values():
                if process.name == COMPILER_SERVER and process.pid not in seen:
                    self._other_compilers[process.identity] = process
        current = [table[pid] for pid in seen]
        self._recent = seen | {pid for pid, _ in self._alive}
        self._alive = {process.identity for process in current}
        for process in current:
            self._members[process.identity] = process
            if process.pid not in self._roots and process.parent not in seen:
                self._detached.add(process.identity)
            else:
                # A sample may have met it before the caller named the command that waits for it.
                self._detached.discard(process.identity)
        self._collect_orphans(table, seen)
        return current

    def _collect_orphans(self, table: dict[int, Process], seen: set[int]) -> None:
        """Charge what ended together with its parent, whose time nobody collected."""
        trees: dict[Identity, dict[Identity, Process]] = {}
        for pid in seen:
            top = pid
            while top not in self._roots and table[top].parent in seen:
                top = table[top].parent
            trees.setdefault(table[top].identity, {})[table[pid].identity] = table[pid]
        alive = {table[pid].identity for pid in seen}
        for top, before in self._trees.items():
            members = {process.pid: process for process in before.values()}
            gone = {pid for pid, process in members.items() if process.identity not in alive}
            ended = gone | {pid for pid in members if pid not in gone and table[pid].zombie}
            # What ended, by the nearest process above it that lives, or by the top when that ended too.
            branches: dict[int, list[Process]] = {}
            for pid in gone:
                above = pid
                while above in gone and above != top[0]:
                    above = members[above].parent
                branches.setdefault(above, []).append(members[pid])
            for above, branch in branches.items():
                if above in gone and above in self._roots:
                    # `wait4` has yet to say what it was charged.
                    trees[top] = {process.identity: process for process in branch}
                    continue
                # A living parent collected its child. When both went, the process above may hold the time, or nobody.
                doubtful = sum(self._spent(process) for process in branch if process.pid != top[0] and process.parent in ended)
                if not doubtful:
                    continue
                if above in gone:
                    held = self._finished.get(above, self._spent(members[above]))
                else:
                    # Only what it collected: its own work, and that of its other children, says nothing about these.
                    held = table[above].collected - members[above].collected
                self._uncollected += min(doubtful, max(0.0, sum(map(self._spent, branch)) - held))
        self._trees = trees
        self._finished.clear()

    def _spent(self, process: Process) -> float:
        before = self._before.get(process.identity)
        return process.cpu_seconds - (before.cpu_seconds if before else 0.0)

    def _own_spent(self, process: Process) -> float:
        before = self._before.get(process.identity)
        return process.own_cpu_seconds - (before.own_cpu_seconds if before else 0.0)

    def sampled(self) -> None:
        now = time.monotonic()
        self.usage.longest_gap_seconds = max(self.usage.longest_gap_seconds, now - self._sampled)
        self._sampled = now

    def charge(self, containers: dict[str, Container]) -> list[Container]:
        """The containers this scope uses now, each charged for what it spent since the last sample."""
        used = []
        for key, container in containers.items():
            started_since = container.created >= self._opened
            # An older one is first read a moment into the scope. Reading it before the command starts would hold every
            # command back while the Docker client says where its daemon is.
            before = self._container_spent.get(key, 0.0 if started_since else container.cpu_seconds)
            # Two threads can read the daemon at once and arrive here in the other order.
            spent = self._container_spent[key] = max(container.cpu_seconds, before)
            if started_since if container.users is None else container.users & self._recent:
                self.usage.container_cpu_seconds += spent - before
                self._containers_used[key] = started_since
                used.append(container)
        return used

    def held(self, by_name: dict[str, int]) -> None:
        peaks = self.usage.peak_by_name
        for name, held in by_name.items():
            peaks[name] = max(peaks.get(name, 0), held)

    def finish(self) -> Usage:
        # Nobody has waited for what is still running, whether or not its parent lives.
        uncharged = self._detached | self._alive
        self.usage.cpu_seconds += self._uncollected + sum(self._spent(self._members[identity]) for identity in uncharged)
        self.usage.other_compiler_cpu_seconds = sum(self._spent(process) for process in self._other_compilers.values())
        by_name: dict[str, float] = {}
        for process in self._members.values():
            name = self._monitor.name(process)
            by_name[name] = by_name.get(name, 0.0) + self._own_spent(process)
        self.usage.cpu_by_name = sorted(by_name.items(), key=lambda item: -item[1])
        self.usage.processes = len(self._members)
        self.usage.containers = len(self._containers_used)
        self.usage.containers_started = sum(self._containers_used.values())
        return self.usage


class Monitor:
    """Samples every open scope from one thread, so stages that run together share one pass over the process table.

    NAME turns a command line into the name its cost is reported under. Without it a process keeps the kernel's name.
    """

    def __init__(self, *, sample_seconds: float = SAMPLE_SECONDS, name: Callable[[str], str] | None = None) -> None:
        self._processes = MacProcesses() if sys.platform == "darwin" else LinuxProcesses()
        self._sample_seconds = sample_seconds
        self._name = name
        self._names: dict[tuple[Identity, str], str] = {}
        self._containers: Containers | None = None
        self._scopes: list[Scope] = []
        # The open runs, each inside the one before it.
        self._runs: list[Scope] = []
        # The scopes each command was started in: other runs may be open by the time it ends.
        self._watching: dict[int, set[Scope]] = {}
        self._carriers: dict[tuple[Identity, bytes], bool] = {}
        # Each process's last exact read: its counters then, what they counted twice, and the children it had.
        self._exact: dict[Identity, tuple[int, int, frozenset[int]]] = {}
        self._exact_seconds = 0.0
        # When the processes that share may be read exactly again although none of them changed.
        self._reread_at = 0.0
        self._lock = threading.Lock()
        self._stop = threading.Event()
        self._thread: threading.Thread | None = None
        self._error = ""

    @contextmanager
    def run(self, name: str, *, containers: bool = False) -> Iterator[Scope]:
        """Everything started until the block ends, and what earlier processes of the run NAME left alive.

        Two runs of one NAME at the same time count each other, so NAME has to be the run's own. CONTAINERS adds the test
        containers it uses.
        """
        outer = os.environ.get(RUN_MARKER)
        # A run inside another one, two gates measured together, carries both names, so each still finds its own.
        os.environ[RUN_MARKER] = f"{outer or ';'}{name};"
        try:
            with self._open(containers=containers, marker=f";{name};".encode()) as scope:
                self._runs.append(scope)
                try:
                    yield scope
                finally:
                    self._runs.remove(scope)
        finally:
            if outer is None:
                del os.environ[RUN_MARKER]
            else:
                os.environ[RUN_MARKER] = outer

    @contextmanager
    def stage(self, *, containers: bool = False) -> Iterator[Scope]:
        """What the commands the block watches start; CONTAINERS adds the test containers they use."""
        with self._open(containers=containers, marker=b"") as scope:
            yield scope

    @contextmanager
    def _open(self, *, containers: bool, marker: bytes) -> Iterator[Scope]:
        scope = Scope(self, containers=containers, marker=marker)
        with self._lock:
            self._guarded(lambda: scope.begin(*self._tables()))
            self._scopes.append(scope)
            if self._thread is None and not self._error:
                self._stop.clear()
                self._thread = threading.Thread(target=self._loop, name="resource-usage", daemon=True)
                self._thread.start()
        try:
            yield scope
        finally:
            containers_now = self._read_containers()
            with self._lock:
                self._guarded(lambda: self._sample(containers_now))
                self._scopes.remove(scope)
                thread = None if self._scopes else self._thread
                if thread is not None:
                    self._thread = None
                    self._stop.set()
            if thread is not None:
                thread.join()
            self._guarded(scope.finish)
            scope.usage.error = self._error or (self._containers.unread if scope.containers and self._containers else "")

    def watch(self, scope: Scope, pid: int) -> None:
        with self._lock:
            self._watching[pid] = {scope, *self._runs}
            for each in self._watching[pid]:
                each.add_root(pid)

    def wait(self, scope: Scope, process: subprocess.Popen) -> int:
        if not hasattr(os, "wait4"):
            return process.wait()
        _, status, spent = os.wait4(process.pid, 0)
        process.returncode = os.waitstatus_to_exitcode(status)
        self.ended(scope, process.pid, spent.ru_utime + spent.ru_stime)
        return process.returncode

    def ended(self, scope: Scope, pid: int, cpu_seconds: float) -> None:
        with self._lock:
            for each in self._watching.pop(pid, {scope, *self._runs}):
                # One that closed meanwhile has charged the command as still running.
                if each in self._scopes:
                    each.finish_root(pid, cpu_seconds)

    def carries(self, process: Process, marker: bytes) -> bool:
        # One read per process: an environment is fixed once the program starts.
        key = process.identity, marker
        if key not in self._carriers:
            self._carriers[key] = self._processes.carries(process.pid, marker)
        return self._carriers[key]

    def name(self, process: Process) -> str:
        if self._name is None:
            return process.name
        # A command line changes only when the process starts another program, and that changes the kernel's name too.
        key = process.identity, process.name
        if key not in self._names:
            command = self._processes.command(process.pid)
            self._names[key] = self._name(command) if command else process.name
        return self._names[key]

    def _tables(self) -> tuple[dict[int, Process], dict[int, list[int]]]:
        table = self._processes.snapshot()
        table.pop(os.getpid(), None)
        children: dict[int, list[int]] = {}
        for process in table.values():
            children.setdefault(process.parent, []).append(process.pid)
        return table, children

    def sample(self) -> None:
        containers = self._read_containers()
        with self._lock:
            self._guarded(lambda: self._sample(containers))

    def _read_containers(self) -> dict[str, Container]:
        """Read before the lock is taken: a daemon that hangs must not hold up a command that has ended."""
        read: dict[str, Container] = {}

        def snapshot() -> None:
            self._containers = self._containers or Containers()
            read.update(self._containers.snapshot())

        if any(scope.containers for scope in list(self._scopes)):
            self._guarded(snapshot)
        return read

    def _sample(self, containers: dict[str, Container]) -> None:
        table, children = self._tables()
        began = time.monotonic()
        due = began >= self._reread_at
        # Read once for all scopes: the counters of each process, and which ones were read exactly.
        bounds: dict[int, int] = {}
        fresh: set[int] = set()
        repeated = 0.0
        for scope in self._scopes:
            scope.sampled()
            current = scope.observe(table, children)
            if self._name is not None:
                # While they live: a command line cannot be read afterwards.
                for process in current:
                    self.name(process)
            held = [(container.image, container.memory_bytes) for container in scope.charge(containers)] if scope.containers else []
            in_containers, usage = sum(size for _, size in held), scope.usage
            for process in current:
                if process.pid not in bounds:
                    bounds[process.pid] = self._processes.bound(process.pid)
            scope.held(self._by_name(current, bounds))
            if not usage.exceeded_by(sum(bounds[process.pid] for process in current), in_containers):
                continue
            self._read_exactly([process for process in current if self._changed(process, bounds, children)], bounds, children, fresh)
            # No counter changes when a relative forks or ends, or writes to a page and so gets its own copy. Those that
            # share are read again when that is affordable, and before their last reading would set a new peak.
            if due or usage.exceeded_by(sum(self._held(process, bounds) for process in current), in_containers):
                shared = [process for process in current if process.pid not in fresh and self._shares(process)]
                repeated += self._read_exactly(shared, bounds, children, fresh)
            held += [(self.name(process), self._held(process, bounds)) for process in current]
            total = sum(size for _, size in held)
            usage.peak_process_bytes = max(usage.peak_process_bytes, total - in_containers)
            if total > usage.peak_memory_bytes:
                usage.peak_memory_bytes = total
                usage.peak_holders = _largest(held)
        self._reread_at = max(self._reread_at, began + repeated / SAMPLING_SHARE)

    def _by_name(self, processes: list[Process], bounds: dict[int, int]) -> dict[str, int]:
        held: dict[str, int] = {}
        for process in processes:
            name = self.name(process)
            held[name] = held.get(name, 0) + self._held(process, bounds)
        return held

    def _held(self, process: Process, bounds: dict[int, int]) -> int:
        """What its counters say now, less what they counted twice at its last exact read."""
        _, twice, _ = self._exact.get(process.identity, (0, 0, None))
        return max(bounds[process.pid] - twice, 0)

    def _changed(self, process: Process, bounds: dict[int, int], children: dict[int, list[int]]) -> bool:
        # A fork splits the parent's pages with the child and an exit gives them back, both without changing its counters.
        counted, _, had = self._exact.get(process.identity, (0, 0, None))
        return had != frozenset(children.get(process.pid, ())) or abs(bounds[process.pid] - counted) > counted * REREAD_CHANGE

    def _shares(self, process: Process) -> bool:
        counted, twice, _ = self._exact[process.identity]
        return twice > counted * REREAD_CHANGE

    def _read_exactly(self, processes: list[Process], bounds: dict[int, int], children: dict[int, list[int]], fresh: set[int]) -> float:
        """Read each process's page tables, and say how long that took."""
        began = time.thread_time()
        for process in processes:
            # The counters again, right before: what the process freed since they were read would pass for shared pages.
            bound = bounds[process.pid] = self._processes.bound(process.pid)
            self._exact[process.identity] = bound, max(bound - self._processes.memory(process.pid), 0), frozenset(children.get(process.pid, ()))
            fresh.add(process.pid)
        spent = time.thread_time() - began
        self._exact_seconds += spent
        return spent

    def _guarded(self, step: Callable[[], object]) -> None:
        """A measurement that breaks is reported as broken; it never stops the command it measures."""
        if self._error:
            return
        try:
            step()
        except Exception as error:  # noqa: BLE001
            self._error = f"{type(error).__name__}: {error}"

    def _loop(self) -> None:
        delay = self._sample_seconds
        while not self._stop.wait(delay):
            began, exact = time.thread_time(), self._exact_seconds
            self.sample()
            # Exact reads are left out. Those after a change come while memory grows, when a longer wait misses the peak, and
            # the others keep to the same share of a core by themselves.
            spent = time.thread_time() - began - (self._exact_seconds - exact)
            delay = max(self._sample_seconds, spent / SAMPLING_SHARE)


def _largest(holders: Iterable[tuple[str, int]]) -> list[tuple[str, int]]:
    """Processes of one name together, largest first: six test hosts read as one line with their sum."""
    totals: dict[str, tuple[int, int]] = {}
    for name, held in holders:
        count, total = totals.get(name, (0, 0))
        totals[name] = (count + 1, total + held)
    ordered = sorted(totals.items(), key=lambda item: -item[1][1])[:TOP_HOLDERS]
    return [(f"{name} x{count}" if count > 1 else name, total) for name, (count, total) in ordered]
