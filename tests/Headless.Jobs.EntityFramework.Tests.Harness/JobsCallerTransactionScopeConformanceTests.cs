// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Transactions;
using AwesomeAssertions.Execution;
using Headless.Jobs;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// A Jobs call given no unit of work commits on its own, also inside a caller's <see cref="TransactionScope" />: a scope
/// that rolls back undoes nothing the call wrote, and an open one never makes the call fail. Each scenario reaches the
/// store through a different path, because every path opens its own connection.
/// </summary>
public abstract class JobsCallerTransactionScopeConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private const string _Function = "caller-scope-job";
    private const string _ClaimOwner = "caller-scope@1";

    [Fact]
    public virtual async Task a_due_job_enqueued_in_a_scope_that_rolls_back_runs()
    {
        await using var host = await fixture.StartHostAsync(
            "caller-scope",
            runBackgroundServices: true,
            cancellationToken: AbortToken
        );
        Guid id;

        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            id = await host.Scheduler.EnqueueAsync<CoordinatedJob>(AbortToken);
        }

        var stored = await JobsScenarioReads.WaitForTerminalAsync(
            host.Persistence,
            id,
            TimeSpan.FromSeconds(60),
            AbortToken
        );
        stored.Status.Should().BeOneOf(JobsScenarioReads.Success);
    }

    [Fact]
    public virtual async Task a_schedule_and_a_cancel_in_a_scope_that_rolls_back_are_kept()
    {
        await using var host = await fixture.StartHostAsync(
            "caller-scope",
            start: false,
            cancellationToken: AbortToken
        );
        Guid pending;
        Guid cancelled;

        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            pending = await host.Scheduler.ScheduleAsync<CoordinatedJob>(FixedInstants.FarFuture, AbortToken);
            cancelled = await host.Scheduler.ScheduleAsync<CoordinatedJob>(FixedInstants.FarFuture, AbortToken);
            (await host.Scheduler.CancelAsync(cancelled, AbortToken)).Should().BeTrue();
        }

        (await host.Persistence.GetTimeJobByIdAsync(pending, AbortToken))!.Status.Should().Be(JobStatus.Idle);
        (await host.Persistence.GetTimeJobByIdAsync(cancelled, AbortToken))!.Status.Should().Be(JobStatus.Cancelled);
    }

    [Fact]
    public virtual async Task a_recurring_job_created_and_paused_in_a_scope_that_rolls_back_is_kept()
    {
        await using var host = await fixture.StartHostAsync(
            "caller-scope",
            start: false,
            cancellationToken: AbortToken
        );
        Guid id;

        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            id = await host.Scheduler.ScheduleRecurringAsync<CoordinatedJob>("0 0 0 1 1 *", AbortToken);
            (await host.Scheduler.PauseCronAsync(id, AbortToken)).Should().BeTrue();
        }

        (await host.Persistence.GetCronJobByIdAsync(id, AbortToken))!.IsPaused.Should().BeTrue();
    }

    [Fact]
    public virtual async Task a_requeue_in_a_scope_that_rolls_back_is_kept()
    {
        await using var host = await fixture.StartHostAsync(
            "caller-scope",
            start: false,
            cancellationToken: AbortToken
        );
        var id = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(id, _Function, (int)JobStatus.Failed, ownerId: null, AbortToken);

        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            (await host.Scheduler.RequeueAsync(id, AbortToken)).Should().Be(JobRequeueOutcome.Requeued);
        }

        (await host.Persistence.GetTimeJobByIdAsync(id, AbortToken))!.Status.Should().Be(JobStatus.Idle);
    }

    [Fact]
    public virtual async Task a_running_jobs_reports_in_a_scope_that_rolls_back_are_kept()
    {
        await using var host = await fixture.StartHostAsync(
            "caller-scope",
            start: false,
            cancellationToken: AbortToken
        );
        var store = host.Persistence;
        var job = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(
            job,
            _Function,
            (int)JobStatus.InProgress,
            _ClaimOwner,
            AbortToken,
            lockedUntil: FixedInstants.FarFuture
        );
        var recurring = Guid.NewGuid();
        await fixture.SeedCronJobAsync(recurring, _Function, "* * * * *", NodeDeathPolicy.Retry, AbortToken);
        var occurrence = Guid.NewGuid();
        await fixture.SeedCronOccurrenceAsync(
            occurrence,
            recurring,
            (int)JobStatus.InProgress,
            _ClaimOwner,
            NodeDeathPolicy.Retry,
            FixedInstants.FarFuture,
            FixedInstants.LongPast,
            AbortToken
        );

        // The seeded rows carry generation 1. A handler reaches these calls through its JobContext.
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            (await store.UpdateTimeJobProgressAsync(JobsLeaseTables.TimeJob(job, 1), new(40), AbortToken))
                .Should()
                .BeTrue();
            (
                await store.UpdateCronJobOccurrenceProgressAsync(
                    JobsLeaseTables.CronOccurrence(occurrence, 1),
                    new(75),
                    AbortToken
                )
            )
                .Should()
                .BeTrue();
            (
                await store.SaveJobCheckpointAsync(
                    JobValueOwnerKind.TimeJob,
                    job,
                    claimGeneration: 1,
                    "cursor",
                    "v1",
                    "{\"next\":7}"u8.ToArray(),
                    maxKeysPerRow: 32,
                    AbortToken
                )
            )
                .Should()
                .BeTrue();
        }

        (await store.GetTimeJobByIdAsync(job, AbortToken))!.ProgressPercent.Should().Be(40);
        (await store.GetAllCronJobOccurrencesAsync(row => row.Id == occurrence, AbortToken))
            .Should()
            .ContainSingle()
            .Which.ProgressPercent.Should()
            .Be(75);
        (await store.GetJobCheckpointAsync(JobValueOwnerKind.TimeJob, job, "cursor", AbortToken)).Should().NotBeNull();
    }

    [Fact]
    public virtual async Task a_maintenance_call_never_joins_the_scope()
    {
        await using var host = await fixture.StartHostAsync(
            "caller-scope",
            start: false,
            cancellationToken: AbortToken
        );
        var store = host.Persistence;
        var finished = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = _Function,
            Status = JobStatus.Succeeded,
            ScheduledAt = FixedInstants.LongPast,
            ExecutedAt = FixedInstants.LongPast,
            CreatedAt = FixedInstants.LongPast,
            UpdatedAt = FixedInstants.LongPast,
        };
        await store.AddTimeJobsAsync([finished], AbortToken);
        var recurring = Guid.NewGuid();
        await fixture.SeedCronJobAsync(recurring, _Function, "* * * * *", NodeDeathPolicy.Retry, AbortToken);
        var seeded = await fixture.ReadCronSchedulePositionAsync(recurring, AbortToken);

        // Each call gets a scope of its own, and the assertion scope reports every call that joined, not only the first.
        using (new AssertionScope())
        {
            await _ShouldStayOutsideAsync(() =>
                store.PurgeFinishedJobsAsync(
                    new FinishedJobPurgeRequest
                    {
                        SucceededRetention = TimeSpan.FromHours(1),
                        MaxBatchSize = 10,
                        MaxBatches = 1,
                    },
                    AbortToken
                )
            );
            await _ShouldStayOutsideAsync(() =>
                store.DeferStaleFingerprintDefinitionAsync(
                    new CronFingerprintDeferRequest
                    {
                        CronJobId = recurring,
                        ExpectedScheduleRevision = 0,
                        ObservedReconciledThrough = seeded.ReconciledThrough,
                        InitialDelay = TimeSpan.FromMinutes(1),
                        MaximumDelay = TimeSpan.FromMinutes(5),
                    },
                    AbortToken
                )
            );
            await _ShouldStayOutsideAsync(() =>
                store.AdvanceCronScheduleAsync(
                    new CronScheduleAdvance
                    {
                        CronJobId = recurring,
                        ObservedReconciledThrough = seeded.ReconciledThrough,
                        ObservedNextDueAt = seeded.NextDueAt,
                        ExpectedScheduleRevision = 0,
                        ReconciledThrough = seeded.NextDueAt,
                        NextDueAt = seeded.NextDueAt.AddMinutes(1),
                    },
                    AbortToken
                )
            );
            await _ShouldStayOutsideAsync(() => store.PurgeExpiredWorkflowsAsync(10, AbortToken));
            await _ShouldStayOutsideAsync(() => store.SweepExpiredSignalKeysAsync(10, AbortToken));
            await _ShouldStayOutsideAsync(() => store.DeleteExpiredIdempotencyReservationsAsync(AbortToken));
        }

        (await store.GetTimeJobByIdAsync(finished.Id, AbortToken)).Should().BeNull();
        (await fixture.ReadCronSchedulePositionAsync(recurring, AbortToken))
            .ReconciledThrough.Should()
            .BeAfter(seeded.ReconciledThrough);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task a_claim_never_joins_the_scope(bool useNativeClaims)
    {
        await using var host = await fixture.StartHostAsync(
            "caller-scope",
            useNativeClaims: useNativeClaims,
            cancellationToken: AbortToken
        );
        var store = host.Persistence;
        // Two of them, because a portable claim writes each row in a step of its own.
        TimeJobEntity[] due = [await seedDueJobAsync(), await seedDueJobAsync()];
        var recurring = Guid.NewGuid();
        await fixture.SeedCronJobAsync(recurring, _Function, "* * * * *", NodeDeathPolicy.Retry, AbortToken);
        var occurrence = Guid.NewGuid();
        await fixture.SeedCronOccurrenceAsync(
            occurrence,
            recurring,
            (int)JobStatus.Idle,
            ownerId: null,
            NodeDeathPolicy.Retry,
            lockedUntil: null,
            FixedInstants.LongPast,
            AbortToken
        );
        TimeJobEntity overdue;
        List<Guid> claimed = [];

        using (new AssertionScope())
        {
            await _ShouldStayOutsideAsync(() => claimAsync(store.QueueTimeJobsAsync(due, AbortToken), x => x.Id));
            overdue = await seedDueJobAsync();
            await _ShouldStayOutsideAsync(() => claimAsync(store.QueueTimedOutTimeJobsAsync(AbortToken), x => x.Id));
            await _ShouldStayOutsideAsync(() =>
                claimAsync(store.QueueTimedOutCronJobOccurrencesAsync(AbortToken), x => x.Id)
            );
            await _ShouldStayOutsideAsync(() =>
                claimAsync(
                    store.QueueCronJobOccurrencesAsync(
                        (
                            FixedInstants.FarFuture,
                            [
                                new JobManagerDispatchContext(recurring)
                                {
                                    FunctionName = _Function,
                                    Expression = "* * * * *",
                                },
                            ]
                        ),
                        AbortToken
                    ),
                    x => x.CronJobId
                )
            );
            await _ShouldStayOutsideAsync(() =>
                claimAsync(store.ClaimExpiredWorkflowCompletionsAsync(10, AbortToken), x => x.Id)
            );
        }

        claimed.Should().Equal(due[0].Id, due[1].Id, overdue.Id, occurrence, recurring);

        async Task<TimeJobEntity> seedDueJobAsync()
        {
            var id = Guid.NewGuid();
            await fixture.SeedTimeJobAsync(
                id,
                _Function,
                (int)JobStatus.Idle,
                ownerId: null,
                AbortToken,
                scheduledAt: FixedInstants.LongPast
            );

            return (await store.GetTimeJobByIdAsync(id, AbortToken))!;
        }

        // A claim hands each row out between two of its steps, and the caller's scope must be the current one there.
        async Task<int> claimAsync<TRow>(IAsyncEnumerable<TRow> claims, Func<TRow, Guid> id)
        {
            var callers = Transaction.Current;

            await foreach (var row in claims.WithCancellation(AbortToken))
            {
                Transaction.Current.Should().BeSameAs(callers);
                claimed.Add(id(row));
            }

            return claimed.Count;
        }
    }

    // The caller's own connection joins the scope first, so a store connection that joined too would make the commit a
    // distributed one, which fails here on PostgreSQL and SQL Server. EF Core refuses an open scope on SQLite.
    private async Task _ShouldStayOutsideAsync<TResult>(Func<Task<TResult>> call)
    {
        var act = async () =>
        {
            using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
            await using var connection = fixture.CreateConnection();
            await connection.OpenAsync(AbortToken);
            await call();
            scope.Complete();
        };

        await act.Should().NotThrowAsync();
    }
}
