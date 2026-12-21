// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Text;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Cross-store conformance scenarios for workflow step results, typed fan-out branch results, checkpoints, fenced
/// settlement replay, owner-deletion cleanup, ordinal key/version sensitivity, and <see cref="JobContext.Fail"/>.
/// Runs identically on InMemory, PostgreSQL, SQL Server (Read Committed), and SQL Server (RCSI).
/// </summary>
public static class JobsStepValuesScenarios
{
    private static readonly TimeSpan _WaitBudget = TimeSpan.FromSeconds(30);

    public static readonly JobStepKey<StepOutputDto> StepOneKey = new("step.one", "v1");
    public static readonly JobStepKey<StepOutputDto> StepOneV2Key = new("step.one", "v2");
    public static readonly JobStepKey<string?> NullableStepKey = new("step.nullable", "v1");
    public static readonly JobStepKey<StepOutputDto> UnsetStepKey = new("step.unset", "v1");
    public static readonly JobStepKey<StepOutputDto> LaterStepKey = new("step.later", "v1");
    public static readonly JobStepKey<BranchOutputDto> FanOutGroupKey = new("fanout.lines", "v1");
    public static readonly JobStepKey<BranchOutputDto> FanOutGroupV2Key = new("fanout.lines", "v2");
    public static readonly JobCheckpointKey<CheckpointDto> CursorCheckpointKey = new("cursor", "v1");
    public static readonly JobCheckpointKey<CheckpointDto> CursorCheckpointV2Key = new("cursor", "v2");

    public static async Task SequentialStepResultsNullMissingAndIncompatibleAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var correlation = Guid.NewGuid().ToString("N");
        var probe = StepValuesTestModule.RegisterRun(correlation);

        var builder = JobWorkflow.Start(new StepValuesArgs(correlation, "produce-one")).Named("sequential-results");
        builder
            .Root.Named(StepOneKey)
            .Then(new StepValuesArgs(correlation, "produce-null"))
            .Named(NullableStepKey)
            .Then(new StepValuesArgs(correlation, "produce-unset"))
            .Named(UnsetStepKey)
            .Then(new StepValuesArgs(correlation, "verify-reads"))
            .Named("verifier")
            .Then(new StepValuesArgs(correlation, "produce-later"))
            .Named(LaterStepKey);

