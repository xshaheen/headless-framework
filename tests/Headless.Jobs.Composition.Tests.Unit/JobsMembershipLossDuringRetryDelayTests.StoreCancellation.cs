// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Coordination;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Instrumentation;
using Headless.Jobs.JobsThreadPool;
using Microsoft.Extensions.Logging;

namespace Tests;

// A driver can report the command a stop or a membership loss cancelled as its own error, which the loops must not
// report as a store fault, while a real fault still reaches the host and the log.
public sealed partial class JobsMembershipLossDuringRetryDelayTests
{
    private const string _Database = "database";
    private const string _WrappedDatabase = "wrapped database";
    private const string _Canceled = "canceled";
    private const string _Programming = "programming";
    private const string _InvalidOperation = "invalid operation";
    private const int _OrphanedOwnerReclaimedEventId = 3202;

    [Theory]
    [InlineData(_Database, false)]
    [InlineData(_WrappedDatabase, false)]
    [InlineData(_Database, true)]
    [InlineData(_WrappedDatabase, true)]
    public async Task should_report_nothing_when_a_cancelled_poll_fails_with_a_store_error(string kind, bool hostStops)
    {
        var manager = Substitute.For<IInternalJobManager>();
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager
            .GetNextJobs(Arg.Any<CancellationToken>())
            .Returns(call =>
                _FailOnceCancelled<(JobsWakeSchedule, JobExecutionState[])>(
                    _Fault(kind),
                    () => polled.TrySetResult(),
                    call.Arg<CancellationToken>()
                )
            );
        await using var fixture = new SchedulerFixture(manager);
        var reported = _CaptureHostExceptions(fixture);
        await fixture.Service.StartAsync(AbortToken);
        await polled.Task.Bounded();

        if (hostStops)
        {
            await fixture.Service.StopAsync(AbortToken);
        }
        else
        {
            await fixture.MembershipLost.CancelAsync();
        }

        await _AssertCompletedAsync(fixture.Service.ExecuteTask);
        reported.Should().BeEmpty();
    }

    [Theory]
    [InlineData(_Programming)]
    // SqlClient raises this type for some cancels, but only the store's own calls may read it that way.
    [InlineData(_InvalidOperation)]
    public async Task should_report_a_programming_error_that_a_stopping_poll_raises(string kind)
    {
        var manager = Substitute.For<IInternalJobManager>();
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager
            .GetNextJobs(Arg.Any<CancellationToken>())
            .Returns(call =>
                _FailOnceCancelled<(JobsWakeSchedule, JobExecutionState[])>(
                    _Fault(kind),
                    () => polled.TrySetResult(),
                    call.Arg<CancellationToken>()
                )
            );
        await using var fixture = new SchedulerFixture(manager);
        var reported = _CaptureHostExceptions(fixture);
        await fixture.Service.StartAsync(AbortToken);
        await polled.Task.Bounded();

        await fixture.MembershipLost.CancelAsync();

        await _AssertCompletedAsync(fixture.Service.ExecuteTask);
        reported.Should().ContainSingle();
    }

    [Fact]
    public async Task should_report_a_store_error_that_no_cancel_explains()
    {
        var manager = Substitute.For<IInternalJobManager>();
        manager
            .GetNextJobs(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<(JobsWakeSchedule, JobExecutionState[])>(_Fault(_Database)));
        await using var fixture = new SchedulerFixture(manager);
        var reported = _CaptureHostExceptions(fixture);

        await fixture.Service.StartAsync(AbortToken);
        await fixture.Clock.WaitForTimerAsync(_ErrorDelay, AbortToken);

        reported.Should().ContainSingle();
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("bare invalid operation", true)]
    // PostgreSQL acknowledging the driver's own cancel request is not a failing store.
    [InlineData("57014", false)]
    public async Task should_report_the_fourth_consecutive_restart_that_cancels_a_failing_poll(
        string? sqlState,
        bool reports
    )
    {
        var manager = Substitute.For<IInternalJobManager>();
        using var polls = new SemaphoreSlim(0);
        manager
            .GetNextJobs(Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                Exception driverError = string.Equals(sqlState, "bare invalid operation", StringComparison.Ordinal)
                    ? new InvalidOperationException("Operation cancelled by user.")
                    : new StoreFault(sqlState);

                return _FailOnceCancelled<(JobsWakeSchedule, JobExecutionState[])>(
                    new OperationCanceledException("The database command was cancelled.", driverError),
                    () => polls.Release(),
                    call.Arg<CancellationToken>()
                );
            });
        await using var fixture = new SchedulerFixture(manager);
        var reported = _CaptureHostExceptions(fixture);
        await fixture.Service.StartAsync(AbortToken);

        for (var restart = 1; restart <= 3; restart++)
        {
            await _RestartRunningPollAsync(fixture, polls);
            await fixture.Clock.WaitForTimerAsync(_RestartDelay, AbortToken);
            reported.Should().BeEmpty();
            fixture.Clock.Advance(_RestartDelay);
        }

        await _RestartRunningPollAsync(fixture, polls);
        await fixture.Clock.WaitForTimerAsync(reports ? _ErrorDelay : _RestartDelay, AbortToken);

