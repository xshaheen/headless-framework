// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using DotNet.Testcontainers.Containers;
using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;

namespace Tests.Testcontainers;

public sealed class RabbitMqCtlTests : TestBase
{
    [Fact]
    public async Task should_fail_with_a_timeout_when_rabbitmqctl_never_exits()
    {
        // given - a stalled rabbitmqctl: the exec answers only when its token is cancelled
        var container = Substitute.For<IContainer>();
        container
            .ExecAsync(Arg.Any<IList<string>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
                return new ExecResult(string.Empty, string.Empty, 0);
            });

        // when
        var act = () =>
            RabbitMqCtl.ExecAsync(container, ["delete_queue", "q"], AbortToken, TimeSpan.FromMilliseconds(50));

        // then
        var thrown = await act.Should().ThrowAsync<TimeoutException>();
        thrown.Which.Message.Should().Contain("rabbitmqctl delete_queue q");
    }

    [Theory]
    [InlineData("list_queues")]
    [InlineData("delete_vhost")]
    public async Task should_run_a_stalled_call_again_and_return_the_answer(string command)
    {
        // given - the call stalls on its first run and answers on the next one
        var calls = 0;
        var container = Substitute.For<IContainer>();
        container
            .ExecAsync(Arg.Any<IList<string>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                if (Interlocked.Increment(ref calls) < RabbitMqCtl.Attempts)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
                }

                return new ExecResult("answer", string.Empty, 0);
            });

        // when
        var result = await RabbitMqCtl.ExecAsync(container, [command, "x"], AbortToken, TimeSpan.FromMilliseconds(100));

        // then
        result.Stdout.Should().Be("answer");
        calls.Should().Be(RabbitMqCtl.Attempts);
    }

    [Fact]
    public async Task should_return_a_failed_call_without_running_it_again()
    {
        // given
        var container = Substitute.For<IContainer>();
        container
            .ExecAsync(Arg.Any<IList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new ExecResult(string.Empty, "Virtual host 'x' does not exist", 65));

        // when
        var result = await RabbitMqCtl.ExecAsync(container, ["delete_vhost", "x"], AbortToken);

        // then
        result.ExitCode.Should().Be(65);
        await container.Received(1).ExecAsync(Arg.Any<IList<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_report_cancellation_not_a_timeout_when_the_caller_cancels()
    {
        // given
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var container = Substitute.For<IContainer>();
        container
            .ExecAsync(Arg.Any<IList<string>>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromCanceled<ExecResult>(call.Arg<CancellationToken>()));

        // when
        var act = () => RabbitMqCtl.ExecAsync(container, ["list_vhosts"], cts.Token, TimeSpan.FromMinutes(1));

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_run_the_command_through_rabbitmqctl_and_return_its_result()
    {
        // given
        var container = Substitute.For<IContainer>();
        container
            .ExecAsync(Arg.Any<IList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new ExecResult("hf_1\n", string.Empty, 0));

        // when
        var result = await RabbitMqCtl.ExecAsync(container, ["list_vhosts", "-q"], AbortToken);

        // then
        result.Stdout.Should().Be("hf_1\n");
        await container
            .Received(1)
            .ExecAsync(
                Arg.Is<IList<string>>(arguments =>
                    arguments.SequenceEqual(new[] { "rabbitmqctl", "list_vhosts", "-q" })
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_observe_fault_from_abandoned_exec_after_timeout()
    {
        var abandoned = new IOException("abandoned-docker-exec");
        var control = new InvalidOperationException("control-unobserved-docker-exec");
        var unobserved = new ConcurrentQueue<Exception>();

        void handler(object? _, UnobservedTaskExceptionEventArgs args)
        {
            foreach (var exception in args.Exception.Flatten().InnerExceptions)
            {
                if (ReferenceEquals(exception, abandoned) || ReferenceEquals(exception, control))
                {
                    unobserved.Enqueue(exception);
                    args.SetObserved();
                }
            }
        }

        TaskScheduler.UnobservedTaskException += handler;

        try
        {
            var weakTask = await Task.Run(() => _RunTimedOutExecAndFaultAsync(abandoned), AbortToken);

            await Task.Run(
                () =>
                {
                    _ = Task.FromException(control);
                },
                AbortToken
            );

            for (var i = 0; i < 50; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);

                if (unobserved.Contains(control) && !weakTask.IsAlive)
                {
                    break;
                }

                // real-wait: allow Task.WaitAsync's timer cleanup or queued continuations to release the task before retrying GC.
                await Task.Delay(10, AbortToken);
            }

            weakTask.IsAlive.Should().BeFalse();
            unobserved.Should().Contain(control).And.NotContain(abandoned);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> _RunTimedOutExecAndFaultAsync(Exception fault)
    {
        TaskCompletionSource<ExecResult>? tcs = null;
        var container = Substitute.For<IContainer>();
        container
            .ExecAsync(Arg.Any<IList<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                // Run continuations inline on the pool thread so Forget() observes the fault before returning.
                tcs = new TaskCompletionSource<ExecResult>();
                return tcs.Task;
            });

        var act = () => ContainerExec.ExecAsync(container, ["echo", "hi"], TimeSpan.FromMilliseconds(30), AbortToken);
        await act.Should().ThrowExactlyAsync<TimeoutException>();

        var weakTask = new WeakReference(tcs!.Task, trackResurrection: true);
        tcs.SetException(fault);
        tcs = null;
        return weakTask;
    }
}
