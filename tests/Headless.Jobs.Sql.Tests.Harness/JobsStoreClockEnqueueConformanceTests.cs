// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Globalization;
using Headless.Jobs;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;

namespace Tests;

/// <summary>
/// Provider-neutral conformance for run-now and delayed enqueue under clock skew: a job enqueued with no due time, or
/// with a delay, is stamped by the STORE inside its write, from the store's current-statement clock plus the delay, and
/// a run-now job takes the immediate-dispatch path whichever way the enqueuing node's clock is off. Each host here runs a deliberately skewed <see cref="TimeProvider"/>, so a
/// stamp taken from the node's clock lands two minutes away from the database's and fails the tolerance below.
/// </summary>
/// <remarks>
/// Tolerances compare a database instant with database instants read before and after the call on independent
/// connections, so they absorb only round-trip latency, never the injected skew.
/// </remarks>
public abstract class JobsStoreClockEnqueueConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private static readonly TimeSpan _Skew = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan _Tolerance = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _Delay = TimeSpan.FromMinutes(10);

    // Lands past DateTimeOffset.MaxValue from any instant this century, so only the store-side addition can reject it.
    private static readonly TimeSpan _OverflowingDelay =
        DateTimeOffset.MaxValue - new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // Well inside the 30-second fallback sweep, so a job found Succeeded by then went through the immediate path.
    private static readonly TimeSpan _ImmediateDispatchBound = TimeSpan.FromSeconds(10);

    protected async Task VerifyRunNowEnqueueFromASkewedHostIsStampedByTheStoreAndRunsImmediatelyAsync(bool ahead)
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            ahead ? "run-now-ahead" : "run-now-behind",
            timeProvider: await fixture.CreateSkewedNodeClockAsync(ahead ? _Skew : -_Skew, ct),
            runBackgroundServices: true,
            cancellationToken: ct
        );
        var job = _RunNowJob();

        var before = await fixture.ReadStoreUtcNowAsync(ct);
        var returned = await host.TimeJobs.AddAsync(job, ct);
        var after = await fixture.ReadStoreUtcNowAsync(ct);

        var stamp = await _ReadTimeJobScheduledAtAsync(job.Id, ct);
        stamp.Should().BeOnOrAfter(before - _Tolerance).And.BeOnOrBefore(after + _Tolerance);
        returned.ScheduledAt.Should().BeCloseTo(stamp, TimeSpan.FromMilliseconds(1));

        await _WaitForImmediateSuccessAsync(job.Id, ct);
    }

    /// <summary>
    /// A coordinated run-now write joins a transaction that opened seconds earlier and commits seconds later. The stamp
    /// must be the statement's instant, not the transaction's start (PostgreSQL's <c>now()</c>), and the post-commit
    /// worker must still take the job on the immediate path after the slow commit.
    /// </summary>
    protected async Task VerifyCoordinatedRunNowEnqueueIsStampedAtTheWriteAndRunsImmediatelyAfterASlowCommitAsync()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "run-now-coordinated",
            timeProvider: await fixture.CreateSkewedNodeClockAsync(-_Skew, ct),
            runBackgroundServices: true,
            configureServices: fixture.ConfigureUnitOfWork,
            cancellationToken: ct
        );
        var job = _RunNowJob();
        TimeJobEntity? returned = null;
        DateTimeOffset transactionStart = default;
        DateTimeOffset beforeWrite = default;
        DateTimeOffset afterWrite = default;

        await fixture.RunCoordinatedTransactionAsync(
            host.Services,
            async (_, unitOfWork, connection, transaction, innerCt) =>
            {
                transactionStart = await _ReadEnlistedClockAsync(connection, transaction, innerCt);
                // real-wait: the transaction's age on the database's clock is the quantity under test (the stamp must be the statement's instant, not the transaction start); a host fake cannot age a database transaction
                await Task.Delay(TimeSpan.FromSeconds(3), innerCt);
                beforeWrite = await fixture.ReadStoreUtcNowAsync(innerCt);
                returned = await unitOfWork.TimeJobs.AddAsync(job, innerCt);
                afterWrite = await fixture.ReadStoreUtcNowAsync(innerCt);
                // real-wait: the commit has to land seconds after the write on the database's clock, which is what makes the commit slow; a host fake cannot delay a database commit
                await Task.Delay(TimeSpan.FromSeconds(2), innerCt);
            },
            ct
        );

        var stamp = await _ReadTimeJobScheduledAtAsync(job.Id, ct);
        stamp.Should().BeOnOrAfter(beforeWrite - _Tolerance).And.BeOnOrBefore(afterWrite + _Tolerance);
        stamp
            .Should()
            .BeAfter(transactionStart.AddSeconds(2), "the stamp is the statement's clock, not the transaction's start");
        returned!.ScheduledAt.Should().BeCloseTo(stamp, TimeSpan.FromMilliseconds(1));

        await _WaitForImmediateSuccessAsync(job.Id, ct);
    }

    /// <summary>
    /// Run-now jobs that commit together queue one post-commit signal each, and the worker claims the waiting ones in one
    /// store pass. Every one of them, a chain's untimed child included, must still start on the immediate path, and a
    /// job due later must stay unclaimed.
    /// </summary>
    protected async Task VerifyRunNowJobsWaitingForOneClaimAllRunImmediatelyAndALaterJobWaitsAsync()
    {
        const int runNowCount = 12;
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "run-now-together",
            // The sample job is long-running. A burst past that budget's backlog is refused and left to the fallback
            // sweep, which would test the budget instead of the shared claim, so every root gets a slot.
            configureJobs: jobs =>
                jobs.ConfigureScheduler(scheduler => scheduler.MaxLongRunningConcurrency = runNowCount),
            runBackgroundServices: true,
            configureServices: fixture.ConfigureUnitOfWork,
            cancellationToken: ct
        );
        TimeJobEntity[] runNow = [.. Enumerable.Range(0, runNowCount).Select(_ => _RunNowJob())];
        var child = _RunNowJob();
        child.RunCondition = RunCondition.OnSuccess;
        runNow[5].Children = [child];
        var later = _RunNowJob();
        later.ScheduledAt = FixedInstants.FarFuture;

        await fixture.RunCoordinatedTransactionAsync(
            host.Services,
            async (_, unitOfWork, _, _, innerCt) =>
            {
                var jobs = unitOfWork.TimeJobs;

                foreach (var job in runNow.Append(later))
                {
                    await jobs.AddAsync(job, innerCt);
                }
            },
            ct
        );

        foreach (var (index, job) in runNow.Append(child).Index())
        {
            await _WaitForImmediateSuccessAsync(job.Id, ct, job == child ? "the chain child" : $"root {index}");
            (await host.Persistence.GetTimeJobAttemptsAsync(job.Id, ct)).Should().ContainSingle();
        }

        ((JobStatus)(await fixture.ReadTimeJobAsync(later.Id, ct)).Status).Should().Be(JobStatus.Idle);
    }

    protected async Task VerifyRunNowBatchRootsShareOneStoreInstantAndAnAbsoluteRootIsKeptAsync()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "run-now-batch",
            timeProvider: await fixture.CreateSkewedNodeClockAsync(_Skew, ct),
            cancellationToken: ct
        );
        TimeJobEntity[] runNow = [_RunNowJob(), _RunNowJob(), _RunNowJob()];
        // Whole seconds, so neither backend's timestamp precision can round the stored value.
        var absoluteTime = new DateTimeOffset(2031, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var absolute = _RunNowJob();
        absolute.ScheduledAt = absoluteTime;

        var before = await fixture.ReadStoreUtcNowAsync(ct);
        var returned = await host.TimeJobs.AddBatchAsync([.. runNow, absolute], ct);
        var after = await fixture.ReadStoreUtcNowAsync(ct);

        var stamps = new List<DateTimeOffset>(runNow.Length);
        foreach (var job in runNow)
        {
            stamps.Add(await _ReadTimeJobScheduledAtAsync(job.Id, ct));
        }

        stamps.Distinct().Should().ContainSingle("every run-now root of one write shares one store instant");
        stamps[0].Should().BeOnOrAfter(before - _Tolerance).And.BeOnOrBefore(after + _Tolerance);
        (await _ReadTimeJobScheduledAtAsync(absolute.Id, ct)).Should().Be(absoluteTime);
        returned
            .Take(3)
            .Should()
            .AllSatisfy(x => x.ScheduledAt.Should().BeCloseTo(stamps[0], TimeSpan.FromMilliseconds(1)));
        returned[3].ScheduledAt.Should().Be(absoluteTime);
    }

    protected async Task VerifyIdempotentRunNowEnqueueIsStampedByTheStoreAndARepeatWritesNothingAsync()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "run-now-idempotent",
            timeProvider: await fixture.CreateSkewedNodeClockAsync(_Skew, ct),
            cancellationToken: ct
        );
        var manager = host.TimeJobs;

        var before = await fixture.ReadStoreUtcNowAsync(ct);
        var created = await manager.AddIdempotentAsync(_RunNowJob(), "store-clock-key", TimeSpan.FromMinutes(10), ct);
        var after = await fixture.ReadStoreUtcNowAsync(ct);
        var repeat = await manager.AddIdempotentAsync(_RunNowJob(), "store-clock-key", TimeSpan.FromMinutes(10), ct);

        var stamp = await _ReadTimeJobScheduledAtAsync(created.Id, ct);
        stamp.Should().BeOnOrAfter(before - _Tolerance).And.BeOnOrBefore(after + _Tolerance);
        created.ScheduledAt.Should().BeCloseTo(stamp, TimeSpan.FromMilliseconds(1));
        repeat.Id.Should().Be(created.Id);
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(1);
    }

    /// <summary>
    /// A run-now or delayed idempotent enqueue inside a unit of work goes through the coordinated idempotent writer,
    /// inside a transaction that opened seconds earlier. The stamp must be the write statement's instant plus any
    /// delay, not the transaction's start or the skewed node clock, and a repeat with the same key in a later unit of
    /// work writes nothing.
    /// </summary>
    protected async Task VerifyCoordinatedIdempotentEnqueueIsStampedAtTheWriteAndARepeatWritesNothingAsync(bool delayed)
    {
        const string key = "coordinated-store-clock-key";
        var ct = AbortToken;
        var delay = delayed ? _Delay : TimeSpan.Zero;
        await using var host = await fixture.StartHostAsync(
            delayed ? "delayed-idempotent-coordinated" : "run-now-idempotent-coordinated",
            timeProvider: await fixture.CreateSkewedNodeClockAsync(_Skew, ct),
            configureServices: fixture.ConfigureUnitOfWork,
            cancellationToken: ct
        );
        (Guid Id, DateTimeOffset? ScheduledAt) created = default;
        DateTimeOffset transactionStart = default;
        DateTimeOffset beforeWrite = default;
        DateTimeOffset afterWrite = default;

        await fixture.RunCoordinatedTransactionAsync(
            host.Services,
            async (_, unitOfWork, connection, transaction, innerCt) =>
            {
                transactionStart = await _ReadEnlistedClockAsync(connection, transaction, innerCt);
                // real-wait: the transaction's age on the database's clock is the quantity under test (the stamp must be the statement's instant, not the transaction start); a host fake cannot age a database transaction
                await Task.Delay(TimeSpan.FromSeconds(3), innerCt);
                beforeWrite = await fixture.ReadStoreUtcNowAsync(innerCt);
                created = await enqueueAsync(unitOfWork, innerCt);
                afterWrite = await fixture.ReadStoreUtcNowAsync(innerCt);
            },
            ct
        );

        Guid repeatId = default;
        await fixture.RunCoordinatedTransactionAsync(
            host.Services,
            async (_, unitOfWork, _, _, innerCt) => repeatId = (await enqueueAsync(unitOfWork, innerCt)).Id,
            ct
        );

        var stamp = await _ReadTimeJobScheduledAtAsync(created.Id, ct);
        stamp.Should().BeOnOrAfter(beforeWrite + delay - _Tolerance).And.BeOnOrBefore(afterWrite + delay + _Tolerance);
        (stamp - delay)
            .Should()
            .BeAfter(transactionStart.AddSeconds(2), "the stamp is the statement's clock, not the transaction's start");
        if (!delayed)
        {
            created.ScheduledAt.Should().BeCloseTo(stamp, TimeSpan.FromMilliseconds(1));
        }

        repeatId.Should().Be(created.Id);
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(1);

        async Task<(Guid Id, DateTimeOffset? ScheduledAt)> enqueueAsync(
            IUnitOfWork unitOfWork,
            CancellationToken innerCt
        )
        {
            if (delayed)
            {
                var options = new JobOptions { IdempotencyKey = key, IdempotencyTtl = TimeSpan.FromHours(1) };
                return (await unitOfWork.Jobs.ScheduleAfterAsync<CoordinatedJob>(_Delay, options, innerCt), null);
            }

            var returned = await unitOfWork.TimeJobs.AddIdempotentAsync(
                _RunNowJob(),
                key,
                TimeSpan.FromHours(1),
                innerCt
            );
            return (returned.Id, returned.ScheduledAt);
        }
    }

    /// <summary>A write whose due times are all absolute has nothing for the store to resolve, so it reads no clock first.</summary>
    protected async Task VerifyAbsoluteOnlyEnqueueReadsNoStoreClockAsync()
    {
        var ct = AbortToken;
        var capture = new JobsCommandRecorder();
        await using var host = await fixture.StartInterceptedHostAsync(
            "absolute-only",
            capture,
            start: false,
            cancellationToken: ct
        );
        var job = _RunNowJob();
        job.ScheduledAt = FixedInstants.FarFuture;

        capture.Clear();
        await host.TimeJobs.AddAsync(job, ct);

        // The insert stamps its own row times from the server clock, so only a separate read would show up here.
        capture.Statements.Should().ContainSingle().Which.Should().Match(sql => SqlStatementKind.Is(sql, "INSERT"));
    }

    protected async Task VerifyDelayedScheduleFromASkewedHostIsDueAtTheStoreInstantPlusTheDelayAsync(bool ahead)
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            ahead ? "delayed-ahead" : "delayed-behind",
            timeProvider: await fixture.CreateSkewedNodeClockAsync(ahead ? _Skew : -_Skew, ct),
            cancellationToken: ct
        );

        var before = await fixture.ReadStoreUtcNowAsync(ct);
        var id = await host.Scheduler.ScheduleAfterAsync<CoordinatedJob>(_Delay, ct);
        var after = await fixture.ReadStoreUtcNowAsync(ct);

        var stamp = await _ReadTimeJobScheduledAtAsync(id, ct);
        stamp.Should().BeOnOrAfter(before + _Delay - _Tolerance).And.BeOnOrBefore(after + _Delay + _Tolerance);
    }

    protected async Task VerifyIdempotentDelayedScheduleIsDueAtTheStoreInstantPlusTheDelayAsync()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "delayed-idempotent",
            timeProvider: await fixture.CreateSkewedNodeClockAsync(_Skew, ct),
            cancellationToken: ct
        );
        var options = new JobOptions { IdempotencyKey = "delayed-key", IdempotencyTtl = TimeSpan.FromHours(1) };

        var before = await fixture.ReadStoreUtcNowAsync(ct);
        var id = await host.Scheduler.ScheduleAfterAsync<CoordinatedJob>(_Delay, options, ct);
        var after = await fixture.ReadStoreUtcNowAsync(ct);
        var repeat = await host.Scheduler.ScheduleAfterAsync<CoordinatedJob>(_Delay, options, ct);

        var stamp = await _ReadTimeJobScheduledAtAsync(id, ct);
        stamp.Should().BeOnOrAfter(before + _Delay - _Tolerance).And.BeOnOrBefore(after + _Delay + _Tolerance);
        repeat.Should().Be(id);
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(1);
    }

    /// <summary>A zero delay is a run-now enqueue: stamped by the store and taken by the immediate path.</summary>
    protected async Task VerifyZeroDelayScheduleFromAHostBehindTheStoreRunsImmediatelyAsync()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "delayed-zero",
            timeProvider: await fixture.CreateSkewedNodeClockAsync(-_Skew, ct),
            runBackgroundServices: true,
            cancellationToken: ct
        );

        var before = await fixture.ReadStoreUtcNowAsync(ct);
        var id = await host.Scheduler.ScheduleAfterAsync<CoordinatedJob>(TimeSpan.Zero, ct);
        var after = await fixture.ReadStoreUtcNowAsync(ct);

        var stamp = await _ReadTimeJobScheduledAtAsync(id, ct);
        stamp.Should().BeOnOrAfter(before - _Tolerance).And.BeOnOrBefore(after + _Tolerance);

        await _WaitForImmediateSuccessAsync(id, ct);
    }

    [Fact]
    public virtual async Task delay_that_overflows_the_store_instant_throws_and_writes_no_row()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("delayed-overflow", ct);

        var overflow = () => host.Scheduler.ScheduleAfterAsync<CoordinatedJob>(_OverflowingDelay, ct);

        await overflow.Should().ThrowAsync<ArgumentOutOfRangeException>();
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(0);
    }

    /// <summary>
    /// An overflowing delay inside a unit of work fails before its insert, so the caller's transaction stays usable and
    /// commits the rest of its work.
    /// </summary>
    [Fact]
    public virtual async Task coordinated_overflowing_delay_throws_and_leaves_the_caller_transaction_usable()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "delayed-overflow-coordinated",
            configureServices: fixture.ConfigureUnitOfWork,
            cancellationToken: ct
        );
        var survivor = Guid.Empty;

        await fixture.RunCoordinatedTransactionAsync(
            host.Services,
            async (_, unitOfWork, _, _, innerCt) =>
            {
                var overflow = () => unitOfWork.Jobs.ScheduleAfterAsync<CoordinatedJob>(_OverflowingDelay, innerCt);
                await overflow.Should().ThrowAsync<ArgumentOutOfRangeException>();
                survivor = await unitOfWork.Jobs.ScheduleAfterAsync<CoordinatedJob>(_Delay, innerCt);
            },
            ct
        );

        (await fixture.CountTimeJobsAsync(ct)).Should().Be(1);
        (await _ReadTimeJobScheduledAtAsync(survivor, ct)).Should().BeAfter(await fixture.ReadStoreUtcNowAsync(ct));
    }

    /// <summary>
    /// A dashboard "Run now" whose immediate acquire loses, for example to a saturated cluster limit, leaves an idle
    /// occurrence for the fallback sweep to claim once a slot frees. Stamped from a host two minutes ahead, the sweep
    /// would skip it until the database caught up; stamped by the store, it is claimable as soon as it is overdue.
    /// </summary>
    protected async Task VerifyRunNowCronOccurrenceFromAHostAheadOfTheStoreIsStampedByTheStoreAndClaimedWithoutWaitingAsync()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "run-now-cron-ahead",
            timeProvider: await fixture.CreateSkewedNodeClockAsync(_Skew, ct),
            cancellationToken: ct
        );
        var persistence = host.Persistence;
        var cronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(
            cronId,
            "run-now-cron",
            "0 0 * * * *",
            NodeDeathPolicy.Retry,
            ct,
            reconciledThroughOffsetSeconds: -3600,
            nextDueOffsetSeconds: 3600
        );
        var occurrence = new CronJobOccurrenceEntity { Id = Guid.NewGuid(), CronJobId = cronId };

        var before = await fixture.ReadStoreUtcNowAsync(ct);
        var returned = await persistence.InsertRunNowCronJobOccurrenceAsync(occurrence, ct);
        var after = await fixture.ReadStoreUtcNowAsync(ct);

        var stamp = await _ReadScheduledAtAsync(fixture.QualifiedCronJobOccurrencesTable, occurrence.Id, ct);
        stamp.Should().BeOnOrAfter(before - _Tolerance).And.BeOnOrBefore(after + _Tolerance);
        returned.Should().BeCloseTo(stamp, TimeSpan.FromMilliseconds(1));
        occurrence.ScheduledAt.Should().BeCloseTo(stamp, TimeSpan.FromMilliseconds(1));

        // The fallback sweep claims occurrences more than one second overdue on the database clock, so a store
        // stamp is claimed within seconds while a node stamp two minutes ahead outlasts the whole bound.
        await Eventually.UntilAsync(
            async token =>
                (await persistence.QueueTimedOutCronJobOccurrencesAsync(token).ToArrayAsync(token)).Any(x =>
                    x.Id == occurrence.Id
                ),
            _ImmediateDispatchBound,
            TimeSpan.FromMilliseconds(100),
            cancellationToken: ct,
            conditionExpression: "the occurrence is due on the store clock as soon as it is written"
        );
    }

    private static TimeJobEntity _RunNowJob() =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            Description = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            Request = [],
        };

    private async Task _WaitForImmediateSuccessAsync(
        Guid id,
        CancellationToken cancellationToken,
        string name = "the run-now job"
    )
    {
        // The lease holder tells a job nobody claimed, or that was handed back, from one that is claimed but not started.
        async Task<(JobStatus Status, string? LeaseHolder)> readJobAsync(CancellationToken token)
        {
            var (current, leaseHolder) = await fixture.ReadTimeJobAsync(id, token);

            return ((JobStatus)current, leaseHolder);
        }

        var (status, _) = await Eventually.UntilAsync(
            readJobAsync,
            static current => current.Status == JobStatus.Succeeded,
            _ImmediateDispatchBound,
            TimeSpan.FromMilliseconds(50),
            cancellationToken: cancellationToken,
            conditionExpression: $"{name} ({id}) is taken by the immediate path"
        );

        status.Should().Be(JobStatus.Succeeded, "a run-now job is taken by the immediate path");
    }

    private Task<DateTimeOffset> _ReadTimeJobScheduledAtAsync(Guid id, CancellationToken cancellationToken) =>
        _ReadScheduledAtAsync(fixture.QualifiedTimeJobsTable, id, cancellationToken);

    private Task<DateTimeOffset> _ReadScheduledAtAsync(string table, Guid id, CancellationToken cancellationToken) =>
        fixture.QuerySingleRowAsync(
            $"SELECT \"ScheduledAt\" FROM {table} WHERE \"Id\" = @id;",
            static (reader, _) => Task.FromResult(_AsUtc(reader.GetValue(0))),
            $"Row {id} not found in {table}.",
            cancellationToken,
            ("@id", id)
        );

    /// <summary>The clock an transaction reads as its own, as resolved inside the supplied transaction.</summary>
    private async Task<DateTimeOffset> _ReadEnlistedClockAsync(
        DbConnection connection,
        DbTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {fixture.TransactionClockSql}";

        return _AsUtc(await command.ExecuteScalarAsync(cancellationToken));
    }

    private static DateTimeOffset _AsUtc(object? value) =>
        value switch
        {
            DateTime instant => new DateTimeOffset(DateTime.SpecifyKind(instant, DateTimeKind.Utc), TimeSpan.Zero),
            DateTimeOffset instant => instant,
            // SQLite stores instants as text.
            string instant => DateTimeOffset.Parse(
                instant,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal
            ),
            _ => throw new InvalidOperationException("The store did not return an instant."),
        };
}

