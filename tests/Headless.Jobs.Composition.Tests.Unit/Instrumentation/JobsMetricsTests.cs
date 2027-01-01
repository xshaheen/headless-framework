// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using Headless;
using Headless.Coordination;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Coordination;
using Headless.Jobs.Dispatcher;
using Headless.Jobs.Instrumentation;
using Headless.Jobs.Internal;
using Headless.Jobs.JobsThreadPool;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using OpenTelemetry.Metrics;

namespace Tests.Instrumentation;

/// <summary>
/// The execution, retry, and queue-lag metrics a run emits, observed through a <see cref="MeterListener" /> on the
/// Jobs meter, and the per-host bound on their function tag.
/// </summary>
[Collection<JobsInstrumentationCollection>]
public sealed class JobsMetricsTests : TestBase
{
    // Instrument and attribute names are written out here, not read from the code under test, so a rename fails.
    private const string _Duration = "headless.jobs.execution.duration";
    private const string _Outcomes = "headless.jobs.execution.outcomes";
    private const string _Retries = "headless.jobs.execution.retries";
    private const string _QueueLag = "headless.jobs.queue.lag";
    private const string _Skipped = "headless.jobs.cron.occurrences.skipped";
    private const string _CompletionRejected = "headless.jobs.completion.rejected";
    private const string _Reclaims = "headless.jobs.reclaims";
    private const string _SweepDeferred = "headless.jobs.cron.fingerprint_sweep.deferred";
    private const string _FunctionTag = "headless.jobs.function";
    private const string _OutcomeTag = "headless.jobs.outcome";
    private const string _ErrorTypeTag = "error.type";
    private const string _RetryKindTag = "headless.jobs.retry.kind";
    private const string _TriggerTag = "headless.jobs.trigger";
    private const string _LeaseLossReasonTag = "headless.jobs.lease_loss.reason";
    private const string _ReclaimReasonTag = "headless.jobs.reclaim.reason";
    private const string _ReclaimActionTag = "headless.jobs.reclaim.action";
    private const string _ReasonTag = "headless.jobs.deferral_reason";
    private const int _StallSweepFailedEventId = 3248;
    private const int _OrphanSweepFailedEventId = 3249;

