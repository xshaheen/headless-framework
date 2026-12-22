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

        var builder = JobWorkflow.Named("sequential-results").Start(new StepValuesArgs(correlation, "produce-one"));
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

        var builder = JobWorkflow.Named("typed-fanout").Start(new StepValuesArgs(correlation, "produce-one"));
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
        var wfBuilder = JobWorkflow.Named("delete-wf").Start(new StepValuesArgs(wfCorrelation, "produce-one"));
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
        var replayBuilder = JobWorkflow.Named("replay-wf").Start(new StepValuesArgs(replayCorr, "produce-unset"));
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
            .Named("fail-and-catch")
            .Start(
                new StepValuesArgs(correlation, "fail-with-swallow"),
                new JobOptions { Retries = 3, RetryIntervals = [0, 0, 0] }
            );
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

    public static async Task StaleWorkerFencedWritesCannotCorruptResultsOrCheckpointsAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = _Store(services);
        var timeProvider = services.GetRequiredService<TimeProvider>();
        var now = timeProvider.GetUtcNow();

        var corr = Guid.NewGuid().ToString("N");
        StepValuesTestModule.RegisterRun(corr);
        var key = new JobStepKey<string>("fenced.out", "v1");
        var wfBuilder = JobWorkflow.Named("fenced-wf").Start(new StepValuesArgs(corr, "produce-unset"));
        wfBuilder.Root.Named(key).Then(new StepValuesArgs(corr, "produce-unset")).Named("reader");
        var wfId = await scheduler.EnqueueAsync(wfBuilder.Build(), ct);
        var rootLoaded = (await store.GetTimeJobByIdAsync(wfId, ct))!;
        var readerId = rootLoaded.Children.Single().Id;

        // Worker A acquires generation G1 and saves checkpoint v1.
        var claimA = await store.AcquireImmediateTimeJobsAsync([wfId], ct);
        claimA.Should().ContainSingle();
        var genA = claimA[0].Lease.Generation;
        var ownerA = claimA[0].Lease.Holder;

        (
            await store.SaveJobCheckpointAsync(
                JobValueOwnerKind.TimeJob,
                wfId,
                genA,
                "cursor",
                "v1",
                Encoding.UTF8.GetBytes("{\"page\":1}"),
                maxKeysPerRow: 32,
                ct
            )
        )
            .Should()
            .BeTrue();

        // Release G1 back to Idle so Worker B acquires a newer generation G2 > G1.
        var releaseA = new JobExecutionState
        {
            JobId = wfId,
            WorkflowId = wfId,
            FunctionName = StepValuesTestModule.StepFunction,
            Type = JobType.TimeJob,
            ClaimOwner = ownerA,
            ClaimGeneration = genA,
        };
        releaseA.SetProperty(x => x.Status, JobStatus.Idle).SetProperty(x => x.ReleaseLock, value: true);
        (await store.UpdateTimeJobAsync(releaseA, ct)).Should().Be(1);

        var claimB = await store.AcquireImmediateTimeJobsAsync([wfId], ct);
        claimB.Should().ContainSingle();
        var genB = claimB[0].Lease.Generation;
        var ownerB = claimB[0].Lease.Holder;
        genB.Should().BeGreaterThan(genA);

        // Worker B advances checkpoint under G2.
        (
            await store.SaveJobCheckpointAsync(
                JobValueOwnerKind.TimeJob,
                wfId,
                genB,
                "cursor",
                "v1",
                Encoding.UTF8.GetBytes("{\"page\":2}"),
                maxKeysPerRow: 32,
                ct
            )
        )
            .Should()
            .BeTrue();

        // Stale Worker A tries both checkpoint overwrite AND Succeeded + step result under stale G1 -> both refused.
        (
            await store.SaveJobCheckpointAsync(
                JobValueOwnerKind.TimeJob,
                wfId,
                genA,
                "cursor",
                "v1",
                Encoding.UTF8.GetBytes("{\"page\":999}"),
                maxKeysPerRow: 32,
                ct
            )
        )
            .Should()
            .BeFalse("stale generation must not overwrite active worker's checkpoint");

        var staleSettle = new JobExecutionState
        {
            JobId = wfId,
            WorkflowId = wfId,
            FunctionName = StepValuesTestModule.StepFunction,
            Type = JobType.TimeJob,
            ClaimOwner = ownerA,
            ClaimGeneration = genA,
        };
        staleSettle
            .SetProperty(x => x.Status, JobStatus.Succeeded)
            .SetProperty(x => x.ExecutedAt, now)
            .SetProperty(x => x.ElapsedTime, 1L)
            .SetProperty(
                x => x.PendingStepResult,
                new JobPendingStepResult
                {
                    Name = key.Name,
                    Version = key.Version,
                    Payload = Encoding.UTF8.GetBytes("\"stale-a\""),
                }
            );
        (await store.UpdateTimeJobAsync(staleSettle, ct))
            .Should()
            .Be(0, "stale generation must not settle or persist a step result");

        // Verify Worker B's checkpoint is untouched and no step result was written.
        var cpAfterStale = await store.GetJobCheckpointAsync(JobValueOwnerKind.TimeJob, wfId, "cursor", ct);
        cpAfterStale.Should().NotBeNull();
        Encoding.UTF8.GetString(cpAfterStale!.Payload).Should().Be("{\"page\":2}");
        var stepBeforeB = await store.ReadWorkflowStepResultAsync(
            wfId,
            readerId,
            callerTenantId: null,
            rejectCrossTenant: false,
            key.Name,
            ct
        );
        stepBeforeB.Authorized.Should().BeTrue();
        stepBeforeB.Payload.Should().BeNull();

        // Concurrent checkpoint writes under the active generation G2 serialize cleanly without errors or lost keys.
        var concurrentTasks = Enumerable
            .Range(0, 6)
            .Select(i =>
                store.SaveJobCheckpointAsync(
                    JobValueOwnerKind.TimeJob,
                    wfId,
                    genB,
                    i % 2 == 0 ? "cursor" : $"shard-{i}",
                    "v1",
                    Encoding.UTF8.GetBytes($"{{\"page\":{10 + i}}}"),
                    maxKeysPerRow: 32,
                    ct
                )
            )
            .ToArray();
        var concurrentResults = await Task.WhenAll(concurrentTasks);
        concurrentResults.Should().OnlyContain(static saved => saved);

        // Worker B settles Succeeded under G2 -> persists step result and clears all checkpoints atomically.
        var settleB = new JobExecutionState
        {
            JobId = wfId,
            WorkflowId = wfId,
            FunctionName = StepValuesTestModule.StepFunction,
            Type = JobType.TimeJob,
            ClaimOwner = ownerB,
            ClaimGeneration = genB,
        };
        settleB
            .SetProperty(x => x.Status, JobStatus.Succeeded)
            .SetProperty(x => x.ExecutedAt, now)
            .SetProperty(x => x.ElapsedTime, 2L)
            .SetProperty(
                x => x.PendingStepResult,
                new JobPendingStepResult
                {
                    Name = key.Name,
                    Version = key.Version,
                    Payload = Encoding.UTF8.GetBytes("\"winner-b\""),
                }
            );
        (await store.UpdateTimeJobAsync(settleB, ct)).Should().Be(1);

        // Post-completion stale attempts from G1 are still rejected and cannot resurrect checkpoints or alter result.
        (
            await store.SaveJobCheckpointAsync(
                JobValueOwnerKind.TimeJob,
                wfId,
                genA,
                "cursor",
                "v1",
                Encoding.UTF8.GetBytes("{\"page\":0}"),
                maxKeysPerRow: 32,
                ct
            )
        )
            .Should()
            .BeFalse();
        (await store.UpdateTimeJobAsync(staleSettle, ct)).Should().Be(0);

        (await store.GetJobCheckpointAsync(JobValueOwnerKind.TimeJob, wfId, "cursor", ct)).Should().BeNull();
        (await store.GetJobCheckpointAsync(JobValueOwnerKind.TimeJob, wfId, "shard-1", ct)).Should().BeNull();
        var finalRead = await store.ReadWorkflowStepResultAsync(
            wfId,
            readerId,
            callerTenantId: null,
            rejectCrossTenant: false,
            key.Name,
            ct
        );
        Encoding.UTF8.GetString(finalRead.Payload!).Should().Be("\"winner-b\"");
    }

    public static async Task ConcurrentBranchCompletionsScheduleJoinExactlyOnceWithAllResultsAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = _Store(services);
        var correlation = Guid.NewGuid().ToString("N");
        const int branchCount = 6;
        var probe = StepValuesTestModule.RegisterRun(correlation, branchBarrierCount: branchCount);

        var builder = JobWorkflow.Named("concurrent-join-wf").Start(new StepValuesArgs(correlation, "produce-one"));
        builder
            .Root.Named(StepOneKey)
            .FanOut(FanOutGroupKey, branches =>
            {
                for (var i = 0; i < branchCount; i++)
                {
                    var label = $"b-{i}";
                    branches.Add(new StepValuesArgs(correlation, $"barrier-branch:{label}:{i + 1}"), b =>
                        b.Named(label)
                    );
                }
            })
            .Join(new StepValuesArgs(correlation, "join-count-and-verify"), JoinPolicy.AllSucceeded)
            .Named("join-once");

        var workflowId = await scheduler.EnqueueAsync(builder.Build(), ct);
        var completed = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
            scheduler,
            workflowId,
            _WaitBudget,
            ct
        );

        completed.Status.Should().Be(JobWorkflowStatus.Succeeded);
        probe
            .JoinExecutionCount.Should()
            .Be(1, "concurrent branch completions must schedule and run the join exactly once");
        probe.JoinBranchResults.Should().HaveCount(branchCount);
        probe.JoinBranchResults.Select(static x => x.Id).Should().BeInAscendingOrder();
        probe.JoinBranchResults.Should().OnlyContain(static x => x.Availability == JobValueAvailability.Available);
        probe.JoinBranchResults.Select(static x => x.Value!.Score).Order().Should().Equal([1, 2, 3, 4, 5, 6]);

        var rootRow = (await store.GetTimeJobByIdAsync(workflowId, ct))!;
        var joinRow = rootRow.Children.Single(static x => x.JoinPolicy is not null);
        (await store.GetTimeJobAttemptsAsync(joinRow.Id, ct))
            .Should()
            .ContainSingle("join row must have exactly one persisted attempt");
    }

    public static async Task ResultsAndCheckpointsAreIsolatedAcrossInstancesBranchesAndExecutionsAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = _Store(services);
        var timeProvider = services.GetRequiredService<TimeProvider>();

        var corrA = Guid.NewGuid().ToString("N");
        var corrB = Guid.NewGuid().ToString("N");
        var probeA = StepValuesTestModule.RegisterRun(corrA);
        var probeB = StepValuesTestModule.RegisterRun(corrB);

        var wfABuilder = JobWorkflow.Named("iso-wf").Start(new StepValuesArgs(corrA, "produce-tagged:A:100"));
        wfABuilder
            .Root.Named(StepOneKey)
            .FanOut(FanOutGroupKey, branches =>
            {
                branches.Add(new StepValuesArgs(corrA, "isolated-branch:a1:11"), b => b.Named("a1"));
                branches.Add(new StepValuesArgs(corrA, "isolated-branch:a2:12"), b => b.Named("a2"));
            })
            .Join(new StepValuesArgs(corrA, "join-verify"), JoinPolicy.AllSucceeded)
            .Named("join-a");

        var wfBBuilder = JobWorkflow.Named("iso-wf").Start(new StepValuesArgs(corrB, "produce-tagged:B:200"));
        wfBBuilder
            .Root.Named(StepOneKey)
            .FanOut(FanOutGroupKey, branches =>
            {
                branches.Add(new StepValuesArgs(corrB, "isolated-branch:b1:21"), b => b.Named("b1"));
                branches.Add(new StepValuesArgs(corrB, "isolated-branch:b2:22"), b => b.Named("b2"));
            })
            .Join(new StepValuesArgs(corrB, "join-verify"), JoinPolicy.AllSucceeded)
            .Named("join-b");

        var wfAId = await scheduler.EnqueueAsync(wfABuilder.Build(), ct);
        var wfBId = await scheduler.EnqueueAsync(wfBBuilder.Build(), ct);

        await Task.WhenAll(
            JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(scheduler, wfAId, _WaitBudget, ct),
            JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(scheduler, wfBId, _WaitBudget, ct)
        );

        probeA
            .JoinBranchResults.Select(static x => x.Value!.Branch)
            .Order(StringComparer.Ordinal)
            .Should()
            .Equal(["a1", "a2"]);
        probeB
            .JoinBranchResults.Select(static x => x.Value!.Branch)
            .Order(StringComparer.Ordinal)
            .Should()
            .Equal(["b1", "b2"]);
        probeA.ObservedRootTags.Should().OnlyContain(static tag => string.Equals(tag, "A", StringComparison.Ordinal));
        probeB.ObservedRootTags.Should().OnlyContain(static tag => string.Equals(tag, "B", StringComparison.Ordinal));

        // Direct cross-workflow step result read must be refused.
        var wfBRoot = (await store.GetTimeJobByIdAsync(wfBId, ct))!;
        var wfBJoinId = wfBRoot.Children.Single(static x => x.JoinPolicy is not null).Id;
        var crossWfRead = await store.ReadWorkflowStepResultAsync(
            wfAId,
            wfBJoinId,
            callerTenantId: null,
            rejectCrossTenant: false,
            StepOneKey.Name,
            ct
        );
        crossWfRead.Authorized.Should().BeFalse();

        // Two cron occurrences of the same definition maintain isolated checkpoints under the same key name.
        var cronId = Guid.NewGuid();
        var now = timeProvider.GetUtcNow();
        await store.InsertCronJobsAsync(
            [
                new CronJobEntity
                {
                    Id = cronId,
                    Function = StepValuesTestModule.StepFunction,
                    ContractVersion = JobContract.InitialVersion,
                    Expression = "0 0 1 1 *",
                },
            ],
            ct
        );
        var occ1Id = Guid.NewGuid();
        var occ2Id = Guid.NewGuid();
        await store.InsertCronJobOccurrencesAsync(
            [
                new CronJobOccurrenceEntity<CronJobEntity>
                {
                    Id = occ1Id,
                    CronJobId = cronId,
                    Function = StepValuesTestModule.StepFunction,
                    ContractVersion = JobContract.InitialVersion,
                    ExecutionTime = now.UtcDateTime.AddHours(1),
                },
                new CronJobOccurrenceEntity<CronJobEntity>
                {
                    Id = occ2Id,
                    CronJobId = cronId,
                    Function = StepValuesTestModule.StepFunction,
                    ContractVersion = JobContract.InitialVersion,
                    ExecutionTime = now.UtcDateTime.AddHours(2),
                },
            ],
            ct
        );

        var claimedOccs = await store.AcquireImmediateCronOccurrencesAsync([occ1Id, occ2Id], ct);
        var occ1Gen = claimedOccs.Single(x => x.Id == occ1Id).Lease.Generation;
        var occ2Gen = claimedOccs.Single(x => x.Id == occ2Id).Lease.Generation;

        (
            await store.SaveJobCheckpointAsync(
                JobValueOwnerKind.CronJobOccurrence,
                occ1Id,
                occ1Gen,
                "cursor",
                "v1",
                Encoding.UTF8.GetBytes("{\"occ\":1}"),
                maxKeysPerRow: 32,
                ct
            )
        )
            .Should()
            .BeTrue();
        (
            await store.SaveJobCheckpointAsync(
                JobValueOwnerKind.CronJobOccurrence,
                occ2Id,
                occ2Gen,
                "cursor",
                "v1",
                Encoding.UTF8.GetBytes("{\"occ\":2}"),
                maxKeysPerRow: 32,
                ct
            )
        )
            .Should()
            .BeTrue();

        Encoding
            .UTF8.GetString(
                (await store.GetJobCheckpointAsync(JobValueOwnerKind.CronJobOccurrence, occ1Id, "cursor", ct))!.Payload
            )
            .Should()
            .Be("{\"occ\":1}");
        Encoding
            .UTF8.GetString(
                (await store.GetJobCheckpointAsync(JobValueOwnerKind.CronJobOccurrence, occ2Id, "cursor", ct))!.Payload
            )
            .Should()
            .Be("{\"occ\":2}");

        await store.RemoveCronJobsAsync([cronId], ct);
    }

    public static async Task RetentionAndCleanupNeverDeleteValuesPrematurelyAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = _Store(services);
        var timeProvider = services.GetRequiredService<TimeProvider>();
        var now = timeProvider.GetUtcNow();

        // 1. Running workflow refuses deletion and preserves already-persisted predecessor step results.
        var corr = Guid.NewGuid().ToString("N");
        StepValuesTestModule.RegisterRun(corr);
        var wfBuilder = JobWorkflow.Named("retain-wf").Start(new StepValuesArgs(corr, "produce-unset"));
        wfBuilder
            .Root.Named(StepOneKey)
            .Then(new StepValuesArgs(corr, "produce-unset"), now.AddHours(2))
            .Named("pending-step");
        var wfId = await scheduler.EnqueueAsync(wfBuilder.Build(), ct);
        var rootRow = (await store.GetTimeJobByIdAsync(wfId, ct))!;
        var childId = rootRow.Children.Single().Id;

        var claimedRoot = await store.AcquireImmediateTimeJobsAsync([wfId], ct);
        var settleRoot = new JobExecutionState
        {
            JobId = wfId,
            WorkflowId = wfId,
            FunctionName = StepValuesTestModule.StepFunction,
            Type = JobType.TimeJob,
            ClaimOwner = claimedRoot[0].Lease.Holder,
            ClaimGeneration = claimedRoot[0].Lease.Generation,
        };
        settleRoot
            .SetProperty(x => x.Status, JobStatus.Succeeded)
            .SetProperty(x => x.ExecutedAt, now)
            .SetProperty(
                x => x.PendingStepResult,
                new JobPendingStepResult
                {
                    Name = StepOneKey.Name,
                    Version = StepOneKey.Version,
                    Payload = Encoding.UTF8.GetBytes("{\"code\":\"kept\",\"count\":7}"),
                }
            );
        (await store.UpdateTimeJobAsync(settleRoot, ct)).Should().Be(1);

        // Deleting a running workflow must fail and preserve the root's step result.
        var actDeleteRunning = () => store.RemoveTimeJobsAsync([wfId], ct);
        await actDeleteRunning.Should().ThrowAsync<InvalidOperationException>();
        var afterRefusedDelete = await store.ReadWorkflowStepResultAsync(
            wfId,
            childId,
            callerTenantId: null,
            rejectCrossTenant: false,
            StepOneKey.Name,
            ct
        );
        afterRefusedDelete.Authorized.Should().BeTrue();
        afterRefusedDelete.Payload.Should().NotBeNull("refused running-workflow delete must preserve step results");

        // 2. Cancelling the workflow cancels pending steps and STILL preserves predecessor step results until deleted.
        (await scheduler.CancelWorkflowAsync(wfId, ct)).Should().BeTrue();
        var afterCancel = await store.ReadWorkflowStepResultAsync(
            wfId,
            childId,
            callerTenantId: null,
            rejectCrossTenant: false,
            StepOneKey.Name,
            ct
        );
        afterCancel.Authorized.Should().BeTrue();
        afterCancel.Payload.Should().NotBeNull("cancelling a workflow must preserve predecessor step results");

        // Cancelling an already-drained workflow with no armed undos transitions directly to Cancelled; if a store
        // deferred adjudication to the completion row, settle it now before deleting.
        var afterCancelRun = await scheduler.GetWorkflowAsync(wfId, ct);
        if (afterCancelRun?.Status == JobWorkflowStatus.Running)
        {
            await store.ReleaseWorkflowCompletionAsync(wfId, ct);
            var peeked = await store.GetEarliestTimeJobsAsync(ct);
            var completionCandidate = peeked.Jobs.Single(x =>
                x.WorkflowId == wfId && JobContract.IsWorkflowCompletionFunction(x.Function)
            );
            var claimedCompletion = await store.QueueTimeJobsAsync([completionCandidate], ct).ToArrayAsync(ct);
            var completionRow = claimedCompletion.Single();
            var completed = await store.CompleteWorkflowAsync(
                JobsLeaseTables.TimeJob(completionRow.Id, completionRow.Lease.Generation),
                wfId,
                ct
            );
            completed.InstanceTransitioned.Should().BeTrue();
            completed.FinalStatus.Should().Be(JobWorkflowStatus.Cancelled);
        }
        else
        {
            afterCancelRun!.Status.Should().Be(JobWorkflowStatus.Cancelled);
        }
        (await store.RemoveTimeJobsAsync([wfId], ct)).Should().BePositive();
        (
            await store.ReadWorkflowStepResultAsync(
                wfId,
                childId,
                callerTenantId: null,
                rejectCrossTenant: false,
                StepOneKey.Name,
                ct
            )
        )
            .Authorized.Should()
            .BeFalse();

        // 3. Seed retirement via MigrateDefinedCronJobsAsync preserves an InProgress occurrence's checkpoint while
        // cleaning up Idle occurrences' checkpoints.
        var seedOwner = $"retire-owner-{Guid.NewGuid():N}";
        var seedCronId = Guid.NewGuid();
        var marker = $"headless.jobs.seed:{seedOwner}:decl:retire-job";
        await store.MigrateDefinedCronJobsAsync(
            seedOwner,
            [
                new CronSeedDefinition(
                    Id: seedCronId,
                    Marker: marker,
                    Function: StepValuesTestModule.StepFunction,
                    Expression: "0 0 1 1 *",
                    OnMissedRun: MissedRunPolicy.Skip,
                    MissedRunGraceSeconds: 0,
                    OnOverlap: CronOverlapPolicy.Allow,
                    EvaluationFingerprint: "fp",
                    ContractVersion: JobContract.InitialVersion,
                    TimeZoneId: "UTC",
                    Retries: 0,
                    OnNodeDeath: NodeDeathPolicy.Retry
                ),
            ],
            ct
        );

        var runningOccId = Guid.NewGuid();
        var idleOccId = Guid.NewGuid();
        await store.InsertCronJobOccurrencesAsync(
            [
                new CronJobOccurrenceEntity<CronJobEntity>
                {
                    Id = runningOccId,
                    CronJobId = seedCronId,
                    Function = StepValuesTestModule.StepFunction,
                    ContractVersion = JobContract.InitialVersion,
                    ExecutionTime = now.UtcDateTime,
                },
                new CronJobOccurrenceEntity<CronJobEntity>
                {
                    Id = idleOccId,
                    CronJobId = seedCronId,
                    Function = StepValuesTestModule.StepFunction,
                    ContractVersion = JobContract.InitialVersion,
                    ExecutionTime = now.UtcDateTime.AddMinutes(5),
                },
            ],
            ct
        );

        var claimedBoth = await store.AcquireImmediateCronOccurrencesAsync([runningOccId, idleOccId], ct);
        var runningOcc = claimedBoth.Single(x => x.Id == runningOccId);
        var idleOcc = claimedBoth.Single(x => x.Id == idleOccId);

        (
            await store.SaveJobCheckpointAsync(
                JobValueOwnerKind.CronJobOccurrence,
                runningOccId,
                runningOcc.Lease.Generation,
                "cp",
                "v1",
                Encoding.UTF8.GetBytes("{\"keep\":true}"),
                maxKeysPerRow: 32,
                ct
            )
        )
            .Should()
            .BeTrue();
        (
            await store.SaveJobCheckpointAsync(
                JobValueOwnerKind.CronJobOccurrence,
                idleOccId,
                idleOcc.Lease.Generation,
                "cp",
                "v1",
                Encoding.UTF8.GetBytes("{\"drop\":true}"),
                maxKeysPerRow: 32,
                ct
            )
        )
            .Should()
            .BeTrue();

        // Release idleOcc back to Idle; keep runningOcc InProgress.
        var releaseIdle = new JobExecutionState
        {
            JobId = idleOccId,
            FunctionName = StepValuesTestModule.StepFunction,
            Type = JobType.CronJobOccurrence,
            ClaimOwner = idleOcc.Lease.Holder,
            ClaimGeneration = idleOcc.Lease.Generation,
        };
        releaseIdle.SetProperty(x => x.Status, JobStatus.Idle).SetProperty(x => x.ReleaseLock, value: true);
        (await store.UpdateCronJobOccurrenceAsync(releaseIdle, ct)).Should().Be(1);

        // Reconcile with empty declared set -> retires definition, deletes idleOcc + its checkpoint, preserves runningOcc + its checkpoint.
        await store.MigrateDefinedCronJobsAsync(seedOwner, [], ct);

        (await store.GetJobCheckpointAsync(JobValueOwnerKind.CronJobOccurrence, idleOccId, "cp", ct))
            .Should()
            .BeNull("deleted pending occurrence must lose its checkpoints");
        (await store.GetJobCheckpointAsync(JobValueOwnerKind.CronJobOccurrence, runningOccId, "cp", ct))
            .Should()
            .NotBeNull("running occurrence under retired seed must keep its checkpoints");

        // Cleanup the retired definition.
        await store.RemoveCronJobsAsync([seedCronId], ct);
    }

    public static async Task IdempotentEnqueueAndImmediateFailTerminationAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = _Store(services);
        var observer = services.GetService<JobStateObserver>();

        // 1. Concurrent idempotent enqueue calls deduplicate to a single job execution.
        var idemCorr = Guid.NewGuid().ToString("N");
        var idemProbe = StepValuesTestModule.RegisterRun(idemCorr);
        var idemKey = $"idem-{idemCorr}";
        var idemOptions = new JobOptions
        {
            IdempotencyKey = idemKey,
            IdempotencyTtl = TimeSpan.FromMinutes(10),
            Retries = 0,
        };

        var ids = await Task.WhenAll(
            Enumerable
                .Range(0, 6)
                .Select(_ => scheduler.EnqueueAsync(new StepValuesArgs(idemCorr, "count-side-effect"), idemOptions, ct))
        );
        ids.Distinct().Should().ContainSingle("concurrent idempotent enqueues must resolve to one job row");
        await _WaitForJobTerminalSuccessAsync(store, observer, ids[0], _WaitBudget, ct);
        idemProbe.SideEffectCount.Should().Be(1, "deduplicated job must execute its external side effect once");

        // 2. context.Fail() terminates handler immediately, discards prior SetResult, and blocks post-Fail writes even
        // when catching code swallows JobFailedException.
        var failCorr = Guid.NewGuid().ToString("N");
        var failProbe = StepValuesTestModule.RegisterRun(failCorr);
        var failWf = JobWorkflow
            .Named("immediate-fail-wf")
            .Start(
                new StepValuesArgs(failCorr, "set-result-then-fail-and-try-post-fail-writes"),
                new JobOptions { Retries = 2, RetryIntervals = [0, 0] }
            );
        failWf.Root.Named(StepOneKey).Then(new StepValuesArgs(failCorr, "produce-unset")).Named("never-runs");

        var failWfId = await scheduler.EnqueueAsync(failWf.Build(), ct);
        var terminal = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
            scheduler,
            failWfId,
            _WaitBudget,
            ct
        );

        terminal.Status.Should().Be(JobWorkflowStatus.Failed);
        failProbe.FailStepAttemptCount.Should().Be(1);
        failProbe.CodeAfterFailRan.Should().BeFalse("code directly after context.Fail() must never run");
        failProbe.PostFailSetResultBlocked.Should().BeTrue("post-Fail SetResult must be blocked even when swallowed");
        failProbe
            .PostFailCheckpointBlocked.Should()
            .BeTrue("post-Fail SaveCheckpointAsync must be blocked even when swallowed");

        var failRoot = (await store.GetTimeJobByIdAsync(failWfId, ct))!;
        var failChildId = failRoot.Children.Single().Id;
        failRoot.Status.Should().Be(JobStatus.Failed);
        failRoot.FailureFingerprint.Should().Be(JobFailureFingerprints.IntentionalFailure);

        // Prior SetResult must be discarded and no post-Fail checkpoint may exist.
        var storedResult = await store.ReadWorkflowStepResultAsync(
            failWfId,
            failChildId,
            callerTenantId: null,
            rejectCrossTenant: false,
            StepOneKey.Name,
            ct
        );
        storedResult.Payload.Should().BeNull("SetResult buffered before context.Fail() must never persist");
        (await store.GetJobCheckpointAsync(JobValueOwnerKind.TimeJob, failWfId, "post-fail-cp", ct))
            .Should()
            .BeNull("post-Fail checkpoint write must never persist");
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

