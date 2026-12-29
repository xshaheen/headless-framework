// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Jobs;

namespace Tests;

public abstract partial class JobsKeyedSchedulingConformanceTests<TFixture>
{
    // A transient fault after a store write already ran inside its transaction must replay the whole transaction on a
    // fresh connection: had the first attempt's write survived, the replay's fenced update would match nothing.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task store_transaction_replays_whole_after_a_transient_fault(bool cron)
    {
        var fault = new JobsTransientFaultAfterWrite();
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

        fault.Failures.Should().Be(1);
        fault.Attempts.Should().Be(2);
    }

    // A fault raised once the commit started is surfaced, never replayed: the commit may already be durable.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task store_transaction_commit_fault_is_not_replayed(bool afterCommit)
    {
        var fault = new JobsCommitFault(afterCommit);
        await using var host = await _CreateRetryHostAsync(fault);
        var (job, _) = await _SeedStoreRetryRowsAsync(host);
        var store = _RetryStore(host);
        await Fixture.ArmCommitFaultAsync(fault, AbortToken);

        var cancel = () => store.RequestTimeJobCancellationAsync(job.Id, AbortToken);

        await cancel.Should().ThrowAsync<DbException>();
        (await Fixture.DisarmCommitFaultAsync(fault, AbortToken)).Should().Be(1);
        (await store.GetTimeJobByIdAsync(job.Id, AbortToken))!
            .Status.Should()
            .Be(afterCommit ? JobStatus.Cancelled : JobStatus.Idle);
    }

    private static async Task<(TimeJobEntity Job, CronJobEntity Definition)> _SeedStoreRetryRowsAsync(
        StartedJobsHost host
    )
    {
        var job = _RetryCandidate();
        var definition = _OrdinaryRetryDefinition();
        await _SeedRetryRowsAsync(host, job, definition);
        return (job, definition);
    }
}
