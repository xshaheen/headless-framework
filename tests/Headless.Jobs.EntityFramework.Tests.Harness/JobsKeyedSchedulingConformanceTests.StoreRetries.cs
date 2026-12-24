// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Tests;

public abstract partial class JobsKeyedSchedulingConformanceTests<TFixture>
{
    // A transient fault after a store write already ran inside its transaction must replay the whole transaction on a
    // fresh context: had the first attempt's write survived, the replay's fenced update would match nothing.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task store_transaction_replays_whole_after_a_transient_fault(bool cron)
    {
        var fault = new FirstUpdateFailureInterceptor();
        await using var host = await _CreateRetryHostAsync(fault);
        var (job, definition) = await _SeedStoreRetryRowsAsync(host);
        var store = _RetryStore(host);
        fault.Armed = true;

        if (cron)
        {
            var paused = await store.PauseCronJobAsync(definition.Id, FixedInstants.LongPast, AbortToken);
            paused.Should().NotBeNull();
            paused!.IsPaused.Should().BeTrue();
            paused.ScheduleRevision.Should().Be(definition.ScheduleRevision + 1);
        }
        else
        {
            (await store.RequestTimeJobCancellationAsync(job.Id, AbortToken)).Should().BeTrue();
            (await store.GetTimeJobByIdAsync(job.Id, AbortToken))!.Status.Should().Be(JobStatus.Cancelled);
        }

        fault.Contexts.Should().HaveCount(2);
    }

    // A fault raised once the commit started is surfaced, never replayed: the commit may already be durable.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task store_transaction_commit_fault_is_not_replayed(bool afterCommit)
    {
        var fault = new KeyedCommitFailureInterceptor(afterCommit);
        await using var host = await _CreateRetryHostAsync(fault);
        var (job, _) = await _SeedStoreRetryRowsAsync(host);
        var store = _RetryStore(host);
        fault.Armed = true;

        var cancel = () => store.RequestTimeJobCancellationAsync(job.Id, AbortToken);

        await cancel.Should().ThrowAsync<KeyedTransientFailureException>();
        fault.Attempts.Should().Be(1);
        fault.Armed = false;
        (await store.GetTimeJobByIdAsync(job.Id, AbortToken))!
            .Status.Should()
            .Be(afterCommit ? JobStatus.Cancelled : JobStatus.Idle);
    }

    private static async Task<(RetryTimeJob Job, CronJobEntity Definition)> _SeedStoreRetryRowsAsync(
        StartedJobsHost host
    )
    {
        var job = _RetryCandidate();
        var definition = _OrdinaryRetryDefinition();
        await _SeedRetryRowsAsync(host, job, definition);
        return (job, definition);
    }

    private sealed class FirstUpdateFailureInterceptor : DbCommandInterceptor
    {
        public bool Armed { get; set; }

        public HashSet<DbContextId> Contexts { get; } = [];

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                Armed
                && command.CommandText.StartsWith("UPDATE", StringComparison.Ordinal)
                && Contexts.Add(eventData.Context!.ContextId)
                && Contexts.Count == 1
            )
            {
                // Fail only the first attempt, after its UPDATE already ran inside the transaction.
                throw new KeyedTransientFailureException();
            }

            return ValueTask.FromResult(result);
        }
    }
}
