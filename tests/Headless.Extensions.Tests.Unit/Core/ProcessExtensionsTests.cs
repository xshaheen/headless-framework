// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Threading.Channels;
using Headless;
using Headless.Testing;
using Headless.Testing.Tests;

namespace Tests.Core;

public sealed class ProcessExtensionsTests : TestBase
{
    private readonly string _marker = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

    protected override async ValueTask DisposeAsyncCore()
    {
        File.Delete(_marker);
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task run_and_stream_yields_output_and_error_lines_then_one_exit_code()
    {
        // given
        var psi = _Shell("echo out; echo err 1>&2; exit 3");

        // when
        var items = new List<ProcessStreamedOutput>();

        await foreach (var item in psi.RunAndStreamAsync(AbortToken))
        {
            items.Add(item);
        }

        // then
        items.Should().Contain(new ProcessStreamedOutput(ProcessStreamedOutputType.StandardOutput, "out"));
        items.Should().Contain(new ProcessStreamedOutput(ProcessStreamedOutputType.StandardError, "err"));
        items.Should().ContainSingle(item => item.Type == ProcessStreamedOutputType.ExitCode);
        items[^1].Should().Be(new ProcessStreamedOutput(ProcessStreamedOutputType.ExitCode, "3"));
    }

    [Fact]
    public async Task run_and_stream_kills_the_process_when_the_consumer_stops_early()
    {
        // given
        var psi = _ShellWithBackgroundChild();

        // when
        ProcessStreamedOutput? first = null;

        await foreach (var item in psi.RunAndStreamAsync(AbortToken))
        {
            first = item;

            break;
        }

        // then
        _AssertProcessTreeWasKilled(first);
    }

    [Fact]
    public async Task run_and_stream_throws_and_kills_the_process_when_canceled()
    {
        // given
        var psi = _ShellWithBackgroundChild();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);

        // when
        ProcessStreamedOutput? first = null;

        var act = async () =>
        {
            await foreach (var item in psi.RunAndStreamAsync(cts.Token))
            {
                first = item;
                await cts.CancelAsync();
            }
        };

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        _AssertProcessTreeWasKilled(first);
    }

