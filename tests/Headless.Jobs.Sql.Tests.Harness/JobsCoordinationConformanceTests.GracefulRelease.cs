// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing;

namespace Tests;

// A graceful host stop hands a job back without spending its retry budget: a run that never started returns to Idle,
// and an interrupted run is settled by its node-death policy. Neither write may touch a row a peer already reclaimed.
public abstract partial class JobsCoordinationConformanceTests<TFixture>
{
    private const string _StopOwner = "node-a@1";
    private const string _StopPeer = "node-b@1";
    private const string _StopReason = "interrupted by host shutdown";

    [Fact]
    public virtual async Task graceful_release_returns_a_running_job_to_idle_uncharged_at_its_stored_instant()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync("node-a", start: false, cancellationToken: ct);
        var persistence = host.Persistence;

        var id = Guid.NewGuid();
        await Fixture.SeedTimeJobAsync(
            id,
            "GracefulRelease",
            (int)JobStatus.InProgress,
            _StopOwner,
            ct,
            NodeDeathPolicy.MarkFailed,
            lockedUntil: FixedInstants.FarFuture
        );
        var before = await persistence.GetTimeJobByIdAsync(id, ct);

        (await persistence.ReleaseInProgressTimeJobAsync(JobsLeaseTables.TimeJob(id, 1), ct))
            .Should()
            .Be(JobStatus.Idle);

