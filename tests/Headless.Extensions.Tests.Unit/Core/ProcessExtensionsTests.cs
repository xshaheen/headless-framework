// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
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
