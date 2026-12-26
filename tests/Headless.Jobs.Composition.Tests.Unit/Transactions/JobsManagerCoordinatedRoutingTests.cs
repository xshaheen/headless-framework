// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Dispatcher;
using Headless.Jobs.Instrumentation;
using Headless.Jobs.JobsThreadPool;
using Headless.Jobs.Managers;
using Headless.Jobs.Provider;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Transactions;

/// <summary>
/// Unit coverage for <see cref="JobsManager{TTimeJob,TCronJob}" /> commit-coordination routing: the synchronous
/// capture fork, the fail-loud cases, and the post-commit signal hand-off to the hosted worker. Atomicity itself
/// (rows committing / discarding with the caller's transaction) is integration-only — see the EF harness conformance
/// suite; the worker's own bounds are covered by <see cref="JobsPostCommitSignalServiceTests" />.
/// </summary>
public sealed partial class JobsManagerCoordinatedRoutingTests : TestBase
{
    // The node clock a test gets unless it passes its own; the time-job builders below are due relative to it.
    private static readonly DateTimeOffset _NodeNow = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const string _FunctionName = "routing-test-fn";

    // The refusal the enlisted receiver raises over a resource-less unit: it names the missing relational resource.
    private const string _NoRelationalResourceRefusal =
        "*requires the unit of work to carry a live relational resource*";

    // Every wait on worker progress is bounded so a regression fails the test instead of hanging the run.
    private static readonly TimeSpan _WaitTimeout = TimeSpan.FromSeconds(30);

    // A store anchor far from any plausible node clock, so a store-anchored seed is unmistakable in an assertion.
    private static readonly DateTimeOffset _StoreAnchorUtc = new(2031, 3, 4, 5, 6, 7, TimeSpan.Zero);

    private readonly List<JobsPostCommitSignalService> _workers = [];
    private readonly List<UnitOfWorkProbe> _scopes = [];

