// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Headless.Fencing;
using Headless.Jobs;

namespace Tests;

/// <summary>Counts of rows still stored for a workflow across all Jobs tables.</summary>
public sealed record WorkflowOwnedRowCounts
{
    public required int Instances { get; init; }

    public required int TimeJobs { get; init; }

    public required int Attempts { get; init; }

    public required int Values { get; init; }

    public required int Descriptors { get; init; }

    public required int Events { get; init; }

    public required int OwnedSignalKeys { get; init; }

    public required int DetachedTombstoneSignalKeys { get; init; }
}

/// <summary>What a workflow retention conformance scenario needs from the store under test.</summary>
public interface IJobsWorkflowRetentionBackend
{
    IJobPersistenceProvider Store { get; }

    /// <summary>The store's current instant, which seeded retention expiries count relative to.</summary>
    DateTimeOffset Now { get; }

    /// <summary>Whether the store supports <see cref="IJobPersistenceProvider.SendWorkflowSignalAsync"/>.</summary>
    /// <remarks>
    /// <see cref="JobsWorkflowRetentionScenarios.DeletesAllOwnedRowsAndPreservesSignalTombstonesAsync"/> fails when a store
    /// declares it and breaks it.
    /// </remarks>
    bool SupportsSignals { get; }

    /// <summary>Overrides a workflow instance's stored <c>PurgeAfter</c> instant without sleeping for the window.</summary>
    Task SetWorkflowPurgeAfterAsync(Guid workflowId, DateTimeOffset? purgeAfter, CancellationToken cancellationToken);

    /// <summary>
    /// Marks one non-completion member of <paramref name="workflowId"/> as <see cref="JobStatus.InProgress"/> with a
    /// live future lease so the purge guard must skip that workflow.
    /// </summary>
    Task MarkMemberActiveAsync(Guid workflowId, CancellationToken cancellationToken);

    /// <summary>Counts persisted rows owned by <paramref name="workflowId"/> and its signal tombstones.</summary>
    Task<WorkflowOwnedRowCounts> CountOwnedRowsAsync(
        Guid workflowId,
        Guid[] memberIds,
        string? signalOccurrence,
        CancellationToken cancellationToken
    );
}

/// <summary>
/// Shared conformance suite for <see cref="IJobPersistenceProvider.PurgeExpiredWorkflowsAsync"/>
/// across the in-memory, PostgreSQL, and SQL Server stores.
/// </summary>
public static class JobsWorkflowRetentionScenarios
{
    private const string _RootFunction = "orders.start";
    private const string _ChildFunction = "orders.charge";
    private const string _UndoFunction = "orders.refund";
    private const string _SignalName = "payments.captured";
    private const string _SignalVersion = "v1";

    /// <summary>
    /// Deletes each of the five final statuses past <c>PurgeAfter</c>, keeps each final status before expiry, keeps
    /// workflows without retention configured, and never deletes <c>Running</c>, <c>Compensating</c>, or
    /// <c>CompensationFailed</c> even if <c>PurgeAfter</c> is in the past.
    /// </summary>
    public static async Task DeletesEachFinalStatusPastExpiryAndKeepsUnexpiredAndNonFinalAsync(
        IJobsWorkflowRetentionBackend backend,
        CancellationToken cancellationToken
    )
    {
        var past = backend.Now.AddHours(-2);
        var future = backend.Now.AddHours(2);

        // Final statuses past expiry -> MUST be deleted.
        var expiredSucceeded = await _CreateFinalWorkflowAsync(
            backend,
            JobWorkflowStatus.Succeeded,
            retentionSeconds: 3600,
            purgeAfter: past,
            cancellationToken
        );
        var expiredFailed = await _CreateFinalWorkflowAsync(
            backend,
            JobWorkflowStatus.Failed,
            retentionSeconds: 3600,
            purgeAfter: past.AddMinutes(1),
            cancellationToken
        );
        var expiredCancelled = await _CreateFinalWorkflowAsync(
            backend,
            JobWorkflowStatus.Cancelled,
            retentionSeconds: 3600,
            purgeAfter: past.AddMinutes(2),
            cancellationToken
        );
        var expiredCompensated = await _CreateFinalWorkflowAsync(
            backend,
            JobWorkflowStatus.Compensated,
            retentionSeconds: 3600,
            purgeAfter: past.AddMinutes(3),
            cancellationToken
        );
        var expiredResolved = await _CreateFinalWorkflowAsync(
            backend,
            JobWorkflowStatus.Resolved,
            retentionSeconds: 3600,
            purgeAfter: past.AddMinutes(4),
            cancellationToken
        );

        // Final statuses before expiry -> MUST be kept.
        var unexpiredSucceeded = await _CreateFinalWorkflowAsync(
            backend,
            JobWorkflowStatus.Succeeded,
            retentionSeconds: 3600,
            purgeAfter: future,
            cancellationToken
        );
        var unexpiredFailed = await _CreateFinalWorkflowAsync(
            backend,
            JobWorkflowStatus.Failed,
            retentionSeconds: 3600,
            purgeAfter: future,
            cancellationToken
        );
        var unexpiredCancelled = await _CreateFinalWorkflowAsync(
            backend,
            JobWorkflowStatus.Cancelled,
            retentionSeconds: 3600,
            purgeAfter: future,
            cancellationToken
        );
        var unexpiredCompensated = await _CreateFinalWorkflowAsync(
            backend,
            JobWorkflowStatus.Compensated,
            retentionSeconds: 3600,
            purgeAfter: future,
            cancellationToken
        );
        var unexpiredResolved = await _CreateFinalWorkflowAsync(
            backend,
            JobWorkflowStatus.Resolved,
            retentionSeconds: 3600,
            purgeAfter: future,
            cancellationToken
        );

        // Retention not configured -> PurgeAfter is null -> MUST be kept.
        var noRetention = await _CreateFinalWorkflowAsync(
            backend,
            JobWorkflowStatus.Succeeded,
            retentionSeconds: null,
            purgeAfter: null,
            cancellationToken
        );

        // Non-final statuses (even if PurgeAfter is forced into the past) -> MUST NEVER be deleted.
        var running = await _EnqueueWorkflowAsync(
            backend,
            retentionSeconds: 3600,
            withStaticComp: false,
            cancellationToken
        );
        await backend.SetWorkflowPurgeAfterAsync(running.WorkflowId, past, cancellationToken);

        var compensating = await _CreateCompensatingWorkflowAsync(backend, retentionSeconds: 3600, cancellationToken);
        await backend.SetWorkflowPurgeAfterAsync(compensating.WorkflowId, past, cancellationToken);

        var compensationFailed = await _CreateCompensationFailedWorkflowAsync(
            backend,
            retentionSeconds: 3600,
            cancellationToken
        );
        await backend.SetWorkflowPurgeAfterAsync(compensationFailed.WorkflowId, past, cancellationToken);

        // when
        var result = await backend.Store.PurgeExpiredWorkflowsAsync(maxBatchSize: 50, cancellationToken);

        // then
        Guid[] expectedDeleted =
        [
            expiredSucceeded.WorkflowId,
            expiredFailed.WorkflowId,
            expiredCancelled.WorkflowId,
            expiredCompensated.WorkflowId,
            expiredResolved.WorkflowId,
        ];
        result.PurgedCount.Should().Be(expectedDeleted.Length);
        result.PurgedWorkflowIds.Should().BeEquivalentTo(expectedDeleted);

        foreach (var id in expectedDeleted)
        {
            (await backend.Store.GetWorkflowAsync(id, cancellationToken)).Should().BeNull();
        }

        Guid[] expectedKept =
        [
            unexpiredSucceeded.WorkflowId,
            unexpiredFailed.WorkflowId,
            unexpiredCancelled.WorkflowId,
            unexpiredCompensated.WorkflowId,
            unexpiredResolved.WorkflowId,
            noRetention.WorkflowId,
            running.WorkflowId,
            compensating.WorkflowId,
            compensationFailed.WorkflowId,
        ];
        foreach (var id in expectedKept)
        {
            (await backend.Store.GetWorkflowAsync(id, cancellationToken)).Should().NotBeNull();
        }
    }