        // The release ignores the policy: the job never ran.
        var (status, lease, _, _) = await Fixture.ReadTimeJobDetailAsync(id, ct);
        status.Should().Be((int)JobStatus.Idle);
        lease.State.Should().NotBe(RowLeaseState.Active);
        (await Fixture.ReadTimeJobRetryCountAsync(id, ct)).Should().Be(0);
        (await persistence.GetTimeJobByIdAsync(id, ct))!.ScheduledAt.Should().Be(before!.ScheduledAt);
    }

    [Theory]
    [InlineData((int)NodeDeathPolicy.Retry)]
    [InlineData((int)NodeDeathPolicy.MarkFailed)]
    [InlineData((int)NodeDeathPolicy.Skip)]
    public virtual async Task graceful_settlement_applies_the_node_death_policy_without_charging(int policy)
    {
        var ct = AbortToken;
        // The node lags the database by two minutes, so a due time it computed itself would miss the tolerance below:
        // the settle runs as a fenced raw command, so the stored due time is the evidence that the database set it.
        await using var host = await Fixture.StartHostAsync(
            "node-a",
            start: false,
            timeProvider: await fixture.CreateSkewedNodeClockAsync(TimeSpan.FromMinutes(-2), ct),
            cancellationToken: ct
        );
        var persistence = host.Persistence;

        var nodeDeathPolicy = (NodeDeathPolicy)policy;
        var id = Guid.NewGuid();
        await Fixture.SeedTimeJobAsync(
            id,
            "GracefulSettle",
            (int)JobStatus.InProgress,
            _StopOwner,
            ct,
            nodeDeathPolicy,
            lockedUntil: (await fixture.ReadStoreUtcNowAsync(ct)).AddMinutes(5)
        );
        var before = await persistence.GetTimeJobByIdAsync(id, ct);
        var remaining = TimeSpan.FromSeconds(20);

        var expectedStatus = nodeDeathPolicy switch
        {
            NodeDeathPolicy.MarkFailed => JobStatus.Failed,
            NodeDeathPolicy.Skip => JobStatus.Skipped,
            _ => JobStatus.Idle,
        };
        var storeBefore = await Fixture.ReadStoreUtcNowAsync(ct);
        (await persistence.SettleInterruptedTimeJobAsync(JobsLeaseTables.TimeJob(id, 1), _StopReason, remaining, ct))
            .Should()
            .Be(expectedStatus);
        var storeAfter = await Fixture.ReadStoreUtcNowAsync(ct);

        var (status, lease, exceptionMessage, skippedReason) = await Fixture.ReadTimeJobDetailAsync(id, ct);
        var stored = (await persistence.GetTimeJobByIdAsync(id, ct))!;
        (await Fixture.ReadTimeJobRetryCountAsync(id, ct)).Should().Be(0);
        lease.State.Should().NotBe(RowLeaseState.Active);

        switch (nodeDeathPolicy)
        {
            case NodeDeathPolicy.Retry:
                status.Should().Be((int)JobStatus.Idle);
                stored
                    .ScheduledAt.Should()
                    .BeOnOrAfter(storeBefore + remaining - TimeSpan.FromSeconds(1))
                    .And.BeOnOrBefore(storeAfter + remaining + TimeSpan.FromSeconds(1));
                break;
            case NodeDeathPolicy.MarkFailed:
                status.Should().Be((int)JobStatus.Failed);
                lease.Holder.Should().Be(_StopOwner);
                exceptionMessage.Should().Be(_StopReason);
                stored.ScheduledAt.Should().Be(before!.ScheduledAt);
                break;
            default:
                status.Should().Be((int)JobStatus.Skipped);
                lease.Holder.Should().Be(_StopOwner);
                skippedReason.Should().Be(_StopReason);
                stored.ScheduledAt.Should().Be(before!.ScheduledAt);
                break;
        }
    }

    [Fact]
    public virtual async Task graceful_release_and_settlement_leave_a_row_a_peer_reclaimed_untouched()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync("node-a", start: false, cancellationToken: ct);
        var persistence = host.Persistence;

        var reclaimed = Guid.NewGuid();
        var notStarted = Guid.NewGuid();
        var lockedUntil = FixedInstants.FarFuture;
        await _SeedPeerTakenOverTimeJobAsync(reclaimed, "GracefulFence", lockedUntil, ct);
        await Fixture.SeedTimeJobAsync(
            notStarted,
            "GracefulFence",
            (int)JobStatus.Queued,
            _StopOwner,
            ct,
            lockedUntil: lockedUntil
        );

        foreach (var id in new[] { reclaimed, notStarted })
        {
            (await persistence.ReleaseInProgressTimeJobAsync(JobsLeaseTables.TimeJob(id, 1), ct)).Should().BeNull();
            (await persistence.SettleInterruptedTimeJobAsync(JobsLeaseTables.TimeJob(id, 1), _StopReason, null, ct))
                .Should()
                .BeNull();
        }

        (await Fixture.ReadTimeJobAsync(reclaimed, ct)).Should().Be(((int)JobStatus.InProgress, _StopPeer));
        (await Fixture.ReadTimeJobAsync(notStarted, ct)).Should().Be(((int)JobStatus.Queued, _StopOwner));
    }

    [Theory]
    [InlineData((int)NodeDeathPolicy.Retry)]
    [InlineData((int)NodeDeathPolicy.MarkFailed)]
    [InlineData((int)NodeDeathPolicy.Skip)]
    public virtual async Task retry_reschedule_charges_the_attempt_and_waits_at_the_store_clock_under_any_policy(
        int policy
    )
    {
        var ct = AbortToken;
        // The node lags the database by two minutes, so a due time it computed itself would miss the tolerance below:
        // the reschedule runs as a fenced raw command, so the stored due time is the evidence that the database set it.
        await using var host = await Fixture.StartHostAsync(
            "node-a",
            start: false,
            timeProvider: await fixture.CreateSkewedNodeClockAsync(TimeSpan.FromMinutes(-2), ct),
            cancellationToken: ct
        );
        var persistence = host.Persistence;

        var id = Guid.NewGuid();
        var peerId = Guid.NewGuid();
        var lockedUntil = (await fixture.ReadStoreUtcNowAsync(ct)).AddMinutes(5);
        await Fixture.SeedTimeJobAsync(
            id,
            "RetryReschedule",
            (int)JobStatus.InProgress,
            _StopOwner,
            ct,
            (NodeDeathPolicy)policy,
            lockedUntil: lockedUntil
        );
        await _SeedPeerTakenOverTimeJobAsync(peerId, "RetryReschedule", lockedUntil, ct);
        var delay = TimeSpan.FromSeconds(60);

        var storeBefore = await Fixture.ReadStoreUtcNowAsync(ct);
        (await persistence.RescheduleTimeJobRetryAsync(JobsLeaseTables.TimeJob(id, 1), 2, delay, ct))
            .Should()
            .Be(JobStatus.Idle);
        var storeAfter = await Fixture.ReadStoreUtcNowAsync(ct);

        // The node-death policy plays no part: the run failed with budget left, it was not interrupted.
        var (status, lease, _, _) = await Fixture.ReadTimeJobDetailAsync(id, ct);
        status.Should().Be((int)JobStatus.Idle);
        lease.State.Should().NotBe(RowLeaseState.Active);
        (await Fixture.ReadTimeJobRetryCountAsync(id, ct)).Should().Be(2);
        (await persistence.GetTimeJobByIdAsync(id, ct))!
            .ScheduledAt.Should()
            .BeOnOrAfter(storeBefore + delay - TimeSpan.FromSeconds(1))
            .And.BeOnOrBefore(storeAfter + delay + TimeSpan.FromSeconds(1));

        // A row a peer reclaimed, and a repeat of the landed write, match nothing.
        (await persistence.RescheduleTimeJobRetryAsync(JobsLeaseTables.TimeJob(peerId, 1), 1, delay, ct))
            .Should()
            .BeNull();
        (await persistence.RescheduleTimeJobRetryAsync(JobsLeaseTables.TimeJob(id, 1), 3, delay, ct)).Should().BeNull();
        (await Fixture.ReadTimeJobAsync(peerId, ct)).Should().Be(((int)JobStatus.InProgress, _StopPeer));
        (await Fixture.ReadTimeJobRetryCountAsync(id, ct)).Should().Be(2);
    }

    [Theory]
    [InlineData((int)NodeDeathPolicy.Retry)]
    [InlineData((int)NodeDeathPolicy.MarkFailed)]
    [InlineData((int)NodeDeathPolicy.Skip)]
    public virtual async Task graceful_settlement_of_a_cron_occurrence_applies_its_policy_without_charging(int policy)
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync("node-a", start: false, cancellationToken: ct);
        var persistence = host.Persistence;

        var nodeDeathPolicy = (NodeDeathPolicy)policy;
        var cronId = Guid.NewGuid();
        var occurrenceId = Guid.NewGuid();
        var peerOccurrenceId = Guid.NewGuid();
        var scheduledAt = FixedInstants.LongPast;
        var lockedUntil = FixedInstants.FarFuture;
        await Fixture.SeedCronJobAsync(cronId, "GracefulCron", "* * * * *", nodeDeathPolicy, ct);
        await Fixture.SeedCronOccurrenceAsync(
            occurrenceId,
            cronId,
            (int)JobStatus.InProgress,
            _StopOwner,
            nodeDeathPolicy,
            lockedUntil,
            scheduledAt,
            ct,
            disposition: CronOccurrenceDisposition.ReplacementOwed
        );
        await Fixture.SeedCronOccurrenceAsync(
            peerOccurrenceId,
            cronId,
            (int)JobStatus.InProgress,
            _StopPeer,
            nodeDeathPolicy,
            lockedUntil,
            scheduledAt.AddMinutes(-1),
            ct
        );
        // The peer took the occurrence over at the next generation; this node's attempt held the earlier one.
        await Fixture.OverwriteLeaseAsync(
            Fixture.QualifiedCronJobOccurrencesTable,
            peerOccurrenceId,
            new RowLeaseSnapshot(2, RowLeaseState.Active, lockedUntil, _StopPeer, 1),
            ct
        );

        (
            await persistence.SettleInterruptedCronJobOccurrenceAsync(
                JobsLeaseTables.CronOccurrence(occurrenceId, 1),
                _StopReason,
                ct
            )
        )
            .Should()
            .Be(1);
        (
            await persistence.ReleaseInProgressCronJobOccurrenceAsync(
                JobsLeaseTables.CronOccurrence(peerOccurrenceId, 1),
                ct
            )
        )
            .Should()
            .Be(0);

        var stored = (await persistence.GetAllCronJobOccurrencesAsync(predicate: null, ct)).Single(x =>
            x.Id == occurrenceId
        );
        stored.RetryCount.Should().Be(0);
        stored.Lease.State.Should().NotBe(RowLeaseState.Active);

        switch (nodeDeathPolicy)
        {
            case NodeDeathPolicy.Retry:
                stored.Status.Should().Be(JobStatus.Idle);
                break;
            case NodeDeathPolicy.MarkFailed:
                stored.Status.Should().Be(JobStatus.Failed);
                stored.ExceptionMessage.Should().Be(_StopReason);
                break;
            default:
                stored.Status.Should().Be(JobStatus.Skipped);
                stored.SkippedReason.Should().Be(_StopReason);
                stored.Disposition.Should().Be(CronOccurrenceDisposition.Accounted);
                break;
        }

        (await Fixture.ReadCronOccurrenceAsync(peerOccurrenceId, ct))
            .Should()
            .Be(((int)JobStatus.InProgress, _StopPeer));
    }

    [Fact]
    public virtual async Task graceful_release_returns_a_running_cron_occurrence_to_idle_uncharged()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync("node-a", start: false, cancellationToken: ct);
        var persistence = host.Persistence;

        var cronId = Guid.NewGuid();
        var occurrenceId = Guid.NewGuid();
        await Fixture.SeedCronJobAsync(cronId, "GracefulCronRelease", "* * * * *", NodeDeathPolicy.Skip, ct);
        await Fixture.SeedCronOccurrenceAsync(
            occurrenceId,
            cronId,
            (int)JobStatus.InProgress,
            _StopOwner,
            NodeDeathPolicy.Skip,
            FixedInstants.FarFuture,
            FixedInstants.LongPast,
            ct
        );

        (await persistence.ReleaseInProgressCronJobOccurrenceAsync(JobsLeaseTables.CronOccurrence(occurrenceId, 1), ct))
            .Should()
            .Be(1);

        (await Fixture.ReadCronOccurrenceAsync(occurrenceId, ct)).Should().Be(((int)JobStatus.Idle, null));
        (await Fixture.ReadCronOccurrenceClaimAsync(occurrenceId, ct)).State.Should().NotBe(RowLeaseState.Active);
    }

    /// <summary>
    /// A zero-retry job running when its host stops gracefully is handed back with its budget intact, so the next
    /// node runs it once instead of failing it for an attempt the stop interrupted.
    /// </summary>
    [Fact]
    public virtual async Task graceful_stop_hands_a_zero_retry_job_to_the_next_node_which_runs_it_once()
    {
        var ct = AbortToken;
        var id = Guid.NewGuid();

        await using (var first = await _StartGracefulStopHostAsync("node-a", resetDatabase: true, ct))
        {
            await first.Persistence.AddTimeJobsAsync(
                [
                    new TimeJobEntity
                    {
                        Id = id,
                        Function = GracefulStopJobsModule.FunctionName,
                        ScheduledAt = FixedInstants.LongPast,
                        Retries = 0,
                        OnNodeDeath = NodeDeathPolicy.Retry,
                    },
                ],
                ct
            );
            await GracefulStopJobsModule.FirstRunStarted(id).WaitAsync(TimeSpan.FromSeconds(60), ct);

            // A short stop budget: the running job is cancelled when only its release window remains and must still
            // hand its row back before the stop returns.
            await first.StopAsync(ct);
        }

        var (releasedStatus, releasedOwnerId) = await Fixture.ReadTimeJobAsync(id, ct);
        releasedStatus.Should().Be((int)JobStatus.Idle);
        releasedOwnerId.Should().BeNull();
        (await Fixture.ReadTimeJobRetryCountAsync(id, ct)).Should().Be(0, "a graceful stop is not a used-up attempt");

        await using var second = await _StartGracefulStopHostAsync("node-b", resetDatabase: false, ct);
        var done = await Eventually.UntilAsync(
            probeCt => second.Persistence.GetTimeJobByIdAsync(id, probeCt),
            job => job?.Status is JobStatus.Succeeded or JobStatus.DueDone or JobStatus.Failed,
            timeout: TimeSpan.FromSeconds(60),
            interval: TimeSpan.FromMilliseconds(100),
            cancellationToken: ct
        );

        done!.Status.Should().BeOneOf(JobStatus.Succeeded, JobStatus.DueDone);
        done.RetryCount.Should().Be(0);
        GracefulStopJobsModule
            .Invocations(id)
            .Should()
            .Be(2, "the first node was interrupted once, the next ran it once");
    }

    private async Task _SeedPeerTakenOverTimeJobAsync(
        Guid id,
        string function,
        DateTimeOffset lockedUntil,
        CancellationToken ct
    )
    {
        await Fixture.SeedTimeJobAsync(
            id,
            function,
            (int)JobStatus.InProgress,
            _StopPeer,
            ct,
            lockedUntil: lockedUntil
        );
        // The peer's takeover drew the next generation, so this node's attempt still holds the earlier one.
        await Fixture.OverwriteLeaseAsync(
            Fixture.QualifiedTimeJobsTable,
            id,
            new RowLeaseSnapshot(2, RowLeaseState.Active, lockedUntil, _StopPeer, 1),
            ct
        );
    }

    // The job is written straight to the store, which wakes no scheduler: a first poll that ran before the write leaves
    // the job to the fallback sweep, so a short sweep period keeps the wait for its first run short either way.
    private Task<StartedJobsHost> _StartGracefulStopHostAsync(
        string nodeId,
        bool resetDatabase,
        CancellationToken ct
    ) =>
        Fixture.StartHostAsync(
            nodeId,
            resetDatabase: resetDatabase,
            createSchema: resetDatabase,
            configureJobs: static jobs =>
                jobs.AddModule<GracefulStopJobsModule>()
                    .ConfigureScheduler(static scheduler =>
                    {
                        scheduler.ShutdownTimeout = TimeSpan.FromSeconds(2);
                        scheduler.FallbackIntervalChecker = TimeSpan.FromSeconds(1);
                    }),
            runBackgroundServices: true,
            cancellationToken: ct
        );
}