public sealed class StepValuesRunProbe(int branchBarrierCount = 0)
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
    private int _joinExecutionCount;
    private int _sideEffectCount;
    private int _barrierArrived;
    private readonly int _barrierTarget = branchBarrierCount;
    private readonly TaskCompletionSource _barrierReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ConcurrentBag<string> ObservedRootTags { get; } = [];

    public int CheckpointAttemptCount => Volatile.Read(ref _checkpointAttemptCount);

    public int IncrementCheckpointAttemptCount() => Interlocked.Increment(ref _checkpointAttemptCount);

    public CheckpointDto? CheckpointSeenOnAttempt2 { get; set; }

    public CheckpointDto? CheckpointSeenOnAttempt3 { get; set; }

    public int FailStepAttemptCount => Volatile.Read(ref _failStepAttemptCount);

    public int IncrementFailStepAttemptCount() => Interlocked.Increment(ref _failStepAttemptCount);

    public int JoinExecutionCount => Volatile.Read(ref _joinExecutionCount);

    public int IncrementJoinExecutionCount() => Interlocked.Increment(ref _joinExecutionCount);

    public int SideEffectCount => Volatile.Read(ref _sideEffectCount);

    public int IncrementSideEffectCount() => Interlocked.Increment(ref _sideEffectCount);

    public bool CodeAfterFailRan { get; set; }

    public bool PostFailSetResultBlocked { get; set; }

    public bool PostFailCheckpointBlocked { get; set; }

    public bool CatchRan { get; set; }

    public Task ArriveAtBranchBarrierAsync(CancellationToken ct)
    {
        if (_barrierTarget <= 1)
        {
            return Task.CompletedTask;
        }

        if (Interlocked.Increment(ref _barrierArrived) >= _barrierTarget)
        {
            _barrierReleased.TrySetResult();
        }

        return _barrierReleased.Task.WaitAsync(ct);
    }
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

    public static StepValuesRunProbe RegisterRun(string correlation, int branchBarrierCount = 0)
    {
        var probe = new StepValuesRunProbe(branchBarrierCount);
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

                            case "join-count-and-verify":
                                if (probe is not null)
                                {
                                    probe.IncrementJoinExecutionCount();
                                    probe.JoinBranchResults = await ctx.GetJoinBranchResultsAsync(
                                            JobsStepValuesScenarios.FanOutGroupKey,
                                            ct
                                        )
                                        .ConfigureAwait(false);
                                }

                                break;

                            case "count-side-effect":
                                probe?.IncrementSideEffectCount();
                                break;

                            case "set-result-then-fail-and-try-post-fail-writes":
                                probe?.IncrementFailStepAttemptCount();
                                ctx.SetResult(
                                    JobsStepValuesScenarios.StepOneKey,
                                    new StepOutputDto("must-not-persist", 1)
                                );
                                try
                                {
                                    ctx.Fail("immediate stop");
                                    probe?.CodeAfterFailRan = true;
                                }
                                catch (JobFailedException)
                                {
                                    // Simulate middleware or handler catching JobFailedException and attempting further writes.
                                    try
                                    {
                                        ctx.SetResult(
                                            JobsStepValuesScenarios.StepOneKey,
                                            new StepOutputDto("post-fail", 2)
                                        );
                                    }
                                    catch (InvalidOperationException)
                                    {
                                        probe?.PostFailSetResultBlocked = true;
                                    }

                                    try
                                    {
                                        await ctx.SaveCheckpointAsync(
                                                new JobCheckpointKey<CheckpointDto>("post-fail-cp", "v1"),
                                                new CheckpointDto(1),
                                                ct
                                            )
                                            .ConfigureAwait(false);
                                    }
                                    catch (InvalidOperationException)
                                    {
                                        probe?.PostFailCheckpointBlocked = true;
                                    }
                                }

                                break;

                            default:
                                if (args.Mode.StartsWith("barrier-branch:", StringComparison.Ordinal))
                                {
                                    var parts = args.Mode.Split(':');
                                    var branchLabel = parts[1];
                                    var score = int.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture);
                                    if (probe is not null)
                                    {
                                        await probe.ArriveAtBranchBarrierAsync(ct).ConfigureAwait(false);
                                    }

                                    ctx.SetResult(
                                        JobsStepValuesScenarios.FanOutGroupKey,
                                        new BranchOutputDto(branchLabel, score)
                                    );
                                }
                                else if (args.Mode.StartsWith("produce-tagged:", StringComparison.Ordinal))
                                {
                                    var parts = args.Mode.Split(':');
                                    var tag = parts[1];
                                    var count = int.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture);
                                    ctx.SetResult(JobsStepValuesScenarios.StepOneKey, new StepOutputDto(tag, count));
                                }
                                else if (args.Mode.StartsWith("isolated-branch:", StringComparison.Ordinal))
                                {
                                    var parts = args.Mode.Split(':');
                                    var branchLabel = parts[1];
                                    var score = int.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture);

                                    var rootRes = await ctx.GetStepResultAsync(JobsStepValuesScenarios.StepOneKey, ct)
                                        .ConfigureAwait(false);
                                    rootRes.TryGetValue(out var rootVal).Should().BeTrue();
                                    probe?.ObservedRootTags.Add(rootVal!.Code);

                                    // Save and read a branch-local checkpoint under a shared key name.
                                    var cpKey = new JobCheckpointKey<CheckpointDto>("branch-cp", "v1");
                                    (await ctx.GetCheckpointAsync(cpKey, ct).ConfigureAwait(false))
                                        .Availability.Should()
                                        .Be(JobValueAvailability.Missing);
                                    await ctx.SaveCheckpointAsync(cpKey, new CheckpointDto(score), ct)
                                        .ConfigureAwait(false);
                                    var cpRead = await ctx.GetCheckpointAsync(cpKey, ct).ConfigureAwait(false);
                                    cpRead.TryGetValue(out var cpVal).Should().BeTrue();
                                    cpVal!.Cursor.Should().Be(score);

                                    // Own scalar read of group key resolves only this branch (Missing/InProgress).
                                    var ownRead = await ctx.GetStepResultAsync(
                                            JobsStepValuesScenarios.FanOutGroupKey,
                                            ct
                                        )
                                        .ConfigureAwait(false);
                                    ownRead.Availability.Should().Be(JobValueAvailability.Missing);
                                    ownRead.Status.Should().Be(JobStatus.InProgress);

                                    ctx.SetResult(
                                        JobsStepValuesScenarios.FanOutGroupKey,
                                        new BranchOutputDto(branchLabel, score)
                                    );
                                }

                                break;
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