    /// <summary>
    /// Purging an expired workflow deletes all members, undo jobs, completion row, attempts, stored values,
    /// compensation descriptors, and events, while detaching signal keys into tombstones that preserve redelivery
    /// semantics.
    /// </summary>
    public static async Task DeletesAllOwnedRowsAndPreservesSignalTombstonesAsync(
        IJobsWorkflowRetentionBackend backend,
        CancellationToken cancellationToken
    )
    {
        var workflowId = Guid.NewGuid();
        var waitId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        var completionId = Guid.NewGuid();
        var occurrence = backend.SupportsSignals ? $"sig-{workflowId:N}" : null;
        var payloadBytes = Encoding.UTF8.GetBytes("{\"ok\":true}");
        var payloadDigest = Convert.ToHexStringLower(SHA256.HashData(payloadBytes));
        var conflictBytes = Encoding.UTF8.GetBytes("{\"ok\":false}");
        var conflictDigest = Convert.ToHexStringLower(SHA256.HashData(conflictBytes));

        var instance = new JobWorkflowInstanceEntity
        {
            Id = workflowId,
            Name = "wf-full-cleanup",
            RootFunction = _RootFunction,
            Status = JobWorkflowStatus.Running,
            RetentionSeconds = 3600,
            CreatedAt = backend.Now,
        };

        var child = new TimeJobEntity
        {
            Id = childId,
            WorkflowId = workflowId,
            ParentId = backend.SupportsSignals ? waitId : workflowId,
            RunCondition = RunCondition.OnSuccess,
            Function = _ChildFunction,
            Status = JobStatus.Idle,
            ScheduledAt = backend.SupportsSignals ? null : backend.Now,
            StepName = "charge",
            CreatedAt = backend.Now,
            UpdatedAt = backend.Now,
        };

        TimeJobEntity[] rootChildren;
        if (backend.SupportsSignals)
        {
            var wait = new TimeJobEntity
            {
                Id = waitId,
                WorkflowId = workflowId,
                ParentId = workflowId,
                RunCondition = RunCondition.OnSuccess,
                Function = JobContract.WorkflowWaitFunction,
                Status = JobStatus.Idle,
                SignalName = _SignalName,
                SignalVersion = _SignalVersion,
                SignalOccurrence = occurrence,
                WaitTimeoutTicks = TimeSpan.FromMinutes(30).Ticks,
                StepName = "wait-payment",
                Children = [child],
                CreatedAt = backend.Now,
                UpdatedAt = backend.Now,
            };
            rootChildren = [wait];
        }
        else
        {
            rootChildren = [child];
        }

        var root = new TimeJobEntity
        {
            Id = workflowId,
            WorkflowId = workflowId,
            Function = _RootFunction,
            Status = JobStatus.Idle,
            ScheduledAt = backend.Now,
            HasDirectWaitChild = backend.SupportsSignals,
            HasStaticCompensation = true,
            StepName = "start",
            ResultName = "start-out",
            ResultVersion = "v1",
            Children = [.. rootChildren],
            CreatedAt = backend.Now,
            UpdatedAt = backend.Now,
        };

        var completion = _CompletionRow(workflowId, completionId, backend.Now);
        var staticDescriptor = _StaticDescriptor(workflowId, workflowId, backend.Now);

        await backend.Store.AddWorkflowAsync(
            instance,
            root,
            completion,
            [staticDescriptor],
            deadlineDuration: null,
            seeder: null,
            cancellationToken
        );

        // Execute root: open attempt, save checkpoint, arm static compensation, complete with step result.
        var claimedRoot = (await backend.Store.AcquireImmediateTimeJobsAsync([workflowId], cancellationToken)).Single();
        await backend.Store.OpenTimeJobAttemptAsync(
            JobsLeaseTables.TimeJob(claimedRoot.Id, claimedRoot.Lease.Generation),
            claimedRoot.Lease.Holder!,
            backend.Now,
            cancellationToken
        );
        (
            await backend.Store.SaveJobCheckpointAsync(
                JobValueOwnerKind.TimeJob,
                claimedRoot.Id,
                claimedRoot.Lease.Generation,
                "cursor",
                "v1",
                Encoding.UTF8.GetBytes("{\"i\":1}"),
                maxKeysPerRow: 32,
                cancellationToken
            )
        )
            .Should()
            .BeTrue();
        (
            await backend.Store.ArmStaticCompensationAsync(
                JobsLeaseTables.TimeJob(claimedRoot.Id, claimedRoot.Lease.Generation),
                workflowId,
                cancellationToken
            )
        )
            .Should()
            .Be(JobCompensationArmOutcome.Armed);

        var rootDone = new JobExecutionState
        {
            JobId = claimedRoot.Id,
            FunctionName = claimedRoot.Function,
            WorkflowId = workflowId,
            HasDirectWaitChild = backend.SupportsSignals,
            ClaimOwner = claimedRoot.Lease.Holder!,
            ClaimGeneration = claimedRoot.Lease.Generation,
            Type = JobType.TimeJob,
            PendingStepResult = new JobPendingStepResult
            {
                Name = "start-out",
                Version = "v1",
                Payload = Encoding.UTF8.GetBytes("{\"step\":1}"),
            },
            AttemptEnd = new JobAttemptEnd { Outcome = JobAttemptOutcome.Succeeded, EndedAt = backend.Now },
        }.SetProperty(x => x.Status, JobStatus.Succeeded);
        (await backend.Store.UpdateTimeJobAsync(rootDone, cancellationToken)).Should().Be(1);

        // Deliver signal to armed wait so the signal key becomes Consumed and stores a Signal JobValue.
        if (backend.SupportsSignals)
        {
            var signalSend = await backend.Store.SendWorkflowSignalAsync(
                new JobSignalSendRequest
                {
                    TenantId = null,
                    SignalName = _SignalName,
                    Occurrence = occurrence!,
                    Version = _SignalVersion,
                    Payload = payloadBytes,
                    PayloadDigest = payloadDigest,
                    EarlyReplyLifetime = TimeSpan.FromHours(24),
                    MaxUnmatchedReplies = 100,
                },
                cancellationToken
            );
            signalSend.Outcome.Should().Be(JobSignalOutcome.Delivered);
        }

        // Fail child (with checkpoint retained on failure) so compensation runs and materializes an undo job.
        var claimedChild = (await backend.Store.AcquireImmediateTimeJobsAsync([childId], cancellationToken)).Single();
        await backend.Store.OpenTimeJobAttemptAsync(
            JobsLeaseTables.TimeJob(claimedChild.Id, claimedChild.Lease.Generation),
            claimedChild.Lease.Holder!,
            backend.Now,
            cancellationToken
        );
        (
            await backend.Store.SaveJobCheckpointAsync(
                JobValueOwnerKind.TimeJob,
                claimedChild.Id,
                claimedChild.Lease.Generation,
                "failed-cp",
                "v1",
                Encoding.UTF8.GetBytes("{\"part\":2}"),
                maxKeysPerRow: 32,
                cancellationToken
            )
        )
            .Should()
            .BeTrue();
        var childFailed = new JobExecutionState
        {
            JobId = claimedChild.Id,
            FunctionName = claimedChild.Function,
            ClaimOwner = claimedChild.Lease.Holder!,
            ClaimGeneration = claimedChild.Lease.Generation,
            Type = JobType.TimeJob,
            AttemptEnd = new JobAttemptEnd { Outcome = JobAttemptOutcome.Failed, EndedAt = backend.Now },
        }.SetProperty(x => x.Status, JobStatus.Failed);
        (await backend.Store.UpdateTimeJobAsync(childFailed, cancellationToken)).Should().Be(1);

        // Run completion row -> publishes Round 1 undo job and transitions to Compensating.
        await backend.Store.ReleaseWorkflowCompletionAsync(workflowId, cancellationToken);
        var comp1 = (await backend.Store.AcquireImmediateTimeJobsAsync([completionId], cancellationToken)).Single();
        await backend.Store.CompleteWorkflowAsync(
            JobsLeaseTables.TimeJob(comp1.Id, comp1.Lease.Generation),
            workflowId,
            cancellationToken
        );

        var compensations = await backend.Store.GetWorkflowCompensationsAsync(
            workflowId,
            failedOnly: false,
            limit: 10,
            cancellationToken: cancellationToken
        );
        var undoId = compensations.Single().UndoJobId!.Value;

        // Succeed undo job with an attempt.
        var claimedUndo = (await backend.Store.AcquireImmediateTimeJobsAsync([undoId], cancellationToken)).Single();
        await backend.Store.OpenTimeJobAttemptAsync(
            JobsLeaseTables.TimeJob(claimedUndo.Id, claimedUndo.Lease.Generation),
            claimedUndo.Lease.Holder!,
            backend.Now,
            cancellationToken
        );
        var undoDone = new JobExecutionState
        {
            JobId = claimedUndo.Id,
            FunctionName = claimedUndo.Function,
            ClaimOwner = claimedUndo.Lease.Holder!,
            ClaimGeneration = claimedUndo.Lease.Generation,
            Type = JobType.TimeJob,
            AttemptEnd = new JobAttemptEnd { Outcome = JobAttemptOutcome.Succeeded, EndedAt = backend.Now },
        }.SetProperty(x => x.Status, JobStatus.Succeeded);
        (await backend.Store.UpdateTimeJobAsync(undoDone, cancellationToken)).Should().Be(1);

        // Run completion row again -> transitions to Compensated and stamps PurgeAfter.
        await backend.Store.ReleaseWorkflowCompletionAsync(workflowId, cancellationToken);
        var comp2 = (await backend.Store.AcquireImmediateTimeJobsAsync([completionId], cancellationToken)).Single();
        await backend.Store.CompleteWorkflowAsync(
            JobsLeaseTables.TimeJob(comp2.Id, comp2.Lease.Generation),
            workflowId,
            cancellationToken
        );
        (await backend.Store.GetWorkflowStatusAsync(workflowId, cancellationToken))
            .Should()
            .Be(JobWorkflowStatus.Compensated);

        // Expire the workflow and purge.
        await backend.SetWorkflowPurgeAfterAsync(workflowId, backend.Now.AddHours(-1), cancellationToken);
        var result = await backend.Store.PurgeExpiredWorkflowsAsync(maxBatchSize: 50, cancellationToken);

        result.PurgedCount.Should().Be(1);
        result.PurgedWorkflowIds.Should().Equal(workflowId);

        Guid[] allMemberIds = backend.SupportsSignals
            ? [workflowId, waitId, childId, undoId, completionId]
            : [workflowId, childId, undoId, completionId];
        var counts = await backend.CountOwnedRowsAsync(workflowId, allMemberIds, occurrence, cancellationToken);
        counts.Instances.Should().Be(0);
        counts.TimeJobs.Should().Be(0);
        counts.Attempts.Should().Be(0);
        counts.Values.Should().Be(0);
        counts.Descriptors.Should().Be(0);
        counts.Events.Should().Be(0);
        counts.OwnedSignalKeys.Should().Be(0);
        counts.DetachedTombstoneSignalKeys.Should().Be(backend.SupportsSignals ? 1 : 0);

        // Signal tombstone must remain effective after workflow purge.
        if (backend.SupportsSignals)
        {
            var redelivery = await backend.Store.SendWorkflowSignalAsync(
                new JobSignalSendRequest
                {
                    TenantId = null,
                    SignalName = _SignalName,
                    Occurrence = occurrence!,
                    Version = _SignalVersion,
                    Payload = payloadBytes,
                    PayloadDigest = payloadDigest,
                    EarlyReplyLifetime = TimeSpan.FromHours(24),
                    MaxUnmatchedReplies = 100,
                },
                cancellationToken
            );
            redelivery.Outcome.Should().Be(JobSignalOutcome.AlreadyDelivered);

            var conflict = await backend.Store.SendWorkflowSignalAsync(
                new JobSignalSendRequest
                {
                    TenantId = null,
                    SignalName = _SignalName,
                    Occurrence = occurrence!,
                    Version = _SignalVersion,
                    Payload = conflictBytes,
                    PayloadDigest = conflictDigest,
                    EarlyReplyLifetime = TimeSpan.FromHours(24),
                    MaxUnmatchedReplies = 100,
                },
                cancellationToken
            );
            conflict.Outcome.Should().Be(JobSignalOutcome.Conflict);
        }
    }

