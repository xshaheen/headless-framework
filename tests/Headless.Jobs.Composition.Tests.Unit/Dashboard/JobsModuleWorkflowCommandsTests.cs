// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Dashboard;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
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
    public async Task should_refuse_deleting_plain_fan_out_branches_and_join_while_allowing_the_fan_out_node_and_preserving_workflow_branch_text()
    {
        await using var node = JobsModuleNode.Create(_time);
        var now = _time.GetUtcNow();
        var join = JobsModuleNode.FailedJob(now);
        join.JoinPolicy = JoinPolicy.AllSucceeded;
        join.RunCondition = RunCondition.OnSuccess;
        var branch1 = JobsModuleNode.FailedJob(now);
        branch1.JoinId = join.Id;
        branch1.RunCondition = RunCondition.OnSuccess;
        var branch2 = JobsModuleNode.FailedJob(now);
        branch2.JoinId = join.Id;
        branch2.RunCondition = RunCondition.OnSuccess;
        var fanOut = JobsModuleNode.FailedJob(now);
        fanOut.Children = [branch1, branch2, join];
        await node.Store.AddTimeJobsAsync([fanOut], AbortToken);

        var fanOutAllowed = await _AllowedAsync(node, fanOut.Id);
        var branchAllowed = await _AllowedAsync(node, branch1.Id);
        var joinAllowed = await _AllowedAsync(node, join.Id);

        _Answer(fanOutAllowed, "jobs.delete").Allowed.Should().BeTrue();
        _Answer(branchAllowed, "jobs.delete").Allowed.Should().BeFalse();
        _Answer(branchAllowed, "jobs.delete").DisabledReason.Should().Contain("fan-out");
        _Answer(joinAllowed, "jobs.delete").Allowed.Should().BeFalse();
        _Answer(joinAllowed, "jobs.delete")
            .DisabledReason.Should()
            .Be(_Answer(branchAllowed, "jobs.delete").DisabledReason);

        (await node.Module.ExecuteAsync(_Command("jobs.delete", branch1.Id), AbortToken))
            .Refusal.Should()
            .Be(_Answer(branchAllowed, "jobs.delete").DisabledReason);
        (await node.Module.ExecuteAsync(_Command("jobs.delete", join.Id), AbortToken))
            .Refusal.Should()
            .Be(_Answer(joinAllowed, "jobs.delete").DisabledReason);

        // Workflow fan-out branch still reports WorkflowMemberDelete rather than the plain fan-out refusal.
        var workflowBranch = new JobRunSummary
        {
            Id = Guid.NewGuid(),
            Kind = JobRunKind.TimeJob,
            Function = JobsModuleNode.Charge,
            Status = JobStatus.Failed,
            WorkflowId = Guid.NewGuid(),
            ParentId = Guid.NewGuid(),
            JoinId = Guid.NewGuid(),
            CreatedAt = now,
            ChangedAt = now,
        };
        JobsRules.Delete(workflowBranch).Should().Be(JobsRules.WorkflowMemberDelete);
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

    [Theory]
    [InlineData("command", true)]
    [InlineData("operation", true)]
    [InlineData("manager", true)]
    [InlineData("command", false)]
    [InlineData("operation", false)]
    [InlineData("manager", false)]
    public async Task should_publish_run_and_workflow_removals_when_deleting_a_workflow_or_chain_root(
        string path,
        bool isWorkflow
    )
    {
        await using var node = JobsModuleNode.Create(_time);
        Guid rootId;

        if (isWorkflow)
        {
            var (workflowId, wfRootId, childId, completionId) = await _AddWorkflowAsync(node.Store, failed: false);
            await _FinishWorkflowMembersAsync(node.Store, wfRootId, childId);
            _time.Advance(TimeSpan.FromSeconds(5));
            await _CompleteWorkflowAsync(node.Store, workflowId, completionId);
            rootId = wfRootId;
        }
        else
        {
            var now = _time.GetUtcNow();
            rootId = Guid.NewGuid();
            var childId = Guid.NewGuid();
            var child = new TimeJobEntity
            {
                Id = childId,
                ParentId = rootId,
                Function = JobsModuleNode.Report,
                RunCondition = RunCondition.OnSuccess,
                Status = JobStatus.Succeeded,
                CreatedAt = now,
                UpdatedAt = now,
            };
            var root = new TimeJobEntity
            {
                Id = rootId,
                Function = JobsModuleNode.Charge,
                ScheduledAt = now.AddMinutes(-5),
                Status = JobStatus.Succeeded,
                CreatedAt = now,
                UpdatedAt = now,
                Children = [child],
            };
            await node.Store.AddTimeJobsAsync([root], AbortToken);
        }

        switch (path)
        {
            case "command":
            {
                var deleted = await node.Module.ExecuteAsync(_Command("jobs.delete", rootId), AbortToken);
                deleted.Refusal.Should().BeNull();
                deleted.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Done);
                break;
            }
            case "operation":
            {
                var filter = isWorkflow
                    ? JsonSerializer.SerializeToElement(new { })
                    : JsonSerializer.SerializeToElement(new { functions = new[] { JobsModuleNode.Charge } });
                var scope = await node.Module.PrepareAsync(
                    new DashboardOperationScopeRequest
                    {
                        CommandId = "jobs.delete",
                        Filter = filter,
                        CountLimit = 100,
                        SampleSize = 10,
                        CanReadPayload = true,
                        User = _User,
                    },
                    AbortToken
                );
                var chunk = await node.Module.RunChunkAsync(
                    new DashboardOperationChunkRequest
                    {
                        CommandId = "jobs.delete",
                        Filter = filter,
                        HighWaterMark = scope.HighWaterMark,
                        ChunkSize = 10,
                        CanReadPayload = true,
                        User = _User,
                    },
                    AbortToken
                );
                chunk
                    .Rows.Should()
                    .Contain(row => row.Id == rootId.ToString() && row.Outcome == DashboardRowOutcome.Done);
                break;
            }
            case "manager":
            {
                var manager = node.Services.GetRequiredService<ITimeJobManager<TimeJobEntity>>();
                var deleted = await manager.DeleteAsync(rootId, AbortToken);
                deleted.IsSucceeded.Should().BeTrue();
                break;
            }
        }

        var changes = node.Published.For(rootId);
        changes
            .Should()
            .ContainSingle(change =>
                change.Target.Kind == JobsViews.RunKind
                && change.Projection == null
                && change.Version == JobsViews.RemovedVersion
            );
        changes
            .Should()
            .ContainSingle(change =>
                change.Target.Kind == JobsViews.WorkflowKind
                && change.Projection == null
                && change.Version == JobsViews.RemovedVersion
            );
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
            ScheduledAt = now,
            Status = JobStatus.Idle,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var completion = new TimeJobEntity
        {
            Id = completionId,
            WorkflowId = rootId,
            Function = JobContract.WorkflowCompletionFunction,
            ScheduledAt = now,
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
            ScheduledAt = now.AddMinutes(30),
            Status = JobStatus.Idle,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var completion = new TimeJobEntity
        {
            Id = completionId,
            WorkflowId = rootId,
            Function = JobContract.WorkflowCompletionFunction,
            ScheduledAt = now.AddMinutes(30),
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

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("anonymous")]
    [InlineData("host-user")]
    public async Task should_fall_back_to_sub_claim_when_name_identifier_is_blank_or_placeholder(string nameIdentifier)
    {
        await using var node = JobsModuleNode.Create(_time);
        var (workflowId, revision) = await _AddCompensationFailedWorkflowAsync(node.Store);

        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, "anonymous"),
                new Claim(ClaimTypes.NameIdentifier, nameIdentifier),
                new Claim("sub", "ops-sub-42"),
            ],
            "test"
        );
        var user = new ClaimsPrincipal(identity);

        var request = new DashboardCommandRequest
        {
            CommandId = "jobs.resolve-workflow",
            Ids = [workflowId.ToString()],
            Arguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["expectedRevision"] = JsonSerializer.SerializeToElement(revision),
            },
            Reason = "resolved manually after review",
            Channel = DashboardChannels.Ui,
            User = user,
        };

        var result = await node.Module.ExecuteAsync(request, AbortToken);

        result.Refusal.Should().BeNull();
        result.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Done);

        var events = await node.Store.GetWorkflowEventsAsync(
            workflowId,
            afterRevision: 0,
            limit: 50,
            callerTenantId: null,
            rejectCrossTenant: false,
            cancellationToken: AbortToken
        );
        events.Should().Contain(e => string.Equals(e.Actor, "ops-sub-42", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_accept_whole_number_decimal_expected_revision_and_refuse_fractional_or_overflowing_values()
    {
        await using var node = JobsModuleNode.Create(_time);
        var (workflowId, revision) = await _AddCompensationFailedWorkflowAsync(node.Store);

        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ops-lead")], "test"));

        foreach (var badJson in new[] { "1.5", "9223372036854775808" })
        {
            using var doc = JsonDocument.Parse(badJson);
            var badRequest = new DashboardCommandRequest
            {
                CommandId = "jobs.resolve-workflow",
                Ids = [workflowId.ToString()],
                Arguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["expectedRevision"] = doc.RootElement.Clone(),
                },
                Reason = "check bad revision",
                Channel = DashboardChannels.Ui,
                User = user,
            };

            var badResult = await node.Module.ExecuteAsync(badRequest, AbortToken);
            badResult.Refusal.Should().Be("Expected revision must be a positive integer.", because: badJson);
        }

        using var wholeDoc = JsonDocument.Parse($"{revision}.0");
        var wholeRequest = new DashboardCommandRequest
        {
            CommandId = "jobs.resolve-workflow",
            Ids = [workflowId.ToString()],
            Arguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["expectedRevision"] = wholeDoc.RootElement.Clone(),
            },
            Reason = "resolve with whole decimal revision",
            Channel = DashboardChannels.Ui,
            User = user,
        };

        var result = await node.Module.ExecuteAsync(wholeRequest, AbortToken);
        result.Refusal.Should().BeNull();
        result.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Done);
    }

    private async Task<(Guid WorkflowId, long Revision)> _AddCompensationFailedWorkflowAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store
    )
    {
        var now = _time.GetUtcNow();
        var rootId = Guid.NewGuid();
        var completionId = Guid.NewGuid();
        var root = new TimeJobEntity
        {
            Id = rootId,
            WorkflowId = rootId,
            Function = "orders.charge",
            ScheduledAt = now,
            Status = JobStatus.Idle,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var completion = new TimeJobEntity
        {
            Id = completionId,
            WorkflowId = rootId,
            Function = JobContract.WorkflowCompletionFunction,
            ScheduledAt = now,
            Status = JobStatus.Idle,
            OnNodeDeath = NodeDeathPolicy.Retry,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var instance = new JobWorkflowInstanceEntity
        {
            Id = rootId,
            Name = "dashboard-repair-workflow",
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

        await store.AddWorkflowAsync(
            instance,
            root,
            completion,
            [staticComp],
            deadlineDuration: null,
            seeder: null,
            AbortToken
        );

        var rootClaim = (await store.AcquireImmediateTimeJobsAsync([rootId], AbortToken)).Single();
        var rootLease = JobsLeaseTables.TimeJob(rootClaim.Id, rootClaim.Lease.Generation);
        (await store.ArmStaticCompensationAsync(rootLease, rootId, AbortToken))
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
        (await store.UpdateTimeJobAsync(failRoot, AbortToken)).Should().Be(1);
        await _CompleteWorkflowAsync(store, rootId, completionId, expectFinalTransition: false);

        var compItems = await store.GetWorkflowCompensationsAsync(
            rootId,
            failedOnly: false,
            limit: 10,
            cancellationToken: AbortToken
        );
        var undoId = compItems.Single().UndoJobId!.Value;
        var undoClaim = (await store.AcquireImmediateTimeJobsAsync([undoId], AbortToken)).Single();
        var failUndo = new JobExecutionState
        {
            JobId = undoClaim.Id,
            FunctionName = undoClaim.Function,
            ClaimOwner = undoClaim.Lease.Holder!,
            ClaimGeneration = undoClaim.Lease.Generation,
            Type = JobType.TimeJob,
        }.SetProperty(x => x.Status, JobStatus.Failed);
        (await store.UpdateTimeJobAsync(failUndo, AbortToken)).Should().Be(1);
        await _CompleteWorkflowAsync(store, rootId, completionId, expectFinalTransition: false);

        var workflow = await store.GetWorkflowAsync(rootId, AbortToken);
        workflow.Should().NotBeNull();
        workflow!.Status.Should().Be(JobWorkflowStatus.CompensationFailed);
        return (rootId, workflow.Revision);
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
            ScheduledAt = now.AddHours(1),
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
            ScheduledAt = now.AddHours(1),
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
