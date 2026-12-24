// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Runtime.ExceptionServices;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Stored job progress on a relational store: a progress write lands only on the running row its node owns, is stamped
/// with the database clock, and is read back by any node, as a dashboard refresh does. The terminal write carries the
/// report the throttle had not written yet, crash recovery keeps progress for the next attempt, and a requeue clears it.
/// A job the real scheduler runs proves the throttle against the store: hundreds of reports cost at most two writes.
/// </summary>
public abstract class JobsProgressConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private const string _Function = "progress-job";
    private const string _ForeignOwner = "other-node@9";
    private static readonly TimeSpan _ClockTolerance = TimeSpan.FromSeconds(30);

    [Fact]
    public virtual async Task time_job_progress_is_fenced_to_the_owning_node_and_read_back_by_any_node()
    {
        var ct = AbortToken;
        await using var writer = await fixture.StartHostAsync("progress-writer", ct);
        await using var reader = await fixture.StartPeerHostAsync(
            "progress-reader",
            start: false,
            cancellationToken: ct
        );
        var owner = writer.OwnerTag;
        var owned = Guid.NewGuid();
        var foreign = Guid.NewGuid();
        var queued = Guid.NewGuid();
        await _SeedTimeJobAsync(owned, owner, cancellationToken: ct);
        await _SeedTimeJobAsync(foreign, _ForeignOwner, cancellationToken: ct);
        await _HandToForeignOwnerAsync(fixture.QualifiedTimeJobsTable, foreign, ct);
        await _SeedTimeJobAsync(queued, owner, JobStatus.Queued, ct);
        var store = writer.Persistence;

        (await store.UpdateTimeJobProgressAsync(JobsLeaseTables.TimeJob(owned, 1), new(10, "warming up"), ct))
            .Should()
            .BeTrue();
        (await store.UpdateTimeJobProgressAsync(JobsLeaseTables.TimeJob(owned, 1), new(42.5, "halfway"), ct))
            .Should()
            .BeTrue();
        (await store.UpdateTimeJobProgressAsync(JobsLeaseTables.TimeJob(foreign, 1), new(99, "not mine"), ct))
            .Should()
            .BeFalse();
        (await store.UpdateTimeJobProgressAsync(JobsLeaseTables.TimeJob(queued, 1), new(99, "not running"), ct))
            .Should()
            .BeFalse();

        // A dashboard refresh is a fresh read through any node's store, here one that never wrote anything.
        var page = await reader.Persistence.GetTimeJobsPaginatedAsync(x => x.Function == _Function, 1, 10, ct);
        var ownedRow = page.Items.Single(x => x.Id == owned);
        ownedRow.ProgressPercent.Should().Be(42.5);
        ownedRow.ProgressMessage.Should().Be("halfway");
        ownedRow
            .ProgressUpdatedAt.Should()
            .BeCloseTo(new DateTimeOffset(await fixture.ReadStoreUtcNowAsync(ct)), _ClockTolerance);
        page.Items.Single(x => x.Id == foreign).ProgressPercent.Should().BeNull();
        page.Items.Single(x => x.Id == queued).ProgressPercent.Should().BeNull();

        // Each report replaces the stored one whole, so a report without a message clears it.
        (await store.UpdateTimeJobProgressAsync(JobsLeaseTables.TimeJob(owned, 1), new(50), ct)).Should().BeTrue();
        var cleared = (await reader.Persistence.GetTimeJobByIdAsync(owned, ct))!;
        cleared.ProgressPercent.Should().Be(50);
        cleared.ProgressMessage.Should().BeNull();
    }

    [Fact]
    public virtual async Task cron_occurrence_progress_is_fenced_to_the_owning_node_and_read_back_by_any_node()
    {
        var ct = AbortToken;
        await using var writer = await fixture.StartHostAsync("progress-writer", ct);
        await using var reader = await fixture.StartPeerHostAsync(
            "progress-reader",
            start: false,
            cancellationToken: ct
        );
        var cronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(cronId, _Function, "* * * * *", NodeDeathPolicy.Retry, ct);
        var owned = Guid.NewGuid();
        var foreign = Guid.NewGuid();
        // Distinct instants: (CronJobId, ExecutionTime) is unique.
        var instant = FixedInstants.LongPastUtc;
        await _SeedOccurrenceAsync(cronId, owned, writer.OwnerTag, instant, ct);
        await _SeedOccurrenceAsync(cronId, foreign, _ForeignOwner, instant.AddMinutes(1), ct);
        await _HandToForeignOwnerAsync(fixture.QualifiedCronJobOccurrencesTable, foreign, ct);
        var store = writer.Persistence;

        (
            await store.UpdateCronJobOccurrenceProgressAsync(
                JobsLeaseTables.CronOccurrence(owned, 1),
                new(75, "nearly"),
                ct
            )
        )
            .Should()
            .BeTrue();
        (await store.UpdateCronJobOccurrenceProgressAsync(JobsLeaseTables.CronOccurrence(foreign, 1), new(75), ct))
            .Should()
            .BeFalse();

        var rows = await reader.Persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronId, ct);
        var ownedRow = rows.Single(x => x.Id == owned);
        ownedRow.ProgressPercent.Should().Be(75);
        ownedRow.ProgressMessage.Should().Be("nearly");
        ownedRow
            .ProgressUpdatedAt.Should()
            .BeCloseTo(new DateTimeOffset(await fixture.ReadStoreUtcNowAsync(ct)), _ClockTolerance);
        rows.Single(x => x.Id == foreign).ProgressPercent.Should().BeNull();
    }

    [Fact]
    public virtual async Task progress_writes_stamp_the_database_clock_not_the_node_clock()
    {
        var ct = AbortToken;
        // A node whose clock runs two hours ahead must still stamp the store's time, or the dashboard's "updated ago"
        // would disagree across nodes.
        var skewed = await fixture.CreateSkewedNodeClockAsync(TimeSpan.FromHours(2), ct);
        await using var host = await fixture.StartHostAsync(
            "progress-skewed",
            timeProvider: skewed,
            cancellationToken: ct
        );
        var id = Guid.NewGuid();
        await _SeedTimeJobAsync(id, host.OwnerTag, cancellationToken: ct);
        var store = host.Persistence;

        (await store.UpdateTimeJobProgressAsync(JobsLeaseTables.TimeJob(id, 1), new(5), ct)).Should().BeTrue();

        (await store.GetTimeJobByIdAsync(id, ct))!
            .ProgressUpdatedAt.Should()
            .BeCloseTo(new DateTimeOffset(await fixture.ReadStoreUtcNowAsync(ct)), _ClockTolerance);
    }

    [Fact]
    public virtual async Task progress_fences_on_the_claim_owner_after_the_node_identity_is_gone()
    {
        var ct = AbortToken;
        // Not started: the node has no live identity, the state after it left membership. Progress settles nothing
        // about ownership, so the row still stamped with the claim owner takes it and a reclaimed row does not.
        await using var host = await fixture.StartHostAsync("progress-unstarted", start: false, cancellationToken: ct);
        const string claimOwner = "progress-unstarted@1";
        var id = Guid.NewGuid();
        var reclaimed = Guid.NewGuid();
        await _SeedTimeJobAsync(id, claimOwner, cancellationToken: ct);
        await _SeedTimeJobAsync(reclaimed, _ForeignOwner, cancellationToken: ct);
        await _HandToForeignOwnerAsync(fixture.QualifiedTimeJobsTable, reclaimed, ct);
        var store = host.Persistence;

        (await store.UpdateTimeJobProgressAsync(JobsLeaseTables.TimeJob(id, 1), new(5), ct)).Should().BeTrue();
        (await store.UpdateTimeJobProgressAsync(JobsLeaseTables.TimeJob(reclaimed, 1), new(5), ct)).Should().BeFalse();
        (await store.GetTimeJobByIdAsync(id, ct))!.ProgressPercent.Should().Be(5);
        (await store.GetTimeJobByIdAsync(reclaimed, ct))!.ProgressPercent.Should().BeNull();
    }

    [Fact]
    public virtual async Task terminal_writes_store_the_report_the_throttle_had_not_written()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("progress-terminal", ct);
        var owner = host.OwnerTag;
        var timeJob = Guid.NewGuid();
        await _SeedTimeJobAsync(timeJob, owner, cancellationToken: ct);
        var cronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(cronId, _Function, "* * * * *", NodeDeathPolicy.Retry, ct);
        var occurrence = Guid.NewGuid();
        await _SeedOccurrenceAsync(cronId, occurrence, owner, FixedInstants.LongPastUtc, ct);
        var store = host.Persistence;
        await store.UpdateTimeJobProgressAsync(JobsLeaseTables.TimeJob(timeJob, 1), new(60, "last written"), ct);

        var timeJobAffected = await store.UpdateTimeJobAsync(
            _Terminal(timeJob, owner, JobType.TimeJob, JobStatus.Succeeded, new JobProgress(100, "done")),
            ct
        );
        var occurrenceAffected = await store.UpdateCronJobOccurrenceAsync(
            _Terminal(
                occurrence,
                owner,
                JobType.CronJobOccurrence,
                JobStatus.Failed,
                new JobProgress(30, "failed here")
            ),
            ct
        );

        timeJobAffected.Should().Be(1);
        occurrenceAffected.Should().Be(1);
        var storedJob = (await store.GetTimeJobByIdAsync(timeJob, ct))!;
        storedJob.Status.Should().Be(JobStatus.Succeeded);
        storedJob.ProgressPercent.Should().Be(100);
        storedJob.ProgressMessage.Should().Be("done");
        storedJob
            .ProgressUpdatedAt.Should()
            .BeCloseTo(new DateTimeOffset(await fixture.ReadStoreUtcNowAsync(ct)), _ClockTolerance);
        var storedOccurrence = (await store.GetAllCronJobOccurrencesAsync(x => x.Id == occurrence, ct)).Single();
        storedOccurrence.Status.Should().Be(JobStatus.Failed);
        storedOccurrence.ProgressPercent.Should().Be(30);
        storedOccurrence.ProgressMessage.Should().Be("failed here");
    }

    [Fact]
    public virtual async Task crash_recovery_keeps_progress_and_a_requeue_clears_it()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("progress-recovery", ct);
        var owner = host.OwnerTag;
        var crashed = Guid.NewGuid();
        var failed = Guid.NewGuid();
        await _SeedTimeJobAsync(crashed, owner, cancellationToken: ct);
        await _SeedTimeJobAsync(failed, owner, cancellationToken: ct);
        var store = host.Persistence;
        await store.UpdateTimeJobProgressAsync(JobsLeaseTables.TimeJob(crashed, 1), new(80, "before the crash"), ct);
        await store.UpdateTimeJobProgressAsync(JobsLeaseTables.TimeJob(failed, 1), new(40, "failed here"), ct);

        // The crashed run's lease lapses; the stalled sweep releases it for another attempt.
        await _ExpireLeaseAsync(crashed, ct);
        (await store.ReclaimStalledTimeJobsAsync(ct)).Total.Should().Be(1);
        var released = (await store.GetTimeJobByIdAsync(crashed, ct))!;
        released.Status.Should().Be(JobStatus.Idle);
        released.RetryCount.Should().Be(1);
        released.ProgressPercent.Should().Be(80);
        released.ProgressMessage.Should().Be("before the crash");

        // A requeue starts a new run, so the failed run's progress goes.
        (
            await store.UpdateTimeJobAsync(
                _Terminal(failed, owner, JobType.TimeJob, JobStatus.Failed, progress: null),
                ct
            )
        )
            .Should()
            .Be(1);
        (await store.GetTimeJobByIdAsync(failed, ct))!.ProgressPercent.Should().Be(40);
        (await store.RequeueTimeJobAsync(failed, traceParent: null, ct)).Should().Be(JobRequeueOutcome.Requeued);
        var requeued = (await store.GetTimeJobByIdAsync(failed, ct))!;
        requeued.ProgressPercent.Should().BeNull();
        requeued.ProgressMessage.Should().BeNull();
        requeued.ProgressUpdatedAt.Should().BeNull();
    }

    [Fact]
    public virtual async Task frequent_reports_from_a_running_job_cost_at_most_two_progress_writes()
    {
        var ct = AbortToken;
        var writes = new ProgressWriteCounter();
        // A one-minute interval makes the bound exact: the run finishes long before a second interval write is due,
        // so only the leading write and the terminal write may touch the progress columns.
        await using var host = await fixture.StartHostAsync(
            "progress-runner",
            configureJobs: jobs => jobs.ConfigureScheduler(s => s.ProgressReportInterval = TimeSpan.FromMinutes(1)),
            runBackgroundServices: true,
            configureServices: writes.Decorate,
            cancellationToken: ct
        );
        var store = host.Persistence;
        var id = Guid.NewGuid();
        await store.AddTimeJobsAsync(
            [
                new TimeJobEntity
                {
                    Id = id,
                    Function = JobsCoordinationFixtureExtensions.CoordinatedProgressFunctionName,
                    ExecutionTime = FixedInstants.LongPastUtc,
                },
            ],
            ct
        );

        var stored = await _WaitForTerminalAsync(store, id, ct);

        // DueDone is the success status of a run picked up after its due time, as this one may be.
        stored.Status.Should().BeOneOf(JobStatus.Succeeded, JobStatus.DueDone);
        stored.ProgressPercent.Should().Be(100);
        stored
            .ProgressMessage.Should()
            .Be($"report {JobsCoordinationFixtureExtensions.ProgressReports.ToString(CultureInfo.InvariantCulture)}");
        // The terminal write carries the last report, so the throttle leaves at most the leading progress write.
        writes
            .Count.Should()
            .BeLessThanOrEqualTo(1, "the throttle coalesces the reports into the leading write and the terminal write");
    }

    [Fact]
    public virtual async Task a_requeued_cron_occurrence_clears_its_progress()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("progress-requeue", ct);
        var owner = host.OwnerTag;
        var cronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(cronId, _Function, "* * * * *", NodeDeathPolicy.Retry, ct);
        var occurrence = Guid.NewGuid();
        await _SeedOccurrenceAsync(cronId, occurrence, owner, FixedInstants.LongPastUtc, ct);
        var store = host.Persistence;
        await store.UpdateCronJobOccurrenceProgressAsync(
            JobsLeaseTables.CronOccurrence(occurrence, 1),
            new(40, "failed here"),
            ct
        );
        await store.UpdateCronJobOccurrenceAsync(
            _Terminal(occurrence, owner, JobType.CronJobOccurrence, JobStatus.Failed, progress: null),
            ct
        );

        (await store.RequeueCronJobOccurrenceAsync(occurrence, traceParent: null, ct))
            .Should()
            .Be(JobRequeueOutcome.Requeued);

        var requeued = (await store.GetAllCronJobOccurrencesAsync(x => x.Id == occurrence, ct)).Single();
        requeued.ProgressPercent.Should().BeNull();
        requeued.ProgressMessage.Should().BeNull();
        requeued.ProgressUpdatedAt.Should().BeNull();
    }

    private Task _SeedTimeJobAsync(
        Guid id,
        string owner,
        JobStatus status = JobStatus.InProgress,
        CancellationToken cancellationToken = default
    ) =>
        fixture.SeedTimeJobAsync(
            id,
            _Function,
            (int)status,
            owner,
            cancellationToken,
            lockedUntil: FixedInstants.FarFutureUtc
        );

    private Task _SeedOccurrenceAsync(
        Guid cronId,
        Guid id,
        string owner,
        DateTime instant,
        CancellationToken cancellationToken
    ) =>
        fixture.SeedCronOccurrenceAsync(
            id,
            cronId,
            (int)JobStatus.InProgress,
            owner,
            NodeDeathPolicy.Retry,
            FixedInstants.FarFutureUtc,
            instant,
            cancellationToken
        );

    private Task _ExpireLeaseAsync(Guid id, CancellationToken cancellationToken) =>
        fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"LeaseExpiresAt\" = @past WHERE \"Id\" = @id;",
            cancellationToken,
            ("@past", FixedInstants.LongPast),
            ("@id", id)
        );

    // A peer's takeover draws the next generation, so a write fenced on this node's generation 1 no longer matches.
    private Task _HandToForeignOwnerAsync(string table, Guid id, CancellationToken cancellationToken) =>
        fixture.OverwriteLeaseAsync(
            table,
            id,
            new RowLeaseSnapshot(2, RowLeaseState.Active, FixedInstants.FarFuture, _ForeignOwner, 1),
            cancellationToken
        );

    private static JobExecutionState _Terminal(
        Guid id,
        string claimOwner,
        JobType type,
        JobStatus status,
        JobProgress? progress
    )
    {
        var state = new JobExecutionState
        {
            JobId = id,
            FunctionName = _Function,
            Type = type,
            ClaimOwner = claimOwner,
            // Every scenario seeds its held rows at generation 1.
            ClaimGeneration = 1,
        }
            .SetProperty(x => x.Status, status)
            .SetProperty(x => x.ExecutedAt, FixedInstants.LongPast);

        return progress is null ? state : state.SetProperty(x => x.Progress, progress);
    }

    private static async Task<TimeJobEntity> _WaitForTerminalAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        TimeJobEntity? job = null;

        try
        {
            await Eventually.UntilAsync(
                async token => job = await store.GetTimeJobByIdAsync(id, token),
                current =>
                    current?.Status
                        is JobStatus.Succeeded
                            or JobStatus.DueDone
                            or JobStatus.Failed
                            or JobStatus.Cancelled
                            or JobStatus.Skipped,
                TimeSpan.FromSeconds(60),
                TimeSpan.FromMilliseconds(250),
                cancellationToken: cancellationToken
            );
        }
        catch (TimeoutException e)
        {
            // The probe's printed value is the entity type name, so the timeout names the fields that explain a stuck job.
            throw new TimeoutException(
                $"Job {id} did not finish within 60 s; last state: status={job?.Status}, owner={job?.Lease.Holder}, "
                    + $"lease={job?.Lease.State}/{job?.Lease.ExpiresAt:O}, executionTime={job?.ExecutionTime:O}, progress={job?.ProgressPercent}, "
                    + $"exception={job?.ExceptionMessage}",
                e
            );
        }

        return job!;
    }

    /// <summary>
    /// Counts the run's progress writes at the persistence boundary. The writes run as fenced raw commands on the
    /// context's connection, which EF interceptors never see, so the count is taken where the throttle hands them off.
    /// </summary>
    internal sealed class ProgressWriteCounter
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        /// <summary>Replaces the registered store with one that counts its progress writes.</summary>
        public void Decorate(IServiceCollection services)
        {
            var registered = services.Last(descriptor =>
                descriptor.ServiceType == typeof(IJobPersistenceProvider<TimeJobEntity, CronJobEntity>)
            );
            var factory = registered.ImplementationFactory
                ?? throw new InvalidOperationException("The Jobs store is expected to register through a factory.");
            services.Remove(registered);
            services.AddSingleton(provider =>
                CountingStore.Wrap((IJobPersistenceProvider<TimeJobEntity, CronJobEntity>)factory(provider), this)
            );
        }

        public void Increment() => Interlocked.Increment(ref _count);
    }

#pragma warning disable CA1852 // False positive: DispatchProxy.Create derives the proxy type at run time, so it cannot be sealed.
    internal class CountingStore : DispatchProxy
#pragma warning restore CA1852
    {
        private IJobPersistenceProvider<TimeJobEntity, CronJobEntity> _inner = null!;
        private Action _onProgressWrite = null!;

        internal static IJobPersistenceProvider<TimeJobEntity, CronJobEntity> Wrap(
            IJobPersistenceProvider<TimeJobEntity, CronJobEntity> inner,
            ProgressWriteCounter counter
        )
        {
            var proxy = Create<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>, CountingStore>();
            var store = (CountingStore)(object)proxy;
            store._inner = inner;
            store._onProgressWrite = counter.Increment;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var method = targetMethod ?? throw new InvalidOperationException("The proxy was invoked without a method.");

            if (
                string.Equals(
                    method.Name,
                    nameof(IJobPersistenceProvider<,>.UpdateTimeJobProgressAsync),
                    StringComparison.Ordinal
                )
            )
            {
                _onProgressWrite();
            }

            try
            {
                return method.Invoke(_inner, args);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
                throw;
            }
        }
    }
}