    /// <summary>Deletes at most <c>maxBatchSize</c> expired workflows per call, oldest <c>PurgeAfter</c> first.</summary>
    public static async Task DeletesExpiredWorkflowsInBoundedBatchesOldestFirstAsync(
        IJobsWorkflowRetentionBackend backend,
        CancellationToken cancellationToken
    )
    {
        var ids = new Guid[7];
        for (var i = 0; i < ids.Length; i++)
        {
            var seeded = await _CreateFinalWorkflowAsync(
                backend,
                JobWorkflowStatus.Succeeded,
                retentionSeconds: 3600,
                purgeAfter: backend.Now.AddHours(-(ids.Length - i)),
                cancellationToken
            );
            ids[i] = seeded.WorkflowId;
        }

        var first = await backend.Store.PurgeExpiredWorkflowsAsync(maxBatchSize: 3, cancellationToken);
        first.PurgedCount.Should().Be(3);
        first.PurgedWorkflowIds.Should().Equal(ids[..3]);

        var second = await backend.Store.PurgeExpiredWorkflowsAsync(maxBatchSize: 3, cancellationToken);
        second.PurgedCount.Should().Be(3);
        second.PurgedWorkflowIds.Should().Equal(ids[3..6]);

        var third = await backend.Store.PurgeExpiredWorkflowsAsync(maxBatchSize: 3, cancellationToken);
        third.PurgedCount.Should().Be(1);
        third.PurgedWorkflowIds.Should().Equal(ids[6..]);

        var fourth = await backend.Store.PurgeExpiredWorkflowsAsync(maxBatchSize: 3, cancellationToken);
        fourth.PurgedCount.Should().Be(0);
    }

