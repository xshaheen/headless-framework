"""What a command costs: descendants, servers that outlive it, memory processes share, and the containers it uses.

Each program prints a line once it holds what the test measures, so a sample is taken then and never on a timer.
"""

from __future__ import annotations

import dataclasses
import hashlib
import http.server
import importlib.util
import json
import os
import shutil
import signal
import socketserver
import subprocess
import sys
import tempfile
import threading
import unittest
from pathlib import Path
from unittest import mock

# The digest of the released module. Repositories carry copies, and a copy edited in place would drift unnoticed.
DIGEST = "2eb3ebf6800b7cbd4add8dd0dafc09bc45fe8d61219283e48569204bcd4bf21c"
MODULE = next(
    path
    for parent in Path(__file__).resolve().parents
    for folder in ("tools", "scripts", "eng/tools")
    if (path := parent / folder / "resource_usage.py").exists()
)
_spec = importlib.util.spec_from_file_location("resource_usage_under_test", MODULE)
assert _spec is not None and _spec.loader is not None
resource_usage = importlib.util.module_from_spec(_spec)
sys.modules[_spec.name] = resource_usage
_spec.loader.exec_module(resource_usage)
Process = resource_usage.Process

MIB = 1024 * 1024
# Runs of one name count each other, and a parallel test runner starts this file several times.
GATE = f"gate-{os.getpid()}"
HOLD = "import sys; b = bytearray({mib} << 20); b[::4096] = b'x' * len(b[::4096]); print('ready', flush=True); sys.stdin.read()"
BURN = "import time\nwhile time.process_time() < {seconds}: sum(range(10000))"
# A server the way a build starts one: its own session, and alive after the build that started it ends.
LEAVES_SERVER = """
import subprocess, sys
server = subprocess.Popen([sys.executable, "-c", "import signal; b = bytearray(b'x' * (64 << 20)); print('ready', flush=True); signal.pause()"],
    stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, start_new_session=True)
server.stdout.readline()
print(server.pid, flush=True)
sys.stdin.read()
"""
SPLITS_SHARED_PAGES = unittest.skipUnless(
    sys.platform == "linux", "macOS charges a shared page to the process that made it, so there is no split to test"
)


class ProcessTable:
    """A process table the test writes, for processes it cannot start: another run's compiler server."""

    def __init__(self, *processes: tuple[Process, int]) -> None:
        self.processes = {process.pid: process for process, _ in processes}
        self.held = {process.pid: held for process, held in processes}
        self.exact_reads = 0

    def snapshot(self) -> dict[int, Process]:
        return dict(self.processes)

    def memory(self, pid: int) -> int:
        self.exact_reads += 1
        return self.held[pid]

    def bound(self, pid: int) -> int:
        return self.held[pid]

    def carries(self, pid: int, marker: bytes) -> bool:
        return False