/// <summary>
/// One time-job function for the graceful-stop scenario: its first run for a job waits until cancelled, every later
/// run succeeds. State is keyed by job id, so parallel scenarios never share it.
/// </summary>
public sealed class GracefulStopJobsModule : IJobsModule
{
    public const string FunctionName = "Graceful_Stop_Sample";

    private static readonly ConcurrentDictionary<Guid, int> _Invocations = new();
    private static readonly ConcurrentDictionary<Guid, TaskCompletionSource> _FirstRunStarted = new();

    private GracefulStopJobsModule() { }

    public static Task FirstRunStarted(Guid jobId) => _Started(jobId).Task;

    public static int Invocations(Guid jobId) => _Invocations.GetValueOrDefault(jobId);

    private static TaskCompletionSource _Started(Guid jobId) =>
        _FirstRunStarted.GetOrAdd(jobId, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

    private static async Task _RunAsync(Guid jobId, CancellationToken cancellationToken)
    {
        if (_Invocations.AddOrUpdate(jobId, 1, static (_, count) => count + 1) > 1)
        {
            return;
        }

        _Started(jobId).TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
    }

    static void IJobsModule.Register(JobsCatalogBuilder catalog)
    {
        catalog.AddFunctions(
            new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
            {
                [FunctionName] = new JobFunctionRegistration
                {
                    CronExpression = string.Empty,
                    FailurePolicy = static () => new NoRetryFailurePolicy(),
                    Priority = JobPriority.Normal,
                    Delegate = static async (_, context, cancellationToken) =>
                    {
                        await _RunAsync(context.Id, cancellationToken);
                        return Result.Success;
                    },
                    MaxConcurrency = 0,
                    JobType = typeof(GracefulStopJob),
                },
            }
        );
        catalog.AddDescriptors(
            new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
            {
                [FunctionName] = new(FunctionName, null, string.Empty, JobPriority.Normal, 0),
            }
        );
    }

    public sealed class GracefulStopJob : IJob
    {
        public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }
}