    /// <summary>
    /// Workflows at the front of the expired window that cannot be deleted (active/non-terminal member) do not keep
    /// the batch from reaching later expired workflows.
    /// </summary>
    public static async Task UnpurgeableWorkflowDoesNotBlockLaterExpiredWorkflowsAsync(
        IJobsWorkflowRetentionBackend backend,
        CancellationToken cancellationToken
    )
    {
        var blocked1 = await _CreateFinalWorkflowAsync(
            backend,
            JobWorkflowStatus.Succeeded,
            retentionSeconds: 3600,
            purgeAfter: backend.Now.AddHours(-5),
            cancellationToken
        );
        var blocked2 = await _CreateFinalWorkflowAsync(
            backend,
            JobWorkflowStatus.Succeeded,
            retentionSeconds: 3600,
            purgeAfter: backend.Now.AddHours(-4),
            cancellationToken
        );
        var purgeable1 = await _CreateFinalWorkflowAsync(
            backend,
            JobWorkflowStatus.Succeeded,
            retentionSeconds: 3600,
            purgeAfter: backend.Now.AddHours(-3),
            cancellationToken
        );
        var purgeable2 = await _CreateFinalWorkflowAsync(
            backend,
            JobWorkflowStatus.Succeeded,
            retentionSeconds: 3600,
            purgeAfter: backend.Now.AddHours(-2),
            cancellationToken
        );

        await backend.MarkMemberActiveAsync(blocked1.WorkflowId, cancellationToken);
        await backend.MarkMemberActiveAsync(blocked2.WorkflowId, cancellationToken);

        // maxBatchSize == 2 equals the number of blocked workflows at the front, so cursor paging is required to reach
        // purgeable1 and purgeable2 behind them.
        var result = await backend.Store.PurgeExpiredWorkflowsAsync(maxBatchSize: 2, cancellationToken);

        result.PurgedCount.Should().Be(2);
        result.PurgedWorkflowIds.Should().Equal(purgeable1.WorkflowId, purgeable2.WorkflowId);
        (await backend.Store.GetWorkflowAsync(blocked1.WorkflowId, cancellationToken)).Should().NotBeNull();
        (await backend.Store.GetWorkflowAsync(blocked2.WorkflowId, cancellationToken)).Should().NotBeNull();
        (await backend.Store.GetWorkflowAsync(purgeable1.WorkflowId, cancellationToken)).Should().BeNull();
        (await backend.Store.GetWorkflowAsync(purgeable2.WorkflowId, cancellationToken)).Should().BeNull();
    }