        var workflowId = await scheduler.EnqueueAsync(builder.Build(), ct);
        var completed = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
            scheduler,
            workflowId,
            _WaitBudget,
            ct
        );

        completed.Status.Should().Be(JobWorkflowStatus.Succeeded);

        probe.StepOneRead.Should().NotBeNull();
        probe.StepOneRead!.Availability.Should().Be(JobValueAvailability.Available);
        probe.StepOneRead.Status.Should().BeOneOf(JobStatus.Succeeded, JobStatus.DueDone);
        probe.StepOneRead.SavedAt.Should().NotBeNull();
        probe.StepOneRead.TryGetValue(out var stepOneVal).Should().BeTrue();
        stepOneVal.Should().Be(new StepOutputDto("ok", 42));

        probe.StepOneV2Read.Should().NotBeNull();
        probe.StepOneV2Read!.Availability.Should().Be(JobValueAvailability.Incompatible);
        probe.StepOneV2Read.Status.Should().BeOneOf(JobStatus.Succeeded, JobStatus.DueDone);
        probe.StepOneV2Read.SavedAt.Should().BeNull();
        probe.StepOneV2Read.TryGetValue(out _).Should().BeFalse();

        probe.NullableRead.Should().NotBeNull();
        probe.NullableRead!.Availability.Should().Be(JobValueAvailability.Available);
        probe.NullableRead.IsAvailable.Should().BeTrue();
        probe.NullableRead.SavedAt.Should().NotBeNull();
        probe.NullableRead.Value.Should().BeNull();
        probe.NullableRead.TryGetValue(out _).Should().BeFalse();

        probe.UnsetRead.Should().NotBeNull();
        probe.UnsetRead!.Availability.Should().Be(JobValueAvailability.Missing);
        probe.UnsetRead.Status.Should().BeOneOf(JobStatus.Succeeded, JobStatus.DueDone);
        probe.UnsetRead.SavedAt.Should().BeNull();

        probe.UnknownRead.Should().NotBeNull();
        probe.UnknownRead!.Availability.Should().Be(JobValueAvailability.Missing);
        probe.UnknownRead.Status.Should().BeNull();
        probe.UnknownRead.SavedAt.Should().BeNull();

        probe.LaterRead.Should().NotBeNull();
        probe.LaterRead!.Availability.Should().Be(JobValueAvailability.Missing);
        probe.LaterRead.Status.Should().BeNull("a step cannot read a downstream successor");
        probe.LaterRead.SavedAt.Should().BeNull();
    }

    public static async Task TypedFanOutBranchOwnReadJoinAndDescendantOrderedReadsAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var correlation = Guid.NewGuid().ToString("N");
        var probe = StepValuesTestModule.RegisterRun(correlation);

        var builder = JobWorkflow.Start(new StepValuesArgs(correlation, "produce-one")).Named("typed-fanout");
        builder
            .Root.Named(StepOneKey)
            .FanOut(FanOutGroupKey, branches =>
            {
                branches.Add(new StepValuesArgs(correlation, "branch-alpha"), b => b.Named("alpha"));
                branches.Add(new StepValuesArgs(correlation, "branch-beta"), b => b.Named("beta"));
            })
            .Join(new StepValuesArgs(correlation, "join-verify"), JoinPolicy.AllSucceeded)
            .Named("join-step")
            .Then(new StepValuesArgs(correlation, "after-join-verify"))
            .Named("after-join");

        var workflowId = await scheduler.EnqueueAsync(builder.Build(), ct);
        var completed = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
            scheduler,
            workflowId,
            _WaitBudget,
            ct
        );

        completed.Status.Should().Be(JobWorkflowStatus.Succeeded);

        // Branch reading its own row via scalar GetStepResultAsync(FanOutGroupKey) is authorized (InProgress / Missing).
        probe.BranchOwnRead.Should().NotBeNull();
        probe.BranchOwnRead!.Availability.Should().Be(JobValueAvailability.Missing);
        probe.BranchOwnRead.Status.Should().Be(JobStatus.InProgress);

        // Scalar read of a group key from the join is refused.
        probe.JoinScalarGroupRead.Should().NotBeNull();
        probe.JoinScalarGroupRead!.Availability.Should().Be(JobValueAvailability.Missing);
        probe.JoinScalarGroupRead.Status.Should().BeNull();

        // Ordered join branch results match GetJoinBranchesAsync order and preserve branch labels.
        probe.JoinBranchResults.Should().HaveCount(2);
        probe.JoinBranchResults.Should().Equal(probe.JoinBranches, static (result, branch) => result.Id == branch.Id);
        probe
            .JoinBranchResults.Single(x => string.Equals(x.Label, "alpha", StringComparison.Ordinal))
            .Value.Should()
            .Be(new BranchOutputDto("alpha", 10));
        probe
            .JoinBranchResults.Single(x => string.Equals(x.Label, "beta", StringComparison.Ordinal))
            .Value.Should()
            .Be(new BranchOutputDto("beta", 20));
        probe
            .JoinBranchResultsV2.Should()
            .HaveCount(2)
            .And.OnlyContain(x => x.Availability == JobValueAvailability.Incompatible);

        // Post-join descendant can also read the same fan-out group.
        probe.AfterJoinBranchResults.Should().HaveCount(2);
        probe
            .AfterJoinBranchResults.Should()
            .Equal(probe.JoinBranchResults, static (after, join) => after.Id == join.Id);
    }

    public static async Task CheckpointsSurviveRetryRequeueAndClearOnSuccessAndOwnerDeleteAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = _Store(services);
        var observer = services.GetService<JobStateObserver>();
        var correlation = Guid.NewGuid().ToString("N");
        var probe = StepValuesTestModule.RegisterRun(correlation);

        // 1. Standalone job saves checkpoint on attempt 1 (fails), reads on attempt 2 (fails out of retries -> Failed).
        var jobId = await scheduler.EnqueueAsync(
            new StepValuesArgs(correlation, "checkpoint-fail-twice-then-succeed"),
            new JobOptions { Retries = 1, RetryIntervals = [0] },
            ct
        );

        await _WaitForJobStatusAsync(store, observer, jobId, JobStatus.Failed, _WaitBudget, ct);
        probe.CheckpointAttemptCount.Should().Be(2);
        probe.CheckpointSeenOnAttempt2.Should().Be(new CheckpointDto(1));

        // Checkpoint must still exist while Failed.
        (await store.GetJobCheckpointAsync(JobValueOwnerKind.TimeJob, jobId, CursorCheckpointKey.Name, ct))
            .Should()
            .NotBeNull();

        // Requeue and finish: attempt 3 sees checkpoint from attempt 2 and succeeds -> checkpoint cleared atomically.
        (await scheduler.RequeueAsync(jobId, ct)).Should().Be(JobRequeueOutcome.Requeued);
        await _WaitForJobTerminalSuccessAsync(store, observer, jobId, _WaitBudget, ct);

        probe.CheckpointSeenOnAttempt3.Should().Be(new CheckpointDto(2));
        (await store.GetJobCheckpointAsync(JobValueOwnerKind.TimeJob, jobId, CursorCheckpointKey.Name, ct))
            .Should()
            .BeNull("checkpoints must be cleared atomically when the job succeeds");

        // 2. Owner deletion cleanup for a failed time job carrying a checkpoint.
        var deleteCorrelation = Guid.NewGuid().ToString("N");
        StepValuesTestModule.RegisterRun(deleteCorrelation);
        var deleteJobId = await scheduler.EnqueueAsync(
            new StepValuesArgs(deleteCorrelation, "checkpoint-and-fail"),
            new JobOptions { Retries = 0 },
            ct
        );
        await _WaitForJobStatusAsync(store, observer, deleteJobId, JobStatus.Failed, _WaitBudget, ct);
        (await store.GetJobCheckpointAsync(JobValueOwnerKind.TimeJob, deleteJobId, CursorCheckpointKey.Name, ct))
            .Should()
            .NotBeNull();

        (await store.RemoveTimeJobsAsync([deleteJobId], ct)).Should().Be(1);
        (await store.GetJobCheckpointAsync(JobValueOwnerKind.TimeJob, deleteJobId, CursorCheckpointKey.Name, ct))
            .Should()
            .BeNull("deleting a time job must remove its JobValues rows in the same transaction");

        // 3. Finished workflow deletion removes step results.
        var wfCorrelation = Guid.NewGuid().ToString("N");
        StepValuesTestModule.RegisterRun(wfCorrelation);
        var wfBuilder = JobWorkflow.Start(new StepValuesArgs(wfCorrelation, "produce-one")).Named("delete-wf");
        wfBuilder.Root.Named(StepOneKey).Then(new StepValuesArgs(wfCorrelation, "produce-unset")).Named("reader-step");
        var wfId = await scheduler.EnqueueAsync(wfBuilder.Build(), ct);
        await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(scheduler, wfId, _WaitBudget, ct);

        var wfRoot = (await store.GetTimeJobByIdAsync(wfId, ct))!;
        var wfChildId = wfRoot.Children.Single().Id;

        var storedBeforeDelete = await store.ReadWorkflowStepResultAsync(
            wfId,
            wfChildId,
            callerTenantId: null,
            rejectCrossTenant: false,
            StepOneKey.Name,
            ct
        );
        storedBeforeDelete.Authorized.Should().BeTrue();
        storedBeforeDelete.Payload.Should().NotBeNull();
        storedBeforeDelete.SavedAt.Should().NotBeNull();

        // Remove the finished workflow via its root ID and confirm JobValues rows are gone.
        (await store.RemoveTimeJobsAsync([wfId], ct)).Should().BePositive();
        var afterDelete = await store.ReadWorkflowStepResultAsync(
            wfId,
            wfChildId,
            callerTenantId: null,
            rejectCrossTenant: false,
            StepOneKey.Name,
            ct
        );
        afterDelete.Authorized.Should().BeFalse();
        afterDelete.Payload.Should().BeNull();
    }

    public static async Task OwnerDeletionWorkReplacementAndFencedPersistenceInvariantsAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var store = _Store(services);
        var timeProvider = services.GetRequiredService<TimeProvider>();
        var now = timeProvider.GetUtcNow();

        // 1. Cron definition delete removes occurrence checkpoints in the same transaction.
        var cronId = Guid.NewGuid();
        var cron = new CronJobEntity
        {
            Id = cronId,
            Function = StepValuesTestModule.StepFunction,
            ContractVersion = JobContract.InitialVersion,
            Expression = "0 0 1 1 *",
        };
        await store.InsertCronJobsAsync([cron], ct);

        var occId = Guid.NewGuid();
        var occ = new CronJobOccurrenceEntity<CronJobEntity>
        {
            Id = occId,
            CronJobId = cronId,
            Function = StepValuesTestModule.StepFunction,
            ContractVersion = JobContract.InitialVersion,
            ExecutionTime = now.UtcDateTime,
        };
        await store.InsertCronJobOccurrencesAsync([occ], ct);

        var claimedOcc = await store.AcquireImmediateCronOccurrencesAsync([occId], ct);
        claimedOcc.Should().ContainSingle();
        var occGen = claimedOcc[0].Lease.Generation;

        var savedOccCp = await store.SaveJobCheckpointAsync(
            JobValueOwnerKind.CronJobOccurrence,
            occId,
            occGen,
            "Cursor",
            "v1",
            Encoding.UTF8.GetBytes("{\"nextIndex\":7}"),
            maxKeysPerRow: 32,
            ct
        );
        savedOccCp.Should().BeTrue();

        // Ordinal case sensitivity: "Cursor" != "cursor" and version "v1" != "V1".
        (await store.GetJobCheckpointAsync(JobValueOwnerKind.CronJobOccurrence, occId, "cursor", ct))
            .Should()
            .BeNull("checkpoint keys must compare ordinally (case-sensitive)");
        (await store.GetJobCheckpointAsync(JobValueOwnerKind.CronJobOccurrence, occId, "Cursor", ct))
            .Should()
            .NotBeNull();

        // Lost-fence save must return false and write nothing.
        (
            await store.SaveJobCheckpointAsync(
                JobValueOwnerKind.CronJobOccurrence,
                occId,
                occGen + 99,
                "stale",
                "v1",
                Encoding.UTF8.GetBytes("{}"),
                maxKeysPerRow: 32,
                ct
            )
        )
            .Should()
            .BeFalse();
        (await store.GetJobCheckpointAsync(JobValueOwnerKind.CronJobOccurrence, occId, "stale", ct)).Should().BeNull();

        // Per-row key limit enforcement.
        var actExceed = () =>
            store.SaveJobCheckpointAsync(
                JobValueOwnerKind.CronJobOccurrence,
                occId,
                occGen,
                "second",
                "v1",
                Encoding.UTF8.GetBytes("{}"),
                maxKeysPerRow: 1,
                ct
            );
        await actExceed.Should().ThrowAsync<InvalidOperationException>();

        // Delete the cron definition -> cascades occurrence AND deletes occurrence's JobValues in same tx.
        (await store.RemoveCronJobsAsync([cronId], ct)).Should().Be(1);
        (await store.GetJobCheckpointAsync(JobValueOwnerKind.CronJobOccurrence, occId, "Cursor", ct))
            .Should()
            .BeNull("deleting a cron definition must delete its occurrences' JobValues rows");

        // 1b. Conditional occurrence delete (dashboard path) removes occurrence's JobValues too.
        var cronId2 = Guid.NewGuid();
        await store.InsertCronJobsAsync(
            [
                new CronJobEntity
                {
                    Id = cronId2,
                    Function = StepValuesTestModule.StepFunction,
                    ContractVersion = JobContract.InitialVersion,
                    Expression = "0 0 1 1 *",
                },
            ],
            ct
        );
        var occId2 = Guid.NewGuid();
        await store.InsertCronJobOccurrencesAsync(
            [
                new CronJobOccurrenceEntity<CronJobEntity>
                {
                    Id = occId2,
                    CronJobId = cronId2,
                    Function = StepValuesTestModule.StepFunction,
                    ContractVersion = JobContract.InitialVersion,
                    ExecutionTime = now.UtcDateTime,
                },
            ],
            ct
        );
        var claimedOcc2 = await store.AcquireImmediateCronOccurrencesAsync([occId2], ct);
        claimedOcc2.Should().ContainSingle();
        (
            await store.SaveJobCheckpointAsync(
                JobValueOwnerKind.CronJobOccurrence,
                occId2,
                claimedOcc2[0].Lease.Generation,
                "dash-cp",
                "v1",
                Encoding.UTF8.GetBytes("{\"x\":1}"),
                maxKeysPerRow: 32,
                ct
            )
        )
            .Should()
            .BeTrue();
        var occRelease = new JobExecutionState
        {
            JobId = occId2,
            FunctionName = StepValuesTestModule.StepFunction,
            Type = JobType.CronJobOccurrence,
            ClaimOwner = claimedOcc2[0].Lease.Holder,
            ClaimGeneration = claimedOcc2[0].Lease.Generation,
        };
        occRelease.SetProperty(x => x.Status, JobStatus.Idle).SetProperty(x => x.ReleaseLock, value: true);
        (await store.UpdateCronJobOccurrenceAsync(occRelease, ct)).Should().Be(1);
        var loadedOcc2 = (await store.GetAllCronJobOccurrencesAsync(x => x.Id == occId2, ct)).Single();
        (await store.RemoveCronJobOccurrenceIfUnchangedAsync(occId2, loadedOcc2.ChangedAt, ct)).Should().BeTrue();
        (await store.GetJobCheckpointAsync(JobValueOwnerKind.CronJobOccurrence, occId2, "dash-cp", ct))
            .Should()
            .BeNull("conditional occurrence delete must remove the occurrence's JobValues rows");
        await store.RemoveCronJobsAsync([cronId2], ct);

        // 2. Fresh vs. replayed settlement writes step result ONCE and clears checkpoints atomically.
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var replayCorr = Guid.NewGuid().ToString("N");
        StepValuesTestModule.RegisterRun(replayCorr);
        var replayKey = new JobStepKey<string>("out", "v1");
        var replayBuilder = JobWorkflow.Start(new StepValuesArgs(replayCorr, "produce-unset")).Named("replay-wf");
        replayBuilder.Root.Named(replayKey).Then(new StepValuesArgs(replayCorr, "produce-unset")).Named("reader");
        var wfId = await scheduler.EnqueueAsync(replayBuilder.Build(), ct);
        var jobId = wfId;
        var rootLoaded = (await store.GetTimeJobByIdAsync(wfId, ct))!;
        var readerId = rootLoaded.Children.Single().Id;

        var claimed = await store.AcquireImmediateTimeJobsAsync([jobId], ct);
        claimed.Should().ContainSingle();
        var jobGen = claimed[0].Lease.Generation;

        (
            await store.SaveJobCheckpointAsync(
                JobValueOwnerKind.TimeJob,
                jobId,
                jobGen,
                "cp",
                "v1",
                Encoding.UTF8.GetBytes("1"),
                maxKeysPerRow: 32,
                ct
            )
        )
            .Should()
            .BeTrue();

        var firstSettlement = new JobExecutionState
        {
            JobId = jobId,
            WorkflowId = wfId,
            FunctionName = StepValuesTestModule.StepFunction,
            Type = JobType.TimeJob,
            ClaimOwner = claimed[0].Lease.Holder,
            ClaimGeneration = jobGen,
        };
        firstSettlement
            .SetProperty(x => x.Status, JobStatus.Succeeded)
            .SetProperty(x => x.ExecutedAt, now)
            .SetProperty(x => x.ElapsedTime, 5L)
            .SetProperty(
                x => x.AttemptEnd,
                new JobAttemptEnd { Outcome = JobAttemptOutcome.Succeeded, EndedAt = now.UtcDateTime }
            )
            .SetProperty(
                x => x.PendingStepResult,
                new JobPendingStepResult
                {
                    Name = "out",
                    Version = "v1",
                    Payload = Encoding.UTF8.GetBytes("\"first\""),
                }
            );

        (await store.UpdateTimeJobAsync(firstSettlement, ct)).Should().Be(1);
        (await store.GetJobCheckpointAsync(JobValueOwnerKind.TimeJob, jobId, "cp", ct))
            .Should()
            .BeNull("fresh Succeeded must clear checkpoints");

        var afterFirst = await store.ReadWorkflowStepResultAsync(
            wfId,
            readerId,
            callerTenantId: null,
            rejectCrossTenant: false,
            "out",
            ct
        );
        afterFirst.Authorized.Should().BeTrue();
        Encoding.UTF8.GetString(afterFirst.Payload!).Should().Be("\"first\"");
        afterFirst.SavedAt.Should().NotBeNull();
        var firstSavedAt = afterFirst.SavedAt!.Value;

        // Replay the same generation settlement with a different payload -> returns 1 and writes NOTHING.
        var replayedSettlement = new JobExecutionState
        {
            JobId = jobId,
            WorkflowId = wfId,
            FunctionName = StepValuesTestModule.StepFunction,
            Type = JobType.TimeJob,
            ClaimOwner = claimed[0].Lease.Holder,
            ClaimGeneration = jobGen,
        };
        replayedSettlement
            .SetProperty(x => x.Status, JobStatus.Succeeded)
            .SetProperty(x => x.ExecutedAt, now.AddSeconds(5))
            .SetProperty(x => x.ElapsedTime, 9L)
            .SetProperty(
                x => x.AttemptEnd,
                new JobAttemptEnd { Outcome = JobAttemptOutcome.Succeeded, EndedAt = now.AddSeconds(5).UtcDateTime }
            )
            .SetProperty(
                x => x.PendingStepResult,
                new JobPendingStepResult
                {
                    Name = "out",
                    Version = "v1",
                    Payload = Encoding.UTF8.GetBytes("\"second\""),
                }
            );

        (await store.UpdateTimeJobAsync(replayedSettlement, ct)).Should().Be(1);

        var afterReplay = await store.ReadWorkflowStepResultAsync(
            wfId,
            readerId,
            callerTenantId: null,
            rejectCrossTenant: false,
            "out",
            ct
        );
        Encoding
            .UTF8.GetString(afterReplay.Payload!)
            .Should()
            .Be("\"first\"", "replayed settlement must not overwrite step results");
        afterReplay.SavedAt.Should().Be(firstSavedAt);
        (await store.GetTimeJobAttemptsAsync(jobId, ct))
            .Should()
            .ContainSingle("replayed settlement must not append a duplicate attempt record");

        // 3. In-place edit replacing Request clears checkpoints; non-work edit preserves checkpoints.
        var editJobId = Guid.NewGuid();
        var editJob = new TimeJobEntity
        {
            Id = editJobId,
            Function = StepValuesTestModule.StepFunction,
            ContractVersion = JobContract.InitialVersion,
            Request = Encoding.UTF8.GetBytes("{\"a\":1}"),
            ExecutionTime = now.UtcDateTime,
        };
        await store.AddTimeJobsAsync([editJob], ct);
        var claimedEdit = await store.AcquireImmediateTimeJobsAsync([editJobId], ct);
        claimedEdit.Should().ContainSingle();
        (
            await store.SaveJobCheckpointAsync(
                JobValueOwnerKind.TimeJob,
                editJobId,
                claimedEdit[0].Lease.Generation,
                "cp",
                "v1",
                Encoding.UTF8.GetBytes("1"),
                maxKeysPerRow: 32,
                ct
            )
        )
            .Should()
            .BeTrue();

        // Release back to Idle (simulating a retry / hand-back that keeps checkpoints).
        var releaseState = new JobExecutionState
        {
            JobId = editJobId,
            FunctionName = StepValuesTestModule.StepFunction,
            Type = JobType.TimeJob,
            ClaimOwner = claimedEdit[0].Lease.Holder,
            ClaimGeneration = claimedEdit[0].Lease.Generation,
        };
        releaseState.SetProperty(x => x.Status, JobStatus.Idle).SetProperty(x => x.ReleaseLock, value: true);
        (await store.UpdateTimeJobAsync(releaseState, ct)).Should().Be(1);

        // Metadata-only edit (Description) keeps checkpoint.
        var loaded1 = (await store.GetTimeJobByIdAsync(editJobId, ct))!;
        loaded1.Description = "metadata-only";
        (await store.UpdateTimeJobsAsync([loaded1], ct)).Should().Be(1);
        (await store.GetJobCheckpointAsync(JobValueOwnerKind.TimeJob, editJobId, "cp", ct))
            .Should()
            .NotBeNull("changing Description alone must preserve checkpoints");

        // Work-changing edit (Request) clears checkpoint in the same transaction.
        var loaded2 = (await store.GetTimeJobByIdAsync(editJobId, ct))!;
        loaded2.Request = Encoding.UTF8.GetBytes("{\"a\":2}");
        (await store.UpdateTimeJobsAsync([loaded2], ct)).Should().Be(1);
        (await store.GetJobCheckpointAsync(JobValueOwnerKind.TimeJob, editJobId, "cp", ct))
            .Should()
            .BeNull("changing Request in place must clear checkpoints");
    }

    public static async Task JobContextFailBypassesRetriesAndCatchingMiddlewareAndTriggersCatchAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = _Store(services);
        var correlation = Guid.NewGuid().ToString("N");
        var probe = StepValuesTestModule.RegisterRun(correlation);

        var builder = JobWorkflow
            .Start(
                new StepValuesArgs(correlation, "fail-with-swallow"),
                new JobOptions { Retries = 3, RetryIntervals = [0, 0, 0] }
            )
            .Named("fail-and-catch");
        builder.Root.Named("failing-step").Catch(new StepValuesArgs(correlation, "catch-handler")).Named("recovery");

        var workflowId = await scheduler.EnqueueAsync(builder.Build(), ct);
        var completed = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
            scheduler,
            workflowId,
            _WaitBudget,
            ct
        );

        completed.Status.Should().Be(JobWorkflowStatus.Succeeded);
        probe
            .FailStepAttemptCount.Should()
            .Be(1, "JobContext.Fail must bypass every retry even when middleware swallows");
        probe.CatchRan.Should().BeTrue();

        var rootRow = (await store.GetTimeJobByIdAsync(workflowId, ct))!;
        rootRow.Status.Should().Be(JobStatus.Failed);
        rootRow.FailureFingerprint.Should().Be(JobFailureFingerprints.IntentionalFailure);

        // Standalone job: accepted durable cancellation beats JobContext.Fail.
        var observer = services.GetService<JobStateObserver>();
        var cancelThenFailCorrelation = Guid.NewGuid().ToString("N");
        StepValuesTestModule.RegisterRun(cancelThenFailCorrelation);
        var cancelThenFailId = await scheduler.EnqueueAsync(
            new StepValuesArgs(cancelThenFailCorrelation, "request-cancel-then-fail"),
            new JobOptions { Retries = 0 },
            ct
        );
        await _WaitForJobStatusAsync(store, observer, cancelThenFailId, JobStatus.Cancelled, _WaitBudget, ct);

        // Standalone job: ordinary handler ignoring cancellation and throwing keeps its natural Failed status.
        var cancelThenThrowCorrelation = Guid.NewGuid().ToString("N");
        StepValuesTestModule.RegisterRun(cancelThenThrowCorrelation);
        var cancelThenThrowId = await scheduler.EnqueueAsync(
            new StepValuesArgs(cancelThenThrowCorrelation, "request-cancel-then-throw"),
            new JobOptions { Retries = 0 },
            ct
        );
        await _WaitForJobStatusAsync(store, observer, cancelThenThrowId, JobStatus.Failed, _WaitBudget, ct);
    }

    private static IJobPersistenceProvider<TimeJobEntity, CronJobEntity> _Store(IServiceProvider services) =>
        services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

    private static async Task _WaitForJobStatusAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        JobStateObserver? observer,
        Guid jobId,
        JobStatus expectedStatus,
        TimeSpan budget,
        CancellationToken ct
    )
    {
        if (observer is not null)
        {
            await observer.WaitForStatusAsync(jobId, expectedStatus, budget, ct).ConfigureAwait(false);
            return;
        }

        await Eventually
            .UntilAsync(
                async token =>
                    (await store.GetTimeJobByIdAsync(jobId, token).ConfigureAwait(false))?.Status == expectedStatus,
                timeout: budget,
                cancellationToken: ct
            )
            .ConfigureAwait(false);
    }

    private static async Task _WaitForJobTerminalSuccessAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        JobStateObserver? observer,
        Guid jobId,
        TimeSpan budget,
        CancellationToken ct
    )
    {
        if (observer is not null)
        {
            await observer
                .WaitForAsync(t => t.JobId == jobId && t.Status is JobStatus.Succeeded or JobStatus.DueDone, budget, ct)
                .ConfigureAwait(false);
            return;
        }

        await Eventually
            .UntilAsync(
                async token =>
                    (await store.GetTimeJobByIdAsync(jobId, token).ConfigureAwait(false))?.Status
                        is JobStatus.Succeeded
                            or JobStatus.DueDone,
                timeout: budget,
                cancellationToken: ct
            )
            .ConfigureAwait(false);
    }
}