    private static readonly DateTimeOffset _Now = new(2026, 10, 13, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset _Due = _Now.AddSeconds(-30);
    private static readonly JobFunctionDelegate _Noop = static (_, _, _) => Task.FromResult(Result.Success);

    [Fact]
    public async Task should_record_one_duration_sample_and_a_succeeded_outcome_when_the_handler_succeeds()
    {
        // given
        const string function = "metrics.succeeds";
        using var recorder = new MetricRecorder();

        // when
        await _ExecuteAsync(_NoopJob(function));

        // then
        var duration = recorder.SingleOf(_Duration);
        duration.Tags.Should().Contain(_FunctionTag, function).And.Contain(_OutcomeTag, "succeeded");
        duration.Tags.Should().NotContainKey(_ErrorTypeTag);
        duration.Value.Should().BeGreaterThanOrEqualTo(0);
        var outcome = recorder.SingleOf(_Outcomes);
        outcome.Value.Should().Be(1);
        outcome.Tags.Should().Contain(_FunctionTag, function).And.Contain(_OutcomeTag, "succeeded");
    }

    [Fact]
    public async Task should_record_a_failed_outcome_with_the_exception_type_when_the_handler_throws()
    {
        // given
        const string function = "metrics.throws";
        using var recorder = new MetricRecorder();
        var job = _Job(function, static (_, _, _) => throw new InvalidOperationException("the job fails"));

        // when
        await _ExecuteAsync(job);

        // then
        recorder
            .SingleOf(_Duration)
            .Tags.Should()
            .Contain(_OutcomeTag, "failed")
            .And.Contain(_ErrorTypeTag, "System.InvalidOperationException");
        recorder
            .SingleOf(_Outcomes)
            .Tags.Should()
            .Contain(_OutcomeTag, "failed")
            .And.Contain(_ErrorTypeTag, "System.InvalidOperationException");
    }

    [Fact]
    public async Task should_record_a_skipped_outcome_and_no_duration_for_a_chain_child_that_never_ran()
    {
        // given: a failing parent whose child runs only on success
        const string parentFunction = "metrics.parent";
        const string childFunction = "metrics.child";
        using var recorder = new MetricRecorder();
        var parent = _Job(parentFunction, static (_, _, _) => throw new InvalidOperationException("parent fails"));
        var childRan = false;
        parent.TimeJobChildren.Add(_Job(childFunction, (_, _, _) =>
            {
                childRan = true;
                return Task.FromResult(Result.Success);
            }));

        // when
        await _ExecuteAsync(parent, registry: _Registry(parentFunction, childFunction));

        // then
        childRan.Should().BeFalse();
        recorder
            .Of(_Outcomes)
            .Where(static x => Equals(x.Tags[_FunctionTag], childFunction))
            .Should()
            .ContainSingle()
            .Which.Tags.Should()
            .Contain(_OutcomeTag, "skipped");
        recorder.Of(_Duration).Should().NotContain(static x => Equals(x.Tags[_FunctionTag], childFunction));
    }

    [Fact]
    public async Task should_record_a_failed_outcome_and_no_duration_when_recovery_already_spent_the_budget()
    {
        // given: crash-recovery reclaims consumed more attempts than the budget allows
        using var recorder = new MetricRecorder();

        // when
        await _ExecuteAsync(_NoopJob("metrics.exhausted", retries: 1, retryCount: 2));

        // then
        recorder.Of(_Duration).Should().BeEmpty("the handler was never invoked");
        recorder.SingleOf(_Outcomes).Tags.Should().Contain(_OutcomeTag, "failed");
        recorder.Of(_Retries).Should().BeEmpty("a run that never invoked the handler retried nothing");
    }

    [Fact]
    public async Task should_count_an_in_process_retry_when_a_failure_schedules_another_attempt()
    {
        // given: the first attempt fails, the second succeeds
        using var recorder = new MetricRecorder();
        var attempts = 0;
        var job = _Job(
            "metrics.retries",
            (_, _, _) =>
                ++attempts == 1 ? throw new InvalidOperationException("transient") : Task.FromResult(Result.Success),
            retries: 2
        );

        // when
        await _ExecuteAsync(job);

        // then
        attempts.Should().Be(2);
        var retry = recorder.SingleOf(_Retries);
        retry.Value.Should().Be(1);
        retry.Tags.Should().Contain(_RetryKindTag, "in_process");
        recorder.SingleOf(_Outcomes).Tags.Should().Contain(_OutcomeTag, "succeeded");
    }

    [Fact]
    public async Task should_count_a_recovery_retry_when_a_reclaimed_run_resumes()
    {
        // given: a reclaim already charged one attempt to the row before this node picked it up
        using var recorder = new MetricRecorder();

        // when
        await _ExecuteAsync(_NoopJob("metrics.recovered", retries: 3, retryCount: 1));

        // then
        var retry = recorder.SingleOf(_Retries);
        retry.Value.Should().Be(1);
        retry.Tags.Should().Contain(_RetryKindTag, "recovery");
    }

    [Theory]
    [InlineData(false, 90d, "scheduled")]
    [InlineData(true, 3600d, "recovery")]
    public async Task should_record_the_lateness_of_a_due_or_recovered_run_as_queue_lag(
        bool recovered,
        double expectedLagSeconds,
        string expectedTrigger
    )
    {
        // given
        using var recorder = new MetricRecorder();
        var scheduledAt = _Now.AddSeconds(-expectedLagSeconds);
        var job = _NoopJob(recovered ? "metrics.recovery-lag" : "metrics.lag");
        job.ScheduledAt = scheduledAt;
        if (recovered)
        {
            job.Type = JobType.CronJobOccurrence;
            job.RecoveredFrom = scheduledAt;
        }

        // when
        await _ExecuteAsync(job, time: new FakeTimeProvider(_Now));

        // then
        var lag = recorder.SingleOf(_QueueLag);
        lag.Value.Should().Be(expectedLagSeconds);
        lag.Tags.Should().Contain(_TriggerTag, expectedTrigger);
    }

    [Fact]
    public async Task should_record_an_immediately_dispatched_run_as_run_now_lag()
    {
        // given
        const string function = "metrics.run-now";
        using var recorder = new MetricRecorder();
        var manager = _HealthyManager();
        manager
            .SetTickersInProgress(default!, AbortToken)
            .ReturnsForAnyArgs(static call => Task.FromResult(call.Arg<JobExecutionState[]>()));
        var handler = _Handler(manager, _Registry(function), new FakeTimeProvider(_Now));
        await using var taskScheduler = new JobsTaskScheduler(maxConcurrency: 1, timeProvider: TimeProvider.System);
        var dispatcher = new JobsDispatcher(
            taskScheduler,
            handler,
            new JobFunctionConcurrencyGate(),
            manager,
            NullLogger<JobsDispatcher>.Instance
        );
        var job = _NoopJob(function);
        job.ScheduledAt = _Now;

        // when
        await dispatcher.DispatchAsync([job], admitted: null, AbortToken);
        (await taskScheduler.WaitForRunningTasksAsync(TimeSpan.FromSeconds(10), AbortToken)).Should().BeTrue();

        // then
        var lag = recorder.SingleOf(_QueueLag);
        lag.Value.Should().Be(0);
        lag.Tags.Should().Contain(_TriggerTag, "run_now");
    }

    [Fact]
    public async Task should_tag_a_function_the_host_does_not_register_as_other()
    {
        // given: a stored row names a function this host never registered
        using var recorder = new MetricRecorder();

        // when
        await _ExecuteAsync(_NoopJob("metrics.stray"), registry: _Registry("metrics.registered"));

        // then
        recorder.SingleOf(_Duration).Tags.Should().Contain(_FunctionTag, "_other");
        recorder.SingleOf(_Outcomes).Tags.Should().Contain(_FunctionTag, "_other");
    }

    [Fact]
    public async Task should_bound_the_function_tag_per_host_when_two_hosts_share_the_process()
    {
        // given: two hosts in one process, each registering a different function
        await using var alphaHost = _Host<AlphaModule>();
        await using var betaHost = _Host<BetaModule>();
        using var alpha = TelemetryRecorder.ForMeterFactory(
            alphaHost.GetRequiredService<IMeterFactory>(),
            JobsDiagnostics.SourceName
        );
        using var beta = TelemetryRecorder.ForMeterFactory(
            betaHost.GetRequiredService<IMeterFactory>(),
            JobsDiagnostics.SourceName
        );

        // when: both run a row for the function only the first host registers
        ServiceProvider[] hosts = [alphaHost, betaHost];
        foreach (var host in hosts)
        {
            var handler = ActivatorUtilities.CreateInstance<JobsExecutionTaskHandler>(
                host,
                _HealthyManager(),
                new JobsExecutionCancellationRegistry(),
                new SchedulerOptionsBuilder()
            );
            await handler.ExecuteTaskAsync(_NoopJob(AlphaModule.Function), isDue: false, AbortToken);
        }

        // then
        alpha.Of(_Outcomes).Should().ContainSingle().Which.Tags[_FunctionTag].Should().Be(AlphaModule.Function);
        beta.Of(_Outcomes).Should().ContainSingle().Which.Tags[_FunctionTag].Should().Be("_other");
        alpha.Of(_Duration).Should().ContainSingle();
        beta.Of(_Duration).Should().ContainSingle();
    }

    [Fact]
    public async Task should_bound_the_skipped_occurrence_function_tag_with_the_same_per_host_bound()
    {
        // given: two definitions whose next occurrence overlaps one still running, one for an unregistered function
        using var recorder = new MetricRecorder();
        await using var host = _Host<AlphaModule>(new FakeTimeProvider(_Now));
        var store = host.GetRequiredService<IJobPersistenceProvider>();
        string[] functions = [AlphaModule.Function, "metrics.not-registered"];
        foreach (var function in functions)
        {
            var definition = _OverlappingDefinition(function);
            await store.InsertCronJobsAsync([definition], AbortToken);
            await store.InsertCronJobOccurrencesAsync([_RunningOccurrence(definition.Id)], AbortToken);
        }

        // when
        await host.GetRequiredService<IInternalJobManager>().GetNextJobs(AbortToken);

        // then
        recorder
            .Of(_Skipped)
            .Select(static x => x.Tags[_FunctionTag])
            .Should()
            .BeEquivalentTo([AlphaModule.Function, "_other"]);
    }

    [Fact]
    public void should_subscribe_the_jobs_meter_when_the_metering_helper_is_added()
    {
        // given
        var builder = new RecordingMeterProviderBuilder();

        // when
        var returned = builder.AddJobsInstrumentation();

        // then
        returned.Should().BeSameAs(builder);
        builder.Meters.Should().Equal("Headless.Jobs");
    }

    [Fact]
    public async Task should_count_a_deferred_fingerprint_sweep_by_reason_without_naming_nodes()
    {
        // given
        using var recorder = new MetricRecorder();
        var unreadable = Substitute.For<INodeMembership>();
        unreadable
            .GetLivenessSnapshotAsync(AbortToken)
            .ReturnsForAnyArgs<ValueTask<IReadOnlyList<NodeLivenessSnapshot>>>(_ =>
                throw new InvalidOperationException("down")
            );
        var disagreeing = Substitute.For<INodeMembership>();
        disagreeing
            .GetLivenessSnapshotAsync(AbortToken)
            .ReturnsForAnyArgs(
                new ValueTask<IReadOnlyList<NodeLivenessSnapshot>>([
                    new NodeLivenessSnapshot(
                        new NodeIdentity(new NodeId("peer"), new NodeIncarnation(1)),
                        NodeLivenessState.Alive,
                        Role: null,
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["headless.jobs.cron-rules-digest"] = "other-rules",
                            ["headless.jobs.fingerprint-sweep"] = "true",
                        },
                        DateTimeOffset.UnixEpoch
                    ),
                ])
            );

        // when
        await _Agreement(unreadable).CheckAsync(AbortToken);
        await _Agreement(disagreeing).CheckAsync(AbortToken);

        // then
        recorder
            .Of(_SweepDeferred)
            .Select(static x => (x.Value, Reason: x.Tags[_ReasonTag]))
            .Should()
            .Equal((1d, "membership_unavailable"), (1d, "fleet_disagreement"));
        recorder.Of(_SweepDeferred).Should().OnlyContain(x => x.Tags.Count == 1, "a node tag would be unbounded");
    }

