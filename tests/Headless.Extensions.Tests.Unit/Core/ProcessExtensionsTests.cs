// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Headless.Testing.Tests;

namespace Tests.Core;

public sealed class ProcessExtensionsTests : TestBase
{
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
        var marker = _NewMarkerPath();
        var psi = _ShellWithBackgroundChild(marker);

        // when
        ProcessStreamedOutput? first = null;

        await foreach (var item in psi.RunAndStreamAsync(AbortToken))
        {
            first = item;

            break;
        }

        // then
        first.Should().Be(new ProcessStreamedOutput(ProcessStreamedOutputType.StandardOutput, "ready"));
        _AssertBackgroundChildWasKilled(marker);
    }

    [Fact]
    public async Task run_and_stream_throws_and_kills_the_process_when_canceled()
    {
        // given
        var marker = _NewMarkerPath();
        var psi = _ShellWithBackgroundChild(marker);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);

        // when
        var act = async () =>
        {
            await foreach (var _ in psi.RunAndStreamAsync(cts.Token))
            {
                await cts.CancelAsync();
            }
        };

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        _AssertBackgroundChildWasKilled(marker);
    }

    private static string _NewMarkerPath()
    {
        return Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    }

    /// <summary>
    /// A shell whose background child writes <paramref name="marker"/> once its long sleep ends. The child inherits the
    /// redirected output, and the enumeration ends only when every holder of that pipe is gone. So a child that survives
    /// the kill delays the end of the enumeration until it has written the marker: when the enumeration has ended and
    /// the marker is absent, the child was killed, not merely still asleep.
    /// </summary>
    private static ProcessStartInfo _ShellWithBackgroundChild(string marker)
    {
        // The child starts before "ready" is printed, so it exists by the time the consumer stops.
        return _Shell("(sleep 60; : > \"$1\") & echo ready; wait", marker);
    }

    private static void _AssertBackgroundChildWasKilled(string marker)
    {
        var childSurvived = File.Exists(marker);
        File.Delete(marker);

        childSurvived.Should().BeFalse("the whole process tree is killed, not only the shell");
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