    [Fact]
    public async Task run_and_stream_does_not_start_the_process_when_already_canceled()
    {
        // given — starting this process would fail with "file not found"
        var psi = new ProcessStartInfo { FileName = _marker, UseShellExecute = false };

        // when
        var act = async () =>
        {
            await foreach (var _ in psi.RunAndStreamAsync(new CancellationToken(canceled: true))) { }
        };

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task run_and_stream_teardown_is_bounded_when_process_resists_termination()
    {
        // given — simulate a child process whose Exited task never completes even after cancellation
        using var process = new Process();
        var neverExits = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = Channel.CreateUnbounded<ProcessStreamedOutput>();
        using var stopDrainCts = new CancellationTokenSource();
        var clock = new TimerSignalingFakeTimeProvider();

#pragma warning disable CA2025 // False positive: exited is awaited before process is disposed.
        var exited = HeadlessProcessExtensions.CompleteOnExitAsync(
            process,
            neverExits.Task,
            stdoutDone: null,
            stderrDone: null,
            outputReadingStarted: false,
            errorReadingStarted: false,
            getLastActivityTicks: static () => 0L,
            channel.Writer,
            stopDrainCts.Token,
            clock
        );
#pragma warning restore CA2025

        // when
        await stopDrainCts.CancelAsync();
        await clock.WaitForTimerAsync(HeadlessProcessExtensions.KillWaitTimeout, AbortToken);
        exited.IsCompleted.Should().BeFalse();

        clock.Advance(HeadlessProcessExtensions.KillWaitTimeout);
        await exited.Bounded();

        // then
        channel.Reader.Completion.IsCompleted.Should().BeTrue();
        channel.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task run_and_stream_teardown_completes_promptly_when_process_exits_after_cancellation()
    {
        // given — process exits shortly after stopDrainCts cancels, before KillWaitTimeout elapses
        using var process = new Process();
        var processExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = Channel.CreateUnbounded<ProcessStreamedOutput>();
        using var stopDrainCts = new CancellationTokenSource();
        var clock = new TimerSignalingFakeTimeProvider();

#pragma warning disable CA2025 // False positive: exited is awaited before process is disposed.
        var exited = HeadlessProcessExtensions.CompleteOnExitAsync(
            process,
            processExited.Task,
            stdoutDone: null,
            stderrDone: null,
            outputReadingStarted: false,
            errorReadingStarted: false,
            getLastActivityTicks: static () => 0L,
            channel.Writer,
            stopDrainCts.Token,
            clock
        );
#pragma warning restore CA2025

        // when
        await stopDrainCts.CancelAsync();
        await clock.WaitForTimerAsync(HeadlessProcessExtensions.KillWaitTimeout, AbortToken);
        processExited.SetResult();
        await exited.Bounded();

        // then — completed without waiting for KillWaitTimeout to elapse
        channel.Reader.Completion.IsCompleted.Should().BeTrue();
        channel.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task run_as_task_returns_result_when_token_cancels_after_process_already_exited()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The test uses POSIX sh and mkfifo.");

        // given - the main shell writes its PID to readyFifo, spawns a grandchild that holds stdout open until
        // releaseFifo is written, and exits cleanly with code 0. Cancelling cts after the main shell has exited
        // (while stdio is still draining) must not turn a completed process into OperationCanceledException.
        var tempDir = Path.Combine(Path.GetTempPath(), $"headless-proc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var readyFifo = Path.Combine(tempDir, "ready.fifo");
        var releaseFifo = Path.Combine(tempDir, "release.fifo");

        try
        {
            await _MakeFifoAsync(readyFifo);
            await _MakeFifoAsync(releaseFifo);

            var psi = _Shell("echo done; (read _ < \"$2\") & echo $$ > \"$1\"; exit 0", readyFifo, releaseFifo);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
            var runTask = psi.RunAsTaskAsync(cts.Token);

            var shellPidText = (await File.ReadAllTextAsync(readyFifo, AbortToken)).Trim();
            var shellPid = int.Parse(shellPidText, CultureInfo.InvariantCulture);

            // Wait until the main shell process has exited so WaitForExitAsync in RunAsTaskAsync can complete.
            try
            {
                using var shellProcess = Process.GetProcessById(shellPid);
                await shellProcess.WaitForExitAsync(AbortToken);
            }
            catch (ArgumentException)
            {
                // Already exited before GetProcessById.
            }

            await cts.CancelAsync();
            await File.WriteAllTextAsync(releaseFifo, "go\n", AbortToken);

            // when
            var result = await runTask;

            // then
            result.ExitCode.Should().Be(0);
            result.Output.Should().Contain(new ProcessOutput(ProcessOutputType.StandardOutput, "done"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task run_as_task_kills_process_and_waits_for_exit_when_canceled()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The test uses POSIX sh and mkfifo.");

        // given
        var tempDir = Path.Combine(Path.GetTempPath(), $"headless-proc-cancel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var readyFifo = Path.Combine(tempDir, "ready.fifo");

        try
        {
            await _MakeFifoAsync(readyFifo);
            var psi = _Shell("echo $$ > \"$1\"; sleep 60", readyFifo);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);

            var runTask = psi.RunAsTaskAsync(cts.Token);
            var pidText = (await File.ReadAllTextAsync(readyFifo, AbortToken)).Trim();
            var pid = int.Parse(pidText, CultureInfo.InvariantCulture);

            // when
            await cts.CancelAsync();
            var act = async () => await runTask;

            // then
            await act.Should().ThrowAsync<OperationCanceledException>();
            var findProcess = () => Process.GetProcessById(pid);
            findProcess
                .Should()
                .Throw<ArgumentException>("the killed process must have exited before RunAsTaskAsync returns");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task process_helper_redirects_and_closes_standard_input_in_all_overloads()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The test uses POSIX sh.");

        // given - when stdin is redirected and closed, fd 0 is a pipe at EOF; without redirection it is inherited
        // (typically /dev/null or a tty, or open). Reading stdin via cat must see immediate EOF and fd 0 must be a pipe.
        const string script = "test -p /dev/fd/0 && cat";

        // when
        var taskResult1 = await ProcessHelper.RunAsTaskAsync("/bin/sh", $"-c \"{script}\"", AbortToken);
        var taskResult2 = await ProcessHelper.RunAsTaskAsync(
            "/bin/sh",
            ["-c", script],
            workingDirectory: null,
            AbortToken
        );

        var stream1 = new List<ProcessStreamedOutput>();
        await foreach (var item in ProcessHelper.RunAndStreamAsync("/bin/sh", $"-c \"{script}\"", AbortToken))
        {
            stream1.Add(item);
        }

        var stream2 = new List<ProcessStreamedOutput>();
        await foreach (
            var item in ProcessHelper.RunAndStreamAsync("/bin/sh", ["-c", script], workingDirectory: null, AbortToken)
        )
        {
            stream2.Add(item);
        }

        // then
        taskResult1.ExitCode.Should().Be(0);
        taskResult2.ExitCode.Should().Be(0);
        stream1.Should().Contain(new ProcessStreamedOutput(ProcessStreamedOutputType.ExitCode, "0"));
        stream2.Should().Contain(new ProcessStreamedOutput(ProcessStreamedOutputType.ExitCode, "0"));
    }

    [Fact]
    public async Task run_as_task_does_not_hang_when_a_detached_grandchild_holds_stdio_open()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The test uses POSIX sh and mkfifo.");

        // given - direct shell prints output, spawns a grandchild blocked on a FIFO while inheriting stdout, and exits
        // immediately; without a bounded drain, RunAsTaskAsync would block until the FIFO is unblocked in finally
        var tempDir = Path.Combine(Path.GetTempPath(), $"headless-grandchild-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var releaseFifo = Path.Combine(tempDir, "release.fifo");

        try
        {
            await _MakeFifoAsync(releaseFifo);
            var psi = _Shell("echo done; (read _ < \"$1\") & exit 0", releaseFifo);

            // when
            var result = await psi.RunAsTaskAsync(AbortToken);

            // then
            result.ExitCode.Should().Be(0);
            result.Output.Should().Contain(new ProcessOutput(ProcessOutputType.StandardOutput, "done"));
        }
        finally
        {
            try
            {
                await File.WriteAllTextAsync(releaseFifo, "go\n", AbortToken);
            }
            catch (IOException)
            {
                // Grandchild already exited.
            }

            Directory.Delete(tempDir, recursive: true);
        }
    }

    private async Task _MakeFifoAsync(string path)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "/usr/bin/mkfifo",
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(path);
        var result = await psi.RunAsTaskAsync(AbortToken);
        result.ExitCode.Should().Be(0);
    }

    [Fact]
    public void process_result_snapshots_output_so_late_list_mutation_does_not_break_enumeration()
    {
        // given
        var logs = new List<ProcessOutput>
        {
            new(ProcessOutputType.StandardOutput, "line-1"),
            new(ProcessOutputType.StandardError, "line-2"),
        };
        var result = new ProcessResult(0, logs);

        // when — mutate the source list mid-enumeration as a late stdio callback would after drain timeout
        using var enumerator = result.Output.GetEnumerator();
        enumerator.MoveNext().Should().BeTrue();
        var first = enumerator.Current;

        logs.Add(new ProcessOutput(ProcessOutputType.StandardOutput, "late-line"));

        var rest = new List<ProcessOutput>();
        while (enumerator.MoveNext())
        {
            rest.Add(enumerator.Current);
        }

        // then
        first.Should().Be(new ProcessOutput(ProcessOutputType.StandardOutput, "line-1"));
        rest.Should().Equal(new ProcessOutput(ProcessOutputType.StandardError, "line-2"));
        result.Output.Should().HaveCount(2);
    }

    /// <summary>
    /// A shell whose background child writes the marker file once its long sleep ends. The child inherits the
    /// redirected output, and the enumeration ends only when every holder of that pipe is gone. So a child that survives
    /// the kill delays the end of the enumeration until it has written the marker: when the enumeration has ended and
    /// the marker is absent, the child was killed, not merely still asleep.
    /// </summary>
    private ProcessStartInfo _ShellWithBackgroundChild()
    {
        // The child prints the shell's process id only after it has started its sleep, so the whole tree exists when
        // the consumer stops, and no process is still being started while the tree is killed.
        return _Shell("(sleep 60 & echo $$; wait; : > \"$1\") & wait", _marker);
    }

    private void _AssertProcessTreeWasKilled(ProcessStreamedOutput? processId)
    {
        processId!.Type.Should().Be(ProcessStreamedOutputType.StandardOutput);
        var findShell = () => Process.GetProcessById(int.Parse(processId.Text, CultureInfo.InvariantCulture));

        // The missing marker alone proves nothing: an enumeration that ends without a kill leaves the child asleep.
        findShell.Should().Throw<ArgumentException>("the shell is gone once the enumeration has ended");
        File.Exists(_marker).Should().BeFalse("the whole process tree is killed, not only the shell");
    }

    private static ProcessStartInfo _Shell(string script, params ReadOnlySpan<string> arguments)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The scripts use POSIX sh.");

        var psi = new ProcessStartInfo
        {
            FileName = "/bin/sh",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add("sh"); // $0, so the arguments start at $1

        foreach (var argument in arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        return psi;
    }
}