    [Theory]
    [InlineData(false, "metrics.fenced.success", "succeeded")]
    [InlineData(true, "metrics.fenced.failure", "failed")]
    public async Task should_count_a_rejected_completion_and_lease_lost_outcome_when_the_write_matches_no_row(
        bool handlerThrows,
        string function,
        string expectedOutcome
    )
    {
        // given: a reclaim took the row before the terminal write committed
        using var recorder = new MetricRecorder();
        var manager = _HealthyManager();
        manager.UpdateTickerAsync(default!, AbortToken).ReturnsForAnyArgs(Task.FromResult(0));
        var job = handlerThrows
            ? _Job(function, static (_, _, _) => throw new InvalidOperationException("the job fails"))
            : _NoopJob(function);

        // when
        await _ExecuteAsync(job, manager: manager);

        // then
        var rejected = recorder.SingleOf(_CompletionRejected);
        rejected.Value.Should().Be(1);
        rejected.Tags.Should().Contain(_FunctionTag, function).And.Contain(_OutcomeTag, expectedOutcome);
        recorder
            .Of(_Outcomes)
            .Should()
            .ContainSingle("the store never held the terminal status, so only the lease loss counts")
            .Which.Tags.Should()
            .Contain(_FunctionTag, function)
            .And.Contain(_OutcomeTag, "lease_lost")
            .And.Contain(_LeaseLossReasonTag, "completion_rejected");
        recorder.Of(_Duration).Should().BeEmpty("a run whose outcome the store refused adds no duration sample");
    }