public sealed record StepValuesArgs(string Correlation, string Mode);

public sealed record StepOutputDto(string Code, int Count);

public sealed record BranchOutputDto(string Branch, int Score);

public sealed record CheckpointDto(int Cursor);

public sealed class StepValuesRunProbe
{
    public JobStepResult<StepOutputDto>? StepOneRead { get; set; }

    public JobStepResult<StepOutputDto>? StepOneV2Read { get; set; }

    public JobStepResult<string?>? NullableRead { get; set; }

    public JobStepResult<StepOutputDto>? UnsetRead { get; set; }

    public JobStepResult<StepOutputDto>? UnknownRead { get; set; }

    public JobStepResult<StepOutputDto>? LaterRead { get; set; }

    public JobStepResult<BranchOutputDto>? BranchOwnRead { get; set; }

    public JobStepResult<BranchOutputDto>? JoinScalarGroupRead { get; set; }

    public IReadOnlyList<JobJoinBranch> JoinBranches { get; set; } = [];

    public IReadOnlyList<JobJoinBranchResult<BranchOutputDto>> JoinBranchResults { get; set; } = [];

    public IReadOnlyList<JobJoinBranchResult<BranchOutputDto>> JoinBranchResultsV2 { get; set; } = [];

    public IReadOnlyList<JobJoinBranchResult<BranchOutputDto>> AfterJoinBranchResults { get; set; } = [];