    /// <summary>
    /// Survives two nodes purging the same expired workflows concurrently alongside a manual workflow delete, a
    /// signal redelivery racing a purge, and an operator repair
    /// (<see cref="IJobPersistenceProvider.ResolveWorkflowAsync"/>).
    /// </summary>
    public static async Task SurvivesConcurrentPurgeNodesManualDeleteAndRepairAsync(
        IJobsWorkflowRetentionBackend backend,
        CancellationToken cancellationToken
    )
    {
        var expiredIds = new List<Guid>(10);
        for (var i = 0; i < 10; i++)
        {
            var wf = await _CreateFinalWorkflowAsync(
                backend,
                JobWorkflowStatus.Succeeded,
                retentionSeconds: 3600,
                purgeAfter: backend.Now.AddHours(-(12 - i)),
                cancellationToken
            );
            expiredIds.Add(wf.WorkflowId);
        }

        var manualDeleteWf = await _CreateFinalWorkflowAsync(
            backend,
            JobWorkflowStatus.Failed,
            retentionSeconds: 3600,
            purgeAfter: backend.Now.AddHours(-13),
            cancellationToken
        );
        var repairWf = await _CreateCompensationFailedWorkflowAsync(backend, retentionSeconds: 3600, cancellationToken);
        var repairRun = (await backend.Store.GetWorkflowAsync(repairWf.WorkflowId, cancellationToken))!;

        // Optionally seed an expired workflow with a consumed signal key to race signal redelivery against purge.
        string? raceSignalOccurrence = null;
        byte[]? raceSignalPayload = null;
        string? raceSignalDigest = null;
        Guid? signalRaceWorkflowId = null;
        if (backend.SupportsSignals)
        {
            var (wfId, occ, payload, digest) = await _CreateExpiredWorkflowWithConsumedSignalAsync(
                backend,
                backend.Now.AddHours(-14),
                cancellationToken
            );
            signalRaceWorkflowId = wfId;
            raceSignalOccurrence = occ;
            raceSignalPayload = payload;
            raceSignalDigest = digest;
        }

        // Launch every operation on its own thread-pool task behind a shared start gate so even synchronous in-memory
        // store methods race concurrently across threads.
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var purgeNode1 = Task.Run(
            async () =>
            {
                await go.Task;
                return await backend.Store.PurgeExpiredWorkflowsAsync(maxBatchSize: 20, cancellationToken);
            },
            cancellationToken
        );
        var purgeNode2 = Task.Run(
            async () =>
            {
                await go.Task;
                return await backend.Store.PurgeExpiredWorkflowsAsync(maxBatchSize: 20, cancellationToken);
            },
            cancellationToken
        );
        var manualDelete = Task.Run(
            async () =>
            {
                await go.Task;
                return await backend.Store.RemoveTimeJobsAsync([manualDeleteWf.WorkflowId], cancellationToken);
            },
            cancellationToken
        );
        var repair = Task.Run(
            async () =>
            {
                await go.Task;
                return await backend.Store.ResolveWorkflowAsync(
                    repairWf.WorkflowId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = repairRun.Revision,
                        Actor = "ops@example.com",
                        Reason = "concurrent repair check",
                    },
                    callerTenantId: null,
                    rejectCrossTenant: false,
                    cancellationToken
                );
            },
            cancellationToken
        );
        Task<JobSignalSendResult>? signalRace = backend.SupportsSignals
            ? Task.Run(
                async () =>
                {
                    await go.Task;
                    return await backend.Store.SendWorkflowSignalAsync(
                        new JobSignalSendRequest
                        {
                            TenantId = null,
                            SignalName = _SignalName,
                            Occurrence = raceSignalOccurrence!,
                            Version = _SignalVersion,
                            Payload = raceSignalPayload!,
                            PayloadDigest = raceSignalDigest!,
                            EarlyReplyLifetime = TimeSpan.FromHours(24),
                            MaxUnmatchedReplies = 100,
                        },
                        cancellationToken
                    );
                },
                cancellationToken
            )
            : null;