/// <summary>
/// The facts that need idempotent writes or a view of the store's statements, which only server backends give.
/// </summary>
public abstract class JobsServerStoreClockEnqueueConformanceTests<TFixture>(TFixture fixture)
    : JobsStoreClockEnqueueConformanceTests<TFixture>(fixture)
    where TFixture : class, IJobsCoordinationFixture
{
    [Fact]
    public virtual Task absolute_only_enqueue_reads_no_store_clock() =>
        VerifyAbsoluteOnlyEnqueueReadsNoStoreClockAsync();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual Task coordinated_idempotent_enqueue_is_stamped_at_the_write_and_a_repeat_writes_nothing(
        bool delayed
    ) => VerifyCoordinatedIdempotentEnqueueIsStampedAtTheWriteAndARepeatWritesNothingAsync(delayed);

    [Fact]
    public virtual Task idempotent_delayed_schedule_is_due_at_the_store_instant_plus_the_delay() =>
        VerifyIdempotentDelayedScheduleIsDueAtTheStoreInstantPlusTheDelayAsync();

    [Fact]
    public virtual Task coordinated_run_now_enqueue_is_stamped_at_the_write_and_runs_immediately_after_a_slow_commit() =>
        VerifyCoordinatedRunNowEnqueueIsStampedAtTheWriteAndRunsImmediatelyAfterASlowCommitAsync();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual Task delayed_schedule_from_a_skewed_host_is_due_at_the_store_instant_plus_the_delay(bool ahead) =>
        VerifyDelayedScheduleFromASkewedHostIsDueAtTheStoreInstantPlusTheDelayAsync(ahead);

    [Fact]
    public virtual Task idempotent_run_now_enqueue_is_stamped_by_the_store_and_a_repeat_writes_nothing() =>
        VerifyIdempotentRunNowEnqueueIsStampedByTheStoreAndARepeatWritesNothingAsync();

    [Fact]
    public virtual Task run_now_batch_roots_share_one_store_instant_and_an_absolute_root_is_kept() =>
        VerifyRunNowBatchRootsShareOneStoreInstantAndAnAbsoluteRootIsKeptAsync();

    [Fact]
    public virtual Task run_now_cron_occurrence_from_a_host_ahead_of_the_store_is_stamped_by_the_store_and_claimed_without_waiting() =>
        VerifyRunNowCronOccurrenceFromAHostAheadOfTheStoreIsStampedByTheStoreAndClaimedWithoutWaitingAsync();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual Task run_now_enqueue_from_a_skewed_host_is_stamped_by_the_store_and_runs_immediately(bool ahead) =>
        VerifyRunNowEnqueueFromASkewedHostIsStampedByTheStoreAndRunsImmediatelyAsync(ahead);

    [Fact]
    public virtual Task run_now_jobs_waiting_for_one_claim_all_run_immediately_and_a_later_job_waits() =>
        VerifyRunNowJobsWaitingForOneClaimAllRunImmediatelyAndALaterJobWaitsAsync();

    [Fact]
    public virtual Task zero_delay_schedule_from_a_host_behind_the_store_runs_immediately() =>
        VerifyZeroDelayScheduleFromAHostBehindTheStoreRunsImmediatelyAsync();
}