    private int _checkpointAttemptCount;
    private int _failStepAttemptCount;

    public int CheckpointAttemptCount => Volatile.Read(ref _checkpointAttemptCount);

    public int IncrementCheckpointAttemptCount() => Interlocked.Increment(ref _checkpointAttemptCount);

    public CheckpointDto? CheckpointSeenOnAttempt2 { get; set; }

    public CheckpointDto? CheckpointSeenOnAttempt3 { get; set; }

    public int FailStepAttemptCount => Volatile.Read(ref _failStepAttemptCount);

    public int IncrementFailStepAttemptCount() => Interlocked.Increment(ref _failStepAttemptCount);

    public bool CatchRan { get; set; }
}

/// <summary>
/// Test execute middleware that intentionally swallows <see cref="JobFailedException"/> when running the
/// <c>fail-with-swallow</c> mode, proving that attempt-local fatal verdicts beat catching middleware.
/// </summary>
public sealed class SwallowingFailMiddleware : IJobExecuteMiddleware
{
    public async Task InvokeAsync(
        JobExecuteContext context,
        JobExecuteNext next,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            await next(cancellationToken).ConfigureAwait(false);
        }
        catch (JobFailedException)
            when (string.Equals(context.FunctionContext.StepName, "failing-step", StringComparison.Ordinal))
        {
            // Intentionally swallow to prove the executor's attempt-local fatal verdict still fails the attempt.
        }
    }
}