class Daemon(socketserver.ThreadingMixIn, socketserver.UnixStreamServer):
    """A Docker daemon that answers the way OrbStack does: in chunks, on a connection it leaves open."""

    daemon_threads = True

    def __init__(self, path: str, replies: dict[str, str]) -> None:
        class Reply(http.server.BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def do_GET(self) -> None:
                body = replies[self.path.partition("?")[0]].encode()
                self.send_response(200)
                self.send_header("Transfer-Encoding", "chunked")
                self.end_headers()
                # Two chunks at most: an empty one ends the reply, and the client may be gone before a second end.
                for part in filter(None, (body[:7], body[7:])):
                    self.wfile.write(b"%x\r\n%s\r\n" % (len(part), part))
                self.wfile.write(b"0\r\n\r\n")
                self.close_connection = False

            def log_message(self, *_: object) -> None:
                pass

        super().__init__(path, Reply)


class ResourceUsageTests(unittest.TestCase):
    def setUp(self) -> None:
        self.monitor = resource_usage.Monitor()

    def start(self, scope: object, program: str) -> subprocess.Popen:
        process = subprocess.Popen([sys.executable, "-c", program], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
        scope.watch(process)
        return process

    def hold(self, scope: object, program: str) -> subprocess.Popen:
        process = self.start(scope, program)
        self.assertEqual(process.stdout.readline().strip(), "ready")
        return process

    def release(self, scope: object, process: subprocess.Popen) -> None:
        process.stdin.close()
        self.assertEqual(scope.wait(process), 0)
        process.stdout.close()

    def docker(self, replies: dict[str, str] | None) -> None:
        """Point the monitor at a daemon that sends REPLIES, or at none."""
        folder = tempfile.mkdtemp()
        self.addCleanup(shutil.rmtree, folder)
        environment = mock.patch.dict(os.environ, DOCKER_HOST=f"unix://{folder}/docker.sock")
        environment.start()
        self.addCleanup(environment.stop)
        if replies is not None:
            daemon = Daemon(f"{folder}/docker.sock", replies)
            self.addCleanup(daemon.server_close)
            self.addCleanup(daemon.shutdown)
            threading.Thread(target=daemon.serve_forever, kwargs={"poll_interval": 0.01}, daemon=True).start()

    def leave_server(self, scope: object) -> None:
        process = self.start(scope, LEAVES_SERVER)
        self.addCleanup(self.kill, int(process.stdout.readline()))
        self.monitor.sample()
        self.release(scope, process)

    @staticmethod
    def kill(pid: int) -> None:
        try:
            os.kill(pid, signal.SIGKILL)
        except ProcessLookupError:
            pass

    def test_module_is_the_released_text(self) -> None:
        digest = hashlib.sha256(MODULE.read_bytes()).hexdigest()
        self.assertEqual(
            digest, DIGEST, f"{MODULE.name} is shared between repositories. Change it where it is maintained, set DIGEST in this test, then copy both files."
        )

    def test_peak_adds_up_processes_alive_together_and_names_them(self) -> None:
        with self.monitor.stage() as scope:
            both = [self.hold(scope, HOLD.format(mib=64)) for _ in range(2)]
            self.monitor.sample()
            for process in both:
                self.release(scope, process)
        self.assertEqual(scope.usage.error, "")
        self.assertGreater(scope.usage.peak_memory_bytes, 128 * MIB)
        self.assertLess(scope.usage.peak_memory_bytes, 200 * MIB)
        self.assertTrue(scope.usage.peak_holders[0][0].endswith(" x2"), scope.usage.peak_holders)

    def test_peak_is_not_the_sum_of_processes_that_ran_in_turn(self) -> None:
        with self.monitor.stage() as scope:
            for _ in range(2):
                process = self.hold(scope, HOLD.format(mib=64))
                self.monitor.sample()
                self.release(scope, process)
        self.assertGreater(scope.usage.peak_memory_bytes, 64 * MIB)
        self.assertLess(scope.usage.peak_memory_bytes, 110 * MIB)

    @SPLITS_SHARED_PAGES
    def test_memory_shared_after_a_fork_counts_once(self) -> None:
        forks = "import os, sys\nb = bytearray(96 << 20); b[::4096] = b'x' * len(b[::4096])\nif os.fork() and os.fork(): print('ready', flush=True)\nsys.stdin.read()"
        with self.monitor.stage() as scope:
            process = self.hold(scope, forks)
            self.monitor.sample()
            self.release(scope, process)
        self.assertGreater(scope.usage.peak_memory_bytes, 96 * MIB)
        self.assertLess(scope.usage.peak_memory_bytes, 160 * MIB)

    @SPLITS_SHARED_PAGES
    def test_memory_shared_by_a_later_fork_counts_once(self) -> None:
        forks = (
            "import os, sys\nb = bytearray(96 << 20); b[::4096] = b'x' * len(b[::4096])\nprint('ready', flush=True)\nsys.stdin.readline()\n"
            "if os.fork(): print('forked', flush=True)\nsys.stdin.read()"
        )
        with self.monitor.stage() as scope:
            process = self.hold(scope, forks)
            self.monitor.sample()
            process.stdin.write("fork\n")
            process.stdin.flush()
            self.assertEqual(process.stdout.readline().strip(), "forked")
            self.monitor.sample()
            self.release(scope, process)
        self.assertEqual(scope.usage.error, "")
        self.assertLess(scope.usage.peak_memory_bytes, 130 * MIB)

    def test_large_process_is_not_read_exactly_again_until_its_size_changes(self) -> None:
        worker = Process(pid=80, parent=1, started=1, cpu_seconds=0.0, name="node")
        table = self.monitor._processes = ProcessTable((worker, 8000 * MIB))
        with self.monitor.stage() as scope:
            scope.add_root(80)
            for held in (8000, 8100, 8200, 8300):
                table.held[80] = held * MIB
                self.monitor.sample()
            self.assertEqual(table.exact_reads, 1, "each exact read of 8 GB takes about 0.3 s and delays the next sample")
            table.held[80] = 9000 * MIB
            self.monitor.sample()
        self.assertEqual((scope.usage.error, scope.usage.peak_memory_bytes, table.exact_reads), ("", 9000 * MIB, 2))

    def test_cpu_counts_what_a_grandchild_spent(self) -> None:
        nested = f"import subprocess, sys; subprocess.run([sys.executable, '-c', {BURN.format(seconds=0.5)!r}], check=True)"
        with self.monitor.stage() as scope:
            self.release(scope, self.start(scope, nested))
        self.assertGreater(scope.usage.cpu_seconds, 0.5)
        self.assertLess(scope.usage.cpu_seconds, 1.5)

    def test_cpu_the_caller_collected_itself_counts_once(self) -> None:
        with self.monitor.run(GATE) as run, self.monitor.stage() as stage:
            process = subprocess.Popen([sys.executable, "-c", BURN.format(seconds=0.3)])
            stage.watch(process)
            _, _, spent = os.wait4(process.pid, 0)
            process.returncode = 0
            stage.ended(process.pid, spent.ru_utime + spent.ru_stime)
        for scope in (run, stage):
            self.assertAlmostEqual(scope.usage.cpu_seconds, spent.ru_utime + spent.ru_stime, delta=0.05)

    def test_cpu_of_a_command_sampled_before_it_is_watched_counts_once(self) -> None:
        # The run's marker finds a command as soon as it starts, and a sample can fall before the caller names it.
        with self.monitor.run(GATE) as run:
            program = f"import sys\n{BURN.format(seconds=0.3)}\nprint('ready', flush=True)\nsys.stdin.read()"
            process = subprocess.Popen([sys.executable, "-c", program], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
            self.assertEqual(process.stdout.readline().strip(), "ready")
            self.monitor.sample()
            run.watch(process)
            process.stdin.close()
            _, _, spent = os.wait4(process.pid, 0)
            process.returncode = 0
            process.stdout.close()
            run.ended(process.pid, spent.ru_utime + spent.ru_stime)
        self.assertAlmostEqual(run.usage.cpu_seconds, spent.ru_utime + spent.ru_stime, delta=0.05)

    def test_cpu_counts_a_child_that_ends_with_its_parent(self) -> None:
        # MSBuild's worker processes end this way, so no parent is left to collect their time.
        worker = f"import os\n{BURN.format(seconds=0.5)}\nprint('ready', flush=True)\nparent = os.getppid()\nwhile os.getppid() == parent: time.sleep(0.01)"
        leaves = f"import subprocess, sys\nsubprocess.Popen([sys.executable, '-c', {worker!r}], stdin=subprocess.DEVNULL, start_new_session=True); sys.stdin.read()"
        with self.monitor.run(GATE) as run, self.monitor.stage() as stage:
            process = self.hold(stage, leaves)
            self.monitor.sample()
            self.release(stage, process)
        for scope in (run, stage):
            self.assertGreater(scope.usage.cpu_seconds, 0.5)
            self.assertLess(scope.usage.cpu_seconds, 1.5)

    def test_cpu_of_a_family_its_own_parent_collected_counts_once(self) -> None:
        shell = Process(pid=2**30, parent=1, started=1, cpu_seconds=1.0, name="make")
        build = Process(pid=2**30 + 1, parent=shell.pid, started=2, cpu_seconds=10.0, name="dotnet")
        worker = Process(pid=2**30 + 2, parent=build.pid, started=3, cpu_seconds=40.0, name="dotnet")

        def charge(shell_after: float, wait4: float) -> float:
            table = {process.pid: process for process in (shell, build, worker)}
            scope = resource_usage.Scope(self.monitor, containers=False, marker=b"")
            scope.add_root(shell.pid)
            for step in (table, {shell.pid: dataclasses.replace(shell, cpu_seconds=shell_after)}, {}):
                scope.observe(step, {process.parent: [child.pid for child in step.values() if child.parent == process.parent] for process in step.values()})
            scope.finish_root(shell.pid, wait4)
            scope.observe({}, {})
            return scope.finish().cpu_seconds

        self.assertEqual(charge(51.0, 52.0), 52.0, "the build collected its worker, and make collected the build")
        self.assertEqual(charge(11.0, 12.0), 52.0, "the worker ended with the build, and nobody collected it")

    def test_cpu_counts_the_living_child_of_a_process_that_outlived_the_stage(self) -> None:
        shell = Process(pid=2**30, parent=1, started=1, cpu_seconds=1.0, name="make")
        wrapper = Process(pid=2**30 + 1, parent=shell.pid, started=2, cpu_seconds=2.0, name="sh")
        server = Process(pid=2**30 + 2, parent=wrapper.pid, started=3, cpu_seconds=40.0, name="dotnet")
        scope = resource_usage.Scope(self.monitor, containers=False, marker=b"")
        scope.add_root(shell.pid)
        scope.observe({process.pid: process for process in (shell, wrapper, server)}, {shell.pid: [wrapper.pid], wrapper.pid: [server.pid]})
        scope.finish_root(shell.pid, 1.0)
        orphaned = dataclasses.replace(wrapper, parent=1)
        scope.observe({orphaned.pid: orphaned, server.pid: server}, {1: [orphaned.pid], wrapper.pid: [server.pid]})
        self.assertEqual(scope.finish().cpu_seconds, 43.0, "nobody has waited for the wrapper or the server yet")

    def test_cost_is_reported_under_the_name_given_to_a_command_line(self) -> None:
        program = "import sys; print('ready', flush=True); sys.stdin.read()"
        self.monitor = resource_usage.Monitor(name=lambda command: "the tests" if program in command else "other")
        with self.monitor.stage() as scope:
            process = self.hold(scope, program)
            self.monitor.sample()
            self.release(scope, process)
        self.assertEqual(scope.usage.error, "")
        self.assertEqual([name for name, _ in scope.usage.peak_holders], ["the tests"])
        self.assertEqual([name for name, _ in scope.usage.cpu_by_name], ["the tests"])

    def test_own_time_by_name_leaves_out_what_a_process_collected(self) -> None:
        make = Process(pid=80, parent=1, started=1, cpu_seconds=30.0, name="make", own_cpu_seconds=1.0)
        test = Process(pid=81, parent=80, started=2, cpu_seconds=5.0, name="dotnet", own_cpu_seconds=5.0)
        self.monitor._processes = ProcessTable()
        with self.monitor.stage() as scope:
            scope.add_root(80)
            self.monitor._processes = ProcessTable((make, MIB), (test, MIB))
            self.monitor.sample()
        self.assertEqual((scope.usage.error, scope.usage.cpu_by_name), ("", [("dotnet", 5.0), ("make", 1.0)]))

    def test_every_name_keeps_its_own_cpu_and_peak(self) -> None:
        modules = [Process(pid=80 + n, parent=1, started=1, cpu_seconds=1.0, name=f"module {n}", own_cpu_seconds=1.0) for n in range(40)]
        self.monitor._processes = ProcessTable()
        with self.monitor.stage() as scope:
            for module in modules:
                scope.add_root(module.pid)
            for first, others in ((900, 1), (100, 5)):
                self.monitor._processes = ProcessTable(*((module, (others if module.pid > 80 else first) * MIB) for module in modules))
                self.monitor.sample()
        self.assertEqual((scope.usage.error, scope.usage.processes, len(scope.usage.cpu_by_name)), ("", 40, 40))
        self.assertEqual(scope.usage.peak_memory_bytes, 939 * MIB)
        self.assertEqual({held // MIB for name, held in scope.usage.peak_by_name.items() if name != "module 0"}, {5}, "they grew after the peak of the whole")

    def test_server_a_stage_left_running_counts_in_the_run_and_not_in_the_next_stage(self) -> None:
        with self.monitor.run(GATE), self.monitor.stage() as build:
            self.leave_server(build)
        self.assertGreater(build.usage.peak_memory_bytes, 64 * MIB)
        later = resource_usage.Monitor()
        with later.run(GATE) as gate, later.stage() as tests:
            later.sample()
        self.assertGreater(gate.usage.peak_memory_bytes, 64 * MIB)
        self.assertLess(gate.usage.cpu_seconds, 0.05, "what the server spent before the run opened is not the run's")
        self.assertEqual(tests.usage.peak_memory_bytes, 0)

    def test_server_another_run_left_running_is_not_counted(self) -> None:
        with self.monitor.run(f"another-{GATE}"), self.monitor.stage() as build:
            self.leave_server(build)
        other = resource_usage.Monitor()
        with other.run(GATE) as gate:
            other.sample()
        self.assertEqual(gate.usage.peak_memory_bytes, 0)

    def test_server_left_by_a_run_inside_a_measured_run_counts_in_both(self) -> None:
        with self.monitor.run(f"both-{GATE}") as whole:
            inner = resource_usage.Monitor()
            with inner.run(f"one-{GATE}") as gate:
                self.leave_server(gate)
            self.monitor.sample()
        for scope in (gate, whole):
            self.assertGreater(scope.usage.peak_memory_bytes, 64 * MIB)

    def test_run_restores_the_environment_it_marked(self) -> None:
        before = os.environ.get(resource_usage.RUN_MARKER)
        with self.monitor.run(GATE):
            self.assertIn(f";{GATE};", os.environ[resource_usage.RUN_MARKER])
        self.assertEqual(os.environ.get(resource_usage.RUN_MARKER), before)

    def test_compiler_server_another_run_started_is_reported_beside_the_total(self) -> None:
        def server(cpu_seconds: float) -> tuple[Process, int]:
            return Process(pid=70, parent=1, started=1, cpu_seconds=cpu_seconds, name="VBCSCompiler"), 900 * MIB

        self.monitor._processes = ProcessTable(server(40.0))
        with self.monitor.run(GATE) as gate:
            gate.add_root(80)
            build = (Process(pid=80, parent=2, started=5, cpu_seconds=0.0, name="dotnet"), 50 * MIB)
            self.monitor._processes = ProcessTable(server(47.0), build)
            self.monitor.sample()
        self.assertEqual((gate.usage.error, gate.usage.peak_memory_bytes, gate.usage.cpu_seconds), ("", 50 * MIB, 0.0))
        self.assertAlmostEqual(gate.usage.other_compiler_cpu_seconds, 7.0)

    def test_shared_test_server_is_charged_only_while_a_process_of_the_run_uses_it(self) -> None:
        def servers(ours: float, others: float, users: set[int]) -> dict:
            container = resource_usage.Container
            return {
                "ours": container("postgis", 300 * MIB, ours, frozenset(users)),
                "another project's": container("rustfs", 200 * MIB, others, frozenset({99})),
                "no lease, older than the run": container("postgres", 800 * MIB, others, created=1),
                "no lease, started since the run": container("redis", 10 * MIB, 1.0, created=2**40),
            }

        docker = self.monitor._containers = resource_usage.Containers()
        self.monitor._processes = ProcessTable()
        docker.snapshot = lambda: servers(5.0, 5.0, set())
        with self.monitor.stage(containers=True) as tests:
            self.monitor.sample()
            tests.add_root(80)
            host = (Process(pid=80, parent=1, started=1, cpu_seconds=0.0, name="tests"), 50 * MIB)
            self.monitor._processes = ProcessTable(host)
            docker.snapshot = lambda: servers(6.0, 9.0, set())
            self.monitor.sample()
            docker.snapshot = lambda: servers(8.0, 9.0, {80})
            self.monitor.sample()
            docker.snapshot = lambda: servers(8.0, 9.0, set())
            self.monitor._processes.held[80] = 100 * MIB
            self.monitor.sample()
        self.assertEqual((tests.usage.error, tests.usage.container_cpu_seconds, tests.usage.peak_memory_bytes), ("", 3.0, 360 * MIB))
        self.assertEqual(tests.usage.peak_process_bytes, 100 * MIB, "the processes held the most after the server was let go")
        self.assertEqual((tests.usage.containers, tests.usage.containers_started), (2, 1))

    def test_containers_are_read_from_a_daemon_that_keeps_the_connection_open(self) -> None:
        container = {"Id": "a", "Image": "library/redis", "Names": ["/a"], "Labels": {}, "Created": 2**40}
        stats = {"memory_stats": {"usage": 10 * MIB}, "cpu_stats": {"cpu_usage": {"total_usage": 3e9}}}
        self.docker({"/containers/json": json.dumps([container]), "/volumes": "{}", "/containers/a/stats": json.dumps(stats)})
        with self.monitor.stage(containers=True) as scope:
            self.monitor.sample()
        self.assertEqual((scope.usage.error, scope.usage.container_cpu_seconds), ("", 3.0))
        self.assertEqual(scope.usage.peak_holders, [("redis", 10 * MIB)])

    def test_containers_that_cannot_be_read_are_reported_and_never_as_zero(self) -> None:
        self.docker({"/containers/json": "no JSON", "/volumes": "{}"})
        with self.monitor.stage(containers=True) as tests, self.monitor.stage() as build:
            self.monitor.sample()
        self.assertIn("test containers", tests.usage.error)
        self.assertEqual(build.usage.error, "", "it asked for no containers")

    def test_no_daemon_means_no_containers(self) -> None:
        self.docker(None)
        with self.monitor.stage(containers=True) as scope:
            self.monitor.sample()
        self.assertEqual((scope.usage.error, scope.usage.container_cpu_seconds), ("", 0.0))

    def test_broken_measurement_is_reported_and_does_not_fail_the_command(self) -> None:
        def unreadable() -> dict:
            raise RuntimeError("no process table")

        self.monitor._processes.snapshot = unreadable
        with self.monitor.stage() as scope:
            self.release(scope, self.start(scope, BURN.format(seconds=0.1)))
        self.assertEqual(scope.usage.error, "RuntimeError: no process table")
        self.assertGreater(scope.usage.cpu_seconds, 0.1, "the kernel's figure for the command itself still holds")


if __name__ == "__main__":
    unittest.main()