    private JobFunctionRegistry _registry = _BuildRegistry();

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var worker in _workers)
        {
            await worker.StopAsync(AbortToken);
            worker.Dispose();
        }

        // Newest first: a scope opened inside another must be disposed before it.
        for (var i = _scopes.Count - 1; i >= 0; i--)
        {
            await _scopes[i].DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task without_coordinator_takes_direct_path(bool isCron)
    {
        var sut = _CreateSut(CoordinatorMode.None, withWriter: false);

        if (isCron)
        {
            var result = await sut.Cron.AddAsync(_CronJob(), AbortToken);

            result.Should().NotBeNull();
            await sut
                .Persistence.Received(1)
                .InsertCronJobsAsync(
                    Arg.Any<CronJobEntity[]>(),
                    Arg.Any<CronSchedulePositionSeeder>(),
                    Arg.Any<CancellationToken>()
                );
        }
        else
        {
            var result = await sut.Time.AddAsync(_FutureTimeJob(), AbortToken);

            result.Should().NotBeNull();
            await sut
                .Persistence.Received(1)
                .AddTimeJobsAsync(Arg.Any<TimeJobEntity[]>(), Arg.Any<CancellationToken>());
            sut.Scheduler.Received(1).RestartIfNeeded(Arg.Any<DateTimeOffset>());
            await sut.Notification.Received(1).AddTimeJobNotifyAsync(Arg.Any<Guid>());
        }
    }

    [Fact]
    public async Task immediate_dispatch_threads_the_persisted_tenant_into_the_dispatched_state()
    {
        // #278: the immediate-dispatch branch builds JobExecutionState from the ACQUIRED row via
        // _BuildContextFromNonGeneric. The execute middleware restores the tenant from that state, so a copy-paste
        // slip on the TenantId assignment would silently dispatch the job system-scope. Pin it here.
        var sut = _CreateSut(CoordinatorMode.None, withWriter: false, dispatcherEnabled: true);
        var acquired = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = _FunctionName,
            TenantId = "t-root",
            ScheduledAt = _StoreAnchorUtc,
            Children =
            [
                new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    Function = _FunctionName,
                    TenantId = "t-child",
                },
            ],
        };
        sut.Admission.QueueImmediateTimeJobsAsync(default!, AbortToken).ReturnsForAnyArgs([acquired]);
        JobExecutionState[]? dispatched = null;
        sut.Dispatcher.DispatchAsync(
                Arg.Do<JobExecutionState[]>(states => dispatched = states),
                Arg.Any<Action<JobExecutionState>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.CompletedTask);

        await sut.Time.AddAsync(_ImmediateTimeJob(), AbortToken);

        var rootState = dispatched.Should().ContainSingle().Which;
        rootState.TenantId.Should().Be("t-root");
        rootState.TimeJobChildren.Should().ContainSingle().Which.TenantId.Should().Be("t-child");
    }

    [Fact]
    public async Task add_stamps_the_entire_chain_with_injected_identity_and_time_services()
    {
        var now = new DateTimeOffset(2026, 7, 18, 9, 30, 0, TimeSpan.Zero);
        var rootId = Guid.Parse("01981f40-29c0-7000-8000-000000000001");
        var childId = Guid.Parse("01981f40-29c0-7000-8000-000000000002");
        var grandChildId = Guid.Parse("01981f40-29c0-7000-8000-000000000003");
        var guidGenerator = Substitute.For<IGuidGenerator>();
        guidGenerator.Create().Returns(rootId, childId, grandChildId);
        var sut = _CreateSut(
            CoordinatorMode.None,
            withWriter: false,
            timeProvider: new FakeTimeProvider(now),
            guidGenerator: guidGenerator
        );
        // A pre-built root -> child -> grandchild tree with no ids or parent links, but every node carries distinct
        // stale (non-now) CreatedAt/UpdatedAt. The manager must OVERWRITE those with its injected clock — not merely
        // fill defaults on unstamped nodes.
        var stale = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var job = new TimeJobEntity
        {
            Function = _FunctionName,
            ScheduledAt = now.AddHours(1),
            CreatedAt = stale,
            UpdatedAt = stale.AddDays(1),
            Children =
            [
                new TimeJobEntity
                {
                    Function = _FunctionName,
                    RunCondition = RunCondition.OnSuccess,
                    CreatedAt = stale.AddDays(2),
                    UpdatedAt = stale.AddDays(3),
                    Children =
                    [
                        new TimeJobEntity
                        {
                            Function = _FunctionName,
                            RunCondition = RunCondition.OnSuccess,
                            CreatedAt = stale.AddDays(4),
                            UpdatedAt = stale.AddDays(5),
                        },
                    ],
                },
            ],
        };

        var result = await sut.Time.AddAsync(job, AbortToken);

        var child = result.Children.Should().ContainSingle().Subject;
        var grandChild = child.Children.Should().ContainSingle().Subject;
        result.Id.Should().Be(rootId);
        result.ParentId.Should().BeNull();
        child.Id.Should().Be(childId);
        child.ParentId.Should().Be(rootId);
        grandChild.Id.Should().Be(grandChildId);
        grandChild.ParentId.Should().Be(childId);
        TimeJobEntity[] chain = [result, child, grandChild];
        foreach (var item in chain)
        {
            item.CreatedAt.Should().Be(now);
            item.UpdatedAt.Should().Be(now);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task schedule_middleware_that_omits_next_rejects_before_any_write(bool isBatch)
    {
        using (_ReplaceScheduleDispatch(static (_, _, _) => Task.CompletedTask))
        {
            var sut = _CreateSut(isBatch ? CoordinatorMode.None : CoordinatorMode.LiveRelational, withWriter: !isBatch);
            Func<Task> act = isBatch
                ? async () => _ = await sut.Time.AddBatchAsync([_FutureTimeJob(), _FutureTimeJob()], AbortToken)
                : async () => _ = await sut.Time.AddAsync(_FutureTimeJob(), AbortToken);

            await act.Should().ThrowAsync<JobValidationException>();
            await _AssertNoTimeJobWritesAsync(sut, checkWriter: !isBatch);
            if (isBatch)
            {
                await sut.Notification.DidNotReceive().AddTimeJobsBatchNotifyAsync();
            }
            else
            {
                sut.Coordinator!.OnCommitCount.Should().Be(0);
                sut.Scheduler.DidNotReceiveWithAnyArgs().RestartIfNeeded(default);
            }
        }
    }

    [Fact]
    public async Task Time_batch_schedule_middleware_runs_before_manager_normalizes_the_entity()
    {
        DateTimeOffset? scheduledAtSeenByMiddleware = DateTimeOffset.MaxValue;
        using (
            _ReplaceScheduleDispatch(
                (context, next, token) =>
                {
                    scheduledAtSeenByMiddleware = ((TimeJobEntity)context.Job).ScheduledAt;
                    return next(token);
                }
            )
        )
        {
            var sut = _CreateSut(CoordinatorMode.None, withWriter: false);
            var job = _RunNowTimeJob();

            await sut.Time.AddBatchAsync([job], AbortToken);

            scheduledAtSeenByMiddleware.Should().BeNull();
            job.ScheduledAt.Should().NotBeNull();
        }
    }

    [Fact]
    public async Task Cron_batch_schedule_middleware_runs_before_expression_validation()
    {
        using (
            _ReplaceScheduleDispatch(
                static (context, next, token) =>
                {
                    ((CronJobEntity)context.Job).Expression = "0 0 0 * * *";
                    return next(token);
                }
            )
        )
        {
            var sut = _CreateSut(CoordinatorMode.None, withWriter: false);
            var job = _CronJob();
            job.Expression = "invalid";

            var result = await sut.Cron.AddBatchAsync([job], AbortToken);

            result.Should().ContainSingle().Which.Should().BeSameAs(job);
        }
    }

    [Fact]
    public async Task time_job_resource_less_unit_refuses_before_any_effect()
    {
        // unit.Jobs on a unit that carries no relational resource (BeginAsync() with no db) cannot enlist, and
        // silently falling back to an autonomous insert would break the promise the receiver makes — refuse
        // before any effect and point at the injected scheduler for an autonomous write.
        var sut = _CreateSut(CoordinatorMode.NonRelational, withWriter: true);

        var act = () => sut.Time.AddAsync(_FutureTimeJob(), AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(_NoRelationalResourceRefusal);
        await _AssertNoTimeJobWritesAsync(sut, checkWriter: true);
        sut.Coordinator!.OnCommitCount.Should().Be(0);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    public async Task dead_transaction_or_non_coordinated_provider_throws_and_persists_nothing(
        bool isCron,
        bool isBatch,
        bool deadTransaction
    )
    {
        // Covers both fail-loud cases across single and batch time/cron paths: a closed/dead transaction resource,
        // and a live relational coordinator paired with a provider that does not implement ICoordinatedJobWriter.
        var sut = _CreateSut(
            deadTransaction ? CoordinatorMode.DeadRelational : CoordinatorMode.LiveRelational,
            withWriter: deadTransaction
        );
        Func<Task> act = (isCron, isBatch) switch
        {
            (false, false) => async () => _ = await sut.Time.AddAsync(_FutureTimeJob(), AbortToken),
            (false, true) => async () =>
                _ = await sut.Time.AddBatchAsync([_FutureTimeJob(), _FutureTimeJob()], AbortToken),
            (true, false) => async () => _ = await sut.Cron.AddAsync(_CronJob(), AbortToken),
            (true, true) => async () => _ = await sut.Cron.AddBatchAsync([_CronJob(), _CronJob()], AbortToken),
        };

        await act.Should().ThrowAsync<InvalidOperationException>();
        if (isCron)
        {
            await _AssertNoCronJobWritesAsync(sut, checkWriter: deadTransaction);
        }
        else
        {
            await _AssertNoTimeJobWritesAsync(sut, checkWriter: deadTransaction);
        }
    }

    [Fact]
    public async Task time_job_unit_of_work_completed_during_schedule_pipeline_throws_and_persists_nothing()
    {
        // The drift re-validation. The capture happens synchronously before the schedule middleware runs; if
        // the SAME unit of work completes underneath the in-flight schedule, the write must refuse to enlist in a unit
        // that already reached its outcome rather than silently falling back to the direct path.
        Sut? sut = null;
        using var dispatch = _ReplaceScheduleDispatch(
            async (_, next, ct) =>
            {
                await sut!.Coordinator!.CommitAsync();
                await next(ct);
            }
        );
        sut = _CreateSut(CoordinatorMode.LiveRelational, withWriter: true);

        var act = () => sut.Time.AddAsync(_FutureTimeJob(), AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no longer active*");
        await _AssertNoTimeJobWritesAsync(sut, checkWriter: true);
    }

    [Fact]
    public async Task should_report_cron_update_success_when_post_commit_notification_fails()
    {
        var sut = _CreateSut(CoordinatorMode.None, withWriter: false);
        var current = _CronJob();
        current.ScheduleRevision = 4;
        var update = _CronJob();
        update.Id = current.Id;
        update.Expression = current.Expression;
        sut.Persistence.GetCronJobByIdAsync(current.Id, AbortToken).Returns(current);
        sut.Persistence.UpdateCronJobsAtomicallyAsync(default!, default, AbortToken).ReturnsForAnyArgs([update]);
        var failure = new InvalidOperationException("notification offline");
        sut.Notification.UpdateCronJobNotifyAsync(update).Returns(_ => throw failure);

        var result = await sut.Cron.UpdateAsync(update, AbortToken);

        result.IsSucceeded.Should().BeTrue();
        result.Result.Should().BeSameAs(update);
        result.AffectedRows.Should().Be(1);
        sut.Logger.Entries.Should().ContainSingle(x => x.Level == LogLevel.Warning && x.Exception == failure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task time_job_coordinated_write_ends_replay_only_in_an_observed_mode_unit(bool observed)
    {
        // Replay re-runs the block that owns the unit. An owned unit (BeginAsync / RunAsync) is the caller's block,
        // which schedules again, so the job write leaves it replayable. An observed unit is the EF save pipeline's
        // own save, which replays without re-running the domain-event handler that scheduled; the row lives in a
        // separate context that the retained tracker cannot restore, so that write must end replay.
        var sut = _CreateSut(
            observed ? CoordinatorMode.ObservedRelational : CoordinatorMode.LiveRelational,
            withWriter: true
        );

        await sut.Time.AddAsync(_FutureTimeJob(), AbortToken);

        sut.Coordinator!.IsRetryPrevented.Should().Be(observed);
    }

    [Fact]
    public async Task time_job_live_coordinator_writes_in_transaction_and_signals_side_effects_on_commit()
    {
        var sut = _CreateSut(CoordinatorMode.LiveRelational, withWriter: true);
        var job = _FutureTimeJob();
        var notified = _NotifiedTimeJob(sut);

        var result = await sut.Time.AddAsync(job, AbortToken);

        result.Should().BeSameAs(job);
        await sut
            .Writer.Received(1)
            .WriteTimeJobsAsync(
                Arg.Is<TimeJobEntity[]>(a => a.Length == 1 && a[0].Id == job.Id),
                Arg.Any<TimeJobDueTimeSeeder?>(),
                Arg.Any<IRelationalUnitOfWorkResource>(),
                Arg.Any<CancellationToken>()
            );
        sut.Coordinator!.OnCommitCount.Should().Be(1);

        // Side effects must NOT have fired synchronously and the row must NOT have gone through the direct insert.
        await _AssertNoTimeJobWritesAsync(sut);
        sut.Scheduler.DidNotReceiveWithAnyArgs().RestartIfNeeded(default);
        await sut.Notification.DidNotReceiveWithAnyArgs().AddTimeJobNotifyAsync(default);

        await sut.Coordinator.CommitAsync();

        // The commit callback only hands the worker a signal: it completes synchronously and runs nothing itself.
        sut.Coordinator.SynchronousCommitCallbacks.Should().Be(1);
        sut.Signals.PendingCount.Should().Be(1);
        sut.Scheduler.DidNotReceiveWithAnyArgs().RestartIfNeeded(default);
        await sut.Notification.DidNotReceiveWithAnyArgs().AddTimeJobNotifyAsync(default);

        await _StartWorkerAsync(sut);
        await notified.Task.WaitAsync(_WaitTimeout, AbortToken);

        sut.Scheduler.Received(1).RestartIfNeeded(job.ScheduledAt!.Value);
        await sut.Notification.Received(1).AddTimeJobNotifyAsync(job.Id);
        // The one signal re-stamps the committed row's change marker before the notification it carries.
        await sut
            .Writer.Received(1)
            .RestampChangesAsync(
                JobChangeKind.TimeJob,
                Arg.Is<Guid[]>(ids => ids.SequenceEqual(new[] { job.Id })),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task failed_change_marker_restamp_still_runs_the_side_effects_and_is_logged_by_the_worker()
    {
        var sut = _CreateSut(CoordinatorMode.LiveRelational, withWriter: true);
        var boom = new InvalidOperationException("restamp boom");
        sut.Writer.RestampChangesAsync(default, default!, AbortToken).ReturnsForAnyArgs(Task.FromException(boom));
        var job = _FutureTimeJob();
        var notified = _NotifiedTimeJob(sut);

        await sut.Time.AddAsync(job, AbortToken);
        await _CommitAndWaitAsync(sut, notified);

        sut.Scheduler.Received(1).RestartIfNeeded(job.ScheduledAt!.Value);
        var entry = await sut.SignalsLogger.WaitForAsync(e => e.Exception is not null, AbortToken);
        entry.Level.Should().Be(LogLevel.Warning);
        entry.Exception.Should().BeSameAs(boom);
    }

    [Fact]
    public async Task post_commit_side_effect_failure_is_logged_by_the_worker_and_never_reaches_the_commit()
    {
        // Crash isolation: once the row is durably committed, a post-commit side-effect failure must NOT
        // surface as a caller error after a successful commit — the worker logs it against the job scope and the
        // polling sweep recovers.
        var sut = _CreateSut(CoordinatorMode.LiveRelational, withWriter: true);
        var boom = new InvalidOperationException("post-commit side effect boom");
        sut.Notification.AddTimeJobNotifyAsync(default).ReturnsForAnyArgs(Task.FromException(boom));

        await sut.Time.AddAsync(_FutureTimeJob(), AbortToken);

        var drain = () => sut.Coordinator!.CommitAsync();
        await drain.Should().NotThrowAsync();
        await _StartWorkerAsync(sut);

        var entry = await sut.SignalsLogger.WaitForAsync(e => e.Exception is not null, AbortToken);
        entry.Level.Should().Be(LogLevel.Warning);
        entry.Exception.Should().BeSameAs(boom);
        sut.Logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task worker_dispatches_an_immediately_due_job_after_commit()
    {
        var sut = _CreateSut(CoordinatorMode.LiveRelational, withWriter: true, dispatcherEnabled: true);
        var job = _ImmediateTimeJob();
        // AddAsync re-stamps the entity id, so the acquired row is built from the id the manager actually asks for.
        sut.Admission.QueueImmediateTimeJobsAsync(default!, AbortToken)
            .ReturnsForAnyArgs(call =>
                [
                    new TimeJobEntity
                    {
                        Id = call.Arg<Guid[]>().Single(),
                        Function = _FunctionName,
                        ScheduledAt = job.ScheduledAt,
                    },
                ]
            );
        var notified = _NotifiedTimeJob(sut);

        await sut.Time.AddAsync(job, AbortToken);
        await _CommitAndWaitAsync(sut, notified);

        await sut
            .Dispatcher.Received(1)
            .DispatchAsync(
                Arg.Is<JobExecutionState[]>(states => states.Single().JobId == job.Id),
                Arg.Any<Action<JobExecutionState>?>(),
                Arg.Any<CancellationToken>()
            );
        sut.Scheduler.DidNotReceiveWithAnyArgs().RestartIfNeeded(default);
    }

    [Fact]
    public async Task waiting_commits_share_one_restamp_and_one_claim_and_each_job_keeps_its_own_wakeup()
    {
        var sut = _CreateSut(CoordinatorMode.LiveRelational, withWriter: true, dispatcherEnabled: true);
        var first = _ImmediateTimeJob();
        var later = _FutureTimeJob();
        var refused = _ImmediateTimeJob();
        var last = _ImmediateTimeJob();
        // The store returns claimed rows in its own order and leaves out the one it refused.
        _AcquireImmediately(sut, id => id != refused.Id);
        var dispatched = _DispatchedJobs(sut);

        await _AddAndDrainAsync(sut, first, later, refused, last);

        await sut
            .Writer.Received(1)
            .RestampChangesAsync(
                JobChangeKind.TimeJob,
                Arg.Is<Guid[]>(ids => ids.SequenceEqual(new[] { first.Id, later.Id, refused.Id, last.Id })),
                Arg.Any<CancellationToken>()
            );
        await sut
            .Admission.Received(1)
            .QueueImmediateTimeJobsAsync(
                Arg.Is<Guid[]>(ids => ids.SequenceEqual(new[] { first.Id, refused.Id, last.Id })),
                Arg.Any<CancellationToken>()
            );
        dispatched.Should().Equal(first.Id, last.Id);
        sut.Scheduler.Received(1).RestartIfNeeded(later.ScheduledAt!.Value);
        // The refused row takes the path a lone commit takes: its own claim, then the scheduler.
        await sut
            .Admission.Received(1)
            .QueueImmediateTimeJobsAsync(
                Arg.Is<Guid[]>(ids => ids.SequenceEqual(new[] { refused.Id })),
                Arg.Any<CancellationToken>()
            );
        sut.Scheduler.Received(1).Restart();
        foreach (var job in new[] { first, later, refused, last })
        {
            await sut.Notification.Received(1).AddTimeJobNotifyAsync(job.Id);
        }

        sut.SignalsLogger.Entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData("restamp")]
    [InlineData("claim")]
    [InlineData("dispatch")]
    [InlineData("notify")]
    public async Task one_job_whose_step_fails_costs_the_commits_waiting_beside_it_nothing(string step)
    {
        var sut = _CreateSut(CoordinatorMode.LiveRelational, withWriter: true, dispatcherEnabled: true);
        var before = _ImmediateTimeJob();
        var failing = _ImmediateTimeJob();
        var after = _ImmediateTimeJob();
        var later = _FutureTimeJob();
        var boom = new InvalidOperationException($"{step} boom");
        var restamped = new HashSet<Guid>();
        sut.Writer.RestampChangesAsync(default, default!, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                var ids = call.Arg<Guid[]>();
                if (step is "restamp" && ids.Contains(failing.Id))
                {
                    return Task.FromException(boom);
                }

                restamped.UnionWith(ids);
                return Task.CompletedTask;
            });
        _AcquireImmediately(sut, _ => true, ids => step is "claim" && ids.Contains(failing.Id) ? boom : null);
        var dispatched = _DispatchedJobs(sut, id => step is "dispatch" && id == failing.Id ? boom : null);
        sut.Notification.AddTimeJobNotifyAsync(default)
            .ReturnsForAnyArgs(call =>
                step is "notify" && call.Arg<Guid>() == failing.Id ? Task.FromException(boom) : Task.CompletedTask
            );

        await _AddAndDrainAsync(sut, before, failing, after, later);

        restamped.Should().Contain([before.Id, after.Id, later.Id]);
        dispatched.Should().Contain([before.Id, after.Id]).And.OnlyHaveUniqueItems();
        sut.Scheduler.Received(1).RestartIfNeeded(later.ScheduledAt!.Value);
        foreach (var job in new[] { before, after, later })
        {
            await sut.Notification.Received(1).AddTimeJobNotifyAsync(job.Id);
        }

        // As after a lone commit, a failed re-stamp or notification does not withhold the job's own start.
        dispatched.Contains(failing.Id).Should().Be(step is "restamp" or "notify");
        // The failing job reports once for itself; a failed pass adds one entry for the pass.
        sut.SignalsLogger.Entries.Should()
            .HaveCount(step is "notify" ? 1 : 2)
            .And.OnlyContain(e => e.Level == LogLevel.Warning && ReferenceEquals(e.Exception, boom));
    }

    [Fact]
    public async Task shutdown_during_a_shared_pass_hands_back_every_claimed_job_the_full_pool_did_not_take()
    {
        // A long-running job takes no place in the pool's queue, so it could not wait behind a full one.
        _registry = _BuildRegistry(priority: JobPriority.Normal);
        var sut = _CreateSut(CoordinatorMode.LiveRelational, withWriter: true, dispatcherEnabled: true);
        var jobs = new[] { _ImmediateTimeJob(), _ImmediateTimeJob(), _ImmediateTimeJob() };
        _AcquireImmediately(sut, _ => true);
        var handedBack = new TaskCompletionSource<Guid[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var claims = Substitute.For<IInternalJobManager>();
        claims
            .ReleaseAcquiredResources(default!, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                call.Arg<CancellationToken>().CanBeCanceled.Should().BeFalse("the token that ended the pass has fired");
                handedBack.TrySetResult([.. call.Arg<JobExecutionState[]>().Select(state => state.JobId)]);
                return Task.CompletedTask;
            });
        claims.SetTickersInProgress(default!, AbortToken).ReturnsForAnyArgs([]);
        // The dispatcher asks the gate about a job right before it offers it to the pool, so the second question means
        // the first job took the last place.
        var secondJobOffered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var offered = 0;
        var gate = Substitute.For<IJobFunctionConcurrencyGate>();
        gate.GetSemaphoreOrNull(default!, default)
            .ReturnsForAnyArgs(_ =>
            {
                if (Interlocked.Increment(ref offered) == 2)
                {
                    secondJobOffered.TrySetResult();
                }

                return null;
            });
        await using var pool = new JobsTaskScheduler(maxConcurrency: 1, timeProvider: TimeProvider.System);
        var releasePool = await _FillPoolLeavingOnePlaceAsync(pool);
        await using var handlerServices = new ServiceCollection().BuildServiceProvider();
        var dispatcher = _RealDispatcher(handlerServices, pool, gate, claims);
        sut.Dispatcher.DispatchAsync(default!, default, AbortToken)
            .ReturnsForAnyArgs(call =>
                dispatcher.DispatchAsync(
                    call.Arg<JobExecutionState[]>(),
                    call.Arg<Action<JobExecutionState>?>(),
                    call.Arg<CancellationToken>()
                )
            );

        foreach (var job in jobs)
        {
            await sut.Time.AddAsync(job, AbortToken);
        }

        await sut.Coordinator!.CommitAsync();
        await _StartWorkerAsync(sut);
        await secondJobOffered.Task.WaitAsync(_WaitTimeout, AbortToken);
        using var shutdownBudget = new CancellationTokenSource();
        var stop = sut.Signals.StopAsync(shutdownBudget.Token);
        await shutdownBudget.CancelAsync();
        await stop.WaitAsync(_WaitTimeout, AbortToken);

        (await handedBack.Task.WaitAsync(_WaitTimeout, AbortToken)).Should().Equal(jobs[1].Id, jobs[2].Id);
        releasePool.TrySetResult();
        (await pool.WaitForRunningTasksAsync(_WaitTimeout)).Should().BeTrue();
    }

    [Fact]
    public async Task a_schedule_change_between_two_jobs_keeps_them_out_of_one_shared_pass()
    {
        var sut = _CreateSut(CoordinatorMode.LiveRelational, withWriter: true, dispatcherEnabled: true);
        var before = _ImmediateTimeJob();
        var after = _ImmediateTimeJob();
        _AcquireImmediately(sut, _ => true);
        var dispatched = _DispatchedJobs(sut);
        sut.Writer.CancelKeyedTimeJobAsync(default!, default!, default, default!, AbortToken)
            .ReturnsForAnyArgs(
                new JobScheduleResult(JobScheduleDisposition.Cancelled, Guid.NewGuid(), 2, JobStatus.Cancelled)
            );

        await sut.Time.AddAsync(before, AbortToken);
        await sut.Time.CancelKeyedAsync(new JobKeyScope(_FunctionName), new JobKey("order-1"), 1, AbortToken);
        await sut.Time.AddAsync(after, AbortToken);
        await sut.Coordinator!.CommitAsync();
        await _DrainAsync(sut);

        await sut.Writer.ReceivedWithAnyArgs(3).RestampChangesAsync(default, default!, AbortToken);
        await sut.Admission.ReceivedWithAnyArgs(2).QueueImmediateTimeJobsAsync(default!, AbortToken);
        dispatched.Should().Equal(before.Id, after.Id);
    }

    [Fact]
    public async Task worker_arms_the_scheduler_restart_for_a_job_due_later()
    {
        var sut = _CreateSut(CoordinatorMode.LiveRelational, withWriter: true, dispatcherEnabled: true);
        var job = _FutureTimeJob();
        var notified = _NotifiedTimeJob(sut);

        await sut.Time.AddAsync(job, AbortToken);
        await _CommitAndWaitAsync(sut, notified);

        sut.Scheduler.Received(1).RestartIfNeeded(job.ScheduledAt!.Value);
        await sut.Admission.DidNotReceiveWithAnyArgs().QueueImmediateTimeJobsAsync(default!, AbortToken);
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(600, false)]
    public async Task worker_routes_a_delayed_job_by_whether_its_delay_elapsed_between_write_and_commit(
        int delaySeconds,
        bool expectedImmediate
    )
    {
        // The store anchor is years from this node's clock, so a decision that compared the store-stamped due time
        // with node-now would take the wrong branch. Advancing the node clock by 5s makes a 5s delay due at commit
        // while leaving a 10m delay scheduled for the store's due time.
        var nodeClock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 13, 12, 0, 0, TimeSpan.Zero));
        var sut = _CreateSut(
            CoordinatorMode.LiveRelational,
            withWriter: true,
            dispatcherEnabled: true,
            timeProvider: nodeClock
        );
        var job = _RunNowTimeJob();
        sut.Admission.QueueImmediateTimeJobsAsync(default!, AbortToken).ReturnsForAnyArgs([]);
        var notified = _NotifiedTimeJob(sut);

        await sut.Manager.AddTimeJobAfterAsync(job, TimeSpan.FromSeconds(delaySeconds), sut.Coordinator, AbortToken);
        nodeClock.Advance(TimeSpan.FromSeconds(5));
        await _CommitAndWaitAsync(sut, notified);

        var expectedDueUtc = _StoreAnchorUtc.AddSeconds(delaySeconds);
        job.ScheduledAt.Should().Be(expectedDueUtc);
        if (expectedImmediate)
        {
            await sut
                .Admission.Received(1)
                .QueueImmediateTimeJobsAsync(
                    Arg.Is<Guid[]>(ids => ids.Single() == job.Id),
                    Arg.Any<CancellationToken>()
                );
            // The unacquired due row is handed to the scheduler with an unconditional wake, never a timed one.
            sut.Scheduler.DidNotReceiveWithAnyArgs().RestartIfNeeded(default);
        }
        else
        {
            sut.Scheduler.Received(1).RestartIfNeeded(expectedDueUtc);
            await sut.Admission.DidNotReceiveWithAnyArgs().QueueImmediateTimeJobsAsync(default!, AbortToken);
        }
    }

    // The node clock sits on either side of the store anchor: a run-now job must be stamped from the store and taken
    // by the immediate path in both cases. With the node behind the store, a decision that compared the store stamp
    // with node-now would see the job as not yet due and schedule it.
    [Theory]
    [InlineData(-1825)]
    [InlineData(1825)]
    public async Task run_now_enqueue_is_stamped_from_the_store_and_acquired_immediately_whatever_the_node_skew(
        int nodeOffsetDays
    )
    {
        var nodeClock = new FakeTimeProvider(_StoreAnchorUtc.AddDays(nodeOffsetDays));
        var sut = _CreateSut(CoordinatorMode.None, withWriter: false, dispatcherEnabled: true, timeProvider: nodeClock);
        sut.Admission.QueueImmediateTimeJobsAsync(default!, AbortToken).ReturnsForAnyArgs([]);
        var job = _RunNowTimeJob();

        var result = await sut.Time.AddAsync(job, AbortToken);

        result.ScheduledAt.Should().Be(_StoreAnchorUtc);
        await sut
            .Admission.Received(1)
            .QueueImmediateTimeJobsAsync(Arg.Is<Guid[]>(ids => ids.Single() == job.Id), Arg.Any<CancellationToken>());
        sut.Scheduler.DidNotReceiveWithAnyArgs().RestartIfNeeded(default);
    }

    [Fact]
    public async Task run_now_batch_roots_share_one_store_instant_and_an_absolute_root_is_kept()
    {
        var nodeClock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 13, 12, 0, 0, TimeSpan.Zero));
        var sut = _CreateSut(CoordinatorMode.None, withWriter: false, dispatcherEnabled: true, timeProvider: nodeClock);
        sut.Admission.QueueImmediateTimeJobsAsync(default!, AbortToken).ReturnsForAnyArgs([]);
        var absoluteTime = nodeClock.GetUtcNow().AddHours(1);
        TimeJobEntity[] runNow = [_RunNowTimeJob(), _RunNowTimeJob(), _RunNowTimeJob()];
        var absolute = _CreateTimeJob(absoluteTime);

        var result = await sut.Time.AddBatchAsync([.. runNow, absolute], AbortToken);

        result.Take(3).Should().AllSatisfy(job => job.ScheduledAt.Should().Be(_StoreAnchorUtc));
        result[3].ScheduledAt.Should().Be(absoluteTime);
        var runNowIds = runNow.Select(x => x.Id).ToHashSet();
        await sut
            .Admission.Received(1)
            .QueueImmediateTimeJobsAsync(
                Arg.Is<Guid[]>(ids => ids.Length == 3 && ids.All(runNowIds.Contains)),
                Arg.Any<CancellationToken>()
            );
        sut.Scheduler.Received(1).RestartIfNeeded(absoluteTime);
    }

    [Fact]
    public async Task coordinated_run_now_enqueue_is_stamped_from_the_store_and_acquired_after_a_slow_commit()
    {
        var nodeClock = new FakeTimeProvider(_StoreAnchorUtc.AddDays(-1825));
        var sut = _CreateSut(
            CoordinatorMode.LiveRelational,
            withWriter: true,
            dispatcherEnabled: true,
            timeProvider: nodeClock
        );
        sut.Admission.QueueImmediateTimeJobsAsync(default!, AbortToken).ReturnsForAnyArgs([]);
        var notified = _NotifiedTimeJob(sut);
        var job = _RunNowTimeJob();

        var result = await sut.Time.AddAsync(job, AbortToken);
        nodeClock.Advance(TimeSpan.FromSeconds(3));
        await _CommitAndWaitAsync(sut, notified);

        result.ScheduledAt.Should().Be(_StoreAnchorUtc);
        await sut
            .Admission.Received(1)
            .QueueImmediateTimeJobsAsync(Arg.Is<Guid[]>(ids => ids.Single() == job.Id), Arg.Any<CancellationToken>());
        sut.Scheduler.DidNotReceiveWithAnyArgs().RestartIfNeeded(default);
    }

    [Fact]
    public async Task the_in_memory_store_not_the_manager_stamps_a_run_now_root()
    {
        // The clock moves between the manager's entry and the store's write; the persisted stamp must be the store's
        // reading, taken inside the write, not a value the manager computed before handing the row over.
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 13, 12, 0, 0, TimeSpan.Zero));
        var sut = _CreateSut(CoordinatorMode.None, withWriter: false, timeProvider: clock);
        await using var storeServices = new ServiceCollection()
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton<IGuidGenerator>(new SequentialGuidGenerator(SequentialGuidType.Version7))
            .BuildServiceProvider();
        var store = new JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>(storeServices);
        sut.Persistence.AddTimeJobsAsync([], default!, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                clock.Advance(TimeSpan.FromMinutes(1));
                return store.AddTimeJobsAsync(
                    call.Arg<TimeJobEntity[]>(),
                    call.Arg<TimeJobDueTimeSeeder>(),
                    AbortToken
                );
            });
        var entered = clock.GetUtcNow();

        var result = await sut.Time.AddAsync(_RunNowTimeJob(), AbortToken);

        var stored = await store.GetTimeJobByIdAsync(result.Id, AbortToken);
        stored.Should().NotBeNull();
        stored!.ScheduledAt.Should().Be(entered.AddMinutes(1));
        result.ScheduledAt.Should().Be(stored.ScheduledAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task full_signal_channel_drops_signal_and_the_commit_still_completes(bool isCron)
    {
        // The cron-expressions cache feeds only the fingerprint sweep's zone set, which tolerates a stale entry until
        // it expires, so its invalidation rides the drop-on-full channel like every other side effect.
        var sut = _CreateSut(CoordinatorMode.LiveRelational, withWriter: true);
        _FillSignalChannel(sut);

        if (isCron)
        {
            await sut.Cron.AddAsync(_CronJob(), AbortToken);
        }
        else
        {
            await sut.Time.AddAsync(_FutureTimeJob(), AbortToken);
        }

        var drain = () => sut.Coordinator!.CommitAsync();

        await drain.Should().NotThrowAsync();
        sut.Coordinator!.SynchronousCommitCallbacks.Should().Be(1);
        sut.Signals.PendingCount.Should().Be(JobsPostCommitSignalService.Capacity);
        sut.SignalsLogger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Exception == null);
        if (isCron)
        {
            await sut.Writer.DidNotReceive().InvalidateCronExpressionsCacheAsync();
        }
    }

    [Fact]
    public async Task stalled_cron_cache_invalidation_arms_the_restart_first_and_the_worker_abandons_it_at_its_bound()
    {
        var sut = _CreateSut(
            CoordinatorMode.LiveRelational,
            withWriter: true,
            timeProvider: new FakeTimeProvider(),
            signalDeadline: TimeSpan.FromMilliseconds(50)
        );
        var neverCompletes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.Writer.InvalidateCronExpressionsCacheAsync().Returns(neverCompletes.Task);

        await sut.Cron.AddAsync(_CronJob(), AbortToken);
        await sut.Coordinator!.CommitAsync();
        await _StartWorkerAsync(sut);

        // The registered clock never advances; the bound still fires because it waits real time.
        await sut.SignalsLogger.WaitForAsync(e => e.Level == LogLevel.Warning && e.Exception == null, AbortToken);
        sut.Scheduler.Received(1).RestartIfNeeded(Arg.Any<DateTimeOffset>());
        await sut.Notification.DidNotReceiveWithAnyArgs().AddCronJobNotifyAsync(default!);
        neverCompletes.SetResult();
    }

    [Fact]
    public async Task stalled_cron_cache_invalidation_never_holds_the_commit_when_the_registered_clock_is_frozen()
    {
        // A registered clock that never advances (a test host's FakeTimeProvider) must not turn a stalled cache into
        // a commit that never returns: the commit callback only hands the work to the post-commit worker.
        var sut = _CreateSut(CoordinatorMode.LiveRelational, withWriter: true, timeProvider: new FakeTimeProvider());
        var neverCompletes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.Writer.InvalidateCronExpressionsCacheAsync().Returns(neverCompletes.Task);

        await sut.Cron.AddAsync(_CronJob(), AbortToken);

        try
        {
            await sut.Coordinator!.CommitAsync().WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        }
        finally
        {
            neverCompletes.SetResult();
        }

        sut.Signals.PendingCount.Should().Be(1);
    }

    [Fact]
    public async Task cron_cache_invalidation_failure_is_logged_and_the_notification_still_runs()
    {
        var sut = _CreateSut(CoordinatorMode.LiveRelational, withWriter: true);
        var cron = _CronJob();
        var notified = _NotifiedCronJob(sut, cron);
        var boom = new InvalidOperationException("cache offline");
        sut.Writer.InvalidateCronExpressionsCacheAsync().Returns(Task.FromException(boom));

        await sut.Cron.AddAsync(cron, AbortToken);
        var drain = () => sut.Coordinator!.CommitAsync();

        await drain.Should().NotThrowAsync();
        await _StartWorkerAsync(sut);
        await notified.Task.WaitAsync(_WaitTimeout, AbortToken);

        sut.Logger.Entries.Should()
            .ContainSingle(e => e.Level == LogLevel.Warning && ReferenceEquals(e.Exception, boom));
        sut.Scheduler.Received(1).RestartIfNeeded(Arg.Any<DateTimeOffset>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task coordinated_enqueue_runs_nothing_when_the_scope_rolls_back(bool isCron)
    {
        // Coordinated side effects must fire only on commit — a rollback discards the row, so nothing may reach the
        // worker, the cache invalidation, or the scheduler for work that was rolled back.
        var sut = _CreateSut(CoordinatorMode.LiveRelational, withWriter: true);
        CronJobEntity? cron = null;

        if (isCron)
        {
            cron = _CronJob();
            await sut.Cron.AddAsync(cron, AbortToken);
        }
        else
        {
            await sut.Time.AddAsync(_FutureTimeJob(), AbortToken);
        }

        sut.Coordinator!.OnCommitCount.Should().Be(1);
        await sut.Coordinator.RollbackAsync();

        sut.Signals.PendingCount.Should().Be(0);
        sut.Scheduler.DidNotReceiveWithAnyArgs().RestartIfNeeded(default);
        if (isCron)
        {
            await sut
                .Writer.Received(1)
                .WriteCronJobsAsync(
                    Arg.Is<CronJobEntity[]>(a => a.Single().Id == cron!.Id),
                    Arg.Any<CronSchedulePositionSeeder>(),
                    Arg.Any<IRelationalUnitOfWorkResource>(),
                    Arg.Any<CancellationToken>()
                );
            await sut.Writer.DidNotReceive().InvalidateCronExpressionsCacheAsync();
            await sut.Notification.DidNotReceiveWithAnyArgs().AddCronJobNotifyAsync(default!);
        }
        else
        {
            await sut.Notification.DidNotReceiveWithAnyArgs().AddTimeJobNotifyAsync(default);
        }
    }

    [Fact]
    public async Task keyed_replace_and_cancel_each_enqueue_one_schedule_changed_signal()
    {
        var sut = _CreateSut(CoordinatorMode.LiveRelational, withWriter: true);
        var supersededId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        sut.Writer.WriteKeyedTimeJobAsync(default!, default!, default, default!, AbortToken)
            .ReturnsForAnyArgs(
                new KeyedJobWriteResult(
                    new JobScheduleResult(JobScheduleDisposition.Replaced, runId, 2, JobStatus.Idle),
                    supersededId
                )
            );
        sut.Writer.CancelKeyedTimeJobAsync(default!, default!, default, default!, AbortToken)
            .ReturnsForAnyArgs(new JobScheduleResult(JobScheduleDisposition.Cancelled, runId, 2, JobStatus.Cancelled));
        var restarts = 0;
        var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.Scheduler.When(x => x.Restart())
            .Do(_ =>
            {
                if (Interlocked.Increment(ref restarts) == 2)
                {
                    restarted.TrySetResult();
                }
            });

        var replaced = await sut.Time.ScheduleKeyedAsync(new JobKey("order-1"), _FutureTimeJob(), 1, AbortToken);
        var cancelled = await sut.Time.CancelKeyedAsync(
            new JobKeyScope(_FunctionName),
            new JobKey("order-1"),
            2,
            AbortToken
        );

        replaced.IsProvisional.Should().BeTrue();
        cancelled.IsProvisional.Should().BeTrue();
        sut.Coordinator!.OnCommitCount.Should().Be(2);
        sut.Scheduler.DidNotReceive().Restart();

        await sut.Coordinator.CommitAsync();

        sut.Coordinator.SynchronousCommitCallbacks.Should().Be(2);
        sut.Signals.PendingCount.Should().Be(2);

        await _StartWorkerAsync(sut);
        await restarted.Task.WaitAsync(_WaitTimeout, AbortToken);

        sut.Scheduler.Received(2).Restart();
    }

    [Fact]
    public async Task time_job_batch_produces_one_signal_carrying_all_ids()
    {
        var sut = _CreateSut(CoordinatorMode.LiveRelational, withWriter: true, dispatcherEnabled: true);
        var due = _ImmediateTimeJob();
        var later = _FutureTimeJob();
        sut.Admission.QueueImmediateTimeJobsAsync(default!, AbortToken).ReturnsForAnyArgs([]);
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.Notification.AddTimeJobsBatchNotifyAsync()
            .Returns(_ =>
            {
                notified.TrySetResult();
                return Task.CompletedTask;
            });

        await sut.Time.AddBatchAsync([due, later], AbortToken);
        await sut.Coordinator!.CommitAsync();

        sut.Coordinator.OnCommitCount.Should().Be(1);
        sut.Signals.PendingCount.Should().Be(1);

        await _StartWorkerAsync(sut);
        await notified.Task.WaitAsync(_WaitTimeout, AbortToken);

        await sut.Notification.Received(1).AddTimeJobsBatchNotifyAsync();
        await sut
            .Admission.Received(1)
            .QueueImmediateTimeJobsAsync(Arg.Is<Guid[]>(ids => ids.Single() == due.Id), Arg.Any<CancellationToken>());
        sut.Scheduler.Received(1).RestartIfNeeded(later.ScheduledAt!.Value);
    }

    [Fact]
    public async Task coordinated_enqueue_with_background_services_disabled_commits_and_the_worker_stays_quiet()
    {
        // DisableBackgroundServices(): the dispatcher and scheduler are no-ops, but the callback shape is uniform —
        // the worker still runs the signal (notify only) and nothing surfaces to the caller.
        var sut = _CreateSut(CoordinatorMode.LiveRelational, withWriter: true, dispatcherEnabled: false);
        var notified = _NotifiedTimeJob(sut);

        await sut.Time.AddAsync(_ImmediateTimeJob(), AbortToken);
        var drain = () => sut.Coordinator!.CommitAsync();
        await drain.Should().NotThrowAsync();
        await _StartWorkerAsync(sut);
        await notified.Task.WaitAsync(_WaitTimeout, AbortToken);

        await sut.Admission.DidNotReceiveWithAnyArgs().QueueImmediateTimeJobsAsync(default!, AbortToken);
        await sut.Dispatcher.DidNotReceiveWithAnyArgs().DispatchAsync(default!, default, AbortToken);
        sut.SignalsLogger.Entries.Should().BeEmpty();
    }

    [Fact]
    public void jobs_host_registers_the_post_commit_worker_even_with_background_services_disabled()
    {
        var services = _BuildJobsOnlyServices();
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<ITimeJobManager<TimeJobEntity>>().Should().NotBeNull();
        provider
            .GetServices<IHostedService>()
            .Should()
            .ContainSingle(x => x is JobsPostCommitSignalService)
            .Which.Should()
            .BeSameAs(provider.GetRequiredService<JobsPostCommitSignalService>());
    }

    [Fact]
    public async Task time_job_live_coordinator_defers_immediate_dispatch_to_the_worker()
    {
        var sut = _CreateSut(CoordinatorMode.LiveRelational, withWriter: true, dispatcherEnabled: true);
        sut.Admission.QueueImmediateTimeJobsAsync(default!, AbortToken).ReturnsForAnyArgs([]);
        var notified = _NotifiedTimeJob(sut);

        await sut.Time.AddAsync(_ImmediateTimeJob(), AbortToken);

        // The immediate-acquire probe is part of the post-commit side effects, not the synchronous enqueue — and not
        // the commit callback either.
        await sut.Admission.DidNotReceiveWithAnyArgs().QueueImmediateTimeJobsAsync(default!, AbortToken);
        await sut.Coordinator!.CommitAsync();
        await sut.Admission.DidNotReceiveWithAnyArgs().QueueImmediateTimeJobsAsync(default!, AbortToken);

        await _StartWorkerAsync(sut);
        await notified.Task.WaitAsync(_WaitTimeout, AbortToken);

        await sut.Admission.Received(1).QueueImmediateTimeJobsAsync(Arg.Any<Guid[]>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task time_job_batch_live_coordinator_routes_all_and_signals_side_effects_once()
    {
        var sut = _CreateSut(CoordinatorMode.LiveRelational, withWriter: true);
        List<TimeJobEntity> jobs = [_FutureTimeJob(), _FutureTimeJob()];
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.Notification.AddTimeJobsBatchNotifyAsync()
            .Returns(_ =>
            {
                notified.TrySetResult();
                return Task.CompletedTask;
            });

        var result = await sut.Time.AddBatchAsync(jobs, AbortToken);

        result.Should().HaveCount(2);
        // The batch reaches the seam as one array in insertion order (AddRange preserves it downstream).
        await sut
            .Writer.Received(1)
            .WriteTimeJobsAsync(
                Arg.Is<TimeJobEntity[]>(a => a.Length == 2 && a[0].Id == jobs[0].Id && a[1].Id == jobs[1].Id),
                Arg.Any<TimeJobDueTimeSeeder?>(),
                Arg.Any<IRelationalUnitOfWorkResource>(),
                Arg.Any<CancellationToken>()
            );
        sut.Coordinator!.OnCommitCount.Should().Be(1);
        await sut.Notification.DidNotReceive().AddTimeJobsBatchNotifyAsync();

        await sut.Coordinator.CommitAsync();
        sut.Signals.PendingCount.Should().Be(1);
        await _StartWorkerAsync(sut);
        await notified.Task.WaitAsync(_WaitTimeout, AbortToken);

        await sut.Notification.Received(1).AddTimeJobsBatchNotifyAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task time_job_with_negative_descendant_retries_is_rejected_before_persistence(bool isBatch)
    {
        var sut = _CreateSut(CoordinatorMode.None, withWriter: false);
        var invalidJob = _FutureTimeJob();
        invalidJob.Children =
        [
            new TimeJobEntity
            {
                Function = _FunctionName,
                ScheduledAt = _StoreAnchorUtc,
                Retries = -1,
            },
        ];
        Func<Task> act = isBatch
            ? async () => _ = await sut.Time.AddBatchAsync([_FutureTimeJob(), invalidJob], AbortToken)
            : async () => _ = await sut.Time.AddAsync(invalidJob, AbortToken);

        (await act.Should().ThrowAsync<JobValidationException>()).WithMessage("*Retries must be >= 0*");
        await _AssertNoTimeJobWritesAsync(sut);
        if (isBatch)
        {
            await sut.Notification.DidNotReceive().AddTimeJobsBatchNotifyAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task cron_live_coordinator_writes_in_transaction_and_signals_side_effects_once(bool isBatch)
    {
        var sut = _CreateSut(CoordinatorMode.LiveRelational, withWriter: true);
        List<CronJobEntity> crons = isBatch ? [_CronJob(), _CronJob()] : [_CronJob()];
        var notified = _NotifiedCronJob(sut, crons[^1]);

        if (isBatch)
        {
            var result = await sut.Cron.AddBatchAsync(crons, AbortToken);
            result.Should().HaveCount(2);
        }
        else
        {
            var result = await sut.Cron.AddAsync(crons[0], AbortToken);
            result.Should().BeSameAs(crons[0]);
        }

        // The batch reaches the seam as one array in insertion order.
        await sut
            .Writer.Received(1)
            .WriteCronJobsAsync(
                Arg.Is<CronJobEntity[]>(a => a.Select(x => x.Id).SequenceEqual(crons.Select(x => x.Id))),
                Arg.Any<CronSchedulePositionSeeder>(),
                Arg.Any<IRelationalUnitOfWorkResource>(),
                Arg.Any<CancellationToken>()
            );
        sut.Coordinator!.OnCommitCount.Should().Be(1);

        // Cache invalidation + scheduler + per-entity notify must be deferred — never on a pre-commit snapshot.
        await sut.Writer.DidNotReceive().InvalidateCronExpressionsCacheAsync();
        await _AssertNoCronJobWritesAsync(sut);
        sut.Scheduler.DidNotReceiveWithAnyArgs().RestartIfNeeded(default);
        await sut.Notification.DidNotReceiveWithAnyArgs().AddCronJobNotifyAsync(default!);

        await sut.Coordinator.CommitAsync();

        // Every side effect, the cache invalidation included, is handed to the worker; the commit runs none.
        await sut.Writer.DidNotReceive().InvalidateCronExpressionsCacheAsync();
        sut.Signals.PendingCount.Should().Be(1);
        sut.Scheduler.DidNotReceiveWithAnyArgs().RestartIfNeeded(default);

        await _StartWorkerAsync(sut);
        await notified.Task.WaitAsync(_WaitTimeout, AbortToken);

        await sut.Writer.Received(1).InvalidateCronExpressionsCacheAsync();
        sut.Scheduler.Received(1).RestartIfNeeded(Arg.Any<DateTimeOffset>());
        foreach (var cron in crons)
        {
            await sut.Notification.Received(1).AddCronJobNotifyAsync(cron);
        }
    }

    [Theory]
    [InlineData("single-missed-run")]
    [InlineData("single-overlap")]
    [InlineData("batch-negative-retries")]
    [InlineData("batch-recovery-settings")]
    public async Task cron_add_rejects_invalid_settings_before_persistence(string scenario)
    {
        var sut = _CreateSut(CoordinatorMode.None, withWriter: false);
        Func<Task> act;
        string[] expectedFragments;

        switch (scenario)
        {
            case "single-missed-run":
            {
                var cron = _CronJob();
                cron.OnMissedRun = (MissedRunPolicy)999;
                act = async () => _ = await sut.Cron.AddAsync(cron, AbortToken);
                expectedFragments = ["not defined"];
                break;
            }
            case "single-overlap":
            {
                var cron = _CronJob();
                cron.OnOverlap = (CronOverlapPolicy)999;
                act = async () => _ = await sut.Cron.AddAsync(cron, AbortToken);
                expectedFragments = ["Overlap policy", "not defined"];
                break;
            }
            case "batch-negative-retries":
            {
                var invalidCron = _CronJob();
                invalidCron.Retries = -1;
                act = async () => _ = await sut.Cron.AddBatchAsync([_CronJob(), invalidCron], AbortToken);
                expectedFragments = ["Retries must be >= 0"];
                break;
            }
            case "batch-recovery-settings":
            {
                var invalidPolicy = _CronJob();
                invalidPolicy.OnMissedRun = (MissedRunPolicy)999;
                var invalidGrace = _CronJob();
                invalidGrace.MissedRunGraceSeconds = -1;
                act = async () => _ = await sut.Cron.AddBatchAsync([invalidPolicy, invalidGrace], AbortToken);
                expectedFragments = ["not defined", "greater than zero"];
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario));
        }

        var exception = (await act.Should().ThrowAsync<JobValidationException>()).Which;
        foreach (var fragment in expectedFragments)
        {
            exception.Message.Should().Contain(fragment);
        }

        await _AssertNoCronJobWritesAsync(sut);
    }

    [Theory]
    [InlineData("single-overlap", "Overlap policy", false)]
    [InlineData("single-grace", "greater than zero", false)]
    [InlineData("batch-missed-run", "not defined", true)]
    public async Task cron_update_rejects_invalid_settings_before_reading_storage(
        string scenario,
        string expectedFragment,
        bool isBatch
    )
    {
        var sut = _CreateSut(CoordinatorMode.None, withWriter: false);
        var cron = _CronJob();
        switch (scenario)
        {
            case "single-overlap":
                cron.OnOverlap = (CronOverlapPolicy)999;
                break;
            case "single-grace":
                cron.MissedRunGraceSeconds = 0;
                break;
            case "batch-missed-run":
                cron.OnMissedRun = (MissedRunPolicy)999;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario));
        }

        if (isBatch)
        {
            var result = await sut.Cron.UpdateBatchAsync([cron], AbortToken);

            result.IsSucceeded.Should().BeFalse();
            result
                .Exception.Should()
                .BeOfType<JobValidationException>()
                .Which.Message.Should()
                .Contain(expectedFragment);
            await sut.Persistence.DidNotReceiveWithAnyArgs().GetCronJobsAsync(default, AbortToken);
        }
        else
        {
            var result = await sut.Cron.UpdateAsync(cron, AbortToken);

            result.IsSucceeded.Should().BeFalse();
            result
                .Exception.Should()
                .BeOfType<JobValidationException>()
                .Which.Message.Should()
                .Contain(expectedFragment);
            await sut.Persistence.DidNotReceiveWithAnyArgs().GetCronJobByIdAsync(default, AbortToken);
        }
    }

    [Fact]
    public void jobs_only_host_resolves_the_autonomous_manager_as_a_singleton()
    {
        // The injected manager is the autonomous receiver: a singleton bound to no unit of work, resolvable from
        // the root and from any scope alike — the direct-path condition — even when the host never begins one.
        var services = _BuildJobsOnlyServices();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();

        var fromRoot = provider.GetRequiredService<ITimeJobManager<TimeJobEntity>>();
        scope.ServiceProvider.GetRequiredService<ITimeJobManager<TimeJobEntity>>().Should().BeSameAs(fromRoot);
        services
            .Single(d => d.ServiceType == typeof(IUnitOfWorkFactory))
            .Lifetime.Should()
            .Be(ServiceLifetime.Singleton);
    }

    [Fact]
    public async Task cron_direct_add_persists_the_store_anchored_position_and_arms_the_restart_from_it()
    {
        // #817 + R4b. The definition is positioned from the anchor the STORE reported inside the inserting
        // transaction, and the scheduler wake is armed from what came back — not from a projection this node computed
        // off its own clock before persisting. Under skew those two disagree, and the row is the one that matters.
        var nodeClock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var sut = _CreateSut(CoordinatorMode.None, withWriter: false, timeProvider: nodeClock);
        var cron = _CronJob();

        await sut.Cron.AddAsync(cron, AbortToken);

        // Expression is "0 0 0 * * *" (midnight daily), so the first occurrence after the 2031-03-04T05:06:07 anchor
        // is 2031-03-05T00:00:00 — a value unreachable from the node clock.
        cron.ReconciledThrough.Should().Be(_StoreAnchorUtc);
        cron.NextDueAt.Should().Be(new DateTimeOffset(2031, 3, 5, 0, 0, 0, TimeSpan.Zero));
        cron.EvaluationFingerprint.Should().NotBeNullOrEmpty();
        sut.Scheduler.Received(1).RestartIfNeeded(new DateTimeOffset(2031, 3, 5, 0, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task cron_batch_direct_add_arms_the_restart_from_the_earliest_persisted_position()
    {
        var nodeClock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var sut = _CreateSut(CoordinatorMode.None, withWriter: false, timeProvider: nodeClock);
        var hourly = _CronJob();
        hourly.Expression = "0 0 * * * *";
        var daily = _CronJob();

        await sut.Cron.AddBatchAsync([daily, hourly], AbortToken);

        hourly.ReconciledThrough.Should().Be(_StoreAnchorUtc);
        daily.ReconciledThrough.Should().Be(_StoreAnchorUtc);
        // The hourly definition fires first, so it — not the batch's first element — decides the wake.
        sut.Scheduler.Received(1).RestartIfNeeded(new DateTimeOffset(2031, 3, 4, 6, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task coordinated_cron_add_defers_a_restart_armed_from_the_persisted_position()
    {
        // The coordinated closure used to capture the pre-persistence projection. It must capture what the write
        // returned, or the deferred wake and the committed row describe different schedules.
        var nodeClock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var sut = _CreateSut(CoordinatorMode.LiveRelational, withWriter: true, timeProvider: nodeClock);
        var cron = _CronJob();
        var notified = _NotifiedCronJob(sut, cron);

        await sut.Cron.AddAsync(cron, AbortToken);
        sut.Scheduler.DidNotReceiveWithAnyArgs().RestartIfNeeded(default);

        await _CommitAndWaitAsync(sut, notified);

        cron.ReconciledThrough.Should().Be(_StoreAnchorUtc);
        sut.Scheduler.Received(1).RestartIfNeeded(new DateTimeOffset(2031, 3, 5, 0, 0, 0, TimeSpan.Zero));
    }

    private static ServiceCollection _BuildJobsOnlyServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessJobs(options => options.DisableBackgroundServices());
        return services;
    }

    private static TimeJobEntity _CreateTimeJob(DateTimeOffset? scheduledAt) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = _FunctionName,
            Description = _FunctionName,
            Request = [],
            ScheduledAt = scheduledAt,
        };

    private static TimeJobEntity _FutureTimeJob() => _CreateTimeJob(_NodeNow.AddHours(1));

    // No ScheduledAt: the job runs now and the store stamps it inside the write.
    private static TimeJobEntity _RunNowTimeJob() => _CreateTimeJob(scheduledAt: null);

    private static TimeJobEntity _ImmediateTimeJob() => _CreateTimeJob(_NodeNow);

    private static CronJobEntity _CronJob() =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = _FunctionName,
            Description = _FunctionName,
            // CronScheduleCache parses with IncludingSeconds = true, so the expression has six fields.
            Expression = "0 0 0 * * *",
            Request = [],
        };

    private static async Task _CommitAndWaitAsync(Sut sut, TaskCompletionSource completion)
    {
        await sut.Coordinator!.CommitAsync();
        await _StartWorkerAsync(sut);
        await completion.Task.WaitAsync(_WaitTimeout, AbortToken);
    }

    // Every write signals on the same commit, so all of them wait in the queue before the worker starts.
    private static async Task _AddAndDrainAsync(Sut sut, params TimeJobEntity[] jobs)
    {
        foreach (var job in jobs)
        {
            await sut.Time.AddAsync(job, AbortToken);
        }

        await sut.Coordinator!.CommitAsync();
        sut.Signals.PendingCount.Should().Be(jobs.Length);
        await _DrainAsync(sut);
    }

    private static async Task _DrainAsync(Sut sut)
    {
        await _StartWorkerAsync(sut);
        // A graceful stop returns once the queue is drained, which is what makes the recorded calls final.
        await sut.Signals.StopAsync(AbortToken).WaitAsync(_WaitTimeout, AbortToken);
        sut.Signals.PendingCount.Should().Be(0);
    }

    private static void _AcquireImmediately(Sut sut, Func<Guid, bool> accepts, Func<Guid[], Exception?>? failure = null)
    {
        sut.Admission.QueueImmediateTimeJobsAsync(default!, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                var ids = call.Arg<Guid[]>();

                return failure?.Invoke(ids) is { } exception
                    ? Task.FromException<TimeJobEntity[]>(exception)
                    : Task.FromResult<TimeJobEntity[]>([
                        .. ids.Where(accepts)
                            .Reverse()
                            .Select(id => new TimeJobEntity { Id = id, Function = _FunctionName }),
                    ]);
            });
    }

    private static List<Guid> _DispatchedJobs(Sut sut, Func<Guid, Exception?>? failure = null)
    {
        var dispatched = new List<Guid>();
        sut.Dispatcher.DispatchAsync(default!, default, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                // As the real dispatcher does: in order, reporting each one it took, and stopping at a fault.
                foreach (var state in call.Arg<JobExecutionState[]>())
                {
                    if (failure?.Invoke(state.JobId) is { } exception)
                    {
                        return Task.FromException(exception);
                    }

                    dispatched.Add(state.JobId);
                    call.Arg<Action<JobExecutionState>?>()?.Invoke(state);
                }

                return Task.CompletedTask;
            });

        return dispatched;
    }

    // Occupies the pool's only worker and every queue place but one, until the returned source completes.
    private static async Task<TaskCompletionSource> _FillPoolLeavingOnePlaceAsync(JobsTaskScheduler pool)
    {
        const int queuePlaces = 1024;
        var workerBusy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await pool.QueueAsync(
            _ =>
            {
                workerBusy.TrySetResult();
                return release.Task;
            },
            JobPriority.Normal,
            AbortToken
        );
        await workerBusy.Task.WaitAsync(_WaitTimeout, AbortToken);

        for (var i = 1; i < queuePlaces; i++)
        {
            await pool.QueueAsync(static _ => Task.CompletedTask, JobPriority.Normal, AbortToken);
        }

        return release;
    }

    private static JobsDispatcher _RealDispatcher(
        IServiceProvider services,
        JobsTaskScheduler pool,
        IJobFunctionConcurrencyGate gate,
        IInternalJobManager claims
    )
    {
        var registry = JobFunctionRegistryBuilder.Build([], [], []);
        var handler = new JobsExecutionTaskHandler(
            services,
            TimeProvider.System,
            Substitute.For<IJobsInstrumentation>(),
            claims,
            registry,
            new JobsExecutionCancellationRegistry(),
            new SchedulerOptionsBuilder(),
            NullLogger<JobsExecutionTaskHandler>.Instance,
            new JobsFunctionTagBound(registry)
        );

        return new(pool, handler, gate, claims, NullLogger<JobsDispatcher>.Instance);
    }

    private static async Task _AssertNoTimeJobWritesAsync(Sut sut, bool checkWriter = false)
    {
        await sut.Persistence.DidNotReceiveWithAnyArgs().AddTimeJobsAsync(default!, AbortToken);
        await sut.Persistence.DidNotReceiveWithAnyArgs().AddTimeJobsAsync(default!, default!, AbortToken);
        if (checkWriter)
        {
            await sut.Writer.DidNotReceiveWithAnyArgs().WriteTimeJobsAsync(default!, default, default!, AbortToken);
        }
    }

    private static async Task _AssertNoCronJobWritesAsync(Sut sut, bool checkWriter = false)
    {
        await sut.Persistence.DidNotReceiveWithAnyArgs().InsertCronJobsAsync(default!, AbortToken);
        await sut.Persistence.DidNotReceiveWithAnyArgs().InsertCronJobsAsync(default!, default!, AbortToken);
        if (checkWriter)
        {
            await sut.Writer.DidNotReceiveWithAnyArgs().WriteCronJobsAsync(default!, default!, default!, AbortToken);
        }
    }

    private enum CoordinatorMode
    {
        // The autonomous receiver: the facade is bound to no unit of work.
        None,

        // A resource-less unit of work (IUnitOfWorkFactory.BeginAsync() with no db) bound to the facade: Resource
        // is null, so unit.Jobs has nothing to enlist in and refuses rather than writing autonomously.
        NonRelational,

        // An owned unit of work enlisting a live, open fake connection/transaction.
        LiveRelational,

        // An owned unit of work whose resource's connection reports Closed — the "incompatible/dead resource"
        // case, which the enlisted receiver refuses.
        DeadRelational,

        // An owned unit of work whose connection is still Open and still referenced by Transaction.Connection
        // (matching Npgsql after a direct commit/rollback), while IsTransactionCompleted is true.
        CompletedTransactionRelational,

        // An observed-mode unit of work over a live transaction someone else commits — the shape the EF save
        // pipeline enlists its own save in.
        ObservedRelational,
    }

    private Sut _CreateSut(
        CoordinatorMode mode,
        bool withWriter,
        bool dispatcherEnabled = false,
        TimeProvider? timeProvider = null,
        IGuidGenerator? guidGenerator = null,
        TimeSpan? signalDeadline = null
    )
    {
        var persistence = withWriter
            ? Substitute.For<
                IJobPersistenceProvider<TimeJobEntity, CronJobEntity>,
                ICoordinatedJobWriter<TimeJobEntity, CronJobEntity>,
                IJobImmediateAdmission<CronJobEntity>
            >()
            : Substitute.For<
                IJobPersistenceProvider<TimeJobEntity, CronJobEntity>,
                IJobImmediateAdmission<CronJobEntity>
            >();
        var effectiveTimeProvider = timeProvider ?? new FakeTimeProvider(_NodeNow);

        // Seeded writes supply the STORE's anchor, never this node's clock, so a manager that quietly fell back
        // to its own TimeProvider shows up as a wrong assertion rather than a passing default.
        persistence
            .InsertCronJobsAsync(default!, default!, AbortToken)
            .ReturnsForAnyArgs(call =>
                Task.FromResult(_ApplySeed(call.Arg<CronJobEntity[]>(), call.Arg<CronSchedulePositionSeeder>()))
            );
        persistence
            .AddTimeJobsAsync(default!, default!, AbortToken)
            .ReturnsForAnyArgs(call =>
                Task.FromResult(_ApplyDueTimeSeed(call.Arg<TimeJobEntity[]>(), call.Arg<TimeJobDueTimeSeeder?>()))
            );

        if (withWriter)
        {
            var writer = (ICoordinatedJobWriter<TimeJobEntity, CronJobEntity>)persistence;
            writer
                .WriteTimeJobsAsync(default!, default, default!, AbortToken)
                .ReturnsForAnyArgs(call =>
                    Task.FromResult(_ApplyDueTimeSeed(call.Arg<TimeJobEntity[]>(), call.Arg<TimeJobDueTimeSeeder?>()))
                );
            writer
                .WriteCronJobsAsync(default!, default!, default!, AbortToken)
                .ReturnsForAnyArgs(call =>
                    Task.FromResult(_ApplySeed(call.Arg<CronJobEntity[]>(), call.Arg<CronSchedulePositionSeeder>()))
                );
        }

        var scheduler = Substitute.For<IJobsHostScheduler>();
        var notification = Substitute.For<IJobsNotificationHubSender>();
        var dispatcher = Substitute.For<IJobsDispatcher>();
        dispatcher.IsEnabled.Returns(dispatcherEnabled);

        // A real IUnitOfWorkFactory opened through the production factory (AddUnitOfWork), wrapped only so a test
        // can observe how many OnCompleted callbacks the manager registered and whether each completed synchronously.
        var unitOfWorkServices = new ServiceCollection().AddUnitOfWork().BuildServiceProvider();
        var unitOfWorkFactory = unitOfWorkServices.GetRequiredService<IUnitOfWorkFactory>();

        UnitOfWorkProbe? coordinator = mode switch
        {
            CoordinatorMode.None => null,
            CoordinatorMode.NonRelational => new UnitOfWorkProbe(
                unitOfWorkServices,
                _AwaitSync(unitOfWorkFactory.BeginAsync())
            ),
            CoordinatorMode.LiveRelational => _OpenRelationalProbe(
                unitOfWorkServices,
                unitOfWorkFactory,
                ConnectionState.Open
            ),
            CoordinatorMode.ObservedRelational => new UnitOfWorkProbe(
                unitOfWorkServices,
                unitOfWorkFactory.Enlist(
                    new FakeRelationalResource(_CreateTransaction(ConnectionState.Open), isOwned: false)
                )
            ),
            CoordinatorMode.DeadRelational => _OpenRelationalProbe(
                unitOfWorkServices,
                unitOfWorkFactory,
                ConnectionState.Closed
            ),
            CoordinatorMode.CompletedTransactionRelational => _OpenRelationalProbe(
                unitOfWorkServices,
                unitOfWorkFactory,
                ConnectionState.Open,
                isTransactionCompleted: true
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        };

        if (coordinator is not null)
        {
            _scopes.Add(coordinator);
        }
        else
        {
            unitOfWorkServices.Dispose();
        }

        var logger = new CapturingLogger<JobsManager<TimeJobEntity, CronJobEntity>>();
        var signalsLogger = new CapturingLogger<JobsPostCommitSignalService>();
        // Not started here: a test that needs the side effects to run calls _StartWorkerAsync, so every test can first
        // assert that the commit callback itself ran nothing.
        var signals = new JobsPostCommitSignalService(
            TestActivationBarrier.Opened(),
            effectiveTimeProvider,
            signalsLogger
        )
        {
            SignalDeadline = signalDeadline ?? JobsPostCommitSignalService.DefaultSignalDeadline,
        };
        _workers.Add(signals);

        var manager = new JobsManager<TimeJobEntity, CronJobEntity>(
            persistence,
            scheduler,
            effectiveTimeProvider,
            guidGenerator ?? new SequentialGuidGenerator(SequentialGuidType.Version7),
            notification,
            new JobsExecutionContext(),
            dispatcher,
            new CronScheduleCache(TimeZoneInfo.Utc),
            signals,
            _registry,
            logger
        );

        return new Sut
        {
            Persistence = persistence,
            Scheduler = scheduler,
            Notification = notification,
            Dispatcher = dispatcher,
            Coordinator = coordinator,
            Manager = manager,
            Registry = _registry,
            Logger = logger,
            Signals = signals,
            SignalsLogger = signalsLogger,
        };
    }

    private static UnitOfWorkProbe _OpenRelationalProbe(
        ServiceProvider services,
        IUnitOfWorkFactory factory,
        ConnectionState connectionState,
        bool isTransactionCompleted = false
    )
    {
        return new UnitOfWorkProbe(
            services,
            _AwaitSync(
                factory.BeginAsync(
                    _ =>
                        ValueTask.FromResult<IUnitOfWorkResource>(
                            new FakeRelationalResource(
                                _CreateTransaction(connectionState),
                                isTransactionCompleted: isTransactionCompleted
                            )
                        ),
                    cancellationToken: default
                )
            )
        );
    }

    private static IUnitOfWork _AwaitSync(ValueTask<IUnitOfWork> pending) => pending.GetAwaiter().GetResult();

    private static Task _StartWorkerAsync(Sut sut) => sut.Signals.StartAsync(AbortToken);

    // Notify is the last step of every time-job side-effect path, so its completion is the deterministic "the worker
    // processed the signal" hook without polling the mocks.
    private static TaskCompletionSource _NotifiedTimeJob(Sut sut)
    {
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.Notification.AddTimeJobNotifyAsync(default)
            .ReturnsForAnyArgs(_ =>
            {
                notified.TrySetResult();
                return Task.CompletedTask;
            });

        return notified;
    }

    private static TaskCompletionSource _NotifiedCronJob(Sut sut, CronJobEntity last)
    {
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.Notification.AddCronJobNotifyAsync(last)
            .Returns(_ =>
            {
                notified.TrySetResult();
                return Task.CompletedTask;
            });

        return notified;
    }

    // Schedule-changed signals end in an unconditional Restart(), which is their completion hook.
    private static TaskCompletionSource _Restarted(Sut sut)
    {
        var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.Scheduler.When(x => x.Restart()).Do(_ => restarted.TrySetResult());

        return restarted;
    }

    private static void _FillSignalChannel(Sut sut)
    {
        for (var i = 0; i < JobsPostCommitSignalService.Capacity; i++)
        {
            sut.Signals.TrySignal(TestPostCommitSignal.NoOp()).Should().BeTrue();
        }
    }

    // Managers created while the returned scope is open read a registry whose only schedule middleware is dispatch.
    private IDisposable _ReplaceScheduleDispatch(
        Func<JobScheduleContext, JobScheduleNext, CancellationToken, Task> dispatch
    )
    {
        _registry = _BuildRegistry(dispatch);
        return new RestoreRegistry(this);
    }

    private static JobFunctionRegistry _BuildRegistry(
        Func<JobScheduleContext, JobScheduleNext, CancellationToken, Task>? dispatch = null,
        JobPriority priority = JobPriority.LongRunning
    )
    {
        var registry = JobFunctionRegistryBuilder.Build(
            [
                new KeyValuePair<string, JobFunctionRegistration>(
                    _FunctionName,
                    new JobFunctionRegistration
                    {
                        CronExpression = "0 0 * * *",
                        Priority = priority,
                        Delegate = static (_, _, _) => Task.CompletedTask,
                        MaxConcurrency = 1,
                        JobType = typeof(RoutingJob),
                    }
                ),
            ],
            [],
            []
        );

        return dispatch is null
            ? registry
            : registry with
            {
                Middleware = JobMiddlewarePipeline.Create(
                    [new JobScheduleMiddlewareRegistration("Tests:ScheduleDispatch", null, 0, dispatch.Invoke)],
                    []
                ),
            };
    }

    private sealed class RestoreRegistry(JobsManagerCoordinatedRoutingTests owner) : IDisposable
    {
        public void Dispose() => owner._registry = _BuildRegistry();
    }

    private static CronSchedulePositionSeedResult _ApplySeed(CronJobEntity[] jobs, CronSchedulePositionSeeder seeder)
    {
        DateTimeOffset? earliest = null;

        foreach (var job in jobs)
        {
            var seed = seeder(job, _StoreAnchorUtc);
            job.ReconciledThrough = seed.ReconciledThrough;
            job.NextDueAt = seed.NextDueAt;
            job.EvaluationFingerprint = seed.EvaluationFingerprint;

            if (earliest is null || seed.NextDueAt < earliest.Value)
            {
                earliest = seed.NextDueAt;
            }
        }

        return new CronSchedulePositionSeedResult
        {
            StoreNow = _StoreAnchorUtc,
            AffectedRows = jobs.Length,
            EarliestNextDueAt = earliest,
        };
    }

    private static TimeJobDueTimeSeedResult _ApplyDueTimeSeed(TimeJobEntity[] jobs, TimeJobDueTimeSeeder? seeder)
    {
        if (seeder is null)
        {
            return new TimeJobDueTimeSeedResult { AffectedRows = jobs.Length };
        }

        foreach (var job in jobs)
        {
            if (seeder(job, _StoreAnchorUtc) is { } dueAt)
            {
                job.ScheduledAt = dueAt;
            }
        }

        return new TimeJobDueTimeSeedResult { StoreNow = _StoreAnchorUtc, AffectedRows = jobs.Length };
    }

    private sealed class Sut
    {
        public required IJobPersistenceProvider<TimeJobEntity, CronJobEntity> Persistence { get; init; }
        public required IJobsHostScheduler Scheduler { get; init; }
        public required IJobsNotificationHubSender Notification { get; init; }
        public required IJobsDispatcher Dispatcher { get; init; }
        public required UnitOfWorkProbe? Coordinator { get; init; }
        public required JobsManager<TimeJobEntity, CronJobEntity> Manager { get; init; }
        public required JobFunctionRegistry Registry { get; init; }
        public required CapturingLogger<JobsManager<TimeJobEntity, CronJobEntity>> Logger { get; init; }
        public required JobsPostCommitSignalService Signals { get; init; }
        public required CapturingLogger<JobsPostCommitSignalService> SignalsLogger { get; init; }

        // The facade over the singleton core, bound to THIS test's coordinator — the enlisted shape `unit.Jobs`
        // builds in production — or to no unit at all, which is the injected autonomous receiver.
        public IJobScheduler Jobs =>
            new UnitOfWorkJobsFeature<TimeJobEntity, CronJobEntity>(
                Manager,
                Registry,
                Substitute.For<IInternalJobManager>(),
                Scheduler,
                new JobsRequestSerializationOptions(),
                JobSchedulingPolicies.Empty
            ).Bind(Coordinator!);

        public ITimeJobManager<TimeJobEntity> Time =>
            new JobsManagerFacade<TimeJobEntity, CronJobEntity>(Manager, Coordinator);

        public ICronJobManager<CronJobEntity> Cron =>
            new JobsManagerFacade<TimeJobEntity, CronJobEntity>(Manager, Coordinator);

        public ICoordinatedJobWriter<TimeJobEntity, CronJobEntity> Writer =>
            (ICoordinatedJobWriter<TimeJobEntity, CronJobEntity>)Persistence;

        public IJobImmediateAdmission<CronJobEntity> Admission => (IJobImmediateAdmission<CronJobEntity>)Persistence;
    }

    private static DbTransaction _CreateTransaction(ConnectionState state)
    {
        var connection = Substitute.For<DbConnection>();
        connection.State.Returns(state);
        return new LiveTransaction(connection);
    }

    private sealed class LiveTransaction(DbConnection connection) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.Unspecified;

        protected override DbConnection DbConnection => connection;

        public override void Commit() => throw new NotSupportedException();

        public override void Rollback() => throw new NotSupportedException();
    }

    private sealed class FakeRelationalResource(
        DbTransaction transaction,
        bool isOwned = true,
        bool isTransactionCompleted = false
    ) : IRelationalUnitOfWorkResource
    {
        public DbConnection Connection => Transaction.Connection!;

        public DbTransaction Transaction { get; } = transaction;

        public bool IsOwned => isOwned;

        public bool IsTransactionCompleted => isTransactionCompleted;

        public ValueTask CommitAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask RollbackAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    // A real IUnitOfWork opened through the production UnitOfWorkFactory (AddUnitOfWork), wrapped only so a test can
    // observe how many OnCompleted callbacks the manager registered and whether each completed synchronously.
    private sealed class UnitOfWorkProbe(ServiceProvider services, IUnitOfWork inner) : IUnitOfWork, IAsyncDisposable
    {
        public int OnCommitCount { get; private set; }

        /// <summary>Commit callbacks whose returned <see cref="ValueTask" /> was already complete when it was returned.</summary>
        public int SynchronousCommitCallbacks { get; private set; }

        public UnitOfWorkState State => inner.State;

        public UnitOfWorkFailure? Failure => inner.Failure;

        public IUnitOfWorkResource? Resource => inner.Resource;

        public IRelationalUnitOfWorkResource? Relational => inner.Resource as IRelationalUnitOfWorkResource;

        public bool IsRetryPrevented => inner.IsRetryPrevented;

        public Error? RollbackOnlyError => inner.RollbackOnlyError;

        public IDisposable OnCompleted(Func<ValueTask> work)
        {
            OnCommitCount++;

            return inner.OnCompleted(() =>
            {
                var pending = work();

                if (pending.IsCompleted)
                {
                    SynchronousCommitCallbacks++;
                }

                return pending;
            });
        }

        public IDisposable OnFailed(Func<UnitOfWorkFailure, ValueTask> work) => inner.OnFailed(work);

        public TState GetOrAdd<TState>(Func<IUnitOfWork, TState> factory)
            where TState : class => inner.GetOrAdd(factory);

        public TState GetOrAdd<TState, TArg>(TArg arg, Func<IUnitOfWork, TArg, TState> factory)
            where TState : class => inner.GetOrAdd(arg, factory);

        public TFeature? GetFeature<TFeature>()
            where TFeature : class, IUnitOfWorkFeature => inner.GetFeature<TFeature>();

        public void PreventRetry() => inner.PreventRetry();

        public void MarkRollbackOnly(Error error) => inner.MarkRollbackOnly(error);

        public ValueTask CompleteAsync(CancellationToken cancellationToken = default) =>
            inner.CompleteAsync(cancellationToken);

        public ValueTask RollbackAsync() => inner.RollbackAsync();

        // Compat names matching the pre-existing probe surface used throughout this test file.
        public Task CommitAsync() => CompleteAsync().AsTask();

        public void Dispose() => inner.Dispose();

        public async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await services.DisposeAsync();
        }
    }
}