    [Fact]
    public async Task should_record_one_lease_lost_outcome_when_renewal_matches_no_row_while_the_handler_runs()
    {
        // given: the lease holds when the run starts, and the first renewal during the run matches no row
        const string function = "metrics.renewal.lost";
        using var recorder = new MetricRecorder();
        var time = new FakeTimeProvider(_Now);
        var manager = _HealthyManager();
        manager
            .RenewLeaseAsync(default!, AbortToken)
            .ReturnsForAnyArgs(
                Task.FromResult(JobLeaseRenewalResult.Active),
                Task.FromResult(JobLeaseRenewalResult.Lost)
            );
        var handler = _Handler(manager, _Registry(function), time);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = _Job(function, async (_, _, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);

            return Result.Success;
        });

        // when
        var run = handler.ExecuteTaskAsync(job, isDue: false, AbortToken);
        await started.Task.WaitAsync(AbortToken);
        time.Advance(new SchedulerOptionsBuilder().ResolveLeaseRenewalInterval());
        await run.WaitAsync(TimeSpan.FromSeconds(30), AbortToken);

        // then
        job.LeaseLost.Should().BeTrue();
        recorder
            .SingleOf(_Outcomes)
            .Tags.Should()
            .Contain(_FunctionTag, function)
            .And.Contain(_OutcomeTag, "lease_lost")
            .And.Contain(_LeaseLossReasonTag, "renewal_unmatched");
        recorder.Of(_Duration).Should().BeEmpty("the node-death policy decides how the run ends");
        recorder.Of(_CompletionRejected).Should().BeEmpty("the run attempted no terminal write");
    }

    [Fact]
    public async Task should_record_a_dead_node_reclaim_per_action_that_moved_rows()
    {
        // given: the counts are distinctive, so a reclaim another test records in parallel cannot match them
        using var recorder = new MetricRecorder();
        var manager = Substitute.For<IInternalJobManager>();
        manager
            .ReleaseDeadNodeResources((IReadOnlyCollection<string>)[], AbortToken)
            .ReturnsForAnyArgs(Task.FromResult(new JobReclaimCounts { Released = 7341, Skipped = 7342 }));
        var reclaimer = new JobsDeadOwnerReclaimer(manager, new SchedulerOptionsBuilder());

        // when
        await reclaimer.ReclaimAsync(["node-a@1"], AbortToken);

        // then
        var dead = recorder
            .Of(_Reclaims)
            .Where(static x => Equals(x.Tags[_ReclaimReasonTag], "dead_node"))
            .Select(static x => (x.Value, Action: x.Tags[_ReclaimActionTag]))
            .ToList();
        dead.Should().Contain((7341d, "released")).And.Contain((7342d, "skipped"));
        dead.Should()
            .NotContain(static x => Equals(x.Action, "marked_failed"), "an action that moved nothing records nothing");
    }

    [Theory]
    [InlineData("lease_expired")]
    [InlineData("orphaned_owner")]
    public void should_tag_a_reclaim_with_its_reason_and_skip_a_sweep_that_moved_nothing(string reason)
    {
        // given
        using var recorder = new MetricRecorder();
        var moved = new JobReclaimCounts { MarkedFailed = 6113 };

        // when
        JobsMetrics.Default.Reclaims(reason, default);
        JobsMetrics.Default.Reclaims(reason, moved);

        // then
        var measurement = recorder
            .Of(_Reclaims)
            .Should()
            .ContainSingle(x => Equals(x.Tags[_ReclaimReasonTag], reason) && Equals(x.Value, 6113d))
            .Subject;
        measurement.Tags.Should().Contain(_ReclaimActionTag, "marked_failed").And.HaveCount(2);
    }

    [Fact]
    public void should_map_every_lease_loss_reason_to_its_own_tag_value()
    {
        // when
        var values = Enum.GetValues<JobsLeaseLossReason>().Select(JobsMetrics.LeaseLossReasonOf).ToList();

        // then: a reason added without a tag value would throw while the run exits
        values
            .Should()
            .Equal(
                "renewal_unmatched",
                "renewal_timed_out",
                "renewal_failed",
                "membership_lost",
                "row_not_owned",
                "retry_write_unmatched",
                "completion_rejected",
                "release_unmatched",
                "release_failed",
                "start_rejected"
            );
    }

    [Fact]
    public void should_keep_the_first_lease_loss_reason_when_a_run_is_marked_twice()
    {
        // given
        var job = _NoopJob("metrics.marked.twice");

        // when
        job.MarkLeaseLost(JobsLeaseLossReason.MembershipLost);
        job.MarkLeaseLost(JobsLeaseLossReason.CompletionRejected);

        // then
        job.LeaseLost.Should().BeTrue();
        job.LeaseLossReason.Should().Be(JobsLeaseLossReason.MembershipLost);
    }

    [Fact]
    public async Task should_record_the_rows_a_dead_node_batch_moved_before_it_failed()
    {
        // given: one owner failed, the others moved rows; the counts are distinctive against parallel tests
        using var recorder = new MetricRecorder();
        var manager = Substitute.For<IInternalJobManager>();
        manager
            .ReleaseDeadNodeResources((IReadOnlyCollection<string>)[], AbortToken)
            .ReturnsForAnyArgs(_ReclaimFailure(new JobReclaimCounts { MarkedFailed = 8123 }));
        var reclaimer = new JobsDeadOwnerReclaimer(manager, new SchedulerOptionsBuilder());

        // when
        var act = () => reclaimer.ReclaimAsync(["node-a@1", "node-b@1"], AbortToken);

        // then: the failure still reaches the bridge for its retry, and the moved rows are counted
        await act.Should().ThrowAsync<JobReclaimException>();
        recorder.AssertReclaimRecorded(8123d, "dead_node", "marked_failed");
    }

    [Fact]
    public async Task should_record_the_rows_a_stall_sweep_moved_before_it_failed()
    {
        // given: the stall sweep released rows, then one step failed; the count is distinctive against parallel tests
        using var recorder = new MetricRecorder();
        var manager = Substitute.For<IInternalJobManager>();
        manager
            .ReclaimStalledResources(AbortToken)
            .ReturnsForAnyArgs(_ReclaimFailure(new JobReclaimCounts { Released = 8131 }));

        // when
        var failure = await _RunFailingFallbackSweepAsync(manager, _StallSweepFailedEventId);

        // then: the sweep reports its failure, and the moved rows are counted
        failure.Should().BeOfType<JobReclaimException>();
        recorder.AssertReclaimRecorded(8131d, "lease_expired", "released");
    }

    [Fact]
    public async Task should_record_the_rows_an_orphaned_owner_batch_moved_before_it_failed()
    {
        // given: an owner absent from the liveness snapshot; its release skipped rows, then one owner failed
        using var recorder = new MetricRecorder();
        var manager = Substitute.For<IInternalJobManager>();
        manager.ReclaimStalledResources(AbortToken).ReturnsForAnyArgs(Task.FromResult(new JobReclaimCounts()));
        manager
            .GetActiveOwnerIdsAsync(AbortToken)
            .ReturnsForAnyArgs(
                Task.FromResult<string[]>([NodeOwnerTag.Format("orders", NodeIdentity.Parse("ghost@1"))])
            );
        manager
            .ReleaseDeadNodeResources((IReadOnlyCollection<string>)[], AbortToken)
            .ReturnsForAnyArgs(_ReclaimFailure(new JobReclaimCounts { Skipped = 8137 }));
        var membership = Substitute.For<INodeMembership>();
        membership.ClusterName.Returns("orders");
        membership
            .GetLivenessSnapshotAsync(AbortToken)
            .ReturnsForAnyArgs(new ValueTask<IReadOnlyList<NodeLivenessSnapshot>>([]));

        // when
        var failure = await _RunFailingFallbackSweepAsync(manager, _OrphanSweepFailedEventId, membership);

        // then: the sweep reports its failure, and the moved rows are counted
        failure.Should().BeOfType<JobReclaimException>();
        recorder.AssertReclaimRecorded(8137d, "orphaned_owner", "skipped");
    }

    private static Task _ExecuteAsync(
        JobExecutionState job,
        IInternalJobManager? manager = null,
        JobFunctionRegistry? registry = null,
        TimeProvider? time = null
    )
    {
        var handler = _Handler(manager ?? _HealthyManager(), registry ?? _Registry(job.FunctionName), time);

        return handler.ExecuteTaskAsync(job, isDue: false, AbortToken);
    }

    private static async Task<Exception?> _RunFailingFallbackSweepAsync(
        IInternalJobManager manager,
        int sweepFailedEventId,
        INodeMembership? membership = null
    )
    {
        var logger = new SweepFailureLogger(sweepFailedEventId);
        await using var harness = _FallbackService(manager, logger, membership);
        await harness.Service.StartAsync(AbortToken);

        try
        {
            return await logger.SweepFailed.Bounded();
        }
        finally
        {
            await harness.Service.StopAsync(CancellationToken.None);
        }
    }

    private static Task<JobReclaimCounts> _ReclaimFailure(JobReclaimCounts moved) =>
        Task.FromException<JobReclaimCounts>(
            new JobReclaimException(moved, [new InvalidOperationException("store blip")])
        );

    private static CronJobEntity _OverlappingDefinition(string function) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = function,
            Expression = "0 0 * * * *",
            ScheduleRevision = 0,
            ReconciledThrough = _Due.AddHours(-1),
            NextDueAt = _Due,
            OnMissedRun = MissedRunPolicy.Coalesce,
            MissedRunGraceSeconds = 60,
            OnOverlap = CronOverlapPolicy.Skip,
            CreatedAt = _Now.AddDays(-1),
            UpdatedAt = _Now.AddHours(-4),
        };

    private static CronJobOccurrenceEntity _RunningOccurrence(Guid definitionId) =>
        new()
        {
            Id = Guid.NewGuid(),
            CronJobId = definitionId,
            ScheduledAt = _Due.AddHours(-1),
            Status = JobStatus.InProgress,
            Lease = TestLeases.Held("node-b@1", _Now.AddMinutes(5)),
            CreatedAt = _Now.AddHours(-1),
            UpdatedAt = _Now.AddHours(-1),
        };

    private static ServiceProvider _Host<TModule>(TimeProvider? time = null)
        where TModule : IJobsModule
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(time ?? TimeProvider.System);
        services.AddHeadlessJobs(options =>
        {
            options.DisableBackgroundServices();
            options.AddModule<TModule>();
        });

        services.AddMetrics();
        return services.BuildServiceProvider();
    }

    private static IInternalJobManager _HealthyManager()
    {
        var manager = Substitute.For<IInternalJobManager>();
        manager.RenewLeaseAsync(default!, AbortToken).ReturnsForAnyArgs(Task.FromResult(JobLeaseRenewalResult.Active));
        manager.UpdateTickerAsync(default!, AbortToken).ReturnsForAnyArgs(Task.FromResult(1));
        manager
            .IsTimeJobCancellationRequestedAsync(default, AbortToken)
            .ReturnsForAnyArgs(Task.FromResult<bool?>(false));

        return manager;
    }

    private static JobFunctionRegistry _Registry(params string[] functions) =>
        JobFunctionRegistryBuilder.Build(
            [
                .. functions.Select(static name => new KeyValuePair<string, JobFunctionRegistration>(
                    name,
                    new JobFunctionRegistration
                    {
                        CronExpression = "",
                        FailurePolicy = static () => new NoRetryFailurePolicy(),
                        Priority = JobPriority.Normal,
                        Delegate = _Noop,
                        MaxConcurrency = 0,
                    }
                )),
            ],
            [],
            []
        );

    private static JobsExecutionTaskHandler _Handler(
        IInternalJobManager manager,
        JobFunctionRegistry registry,
        TimeProvider? time = null
    )
    {
        var services = new ServiceCollection();
        services.AddSingleton(manager);

        return _CreateHandler(services.BuildServiceProvider(), manager, registry, time);
    }

    private static JobsExecutionTaskHandler _CreateHandler(
        IServiceProvider serviceProvider,
        IInternalJobManager manager,
        JobFunctionRegistry registry,
        TimeProvider? time = null
    ) =>
        new(
            serviceProvider,
            time ?? TimeProvider.System,
            Substitute.For<IJobsInstrumentation>(),
            manager,
            registry,
            new JobsExecutionCancellationRegistry(),
            new SchedulerOptionsBuilder(),
            NullLogger<JobsExecutionTaskHandler>.Instance,
            new JobsFunctionTagBound(registry)
        );

    private static JobExecutionState _NoopJob(string function, int retries = 0, int retryCount = 0) =>
        _Job(function, _Noop, retries, retryCount);

    private static JobExecutionState _Job(
        string function,
        JobFunctionDelegate body,
        int retries = 0,
        int retryCount = 0
    ) =>
        new()
        {
            JobId = Guid.NewGuid(),
            FunctionName = function,
            Type = JobType.TimeJob,
            ScheduledAt = _Now,
            Retries = retries,
            RetryCount = retryCount,
            RetryDelays = [TimeSpan.Zero],
            Status = JobStatus.Queued,
            RunCondition = RunCondition.OnSuccess,
            CachedDelegate = body,
        };

    public sealed class AlphaModule : IJobsModule
    {
        public const string Function = "metrics.alpha";

        private AlphaModule() { }

        static void IJobsModule.Register(JobsCatalogBuilder catalog) => _Register(catalog, Function);
    }

    public sealed class BetaModule : IJobsModule
    {
        private BetaModule() { }

        static void IJobsModule.Register(JobsCatalogBuilder catalog) => _Register(catalog, "metrics.beta");
    }

    private static void _Register(JobsCatalogBuilder catalog, string function)
    {
        catalog.AddFunctions(
            new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
            {
                [function] = new()
                {
                    CronExpression = "",
                    FailurePolicy = static () => new NoRetryFailurePolicy(),
                    Priority = JobPriority.Normal,
                    Delegate = _Noop,
                    MaxConcurrency = 0,
                },
            }
        );
    }

    private static CronFleetAgreement _Agreement(INodeMembership membership)
    {
        var options = new CoordinationOptions();
        options.Metadata["headless.jobs.cron-rules-digest"] = "local-rules";

        return new CronFleetAgreement(
            membership,
            Options.Create(options),
            Substitute.For<IJobsOwnerIdentity>(),
            TimeProvider.System,
            NullLogger<CronFleetAgreement>.Instance
        );
    }

    // A period far longer than any test, so the loop parks after the failing sweep instead of sweeping again.
    private static FallbackServiceHarness _FallbackService(
        IInternalJobManager manager,
        ILogger<JobsFallbackBackgroundService> logger,
        INodeMembership? membership
    )
    {
        var services = new ServiceCollection();
        services.AddSingleton(manager);
        var serviceProvider = services.BuildServiceProvider();
        var taskScheduler = new JobsTaskScheduler(maxConcurrency: 1, timeProvider: TimeProvider.System);
        var registry = JobFunctionRegistryBuilder.Build([], [], []);
        var handler = _CreateHandler(serviceProvider, manager, registry);
        var ownerIdentity = Substitute.For<IJobsOwnerIdentity>();
        ownerIdentity.MembershipLostToken.Returns(CancellationToken.None);

        return new FallbackServiceHarness(
            new JobsFallbackBackgroundService(
                manager,
                new SchedulerOptionsBuilder { FallbackIntervalChecker = TimeSpan.FromHours(1) },
                handler,
                taskScheduler,
                new JobFunctionConcurrencyGate(),
                registry,
                TimeProvider.System,
                ownerIdentity,
                TestActivationBarrier.Opened(),
                logger,
                membership
            ),
            taskScheduler,
            serviceProvider
        );
    }

    private sealed class FallbackServiceHarness(
        JobsFallbackBackgroundService service,
        JobsTaskScheduler taskScheduler,
        ServiceProvider serviceProvider
    ) : IAsyncDisposable
    {
        public JobsFallbackBackgroundService Service { get; } = service;

        public async ValueTask DisposeAsync()
        {
            Service.Dispose();
            await taskScheduler.DisposeAsync().ConfigureAwait(false);
            await serviceProvider.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Completes with the exception the failing sweep logs. The sweep counts the rows it moved before it logs, so a
    /// test that awaits it sees every metric the failing sweep recorded.
    /// </summary>
    private sealed class SweepFailureLogger(int sweepFailedEventId) : ILogger<JobsFallbackBackgroundService>
    {
        private readonly TaskCompletionSource<Exception?> _sweepFailed = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public Task<Exception?> SweepFailed => _sweepFailed.Task;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (eventId.Id == sweepFailedEventId)
            {
                _sweepFailed.TrySetResult(exception);
            }
        }
    }

    private sealed record Recorded(string Instrument, double Value, IReadOnlyDictionary<string, object?> Tags);

    /// <summary>Records every measurement the Jobs meter emits while it is alive.</summary>
    private sealed class MetricRecorder : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly Lock _gate = new();
        private readonly List<Recorded> _recorded = [];

        public MetricRecorder()
        {
            _listener.InstrumentPublished = static (instrument, listener) =>
            {
                if (string.Equals(instrument.Meter.Name, "Headless.Jobs", StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => _Add(instrument, value, tags));
            _listener.SetMeasurementEventCallback<double>(
                (instrument, value, tags, _) => _Add(instrument, value, tags)
            );
            _listener.Start();
        }

        public IReadOnlyList<Recorded> Of(string instrument)
        {
            lock (_gate)
            {
                return [.. _recorded.Where(x => string.Equals(x.Instrument, instrument, StringComparison.Ordinal))];
            }
        }

        public Recorded SingleOf(string instrument) => Of(instrument).Should().ContainSingle().Subject;

        public void AssertReclaimRecorded(double value, string reason, string action) =>
            Of(_Reclaims)
                .Should()
                .Contain(x =>
                    Equals(x.Value, value)
                    && Equals(x.Tags[_ReclaimReasonTag], reason)
                    && Equals(x.Tags[_ReclaimActionTag], action)
                );

        public void Dispose() => _listener.Dispose();

        private void _Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var tag in tags)
            {
                copy[tag.Key] = tag.Value;
            }

            lock (_gate)
            {
                _recorded.Add(new Recorded(instrument.Name, value, copy));
            }
        }
    }

    private sealed class RecordingMeterProviderBuilder : MeterProviderBuilder
    {
        public List<string> Meters { get; } = [];

        public override MeterProviderBuilder AddInstrumentation<TInstrumentation>(
            Func<TInstrumentation> instrumentationFactory
        ) => this;

        public override MeterProviderBuilder AddMeter(params string[] names)
        {
            Meters.AddRange(names);
            return this;
        }
    }
}