        go.SetResult();

        await Task.WhenAll(
            signalRace is null
                ? [purgeNode1, purgeNode2, manualDelete, repair]
                : [purgeNode1, purgeNode2, manualDelete, repair, signalRace]
        );

        var r1 = await purgeNode1;
        var r2 = await purgeNode2;
        var repairResult = await repair;

        // No workflow may be double-purged across two concurrent nodes.
        r1.PurgedWorkflowIds.Should().NotIntersectWith(r2.PurgedWorkflowIds);

        // On SQL Server a pass skips a workflow row another transaction has locked, the other node's included, so two
        // concurrent passes can leave an expired workflow behind. The next pass owes it.
        var next = await backend.Store.PurgeExpiredWorkflowsAsync(maxBatchSize: 20, cancellationToken);
#pragma warning disable FAA0001 // False positive: NotIntersectWith throws when both results are the same empty array.
        next.PurgedWorkflowIds.Intersect(r1.PurgedWorkflowIds.Concat(r2.PurgedWorkflowIds)).Should().BeEmpty();
#pragma warning restore FAA0001

        foreach (var id in expiredIds)
        {
            (await backend.Store.GetWorkflowAsync(id, cancellationToken)).Should().BeNull();
        }

        if (signalRaceWorkflowId is { } sigWfId)
        {
            (await backend.Store.GetWorkflowAsync(sigWfId, cancellationToken)).Should().BeNull();
            (await signalRace!).Outcome.Should().Be(JobSignalOutcome.AlreadyDelivered);
        }

        (await backend.Store.GetWorkflowAsync(manualDeleteWf.WorkflowId, cancellationToken)).Should().BeNull();