        reported.Should().HaveCount(reports ? 1 : 0);
    }

    [Theory]
    [InlineData(nameof(IInternalJobManager.ReclaimStalledResources), _Database, false)]
    [InlineData(nameof(IInternalJobManager.ReclaimStalledResources), _WrappedDatabase, false)]
    [InlineData(nameof(IInternalJobManager.ReclaimStalledResources), _Canceled, false)]
    [InlineData(nameof(IInternalJobManager.ReclaimStalledResources), _Programming, true)]
    [InlineData(nameof(IInternalJobManager.ReleaseDeadNodeResources), _Database, false)]
    [InlineData(nameof(IInternalJobManager.ReleaseDeadNodeResources), _Programming, true)]
    [InlineData(nameof(IInternalJobManager.RunTimedOutTickers), _Database, false)]
    [InlineData(nameof(IInternalJobManager.RunTimedOutTickers), _Programming, true)]
    public async Task should_log_a_sweep_that_fails_while_cancelled_only_for_a_fault_the_cancel_does_not_explain(
        string step,
        string kind,
        bool logs
    )
    {
        using var membershipLost = new CancellationTokenSource();
        var membership = Substitute.For<INodeMembership>();
        membership.ClusterName.Returns("orders");
        membership
            .GetLivenessSnapshotAsync(Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IReadOnlyList<NodeLivenessSnapshot>>([]));
        var manager = Substitute.For<IInternalJobManager>();
        manager
            .RunTimedOutTickers(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Array.Empty<JobExecutionState>()));

        if (string.Equals(step, nameof(IInternalJobManager.ReclaimStalledResources), StringComparison.Ordinal))
        {
            // The manager reports the steps of a sweep that failed together, so the fault arrives inside one.
            manager
                .ReclaimStalledResources(Arg.Any<CancellationToken>())
                .Returns(_ => fail<JobReclaimCounts>(new JobReclaimException(default, [_Fault(kind)])));
        }
        else if (string.Equals(step, nameof(IInternalJobManager.ReleaseDeadNodeResources), StringComparison.Ordinal))
        {
            manager
                .GetActiveOwnerIdsAsync(Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string[]>([NodeOwnerTag.Format("orders", NodeIdentity.Parse("ghost@1"))]));
            manager
                .ReleaseDeadNodeResources(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
                .Returns(_ => fail<JobReclaimCounts>(new JobReclaimException(default, [_Fault(kind)])));
        }
        else
        {
            manager
                .RunTimedOutTickers(Arg.Any<CancellationToken>())
                .Returns(_ => fail<JobExecutionState[]>(_Fault(kind)));
        }

        await using var serviceProvider = _ServiceProvider(manager);
        await using var taskScheduler = new JobsTaskScheduler(maxConcurrency: 1, timeProvider: TimeProvider.System);
        var logger = new CapturingLogger<JobsFallbackBackgroundService>();
        using var service = _ClusteredFallback(
            manager,
            serviceProvider,
            taskScheduler,
            membership,
            logger,
            membershipLost.Token
        );

        await service.StartAsync(AbortToken);
        await _AssertCompletedAsync(service.ExecuteTask);

        // The membership loss always warns, and so does naming an orphaned owner before its release.
        logger
            .Entries.Where(entry =>
                entry.Level >= LogLevel.Warning
                && entry.EventId is not (_FallbackStoppedOnMembershipLossEventId or _OrphanedOwnerReclaimedEventId)
            )
            .Should()
            .HaveCount(logs ? 1 : 0);

        await service.StopAsync(AbortToken);

        async Task<T> fail<T>(Exception exception)
        {
            await membershipLost.CancelAsync();

            throw exception;
        }
    }

    private static Exception _Fault(string kind)
    {
        return kind switch
        {
            _Database => new StoreFault(),
            _WrappedDatabase => new InvalidOperationException("The retry limit was exceeded.", new StoreFault()),
            _Canceled => new OperationCanceledException(),
            _InvalidOperation => new InvalidOperationException("A bug."),
            _ => new NotSupportedException("A bug."),
        };
    }

    private static async Task<T> _FailOnceCancelled<T>(
        Exception exception,
        Action entered,
        CancellationToken cancellationToken
    )
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = cancellationToken.Register(() => cancelled.TrySetResult());
        entered();
        await cancelled.Task;

        throw exception;
    }

    private static List<object?> _CaptureHostExceptions(SchedulerFixture fixture)
    {
        List<object?> reported = [];
        fixture.ExecutionContext.NotifyCoreAction = (value, type) =>
        {
            if (type == CoreNotifyActionType.NotifyHostExceptionMessage)
            {
                reported.Add(value);
            }
        };

        return reported;
    }

    private async Task _RestartRunningPollAsync(SchedulerFixture fixture, SemaphoreSlim polls)
    {
        (await polls.WaitAsync(HeadlessTestTaskExtensions.DefaultTimeout, AbortToken)).Should().BeTrue();
        fixture.Service.Restart();
        await fixture.Clock.WaitForTimerAsync(_RestartDebounce, AbortToken);
        fixture.Clock.Advance(_RestartDebounce);
    }

    private sealed class StoreFault(string? sqlState = null) : DbException("The store failed.")
    {
        public override string? SqlState => sqlState;
    }
}
