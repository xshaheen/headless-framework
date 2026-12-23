// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Dashboard;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Dashboard;

/// <summary>
/// Dashboard command availability, command execution, and bulk Operation rules for workflow members and workflow roots.
/// </summary>
public sealed class JobsModuleWorkflowCommandsTests : TestBase
{
    private static readonly ClaimsPrincipal _User = new(new ClaimsIdentity("test"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task should_refuse_requeue_edit_duplicate_force_delete_and_member_delete_for_workflow_members()
    {
        await using var node = JobsModuleNode.Create(_time);
        var (workflowId, rootId, childId, _) = await _AddWorkflowAsync(node.Store, failed: true);

        // Run summaries expose WorkflowId
        var rootRun = await node.Store.GetJobRunAsync(rootId, AbortToken);
        rootRun.Should().NotBeNull();
        rootRun!.WorkflowId.Should().Be(workflowId);
        JobsRunView.From(rootRun).WorkflowId.Should().Be(workflowId);

        var childRun = await node.Store.GetJobRunAsync(childId, AbortToken);
        childRun.Should().NotBeNull();
        childRun!.WorkflowId.Should().Be(workflowId);

        // Allowed commands on root while workflow is Running
        var rootAllowed = await _AllowedAsync(node, rootId);
        _Answer(rootAllowed, "jobs.requeue").Allowed.Should().BeFalse();
        _Answer(rootAllowed, "jobs.edit").Allowed.Should().BeFalse();
        _Answer(rootAllowed, "jobs.edit").DisabledReason.Should().Be(JobsRules.WorkflowMemberEdit);
        _Answer(rootAllowed, "jobs.duplicate").Allowed.Should().BeFalse();
        _Answer(rootAllowed, "jobs.force-delete").Allowed.Should().BeFalse();
        _Answer(rootAllowed, "jobs.delete").Allowed.Should().BeFalse();
        _Answer(rootAllowed, "jobs.delete").DisabledReason.Should().Be(JobsRules.RunningWorkflowDelete);

        // Allowed commands on child member
        var childAllowed = await _AllowedAsync(node, childId);
        _Answer(childAllowed, "jobs.requeue").Allowed.Should().BeFalse();
        _Answer(childAllowed, "jobs.edit").Allowed.Should().BeFalse();
        _Answer(childAllowed, "jobs.duplicate").Allowed.Should().BeFalse();
        _Answer(childAllowed, "jobs.force-delete").Allowed.Should().BeFalse();
        _Answer(childAllowed, "jobs.delete").Allowed.Should().BeFalse();
        _Answer(childAllowed, "jobs.delete").DisabledReason.Should().Be(JobsRules.WorkflowMemberDelete);

        // Executing refused commands changes nothing
        (await node.Module.ExecuteAsync(_Command("jobs.edit", rootId), AbortToken))
            .Refusal.Should()
            .Be(JobsRules.WorkflowMemberEdit);
        (await node.Module.ExecuteAsync(_Command("jobs.delete", rootId), AbortToken))
            .Refusal.Should()
            .Be(JobsRules.RunningWorkflowDelete);
        (await node.Module.ExecuteAsync(_Command("jobs.delete", childId), AbortToken))
            .Refusal.Should()
            .Be(JobsRules.WorkflowMemberDelete);
    }

    [Fact]
    public async Task should_allow_deleting_a_finished_workflow_root_and_respect_instance_high_water_mark_in_bulk_delete()
    {
        await using var node = JobsModuleNode.Create(_time);
        var (workflowId, rootId, childId, completionId) = await _AddWorkflowAsync(node.Store, failed: false);

        // Finish both members, leaving the workflow instance still Running for a moment.
        await _FinishWorkflowMembersAsync(node.Store, rootId, childId);

        // Prepare a bulk delete BEFORE the workflow instance transitions out of Running -> high-water mark is before completion.
        var scopeBeforeFinish = await node.Module.PrepareAsync(
            new DashboardOperationScopeRequest
            {
                CommandId = "jobs.delete",
                Filter = JsonSerializer.SerializeToElement(new { }),
                CountLimit = 100,
                SampleSize = 10,
                CanReadPayload = true,
                User = _User,
            },
            AbortToken
        );
        scopeBeforeFinish.Count.Should().Be(0, "a running workflow root and its members are excluded from bulk delete");

        // Now advance time and complete the workflow instance via CompleteWorkflowAsync.
        _time.Advance(TimeSpan.FromSeconds(5));
        await _CompleteWorkflowAsync(node.Store, workflowId, completionId);

        // Running the earlier prepared scope (whose HWM is before completion) still selects nothing because instance.ChangedAt > HWM.
        var staleChunk = await node.Module.RunChunkAsync(
            new DashboardOperationChunkRequest
            {
                CommandId = "jobs.delete",
                Filter = JsonSerializer.SerializeToElement(new { }),
                HighWaterMark = scopeBeforeFinish.HighWaterMark,
                ChunkSize = 10,
                CanReadPayload = true,
                User = _User,
            },
            AbortToken
        );
        staleChunk
            .Rows.Should()
            .BeEmpty("a workflow that finished after confirmation must not be deleted under that HWM");

        // A fresh scope prepared AFTER completion selects only the workflow root (not the child or completion row).
        var scopeAfterFinish = await node.Module.PrepareAsync(
            new DashboardOperationScopeRequest
            {
                CommandId = "jobs.delete",
                Filter = JsonSerializer.SerializeToElement(new { }),
                CountLimit = 100,
                SampleSize = 10,
                CanReadPayload = true,
                User = _User,
            },
            AbortToken
        );
        scopeAfterFinish.Count.Should().Be(1);
        scopeAfterFinish.Sample.Should().ContainSingle().Which.Target.Id.Should().Be(rootId.ToString());

        // Single delete on finished workflow root is allowed and removes the whole workflow.
        var rootAllowed = await _AllowedAsync(node, rootId);
        _Answer(rootAllowed, "jobs.delete").Allowed.Should().BeTrue();
        _Answer(rootAllowed, "jobs.requeue").Allowed.Should().BeFalse();

        var deleted = await node.Module.ExecuteAsync(_Command("jobs.delete", rootId), AbortToken);
        deleted.Refusal.Should().BeNull();
        (await node.Store.GetWorkflowAsync(workflowId, AbortToken)).Should().BeNull();
        (await node.Store.GetJobRunAsync(rootId, AbortToken)).Should().BeNull();
        (await node.Store.GetJobRunAsync(childId, AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_refuse_all_mutation_commands_on_undo_jobs_and_block_delete_during_compensating_and_compensation_failed()
    {
        await using var node = JobsModuleNode.Create(_time);
        var now = _time.GetUtcNow();
        var rootId = Guid.NewGuid();
        var completionId = Guid.NewGuid();
        var root = new TimeJobEntity
        {
            Id = rootId,
            WorkflowId = rootId,
            Function = "orders.charge",
            ExecutionTime = now.UtcDateTime,
            Status = JobStatus.Idle,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var completion = new TimeJobEntity
        {
            Id = completionId,
            WorkflowId = rootId,
            Function = JobContract.WorkflowCompletionFunction,
            ExecutionTime = now.UtcDateTime,
            Status = JobStatus.Idle,
            OnNodeDeath = NodeDeathPolicy.Retry,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var instance = new JobWorkflowInstanceEntity
        {
            Id = rootId,
            Name = "dashboard-comp-workflow",
            RootFunction = "orders.charge",
            Status = JobWorkflowStatus.Running,
            CreatedAt = now,
        };
        var staticComp = new JobCompensationDescriptorEntity
        {
            Id = Guid.NewGuid(),
            WorkflowId = rootId,
            StepId = rootId,
            Ordinal = 1,
            IsStatic = true,
            IsArmed = false,
            Function = "orders.refund",
            ContractVersion = JobContract.InitialVersion,
            Retries = 0,
            State = JobCompensationDescriptorState.Pending,
            CreatedAt = now,
        };

        await node.Store.AddWorkflowAsync(
            instance,
            root,
            completion,
            [staticComp],
            deadlineDuration: null,
            seeder: null,
            AbortToken
        );

        // Claim root, arm static compensation, fail root, then complete workflow to enter Compensating and publish undo job.
        var rootClaim = (await node.Store.AcquireImmediateTimeJobsAsync([rootId], AbortToken)).Single();
        var rootLease = JobsLeaseTables.TimeJob(rootClaim.Id, rootClaim.Lease.Generation);
        (await node.Store.ArmStaticCompensationAsync(rootLease, rootId, AbortToken))
            .Should()
            .Be(JobCompensationArmOutcome.Armed);
        var failRoot = new JobExecutionState
        {
            JobId = rootClaim.Id,
            FunctionName = rootClaim.Function,
            ClaimOwner = rootClaim.Lease.Holder!,
            ClaimGeneration = rootClaim.Lease.Generation,
            Type = JobType.TimeJob,
        }.SetProperty(x => x.Status, JobStatus.Failed);
        (await node.Store.UpdateTimeJobAsync(failRoot, AbortToken)).Should().Be(1);
        await _CompleteWorkflowAsync(node.Store, rootId, completionId, expectFinalTransition: false);

        (await node.Store.GetWorkflowAsync(rootId, AbortToken))!.Status.Should().Be(JobWorkflowStatus.Compensating);
        // Deleting root while Compensating is refused.
        (await node.Module.ExecuteAsync(_Command("jobs.delete", rootId), AbortToken))
            .Refusal.Should()
            .Be(JobsRules.ActiveWorkflowDelete);

        // Find the published undo job and fail it so the workflow transitions into CompensationFailed.
        var compItems = await node.Store.GetWorkflowCompensationsAsync(
            rootId,
            failedOnly: false,
            limit: 10,
            cancellationToken: AbortToken
        );
        var undoId = compItems.Single().UndoJobId!.Value;
        var undoClaim = (await node.Store.AcquireImmediateTimeJobsAsync([undoId], AbortToken)).Single();
        var failUndo = new JobExecutionState
        {
            JobId = undoClaim.Id,
            FunctionName = undoClaim.Function,
            ClaimOwner = undoClaim.Lease.Holder!,
            ClaimGeneration = undoClaim.Lease.Generation,
            Type = JobType.TimeJob,
        }.SetProperty(x => x.Status, JobStatus.Failed);
        (await node.Store.UpdateTimeJobAsync(failUndo, AbortToken)).Should().Be(1);
        await _CompleteWorkflowAsync(node.Store, rootId, completionId, expectFinalTransition: false);

        (await node.Store.GetWorkflowAsync(rootId, AbortToken))!
            .Status.Should()
            .Be(JobWorkflowStatus.CompensationFailed);
        // Deleting root while CompensationFailed is refused.
        (await node.Module.ExecuteAsync(_Command("jobs.delete", rootId), AbortToken))
            .Refusal.Should()
            .Be(JobsRules.ActiveWorkflowDelete);

        // Undo jobs cannot be cancelled, edited, requeued, duplicated, or deleted on their own.
        var undoAllowed = await _AllowedAsync(node, undoId);
        _Answer(undoAllowed, "jobs.cancel").Allowed.Should().BeFalse();
        _Answer(undoAllowed, "jobs.cancel").DisabledReason.Should().Be(JobsRules.CompensationJobMutation);
        _Answer(undoAllowed, "jobs.edit").Allowed.Should().BeFalse();
        _Answer(undoAllowed, "jobs.requeue").Allowed.Should().BeFalse();
        _Answer(undoAllowed, "jobs.delete").Allowed.Should().BeFalse();
        _Answer(undoAllowed, "jobs.duplicate").Allowed.Should().BeFalse();
        _Answer(undoAllowed, "jobs.force-delete").Allowed.Should().BeFalse();

        (await node.Module.ExecuteAsync(_Command("jobs.cancel", undoId), AbortToken))
            .Refusal.Should()
            .Be(JobsRules.CompensationJobMutation);
        (await node.Module.ExecuteAsync(_Command("jobs.delete", undoId), AbortToken))
            .Refusal.Should()
            .Be(JobsRules.CompensationJobMutation);

        // Bulk delete excludes undo jobs and active workflows as well.
        var bulkScope = await node.Module.PrepareAsync(
            new DashboardOperationScopeRequest
            {
                CommandId = "jobs.delete",
                Filter = JsonSerializer.SerializeToElement(new { }),
                CountLimit = 100,
                SampleSize = 10,
                CanReadPayload = true,
                User = _User,
            },
            AbortToken
        );
        bulkScope.Sample.Should().NotContain(row => row.Target.Id == undoId.ToString());
        bulkScope.Sample.Should().NotContain(row => row.Target.Id == rootId.ToString());
    }

    [Fact]
    public async Task should_expose_workflow_deadline_and_hide_cancel_action_after_deadline()
    {
        await using var node = JobsModuleNode.Create(_time);
        var now = _time.GetUtcNow();
        var rootId = Guid.NewGuid();
        var completionId = Guid.NewGuid();
        var deadlineAt = now.AddMinutes(5);

        var root = new TimeJobEntity
        {
            Id = rootId,
            WorkflowId = rootId,
            Function = "orders.charge",
            ExecutionTime = now.UtcDateTime.AddMinutes(30),
            Status = JobStatus.Idle,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var completion = new TimeJobEntity
        {
            Id = completionId,
            WorkflowId = rootId,
            Function = JobContract.WorkflowCompletionFunction,
            ExecutionTime = now.UtcDateTime.AddMinutes(30),
            Status = JobStatus.Idle,
            OnNodeDeath = NodeDeathPolicy.Retry,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var instance = new JobWorkflowInstanceEntity
        {
            Id = rootId,
            Name = "dashboard-deadline-workflow",
            RootFunction = "orders.charge",
            Status = JobWorkflowStatus.Running,
            DeadlineAt = deadlineAt,
            CreatedAt = now,
        };

        await node.Store.AddWorkflowAsync(
            instance,
            root,
            completion,
            [],
            deadlineDuration: null,
            seeder: null,
            AbortToken
        );

        var beforeDeadline = await node.Store.GetWorkflowAsync(rootId, AbortToken);
        beforeDeadline.Should().NotBeNull();
        beforeDeadline!.DeadlineAt.Should().Be(deadlineAt);
        beforeDeadline.AvailableActions.HasFlag(JobWorkflowActions.Cancel).Should().BeTrue();

        _time.Advance(TimeSpan.FromMinutes(6));

        var afterDeadline = await node.Store.GetWorkflowAsync(rootId, AbortToken);
        afterDeadline.Should().NotBeNull();
        afterDeadline!.DeadlineAt.Should().Be(deadlineAt);
        afterDeadline.AvailableActions.HasFlag(JobWorkflowActions.Cancel).Should().BeFalse();
    }

    private async Task<(Guid WorkflowId, Guid RootId, Guid ChildId, Guid CompletionId)> _AddWorkflowAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        bool failed
    )
    {
        var now = _time.GetUtcNow();
        var rootId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        var completionId = Guid.NewGuid();

        const string function = "orders.charge";
        var child = new TimeJobEntity
        {
            Id = childId,
            ParentId = rootId,
            WorkflowId = rootId,
            Function = function,
            RunCondition = RunCondition.OnSuccess,
            Status = JobStatus.Idle,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var root = new TimeJobEntity
        {
            Id = rootId,
            WorkflowId = rootId,
            Function = function,
            ExecutionTime = now.UtcDateTime.AddHours(1),
            Status = failed ? JobStatus.Failed : JobStatus.Idle,
            CreatedAt = now,
            UpdatedAt = now,
            Children = [child],
        };
        var completion = new TimeJobEntity
        {
            Id = completionId,
            WorkflowId = rootId,
            Function = JobContract.WorkflowCompletionFunction,
            ExecutionTime = now.UtcDateTime.AddHours(1),
            Status = JobStatus.Idle,
            OnNodeDeath = NodeDeathPolicy.Retry,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var instance = new JobWorkflowInstanceEntity
        {
            Id = rootId,
            Name = "dashboard-workflow",
            RootFunction = function,
            Status = JobWorkflowStatus.Running,
            CreatedAt = now,
        };

        await store.AddWorkflowAsync(instance, root, completion, [], deadlineDuration: null, seeder: null, AbortToken);
        return (rootId, rootId, childId, completionId);
    }

    private async Task _FinishWorkflowMembersAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Guid rootId,
        Guid childId
    )
    {
        // Make due and claim root + untimed child via immediate acquire, then mark both Succeeded.
        var now = _time.GetUtcNow();
        _time.Advance(TimeSpan.FromHours(1));
        var acquired = await store.AcquireImmediateTimeJobsAsync([rootId], AbortToken);
        var root = acquired.Single(x => x.Id == rootId);
        var child = root.Children.Single(x => x.Id == childId);

        var rootDone = new JobExecutionState
        {
            JobId = root.Id,
            FunctionName = root.Function,
            ClaimOwner = root.Lease.Holder!,
            ClaimGeneration = root.Lease.Generation,
            Type = JobType.TimeJob,
        }.SetProperty(x => x.Status, JobStatus.Succeeded);
        (await store.UpdateTimeJobAsync(rootDone, AbortToken)).Should().Be(1);

        var childDone = new JobExecutionState
        {
            JobId = child.Id,
            FunctionName = child.Function,
            ClaimOwner = child.Lease.Holder!,
            ClaimGeneration = child.Lease.Generation,
            Type = JobType.TimeJob,
        }.SetProperty(x => x.Status, JobStatus.Succeeded);
        (await store.UpdateTimeJobAsync(childDone, AbortToken)).Should().Be(1);
    }

    private async Task _CompleteWorkflowAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Guid workflowId,
        Guid completionId,
        bool expectFinalTransition = true
    )
    {
        await store.ReleaseWorkflowCompletionAsync(workflowId, AbortToken);
        var acquired = await store.AcquireImmediateTimeJobsAsync([completionId], AbortToken);
        var completion = acquired.Single(x => x.Id == completionId);
        var result = await store.CompleteWorkflowAsync(
            JobsLeaseTables.TimeJob(completion.Id, completion.Lease.Generation),
            workflowId,
            AbortToken
        );
        if (expectFinalTransition)
        {
            result.InstanceTransitioned.Should().BeTrue();
        }
    }

    private static Task<IReadOnlyList<DashboardCommandAvailability>> _AllowedAsync(JobsModuleNode node, Guid id) =>
        node.Module.GetAllowedCommandsAsync(
            new DashboardAllowedCommandsRequest
            {
                Targets = [JobsViews.Ref("jobs", JobsViews.RunKind, id.ToString())],
                User = _User,
            },
            TestContext.Current.CancellationToken
        );

    private static DashboardCommandRequest _Command(string commandId, Guid id) =>
        new()
        {
            CommandId = commandId,
            Ids = [id.ToString()],
            Reason = "operator test",
            Channel = DashboardChannels.Ui,
            User = _User,
        };

    private static DashboardCommandAvailability _Answer(
        IReadOnlyList<DashboardCommandAvailability> answers,
        string commandId
    ) => answers.Single(x => string.Equals(x.CommandId, commandId, StringComparison.Ordinal));
}