        repairResult.Accepted.Should().BeTrue();
        var resolved = await backend.Store.GetWorkflowAsync(repairWf.WorkflowId, cancellationToken);
        resolved.Should().NotBeNull();
        resolved!.Status.Should().Be(JobWorkflowStatus.Resolved);
        resolved.PurgeAfter.Should().NotBeNull();
    }

    private static async Task<(
        Guid WorkflowId,
        string Occurrence,
        byte[] Payload,
        string Digest
    )> _CreateExpiredWorkflowWithConsumedSignalAsync(
        IJobsWorkflowRetentionBackend backend,
        DateTimeOffset purgeAfter,
        CancellationToken ct
    )
    {
        var workflowId = Guid.NewGuid();
        var waitId = Guid.NewGuid();
        var completionId = Guid.NewGuid();
        var occurrence = $"race-{workflowId:N}";
        var payload = Encoding.UTF8.GetBytes("{\"race\":1}");
        var digest = Convert.ToHexStringLower(SHA256.HashData(payload));

        var instance = new JobWorkflowInstanceEntity
        {
            Id = workflowId,
            Name = "wf-signal-race",
            RootFunction = _RootFunction,
            Status = JobWorkflowStatus.Running,
            RetentionSeconds = 3600,
            CreatedAt = backend.Now,
        };
        var wait = new TimeJobEntity
        {
            Id = waitId,
            WorkflowId = workflowId,
            ParentId = workflowId,
            RunCondition = RunCondition.OnSuccess,
            Function = JobContract.WorkflowWaitFunction,
            Status = JobStatus.Idle,
            SignalName = _SignalName,
            SignalVersion = _SignalVersion,
            SignalOccurrence = occurrence,
            WaitTimeoutTicks = TimeSpan.FromMinutes(30).Ticks,
            CreatedAt = backend.Now,
            UpdatedAt = backend.Now,
        };
        var root = new TimeJobEntity
        {
            Id = workflowId,
            WorkflowId = workflowId,
            Function = _RootFunction,
            Status = JobStatus.Idle,
            ScheduledAt = backend.Now,
            HasDirectWaitChild = true,
            Children = [wait],
            CreatedAt = backend.Now,
            UpdatedAt = backend.Now,
        };
        var completion = _CompletionRow(workflowId, completionId, backend.Now);
        await backend.Store.AddWorkflowAsync(instance, root, completion, [], deadlineDuration: null, seeder: null, ct);

        var claimedRoot = (await backend.Store.AcquireImmediateTimeJobsAsync([workflowId], ct)).Single();
        var rootDone = new JobExecutionState
        {
            JobId = claimedRoot.Id,
            FunctionName = claimedRoot.Function,
            WorkflowId = workflowId,
            HasDirectWaitChild = true,
            ClaimOwner = claimedRoot.Lease.Holder!,
            ClaimGeneration = claimedRoot.Lease.Generation,
            Type = JobType.TimeJob,
        }.SetProperty(x => x.Status, JobStatus.Succeeded);
        (await backend.Store.UpdateTimeJobAsync(rootDone, ct)).Should().Be(1);

        var send = await backend.Store.SendWorkflowSignalAsync(
            new JobSignalSendRequest
            {
                TenantId = null,
                SignalName = _SignalName,
                Occurrence = occurrence,
                Version = _SignalVersion,
                Payload = payload,
                PayloadDigest = digest,
                EarlyReplyLifetime = TimeSpan.FromHours(24),
                MaxUnmatchedReplies = 100,
            },
            ct
        );
        send.Outcome.Should().Be(JobSignalOutcome.Delivered);

        await backend.Store.ReleaseWorkflowCompletionAsync(workflowId, ct);
        var comp = (await backend.Store.AcquireImmediateTimeJobsAsync([completionId], ct)).Single();
        await backend.Store.CompleteWorkflowAsync(
            JobsLeaseTables.TimeJob(comp.Id, comp.Lease.Generation),
            workflowId,
            ct
        );
        await backend.SetWorkflowPurgeAfterAsync(workflowId, purgeAfter, ct);
        return (workflowId, occurrence, payload, digest);
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct SeededWorkflow(Guid WorkflowId, Guid CompletionId);

    private static async Task<SeededWorkflow> _EnqueueWorkflowAsync(
        IJobsWorkflowRetentionBackend backend,
        int? retentionSeconds,
        bool withStaticComp,
        CancellationToken ct
    )
    {
        var workflowId = Guid.NewGuid();
        var completionId = Guid.NewGuid();
        var instance = new JobWorkflowInstanceEntity
        {
            Id = workflowId,
            Name = $"wf-{workflowId:N}",
            RootFunction = _RootFunction,
            Status = JobWorkflowStatus.Running,
            RetentionSeconds = retentionSeconds,
            CreatedAt = backend.Now,
        };
        var root = new TimeJobEntity
        {
            Id = workflowId,
            WorkflowId = workflowId,
            Function = _RootFunction,
            Status = JobStatus.Idle,
            ScheduledAt = backend.Now,
            HasStaticCompensation = withStaticComp,
            CreatedAt = backend.Now,
            UpdatedAt = backend.Now,
        };
        var completion = _CompletionRow(workflowId, completionId, backend.Now);
        IReadOnlyList<JobCompensationDescriptorEntity> descriptors = withStaticComp
            ? [_StaticDescriptor(workflowId, workflowId, backend.Now)]
            : [];

        await backend.Store.AddWorkflowAsync(
            instance,
            root,
            completion,
            descriptors,
            deadlineDuration: null,
            seeder: null,
            ct
        );
        return new SeededWorkflow(workflowId, completionId);
    }

    private static async Task<SeededWorkflow> _CreateCompensatingWorkflowAsync(
        IJobsWorkflowRetentionBackend backend,
        int? retentionSeconds,
        CancellationToken ct
    )
    {
        var seeded = await _EnqueueWorkflowAsync(backend, retentionSeconds, withStaticComp: true, ct);
        var root = (await backend.Store.AcquireImmediateTimeJobsAsync([seeded.WorkflowId], ct)).Single();
        await backend.Store.ArmStaticCompensationAsync(
            JobsLeaseTables.TimeJob(root.Id, root.Lease.Generation),
            seeded.WorkflowId,
            ct
        );
        var failed = new JobExecutionState
        {
            JobId = root.Id,
            FunctionName = root.Function,
            ClaimOwner = root.Lease.Holder!,
            ClaimGeneration = root.Lease.Generation,
            Type = JobType.TimeJob,
        }.SetProperty(x => x.Status, JobStatus.Failed);
        (await backend.Store.UpdateTimeJobAsync(failed, ct)).Should().Be(1);

        await backend.Store.ReleaseWorkflowCompletionAsync(seeded.WorkflowId, ct);
        var comp = (await backend.Store.AcquireImmediateTimeJobsAsync([seeded.CompletionId], ct)).Single();
        await backend.Store.CompleteWorkflowAsync(
            JobsLeaseTables.TimeJob(comp.Id, comp.Lease.Generation),
            seeded.WorkflowId,
            ct
        );
        (await backend.Store.GetWorkflowStatusAsync(seeded.WorkflowId, ct)).Should().Be(JobWorkflowStatus.Compensating);
        return seeded;
    }

    private static async Task<SeededWorkflow> _CreateCompensationFailedWorkflowAsync(
        IJobsWorkflowRetentionBackend backend,
        int? retentionSeconds,
        CancellationToken ct
    )
    {
        var seeded = await _CreateCompensatingWorkflowAsync(backend, retentionSeconds, ct);
        var undoId = (
            await backend.Store.GetWorkflowCompensationsAsync(seeded.WorkflowId, false, 10, cancellationToken: ct)
        )
            .Single()
            .UndoJobId!.Value;
        var undo = (await backend.Store.AcquireImmediateTimeJobsAsync([undoId], ct)).Single();
        var undoFailed = new JobExecutionState
        {
            JobId = undo.Id,
            FunctionName = undo.Function,
            ClaimOwner = undo.Lease.Holder!,
            ClaimGeneration = undo.Lease.Generation,
            Type = JobType.TimeJob,
        }.SetProperty(x => x.Status, JobStatus.Failed);
        (await backend.Store.UpdateTimeJobAsync(undoFailed, ct)).Should().Be(1);

        await backend.Store.ReleaseWorkflowCompletionAsync(seeded.WorkflowId, ct);
        var comp = (await backend.Store.AcquireImmediateTimeJobsAsync([seeded.CompletionId], ct)).Single();
        await backend.Store.CompleteWorkflowAsync(
            JobsLeaseTables.TimeJob(comp.Id, comp.Lease.Generation),
            seeded.WorkflowId,
            ct
        );
        (await backend.Store.GetWorkflowStatusAsync(seeded.WorkflowId, ct))
            .Should()
            .Be(JobWorkflowStatus.CompensationFailed);
        return seeded;
    }

    private static async Task<SeededWorkflow> _CreateFinalWorkflowAsync(
        IJobsWorkflowRetentionBackend backend,
        JobWorkflowStatus targetStatus,
        int? retentionSeconds,
        DateTimeOffset? purgeAfter,
        CancellationToken ct
    )
    {
        SeededWorkflow seeded;
        switch (targetStatus)
        {
            case JobWorkflowStatus.Succeeded:
            case JobWorkflowStatus.Failed:
            {
                seeded = await _EnqueueWorkflowAsync(backend, retentionSeconds, withStaticComp: false, ct);
                var root = (await backend.Store.AcquireImmediateTimeJobsAsync([seeded.WorkflowId], ct)).Single();
                var endStatus = targetStatus == JobWorkflowStatus.Succeeded ? JobStatus.Succeeded : JobStatus.Failed;
                var update = new JobExecutionState
                {
                    JobId = root.Id,
                    FunctionName = root.Function,
                    ClaimOwner = root.Lease.Holder!,
                    ClaimGeneration = root.Lease.Generation,
                    Type = JobType.TimeJob,
                }.SetProperty(x => x.Status, endStatus);
                (await backend.Store.UpdateTimeJobAsync(update, ct)).Should().Be(1);

                await backend.Store.ReleaseWorkflowCompletionAsync(seeded.WorkflowId, ct);
                var comp = (await backend.Store.AcquireImmediateTimeJobsAsync([seeded.CompletionId], ct)).Single();
                await backend.Store.CompleteWorkflowAsync(
                    JobsLeaseTables.TimeJob(comp.Id, comp.Lease.Generation),
                    seeded.WorkflowId,
                    ct
                );
                break;
            }
            case JobWorkflowStatus.Cancelled:
            {
                seeded = await _EnqueueWorkflowAsync(backend, retentionSeconds, withStaticComp: false, ct);
                var cancelled = await backend.Store.CancelWorkflowAsync(
                    seeded.WorkflowId,
                    callerTenantId: null,
                    rejectCrossTenant: false,
                    ct
                );
                cancelled.Accepted.Should().BeTrue();
                if (await backend.Store.GetWorkflowStatusAsync(seeded.WorkflowId, ct) != JobWorkflowStatus.Cancelled)
                {
                    await backend.Store.ReleaseWorkflowCompletionAsync(seeded.WorkflowId, ct);
                    var comp = (await backend.Store.AcquireImmediateTimeJobsAsync([seeded.CompletionId], ct)).Single();
                    await backend.Store.CompleteWorkflowAsync(
                        JobsLeaseTables.TimeJob(comp.Id, comp.Lease.Generation),
                        seeded.WorkflowId,
                        ct
                    );
                }

                break;
            }
            case JobWorkflowStatus.Compensated:
            {
                seeded = await _CreateCompensatingWorkflowAsync(backend, retentionSeconds, ct);
                var undoId = (
                    await backend.Store.GetWorkflowCompensationsAsync(
                        seeded.WorkflowId,
                        false,
                        10,
                        cancellationToken: ct
                    )
                )
                    .Single()
                    .UndoJobId!.Value;
                var undo = (await backend.Store.AcquireImmediateTimeJobsAsync([undoId], ct)).Single();
                var undoDone = new JobExecutionState
                {
                    JobId = undo.Id,
                    FunctionName = undo.Function,
                    ClaimOwner = undo.Lease.Holder!,
                    ClaimGeneration = undo.Lease.Generation,
                    Type = JobType.TimeJob,
                }.SetProperty(x => x.Status, JobStatus.Succeeded);
                (await backend.Store.UpdateTimeJobAsync(undoDone, ct)).Should().Be(1);

                await backend.Store.ReleaseWorkflowCompletionAsync(seeded.WorkflowId, ct);
                var comp = (await backend.Store.AcquireImmediateTimeJobsAsync([seeded.CompletionId], ct)).Single();
                await backend.Store.CompleteWorkflowAsync(
                    JobsLeaseTables.TimeJob(comp.Id, comp.Lease.Generation),
                    seeded.WorkflowId,
                    ct
                );
                break;
            }
            case JobWorkflowStatus.Resolved:
            {
                seeded = await _CreateCompensationFailedWorkflowAsync(backend, retentionSeconds, ct);
                var run = (await backend.Store.GetWorkflowAsync(seeded.WorkflowId, ct))!;
                var resolved = await backend.Store.ResolveWorkflowAsync(
                    seeded.WorkflowId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = run.Revision,
                        Actor = "ops@example.com",
                        Reason = "resolved for test",
                    },
                    callerTenantId: null,
                    rejectCrossTenant: false,
                    ct
                );
                resolved.Accepted.Should().BeTrue();
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(targetStatus), targetStatus, "Expected a final status.");
        }

        (await backend.Store.GetWorkflowStatusAsync(seeded.WorkflowId, ct)).Should().Be(targetStatus);
        if (purgeAfter is not null)
        {
            await backend.SetWorkflowPurgeAfterAsync(seeded.WorkflowId, purgeAfter, ct);
        }

        return seeded;
    }

    private static TimeJobEntity _CompletionRow(Guid workflowId, Guid completionId, DateTimeOffset now) =>
        new()
        {
            Id = completionId,
            WorkflowId = workflowId,
            Function = JobContract.WorkflowCompletionFunction,
            Status = JobStatus.Idle,
            ScheduledAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };

    private static JobCompensationDescriptorEntity _StaticDescriptor(
        Guid workflowId,
        Guid stepId,
        DateTimeOffset now
    ) =>
        new()
        {
            Id = Guid.CreateVersion7(),
            WorkflowId = workflowId,
            StepId = stepId,
            Ordinal = 0,
            IsStatic = true,
            IsArmed = false,
            Function = _UndoFunction,
            ContractVersion = JobContract.InitialVersion,
            HasExplicitOperationKey = false,
            OperationKey = "op-static",
            RequestDigest = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
            RequestPayloadBytes = 0,
            Retries = 0,
            AttemptTimeoutTicks = TimeSpan.FromMinutes(5).Ticks,
            State = JobCompensationDescriptorState.Pending,
            CreatedAt = now,
        };
}
