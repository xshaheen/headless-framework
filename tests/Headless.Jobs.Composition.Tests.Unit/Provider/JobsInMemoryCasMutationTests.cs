// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Provider;

/// <summary>
/// Workflow mutations in the in-memory store compare-and-swap through <c>_TryUpdateTimeJob</c>, so a concurrent
/// non-keyed claim or terminal write that lands between a read and a write is never overwritten.
/// </summary>
public sealed class JobsInMemoryCasMutationTests : TestBase
{
    private static readonly DateTimeOffset _Start = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task dispatch_grace_sweep_should_not_overwrite_a_member_claimed_between_read_and_write()
    {
        var clock = new HookedClock(_Start);
        var store = _CreateStore(clock);

        var rootId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        var completionId = Guid.NewGuid();
        var child = new TimeJobEntity
        {
            Id = childId,
            ParentId = rootId,
            WorkflowId = rootId,
            Function = "wf.child",
            Status = JobStatus.Idle,
            RunCondition = RunCondition.OnSuccess,
            ScheduledAt = null,
            CreatedAt = _Start,
            UpdatedAt = _Start,
        };
        var root = new TimeJobEntity
        {
            Id = rootId,
            WorkflowId = rootId,
            Function = "wf.root",
            Status = JobStatus.Idle,
            ScheduledAt = _Start,
            EligibleAt = _Start,
            CreatedAt = _Start,
            UpdatedAt = _Start,
            Children = [child],
        };
        var completion = new TimeJobEntity
        {
            Id = completionId,
            WorkflowId = rootId,
            Function = JobContract.WorkflowCompletionFunction,
            Status = JobStatus.Idle,
            ScheduledAt = _Start.AddHours(1),
            CreatedAt = _Start,
            UpdatedAt = _Start,
        };
        var instance = new JobWorkflowInstanceEntity
        {
            Id = rootId,
            RootFunction = root.Function,
            Status = JobWorkflowStatus.Running,
            CreatedAt = _Start,
        };

        await store.AddWorkflowAsync(instance, root, completion, [], deadlineDuration: null, seeder: null, AbortToken);

        // Move past dispatch grace, then claim the member on the clock read inside _NextChangeMarker() between the
        // sweep's read and its write.
        clock.Advance(TimeSpan.FromMinutes(10));
        TimeJobEntity[]? claimedDuringSweep = null;
        clock.ArmOnRead(2, () =>
        {
            var claimTask = store.AcquireImmediateTimeJobsAsync([rootId], AbortToken);
            claimTask.IsCompletedSuccessfully.Should().BeTrue();
            claimedDuringSweep = claimTask.Result;
        });

        var sweep = await store.SweepExpiredWorkflowDispatchGraceAsync(
            dispatchGrace: TimeSpan.FromMinutes(5),
            maxBatchSize: 10,
            AbortToken
        );

        claimedDuringSweep.Should().ContainSingle(job => job.Id == rootId);
        sweep.FailedCount.Should().Be(0);
        sweep.FailedMemberIds.Should().BeEmpty();
        sweep.AffectedWorkflowIds.Should().BeEmpty();

        var storedRoot = (await store.GetTimeJobByIdAsync(rootId, AbortToken))!;
        storedRoot.Status.Should().Be(JobStatus.InProgress);
        storedRoot.Lease.State.Should().Be(RowLeaseState.Active);

        var storedChild = (await store.GetTimeJobByIdAsync(childId, AbortToken))!;
        storedChild.Status.Should().Be(JobStatus.Idle, "children of a claimed member must stay waiting");
    }

    [Fact]
    public async Task incompatible_backoff_should_return_false_and_not_overwrite_a_run_settled_between_read_and_write()
    {
        var clock = new HookedClock(_Start);
        var store = _CreateStore(clock);

        var rootId = Guid.NewGuid();
        var completionId = Guid.NewGuid();
        var root = new TimeJobEntity
        {
            Id = rootId,
            WorkflowId = rootId,
            Function = "wf.root",
            Status = JobStatus.Idle,
            ScheduledAt = _Start,
            EligibleAt = _Start,
            CreatedAt = _Start,
            UpdatedAt = _Start,
        };
        var completion = new TimeJobEntity
        {
            Id = completionId,
            WorkflowId = rootId,
            Function = JobContract.WorkflowCompletionFunction,
            Status = JobStatus.Idle,
            ScheduledAt = _Start.AddHours(1),
            CreatedAt = _Start,
            UpdatedAt = _Start,
        };
        var instance = new JobWorkflowInstanceEntity
        {
            Id = rootId,
            RootFunction = root.Function,
            Status = JobWorkflowStatus.Running,
            CreatedAt = _Start,
        };

        await store.AddWorkflowAsync(instance, root, completion, [], deadlineDuration: null, seeder: null, AbortToken);
        var claimed = (await store.AcquireImmediateTimeJobsAsync([rootId], AbortToken))
            .Should()
            .ContainSingle()
            .Subject;

        var settled = new JobExecutionState
        {
            JobId = rootId,
            FunctionName = root.Function,
            ClaimOwner = claimed.Lease.Holder!,
            ClaimGeneration = claimed.Lease.Generation,
        }.SetProperty(x => x.Status, JobStatus.Succeeded);

        // Complete the claimed row on the clock read inside _NextChangeMarker() right before Backoff writes.
        clock.ArmOnRead(2, () =>
        {
            var finishTask = store.UpdateTimeJobAsync(settled, AbortToken);
            finishTask.IsCompletedSuccessfully.Should().BeTrue();
            finishTask.Result.Should().Be(1);
        });

        var backedOff = await store.BackoffIncompatibleWorkflowMemberAsync(
            JobsLeaseTables.TimeJob(rootId, claimed.Lease.Generation),
            TimeSpan.FromSeconds(30),
            AbortToken
        );

        backedOff.Should().BeFalse();
        var stored = (await store.GetTimeJobByIdAsync(rootId, AbortToken))!;
        stored.Status.Should().Be(JobStatus.Succeeded);
        stored.IncompatibleBackoffUntil.Should().BeNull();
    }

    private static JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity> _CreateStore(TimeProvider clock)
    {
        var services = new ServiceCollection();
        services.AddSingleton(clock);
        services.AddSingleton<IGuidGenerator>(new SequentialGuidGenerator(SequentialGuidType.Version7));
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = "cas-test-node" });
        using var provider = services.BuildServiceProvider();
        return new JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>(provider);
    }

    private sealed class HookedClock(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;
        private int _remainingReads;
        private Action? _onTargetRead;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);

        public void ArmOnRead(int readNumber, Action action)
        {
            _remainingReads = readNumber;
            _onTargetRead = action;
        }

        public override DateTimeOffset GetUtcNow()
        {
            if (_onTargetRead is not null && --_remainingReads == 0)
            {
                var callback = _onTargetRead;
                _onTargetRead = null;
                callback();
            }

            return _utcNow;
        }
    }
}
