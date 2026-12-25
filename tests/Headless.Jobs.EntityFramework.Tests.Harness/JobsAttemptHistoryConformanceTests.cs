// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data.Common;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Attempt history on a relational store: an attempt opens per handler invocation, every write that moves a run out of
/// InProgress closes it atomically with its outcome (inserting it closed when the open was lost), only the write that
/// wins a run closes its attempt, and deleting a run, a chain, or a cron definition deletes the attempts with it.
/// </summary>
public abstract class JobsAttemptHistoryConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private const string _Function = "attempts-job";
    private const string _Fingerprint = "v1:0123456789abcdef";
    private static readonly DateTimeOffset _StartedAt = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset _EndedAt = new(2026, 11, 5, 12, 0, 5, TimeSpan.Zero);

    [Fact]
    public virtual Task retry_writes_and_the_success_write_close_three_attempts_in_order() =>
        _RunAsync("attempts-retries", async (store, owner, ct) =>
        {
            var job = Guid.NewGuid();
            await _SeedRunningTimeJobAsync(job, owner, lapsed: false, NodeDeathPolicy.Retry, ct);

            for (var retry = 1; retry <= 2; retry++)
            {
                await _OpenTimeAttemptAsync(store, job, owner, cancellationToken: ct);
                var retryWrite = _State(job, owner)
                    .SetProperty(x => x.RetryCount, retry)
                    .SetProperty(x => x.FailureFingerprint, _Fingerprint)
                    .SetProperty(x => x.AttemptEnd, _End(JobAttemptOutcome.Failed, $"boom {retry}", _Fingerprint));
                (await store.UpdateTimeJobAsync(retryWrite, ct)).Should().Be(1);
            }

            await _OpenTimeAttemptAsync(store, job, owner, cancellationToken: ct);
            var success = _State(job, owner)
                .SetProperty(x => x.Status, JobStatus.Succeeded)
                .SetProperty(x => x.AttemptEnd, _End(JobAttemptOutcome.Succeeded));
            (await store.UpdateTimeJobAsync(success, ct)).Should().Be(1);

            var attempts = await store.GetTimeJobAttemptsAsync(job, ct);
            attempts.Select(x => x.Number).Should().Equal(1, 2, 3);
            attempts
                .Select(x => x.Outcome)
                .Should()
                .Equal(JobAttemptOutcome.Failed, JobAttemptOutcome.Failed, JobAttemptOutcome.Succeeded);
            attempts
                .Should()
                .AllSatisfy(attempt =>
                {
                    attempt.RunId.Should().Be(job);
                    attempt.OwnerId.Should().Be(owner);
                    attempt.StartedAt.Should().Be(_StartedAt);
                    attempt.EndedAt.Should().Be(_EndedAt);
                });
            attempts[0].ExceptionMessage.Should().Be("boom 1");
            attempts[1].ExceptionMessage.Should().Be("boom 2");
            attempts[0].FailureFingerprint.Should().Be(_Fingerprint);
            attempts[2].ExceptionMessage.Should().BeNull();
            attempts[2].FailureFingerprint.Should().BeNull();
        });

    [Fact]
    public virtual Task store_failing_a_run_of_a_dead_node_leaves_no_open_attempt() =>
        _RunAsync("attempts-dead-failed", async (store, _, ct) =>
        {
            const string dead = "attempts-dead@1";
            var job = Guid.NewGuid();
            await _SeedRunningTimeJobAsync(job, dead, lapsed: true, NodeDeathPolicy.MarkFailed, ct);
            var occurrence = await _SeedRunningOccurrenceAsync(dead, NodeDeathPolicy.MarkFailed, lapsed: true, ct);
            await _OpenTimeAttemptAsync(store, job, dead, cancellationToken: ct);
            await _OpenOccurrenceAttemptAsync(store, occurrence, dead, ct);

            (await store.ReleaseDeadNodeTimeJobResourcesAsync(dead, ct)).Total.Should().Be(1);
            (await store.ReleaseDeadNodeOccurrenceResourcesAsync(dead, ct)).Total.Should().Be(1);

            var attempt = await _OnlyClosedAttemptAsync(store, job, ct);
            attempt.StartedAt.Should().Be(_StartedAt);
            attempt.OwnerId.Should().Be(dead);
            attempt.Outcome.Should().Be(JobAttemptOutcome.Failed);
            attempt.FailureFingerprint.Should().Be(JobFailureFingerprints.NodeNotAlive);
            attempt.ExceptionMessage.Should().Be("Node is not alive!");

            var occurrenceAttempt = (await store.GetCronJobOccurrenceAttemptsAsync(occurrence, ct))
                .Should()
                .ContainSingle()
                .Subject;
            occurrenceAttempt.EndedAt.Should().NotBeNull();
            occurrenceAttempt.Outcome.Should().Be(JobAttemptOutcome.Failed);
            occurrenceAttempt.FailureFingerprint.Should().Be(JobFailureFingerprints.NodeNotAlive);
        });

    [Fact]
    public virtual Task node_death_reclaim_to_idle_closes_the_attempt_as_lost_and_the_next_claim_opens_another() =>
        _RunAsync("attempts-dead-idle", async (store, owner, ct) =>
        {
            const string dead = "attempts-dead-idle@1";
            var job = Guid.NewGuid();
            await _SeedRunningTimeJobAsync(job, dead, lapsed: true, NodeDeathPolicy.Retry, ct);
            await _OpenTimeAttemptAsync(store, job, dead, cancellationToken: ct);

            (await store.ReleaseDeadNodeTimeJobResourcesAsync(dead, ct)).Total.Should().Be(1);
            var reclaimed = (await store.AcquireImmediateTimeJobsAsync([job], ct)).Should().ContainSingle().Subject;
            await _OpenTimeAttemptAsync(store, job, owner, reclaimed.Lease.Generation, ct);

            var attempts = await store.GetTimeJobAttemptsAsync(job, ct);
            attempts.Select(x => x.Number).Should().Equal(1, 2);
            attempts[0].Outcome.Should().Be(JobAttemptOutcome.Lost);
            attempts[0].OwnerId.Should().Be(dead);
            attempts[0].EndedAt.Should().NotBeNull();
            attempts[1].OwnerId.Should().Be(owner);
            attempts[1].Outcome.Should().BeNull("the attempt of the new claim is still running");
            attempts[1].EndedAt.Should().BeNull();
        });

    [Fact]
    public virtual Task skip_reclaim_stalled_lease_and_shutdown_release_each_close_the_attempt_with_their_outcome() =>
        _RunAsync("attempts-outcomes", async (store, owner, ct) =>
        {
            const string dead = "attempts-skip@1";
            var skipped = Guid.NewGuid();
            var stalled = Guid.NewGuid();
            var released = Guid.NewGuid();
            await _SeedRunningTimeJobAsync(skipped, dead, lapsed: true, NodeDeathPolicy.Skip, ct);
            await _SeedRunningTimeJobAsync(stalled, owner, lapsed: true, NodeDeathPolicy.Retry, ct);
            await _SeedRunningTimeJobAsync(released, owner, lapsed: false, NodeDeathPolicy.Retry, ct);
            var stalledOccurrence = await _SeedRunningOccurrenceAsync(owner, NodeDeathPolicy.Retry, lapsed: true, ct);
            await _OpenTimeAttemptAsync(store, skipped, dead, cancellationToken: ct);
            await _OpenTimeAttemptAsync(store, stalled, owner, cancellationToken: ct);
            await _OpenTimeAttemptAsync(store, released, owner, cancellationToken: ct);
            await _OpenOccurrenceAttemptAsync(store, stalledOccurrence, owner, ct);

            (await store.ReleaseDeadNodeTimeJobResourcesAsync(dead, ct)).Total.Should().Be(1);
            (await store.ReclaimStalledTimeJobsAsync(ct)).Total.Should().Be(1);
            (await store.ReclaimStalledCronJobOccurrencesAsync(ct)).Total.Should().Be(1);
            (await store.SettleInterruptedTimeJobAsync(JobsLeaseTables.TimeJob(released, 1), "host stopped", null, ct))
                .Should()
                .Be(JobStatus.Idle);

            var skippedAttempt = await _OnlyClosedAttemptAsync(store, skipped, ct);
            skippedAttempt.Outcome.Should().Be(JobAttemptOutcome.Skipped);
            skippedAttempt.ExceptionMessage.Should().Be("Node is not alive!");
            var lost = await _OnlyClosedAttemptAsync(store, stalled, ct);
            lost.Outcome.Should().Be(JobAttemptOutcome.Lost);
            lost.ExceptionMessage.Should().Be("Lease lapsed while running!");
            var handedBack = await _OnlyClosedAttemptAsync(store, released, ct);
            handedBack.Outcome.Should().Be(JobAttemptOutcome.Released);
            handedBack.ExceptionMessage.Should().Be("host stopped");
            (await store.GetCronJobOccurrenceAttemptsAsync(stalledOccurrence, ct))
                .Should()
                .ContainSingle()
                .Which.Outcome.Should()
                .Be(JobAttemptOutcome.Lost);
        });

    [Fact]
    public virtual Task a_close_with_no_open_attempt_inserts_one_closed_attempt_with_what_it_knows() =>
        _RunAsync("attempts-lost-open", async (store, owner, ct) =>
        {
            const string dead = "attempts-lost-open@1";
            var completed = Guid.NewGuid();
            var swept = Guid.NewGuid();
            await _SeedRunningTimeJobAsync(completed, owner, lapsed: false, NodeDeathPolicy.Retry, ct);
            await _SeedRunningTimeJobAsync(swept, dead, lapsed: true, NodeDeathPolicy.MarkFailed, ct);

            var failure = _State(completed, owner)
                .SetProperty(x => x.Status, JobStatus.Failed)
                .SetProperty(x => x.AttemptEnd, _End(JobAttemptOutcome.Failed, "boom", _Fingerprint));
            (await store.UpdateTimeJobAsync(failure, ct)).Should().Be(1);
            (await store.ReleaseDeadNodeTimeJobResourcesAsync(dead, ct)).Total.Should().Be(1);

            var executorClosed = await _OnlyClosedAttemptAsync(store, completed, ct);
            executorClosed.Number.Should().Be(1);
            executorClosed.OwnerId.Should().Be(owner);
            executorClosed.StartedAt.Should().Be(_StartedAt);
            executorClosed.EndedAt.Should().Be(_EndedAt);
            executorClosed.Outcome.Should().Be(JobAttemptOutcome.Failed);
            executorClosed.ExceptionMessage.Should().Be("boom");
            executorClosed.FailureFingerprint.Should().Be(_Fingerprint);

            var storeClosed = await _OnlyClosedAttemptAsync(store, swept, ct);
            storeClosed.Number.Should().Be(1);
            storeClosed.OwnerId.Should().Be(dead);
            storeClosed.StartedAt.Should().BeNull("the store does not know when the lost attempt started");
            storeClosed.Outcome.Should().Be(JobAttemptOutcome.Failed);
            storeClosed.FailureFingerprint.Should().Be(JobFailureFingerprints.NodeNotAlive);
        });

    /// <summary>One sweep closes the attempts that are open and inserts only for the runs that never recorded one.</summary>
    [Fact]
    public virtual Task a_sweep_of_several_runs_ends_each_with_exactly_one_closed_attempt() =>
        _RunAsync("attempts-mixed", async (store, _, ct) =>
        {
            const string dead = "attempts-mixed@1";
            var opened = Guid.NewGuid();
            var neverOpened = Guid.NewGuid();
            await _SeedRunningTimeJobAsync(opened, dead, lapsed: true, NodeDeathPolicy.MarkFailed, ct);
            await _SeedRunningTimeJobAsync(neverOpened, dead, lapsed: true, NodeDeathPolicy.MarkFailed, ct);
            await _OpenTimeAttemptAsync(store, opened, dead, cancellationToken: ct);

            (await store.ReleaseDeadNodeTimeJobResourcesAsync(dead, ct)).Total.Should().Be(2);

            var closed = await _OnlyClosedAttemptAsync(store, opened, ct);
            closed.Number.Should().Be(1);
            closed.StartedAt.Should().Be(_StartedAt);
            closed.Outcome.Should().Be(JobAttemptOutcome.Failed);

            var inserted = await _OnlyClosedAttemptAsync(store, neverOpened, ct);
            inserted.Number.Should().Be(1);
            inserted.StartedAt.Should().BeNull("the store does not know when the lost attempt started");
            inserted.Outcome.Should().Be(JobAttemptOutcome.Failed);
        });

    /// <summary>The read that finds no open attempt already answers the sweep, so no update follows it.</summary>
    [Fact]
    public virtual async Task a_sweep_of_several_runs_with_no_open_attempt_updates_no_attempt()
    {
        var ct = AbortToken;
        const string dead = "attempts-none-open@1";
        Guid[] runs = [Guid.NewGuid(), Guid.NewGuid()];
        var statements = new AttemptStatements();
        await using var host = await fixture.StartHostAsync(
            "attempts-none-open",
            interceptor: statements,
            cancellationToken: ct
        );

        foreach (var run in runs)
        {
            await _SeedRunningTimeJobAsync(run, dead, lapsed: true, NodeDeathPolicy.MarkFailed, ct);
        }

        statements.Sql.Clear();
        (await host.Persistence.ReleaseDeadNodeTimeJobResourcesAsync(dead, ct)).Total.Should().Be(2);

        statements.Sql.Should().Contain(sql => sql.Contains("INSERT", StringComparison.Ordinal));
        statements.Sql.Should().NotContain(sql => sql.Contains("UPDATE", StringComparison.Ordinal));

        foreach (var run in runs)
        {
            var inserted = await _OnlyClosedAttemptAsync(host.Persistence, run, ct);
            inserted.Number.Should().Be(1);
            inserted.Outcome.Should().Be(JobAttemptOutcome.Failed);
        }
    }

    [Fact]
    public virtual Task a_graceful_release_of_a_run_that_never_started_inserts_no_attempt() =>
        _RunAsync("attempts-release", async (store, owner, ct) =>
        {
            var job = Guid.NewGuid();
            await _SeedRunningTimeJobAsync(job, owner, lapsed: false, NodeDeathPolicy.Retry, ct);

            (await store.ReleaseInProgressTimeJobAsync(JobsLeaseTables.TimeJob(job, 1), ct))
                .Should()
                .Be(JobStatus.Idle);
            (await store.OpenTimeJobAttemptAsync(JobsLeaseTables.TimeJob(job, 1), owner, _StartedAt, ct))
                .Should()
                .BeFalse("a run that left InProgress takes no new attempt");

            (await store.GetTimeJobAttemptsAsync(job, ct)).Should().BeEmpty();
        });

    [Fact]
    public virtual async Task deleting_a_chain_deletes_every_members_attempts()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("attempts-chain-delete", ct);
        var root = Guid.NewGuid();
        var child = Guid.NewGuid();
        var unrelated = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(root, _Function, (int)JobStatus.Failed, null, ct);
        await fixture.SeedTimeJobAsync(child, _Function, (int)JobStatus.Idle, null, ct);
        await fixture.SeedTimeJobAsync(unrelated, _Function, (int)JobStatus.Failed, null, ct);
        await _SetParentAsync(child, root, ct);
        await _AddClosedAttemptsAsync(host.Services, ct, root, child, unrelated);

        (await host.Persistence.RemoveTimeJobsAsync([root], ct)).Should().Be(2);

        (await _CountTimeJobAttemptsAsync(host.Services, ct))
            .Should()
            .Be(1, "only the unrelated run keeps its attempt");
        (await host.Persistence.GetTimeJobAttemptsAsync(unrelated, ct)).Should().ContainSingle();
    }

    [Fact]
    public virtual Task deleting_a_cron_job_deletes_its_occurrences_attempts() =>
        _RunAsync("attempts-cron-delete", async (store, owner, ct) =>
        {
            var occurrence = await _SeedRunningOccurrenceAsync(owner, NodeDeathPolicy.Retry, lapsed: false, ct);
            await _OpenOccurrenceAttemptAsync(store, occurrence, owner, ct);
            var cronJobId = (await store.GetAllCronJobOccurrencesAsync(x => x.Id == occurrence, ct)).Single().CronJobId;

            (await store.RemoveCronJobsAsync([cronJobId], ct)).Should().Be(1);

            (await store.GetCronJobOccurrenceAttemptsAsync(occurrence, ct)).Should().BeEmpty();
        });

    [Fact]
    public virtual Task an_attempt_closes_once_when_two_writers_race_to_end_a_run() =>
        _RunAsync("attempts-race", async (store, owner, ct) =>
        {
            // Repeated so both orders of the race are exercised; each round asserts whichever order happened.
            for (var round = 0; round < 10; round++)
            {
                var job = Guid.NewGuid();
                await _SeedRunningTimeJobAsync(job, owner, lapsed: true, NodeDeathPolicy.MarkFailed, ct);
                await _OpenTimeAttemptAsync(store, job, owner, cancellationToken: ct);
                var success = _State(job, owner)
                    .SetProperty(x => x.Status, JobStatus.Succeeded)
                    .SetProperty(x => x.AttemptEnd, _End(JobAttemptOutcome.Succeeded));

                var executor = Task.Run(() => store.UpdateTimeJobAsync(success, ct), ct);
                var sweep = Task.Run(() => store.ReclaimStalledTimeJobsAsync(ct), ct);
                var secondSweep = Task.Run(() => store.ReclaimStalledTimeJobsAsync(ct), ct);
                var executorWrote = await executor;
                var sweepsWrote = (await sweep).Total + (await secondSweep).Total;

                (executorWrote + sweepsWrote).Should().Be(1, "exactly one writer ends the run");
                var attempt = await _OnlyClosedAttemptAsync(store, job, ct);
                attempt
                    .Outcome.Should()
                    .Be(executorWrote == 1 ? JobAttemptOutcome.Succeeded : JobAttemptOutcome.Failed);
            }
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public virtual Task retry_reclaim_charges_only_an_attempt_in_flight_when_the_run_lapses_during_an_in_process_retry_wait(
        bool deadNode,
        bool nextAttemptStarted
    ) => _RunAsync("attempts-retry-wait", async (store, owner, ct) =>
        {
            var job = Guid.NewGuid();
            await _SeedRunningTimeJobAsync(job, owner, lapsed: false, NodeDeathPolicy.Retry, ct);
            var occurrence = await _SeedRunningOccurrenceAsync(owner, NodeDeathPolicy.Retry, lapsed: false, ct);
            await _OpenTimeAttemptAsync(store, job, owner, cancellationToken: ct);
            await _OpenOccurrenceAttemptAsync(store, occurrence, owner, ct);

            // The executor's in-process retry write charges the failed attempt and closes it; the run stays
            // InProgress through the wait.
            var retryWrite = (Guid id) =>
                _State(id, owner)
                    .SetProperty(x => x.RetryCount, 1)
                    .SetProperty(x => x.AttemptEnd, _End(JobAttemptOutcome.Failed, "transient"));
            (await store.UpdateTimeJobAsync(retryWrite(job), ct)).Should().Be(1);
            (await store.UpdateCronJobOccurrenceAsync(retryWrite(occurrence), ct)).Should().Be(1);

            if (nextAttemptStarted)
            {
                await _OpenTimeAttemptAsync(store, job, owner, cancellationToken: ct);
                await _OpenOccurrenceAttemptAsync(store, occurrence, owner, ct);
            }

            await _ExpireLeasesAsync(owner, ct);
            if (deadNode)
            {
                (await store.ReleaseDeadNodeTimeJobResourcesAsync(owner, ct)).Total.Should().Be(1);
                (await store.ReleaseDeadNodeOccurrenceResourcesAsync(owner, ct)).Total.Should().Be(1);
            }
            else
            {
                (await store.ReclaimStalledTimeJobsAsync(ct)).Total.Should().Be(1);
                (await store.ReclaimStalledCronJobOccurrencesAsync(ct)).Total.Should().Be(1);
            }

            var storedJob = (await store.GetTimeJobByIdAsync(job, ct))!;
            storedJob.Status.Should().Be(JobStatus.Idle);
            var storedOccurrence = (await store.GetAllCronJobOccurrencesAsync(predicate: null, ct)).Single(x =>
                x.Id == occurrence
            );
            storedOccurrence.Status.Should().Be(JobStatus.Idle);

            var jobOutcomes = (await store.GetTimeJobAttemptsAsync(job, ct)).Select(x => x.Outcome);
            var occurrenceOutcomes = (await store.GetCronJobOccurrenceAttemptsAsync(occurrence, ct)).Select(x =>
                x.Outcome
            );
            var expectedRetries = nextAttemptStarted ? 2 : 1;
            JobAttemptOutcome?[] expectedOutcomes = nextAttemptStarted
                ? [JobAttemptOutcome.Failed, JobAttemptOutcome.Lost]
                : [JobAttemptOutcome.Failed];
            storedJob.RetryCount.Should().Be(expectedRetries);
            storedOccurrence.RetryCount.Should().Be(expectedRetries);
            jobOutcomes.Should().Equal(expectedOutcomes);
            occurrenceOutcomes.Should().Equal(expectedOutcomes);
        });

    #region Helpers

    private async Task _RunAsync(
        string nodeId,
        Func<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>, string, CancellationToken, Task> scenario
    )
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(nodeId, ct);
        await scenario(host.Persistence, host.OwnerTag, ct);
    }

    private async Task _ExpireLeasesAsync(string ownerId, CancellationToken cancellationToken)
    {
        var past = FixedInstants.LongPast;
        string[] tables = [fixture.QualifiedTimeJobsTable, fixture.QualifiedCronJobOccurrencesTable];
        foreach (var table in tables)
        {
            await fixture.ExecuteSqlAsync(
                $"UPDATE {table} SET \"LeaseExpiresAt\" = @past WHERE \"LeaseHolder\" = @owner;",
                cancellationToken,
                ("@past", past),
                ("@owner", ownerId)
            );
        }
    }

    private static async Task _AddClosedAttemptsAsync(
        IServiceProvider services,
        CancellationToken cancellationToken,
        params Guid[] runIds
    )
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<JobsDbContext>();
        foreach (var runId in runIds)
        {
            db.Set<TimeJobAttemptEntity>()
                .Add(
                    new TimeJobAttemptEntity
                    {
                        RunId = runId,
                        Number = 1,
                        OwnerId = "attempts-seed@1",
                        StartedAt = _StartedAt,
                        EndedAt = _EndedAt,
                        Outcome = JobAttemptOutcome.Failed,
                    }
                );
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private static async Task<int> _CountTimeJobAttemptsAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        await using var scope = services.CreateAsyncScope();
        return await scope
            .ServiceProvider.GetRequiredService<JobsDbContext>()
            .Set<TimeJobAttemptEntity>()
            .CountAsync(cancellationToken);
    }

    private Task _SetParentAsync(Guid child, Guid parent, CancellationToken cancellationToken) =>
        fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"ParentId\" = @parent WHERE \"Id\" = @child;",
            cancellationToken,
            ("@parent", parent),
            ("@child", child)
        );

    private static async Task _OpenTimeAttemptAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Guid id,
        string owner,
        long generation = 1,
        CancellationToken cancellationToken = default
    ) =>
        (
            await store.OpenTimeJobAttemptAsync(
                JobsLeaseTables.TimeJob(id, generation),
                owner,
                _StartedAt,
                cancellationToken
            )
        )
            .Should()
            .BeTrue();

    private static async Task _OpenOccurrenceAttemptAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Guid id,
        string owner,
        CancellationToken cancellationToken
    ) =>
        (
            await store.OpenCronJobOccurrenceAttemptAsync(
                JobsLeaseTables.CronOccurrence(id, 1),
                owner,
                _StartedAt,
                cancellationToken
            )
        )
            .Should()
            .BeTrue();

    private static async Task<TimeJobAttemptEntity> _OnlyClosedAttemptAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        var attempt = (await store.GetTimeJobAttemptsAsync(id, cancellationToken)).Should().ContainSingle().Subject;
        attempt.EndedAt.Should().NotBeNull("the write that left InProgress closed the attempt");
        return attempt;
    }

    // Wide margins, so database-clock drift between seed and sweep cannot flip a row between lapsed and live.
    private static DateTimeOffset _LeaseExpiry(bool lapsed) =>
        lapsed ? FixedInstants.LongPast : FixedInstants.FarFuture;

    private Task _SeedRunningTimeJobAsync(
        Guid id,
        string owner,
        bool lapsed,
        NodeDeathPolicy policy,
        CancellationToken cancellationToken
    ) =>
        fixture.SeedTimeJobAsync(
            id,
            _Function,
            (int)JobStatus.InProgress,
            owner,
            cancellationToken,
            policy,
            _LeaseExpiry(lapsed)
        );

    private async Task<Guid> _SeedRunningOccurrenceAsync(
        string owner,
        NodeDeathPolicy policy,
        bool lapsed,
        CancellationToken cancellationToken
    )
    {
        var cronId = Guid.NewGuid();
        var occurrence = Guid.NewGuid();
        await fixture.SeedCronJobAsync(cronId, _Function, "* * * * *", policy, cancellationToken);
        await fixture.SeedCronOccurrenceAsync(
            occurrence,
            cronId,
            (int)JobStatus.InProgress,
            owner,
            policy,
            _LeaseExpiry(lapsed),
            FixedInstants.LongPast,
            cancellationToken
        );

        return occurrence;
    }

    private static JobAttemptEnd _End(
        JobAttemptOutcome outcome,
        string? exceptionMessage = null,
        string? failureFingerprint = null
    ) =>
        new()
        {
            Outcome = outcome,
            StartedAt = _StartedAt,
            EndedAt = _EndedAt,
            ExceptionMessage = exceptionMessage,
            FailureFingerprint = failureFingerprint,
        };

    private static JobExecutionState _State(Guid id, string owner) =>
        new()
        {
            FunctionName = _Function,
            JobId = id,
            ClaimOwner = owner,
            ClaimGeneration = 1,
        };

    #endregion

    /// <summary>Records every statement the Jobs context sends to the time-job attempts table.</summary>
    private sealed class AttemptStatements : DbCommandInterceptor
    {
        public ConcurrentQueue<string> Sql { get; } = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            _Record(command);

            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            _Record(command);

            return ValueTask.FromResult(result);
        }

        private void _Record(DbCommand command)
        {
            // The table's name on SQL Server, then on PostgreSQL.
            if (
                command.CommandText.Contains("TimeJobAttempts", StringComparison.Ordinal)
                || command.CommandText.Contains("time_job_attempts", StringComparison.Ordinal)
            )
            {
                Sql.Enqueue(command.CommandText);
            }
        }
    }
}
