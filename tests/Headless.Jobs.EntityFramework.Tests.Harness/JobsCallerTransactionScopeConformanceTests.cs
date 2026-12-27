// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Transactions;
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
}