/// <summary>Module registering step-value test functions for cross-store conformance tests.</summary>
public sealed class StepValuesTestModule : IJobsModule
{
    public const string StepFunction = "test.step-values.step";

    private static readonly ConcurrentDictionary<string, StepValuesRunProbe> _Runs = new(StringComparer.Ordinal);

    public static StepValuesRunProbe RegisterRun(string correlation)
    {
        var probe = new StepValuesRunProbe();
        _Runs[correlation] = probe;
        return probe;
    }

    public static void Register(JobsCatalogBuilder catalog)
    {
        catalog.AddFunctions(
            new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
            {
                [StepFunction] = new()
                {
                    CronExpression = string.Empty,
                    Priority = JobPriority.Normal,
                    Delegate = static async (_, ctx, ct) =>
                    {
                        var args = (
                            await JobsRequestProvider.GetRequestAsync<StepValuesArgs>(ctx, ct).ConfigureAwait(false)
                        )!;
                        _Runs.TryGetValue(args.Correlation, out var probe);

                        switch (args.Mode)
                        {
                            case "produce-one":
                                ctx.SetResult(JobsStepValuesScenarios.StepOneKey, new StepOutputDto("ok", 42));
                                break;

                            case "produce-null":
                                ctx.SetResult(JobsStepValuesScenarios.NullableStepKey, null);
                                break;

                            case "produce-unset":
                                // Intentionally completes without SetResult.
                                break;

                            case "produce-later":
                                ctx.SetResult(JobsStepValuesScenarios.LaterStepKey, new StepOutputDto("later", 99));
                                break;

                            case "verify-reads":
                                if (probe is not null)
                                {
                                    probe.StepOneRead = await ctx.GetStepResultAsync(
                                            JobsStepValuesScenarios.StepOneKey,
                                            ct
                                        )
                                        .ConfigureAwait(false);
                                    probe.StepOneV2Read = await ctx.GetStepResultAsync(
                                            JobsStepValuesScenarios.StepOneV2Key,
                                            ct
                                        )
                                        .ConfigureAwait(false);
                                    probe.NullableRead = await ctx.GetStepResultAsync(
                                            JobsStepValuesScenarios.NullableStepKey,
                                            ct
                                        )
                                        .ConfigureAwait(false);
                                    probe.UnsetRead = await ctx.GetStepResultAsync(
                                            JobsStepValuesScenarios.UnsetStepKey,
                                            ct
                                        )
                                        .ConfigureAwait(false);
                                    probe.UnknownRead = await ctx.GetStepResultAsync(
                                            new JobStepKey<StepOutputDto>("does.not.exist", "v1"),
                                            ct
                                        )
                                        .ConfigureAwait(false);
                                    probe.LaterRead = await ctx.GetStepResultAsync(
                                            JobsStepValuesScenarios.LaterStepKey,
                                            ct
                                        )
                                        .ConfigureAwait(false);
                                }

                                break;

                            case "branch-alpha":
                                probe?.BranchOwnRead = await ctx.GetStepResultAsync(
                                        JobsStepValuesScenarios.FanOutGroupKey,
                                        ct
                                    )
                                    .ConfigureAwait(false);

                                ctx.SetResult(JobsStepValuesScenarios.FanOutGroupKey, new BranchOutputDto("alpha", 10));
                                break;

                            case "branch-beta":
                                var rootOut = await ctx.GetStepResultAsync(JobsStepValuesScenarios.StepOneKey, ct)
                                    .ConfigureAwait(false);
                                rootOut.IsAvailable.Should().BeTrue();
                                ctx.SetResult(JobsStepValuesScenarios.FanOutGroupKey, new BranchOutputDto("beta", 20));
                                break;

                            case "join-verify":
                                if (probe is not null)
                                {
                                    probe.JoinScalarGroupRead = await ctx.GetStepResultAsync(
                                            JobsStepValuesScenarios.FanOutGroupKey,
                                            ct
                                        )
                                        .ConfigureAwait(false);
                                    probe.JoinBranches = await ctx.GetJoinBranchesAsync(ct).ConfigureAwait(false);
                                    probe.JoinBranchResults = await ctx.GetJoinBranchResultsAsync(
                                            JobsStepValuesScenarios.FanOutGroupKey,
                                            ct
                                        )
                                        .ConfigureAwait(false);
                                    probe.JoinBranchResultsV2 = await ctx.GetJoinBranchResultsAsync(
                                            JobsStepValuesScenarios.FanOutGroupV2Key,
                                            ct
                                        )
                                        .ConfigureAwait(false);
                                }

                                break;

                            case "after-join-verify":
                                probe?.AfterJoinBranchResults = await ctx.GetJoinBranchResultsAsync(
                                        JobsStepValuesScenarios.FanOutGroupKey,
                                        ct
                                    )
                                    .ConfigureAwait(false);

                                break;

                            case "checkpoint-fail-twice-then-succeed":
                                var attempt = probe?.IncrementCheckpointAttemptCount() ?? 1;
                                var cp = await ctx.GetCheckpointAsync(JobsStepValuesScenarios.CursorCheckpointKey, ct)
                                    .ConfigureAwait(false);
                                if (attempt == 1)
                                {
                                    cp.Availability.Should().Be(JobValueAvailability.Missing);
                                    await ctx.SaveCheckpointAsync(
                                            JobsStepValuesScenarios.CursorCheckpointKey,
                                            new CheckpointDto(1),
                                            ct
                                        )
                                        .ConfigureAwait(false);
                                    throw new InvalidOperationException("transient-1");
                                }

                                if (attempt == 2)
                                {
                                    if (probe is not null && cp.TryGetValue(out var seen2))
                                    {
                                        probe.CheckpointSeenOnAttempt2 = seen2;
                                    }

                                    await ctx.SaveCheckpointAsync(
                                            JobsStepValuesScenarios.CursorCheckpointKey,
                                            new CheckpointDto(2),
                                            ct
                                        )
                                        .ConfigureAwait(false);
                                    throw new InvalidOperationException("transient-2");
                                }

                                if (probe is not null && cp.TryGetValue(out var seen3))
                                {
                                    probe.CheckpointSeenOnAttempt3 = seen3;
                                }

                                break;

                            case "checkpoint-and-fail":
                                await ctx.SaveCheckpointAsync(
                                        JobsStepValuesScenarios.CursorCheckpointKey,
                                        new CheckpointDto(99),
                                        ct
                                    )
                                    .ConfigureAwait(false);
                                ctx.Fail("intentional terminal failure retaining checkpoint until delete");
                                break;

                            case "fail-with-swallow":
                                probe?.IncrementFailStepAttemptCount();

                                ctx.Fail("permanent business refusal");
                                break;

                            case "catch-handler":
                                probe?.CatchRan = true;
                                break;

                            case "request-cancel-then-fail":
                                await ctx.RequestCancellationAsync(CancellationToken.None).ConfigureAwait(false);
                                ctx.Fail("fail after cancel request must settle Cancelled");
                                break;

                            case "request-cancel-then-throw":
                                await ctx.RequestCancellationAsync(CancellationToken.None).ConfigureAwait(false);
                                throw new InvalidOperationException(
                                    "ordinary error ignoring cancellation stays Failed"
                                );
                        }
                    },
                    MaxConcurrency = 0,
                    JobType = typeof(StepValuesJob),
                },
            }
        );

        catalog.AddDescriptors(
            new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
            {
                [StepFunction] = new(StepFunction, typeof(StepValuesArgs), string.Empty, JobPriority.Normal, 0),
            }
        );

        catalog.AddExecuteMiddleware(
            "test:step-values:swallow-fail",
            StepFunction,
            JobMiddlewarePriority.Default,
            static (context, next, ct) => new SwallowingFailMiddleware().InvokeAsync(context, next, ct)
        );
    }

    public sealed class StepValuesJob : IJob<StepValuesArgs>
    {
        public ValueTask ExecuteAsync(JobContext<StepValuesArgs> context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }
}
