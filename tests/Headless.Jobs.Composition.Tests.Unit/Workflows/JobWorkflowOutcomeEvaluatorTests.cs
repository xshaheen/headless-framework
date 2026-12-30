// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Testing.Tests;

namespace Tests.Workflows;

public sealed class JobWorkflowOutcomeEvaluatorTests : TestBase
{
    [Fact]
    public void returns_cancelled_when_instance_cancel_requested_even_if_members_succeeded_or_failed()
    {
        var rootId = Guid.NewGuid();
        var members = new[]
        {
            _Member(rootId, parentId: null, runCondition: null, JobStatus.Succeeded),
            _Member(Guid.NewGuid(), rootId, RunCondition.OnSuccess, JobStatus.Failed),
        };

        JobWorkflowOutcomeEvaluator.Evaluate(cancelRequested: true, members).Should().Be(JobWorkflowStatus.Cancelled);
    }

    [Fact]
    public void returns_succeeded_when_all_members_succeeded_or_skipped()
    {
        var rootId = Guid.NewGuid();
        var members = new[]
        {
            _Member(rootId, parentId: null, runCondition: null, JobStatus.DueDone),
            _Member(Guid.NewGuid(), rootId, RunCondition.OnSuccess, JobStatus.Succeeded),
            _Member(Guid.NewGuid(), rootId, RunCondition.OnFailure, JobStatus.Skipped),
        };

        JobWorkflowOutcomeEvaluator.Evaluate(cancelRequested: false, members).Should().Be(JobWorkflowStatus.Succeeded);
    }

    [Fact]
    public void returns_skipped_when_maximum_lateness_ended_the_workflow()
    {
        var rootId = Guid.NewGuid();
        var members = new[]
        {
            _Member(rootId, parentId: null, runCondition: null, JobStatus.Skipped),
            _Member(Guid.NewGuid(), rootId, RunCondition.OnSuccess, JobStatus.Skipped),
        };

        var status = JobWorkflowOutcomeEvaluator.Evaluate(JobWorkflowEndReason.MaxLateness, members);

        status.Should().Be(JobWorkflowStatus.Skipped);
        status.IsFinal().Should().BeTrue();
    }

    [Fact]
    public void returns_failed_when_a_failure_went_unhandled()
    {
        var rootId = Guid.NewGuid();
        var members = new[]
        {
            _Member(rootId, parentId: null, runCondition: null, JobStatus.Failed),
            _Member(Guid.NewGuid(), rootId, RunCondition.OnSuccess, JobStatus.Skipped),
        };

        JobWorkflowOutcomeEvaluator.Evaluate(cancelRequested: false, members).Should().Be(JobWorkflowStatus.Failed);
    }

    [Fact]
    public void returns_succeeded_when_a_failed_step_is_handled_by_a_succeeded_catch()
    {
        var rootId = Guid.NewGuid();
        var members = new[]
        {
            _Member(rootId, parentId: null, runCondition: null, JobStatus.Failed),
            _Member(Guid.NewGuid(), rootId, RunCondition.OnFailure, JobStatus.Succeeded),
        };

        JobWorkflowOutcomeEvaluator.Evaluate(cancelRequested: false, members).Should().Be(JobWorkflowStatus.Succeeded);
    }

    [Fact]
    public void returns_succeeded_when_a_failed_catch_is_itself_handled_by_a_downstream_catch()
    {
        var rootId = Guid.NewGuid();
        var catch1Id = Guid.NewGuid();
        var catch2Id = Guid.NewGuid();
        var members = new[]
        {
            _Member(rootId, parentId: null, runCondition: null, JobStatus.Failed),
            _Member(catch1Id, rootId, RunCondition.OnFailure, JobStatus.Failed),
            _Member(catch2Id, catch1Id, RunCondition.OnFailure, JobStatus.DueDone),
        };

        JobWorkflowOutcomeEvaluator.Evaluate(cancelRequested: false, members).Should().Be(JobWorkflowStatus.Succeeded);
    }

    [Fact]
    public void returns_failed_when_a_catch_failed_and_had_no_recovery_of_its_own()
    {
        var rootId = Guid.NewGuid();
        var catchId = Guid.NewGuid();
        var members = new[]
        {
            _Member(rootId, parentId: null, runCondition: null, JobStatus.Failed),
            _Member(catchId, rootId, RunCondition.OnFailure, JobStatus.Failed),
        };

        JobWorkflowOutcomeEvaluator.Evaluate(cancelRequested: false, members).Should().Be(JobWorkflowStatus.Failed);
    }

    [Fact]
    public void returns_cancelled_when_a_step_ended_cancelled_with_no_unhandled_failure()
    {
        var rootId = Guid.NewGuid();
        var members = new[]
        {
            _Member(rootId, parentId: null, runCondition: null, JobStatus.Succeeded),
            _Member(Guid.NewGuid(), rootId, RunCondition.OnSuccess, JobStatus.Cancelled),
        };

        JobWorkflowOutcomeEvaluator.Evaluate(cancelRequested: false, members).Should().Be(JobWorkflowStatus.Cancelled);
    }

    [Fact]
    public void returns_failed_over_cancelled_when_both_an_unhandled_failure_and_cancellation_exist()
    {
        var rootId = Guid.NewGuid();
        var members = new[]
        {
            _Member(rootId, parentId: null, runCondition: null, JobStatus.Failed),
            _Member(Guid.NewGuid(), rootId, RunCondition.OnFailure, JobStatus.Cancelled),
        };

        JobWorkflowOutcomeEvaluator.Evaluate(cancelRequested: false, members).Should().Be(JobWorkflowStatus.Failed);
    }

    [Fact]
    public void all_completed_join_that_succeeded_covers_failed_and_cancelled_branches()
    {
        var rootId = Guid.NewGuid();
        var joinId = Guid.NewGuid();
        var members = new[]
        {
            _Member(rootId, parentId: null, runCondition: null, JobStatus.Succeeded),
            _Member(Guid.NewGuid(), rootId, RunCondition.OnSuccess, JobStatus.Failed, joinId: joinId),
            _Member(Guid.NewGuid(), rootId, RunCondition.OnSuccess, JobStatus.Cancelled, joinId: joinId),
            _Member(joinId, rootId, RunCondition.OnSuccess, JobStatus.Succeeded, joinPolicy: JoinPolicy.AllCompleted),
        };

        JobWorkflowOutcomeEvaluator.Evaluate(cancelRequested: false, members).Should().Be(JobWorkflowStatus.Succeeded);
    }

    [Fact]
    public void all_succeeded_failed_join_is_handled_when_its_catch_succeeds()
    {
        var rootId = Guid.NewGuid();
        var joinId = Guid.NewGuid();
        var members = new[]
        {
            _Member(rootId, parentId: null, runCondition: null, JobStatus.Succeeded),
            _Member(Guid.NewGuid(), rootId, RunCondition.OnSuccess, JobStatus.Failed, joinId: joinId),
            _Member(Guid.NewGuid(), rootId, RunCondition.OnSuccess, JobStatus.Succeeded, joinId: joinId),
            _Member(joinId, rootId, RunCondition.OnSuccess, JobStatus.Failed, joinPolicy: JoinPolicy.AllSucceeded),
            _Member(Guid.NewGuid(), joinId, RunCondition.OnFailure, JobStatus.Succeeded),
        };

        JobWorkflowOutcomeEvaluator.Evaluate(cancelRequested: false, members).Should().Be(JobWorkflowStatus.Succeeded);
    }

    [Fact]
    public void cancelled_join_ends_workflow_cancelled_even_if_another_branch_had_already_failed()
    {
        var rootId = Guid.NewGuid();
        var joinId = Guid.NewGuid();
        var members = new[]
        {
            _Member(rootId, parentId: null, runCondition: null, JobStatus.Succeeded),
            _Member(Guid.NewGuid(), rootId, RunCondition.OnSuccess, JobStatus.Failed, joinId: joinId),
            _Member(Guid.NewGuid(), rootId, RunCondition.OnSuccess, JobStatus.Cancelled, joinId: joinId),
            _Member(joinId, rootId, RunCondition.OnSuccess, JobStatus.Cancelled, joinPolicy: JoinPolicy.AllSucceeded),
        };

        JobWorkflowOutcomeEvaluator.Evaluate(cancelRequested: false, members).Should().Be(JobWorkflowStatus.Cancelled);
    }

    [Fact]
    public void skipped_join_speaks_for_nothing_so_branch_failures_and_cancellations_count_directly()
    {
        var rootId = Guid.NewGuid();
        var joinId = Guid.NewGuid();
        var membersWithFailedBranch = new[]
        {
            _Member(rootId, parentId: null, runCondition: null, JobStatus.Succeeded),
            _Member(Guid.NewGuid(), rootId, RunCondition.OnSuccess, JobStatus.Failed, joinId: joinId),
            _Member(Guid.NewGuid(), rootId, RunCondition.OnSuccess, JobStatus.Succeeded, joinId: joinId),
            _Member(joinId, rootId, RunCondition.OnSuccess, JobStatus.Skipped, joinPolicy: JoinPolicy.AllCompleted),
        };

        JobWorkflowOutcomeEvaluator
            .Evaluate(cancelRequested: false, membersWithFailedBranch)
            .Should()
            .Be(JobWorkflowStatus.Failed);

        var membersWithCancelledBranch = new[]
        {
            _Member(rootId, parentId: null, runCondition: null, JobStatus.Succeeded),
            _Member(Guid.NewGuid(), rootId, RunCondition.OnSuccess, JobStatus.Cancelled, joinId: joinId),
            _Member(Guid.NewGuid(), rootId, RunCondition.OnSuccess, JobStatus.Succeeded, joinId: joinId),
            _Member(joinId, rootId, RunCondition.OnSuccess, JobStatus.Skipped, joinPolicy: JoinPolicy.AllCompleted),
        };

        JobWorkflowOutcomeEvaluator
            .Evaluate(cancelRequested: false, membersWithCancelledBranch)
            .Should()
            .Be(JobWorkflowStatus.Cancelled);
    }

    [Fact]
    public void plan_retry_selects_failed_frontier_and_all_downstream_descendants()
    {
        var rootId = Guid.NewGuid();
        var midId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        var grandChildId = Guid.NewGuid();
        var siblingCatchId = Guid.NewGuid();

        var members = new[]
        {
            _RetryMember(rootId, parentId: null, runCondition: null, JobStatus.Succeeded),
            _RetryMember(
                siblingCatchId,
                rootId,
                RunCondition.OnFailure,
                JobStatus.Skipped,
                skippedReason: ChainRunConditionRules.RunConditionMismatchReason
            ),
            _RetryMember(midId, rootId, RunCondition.OnSuccess, JobStatus.Failed),
            _RetryMember(
                childId,
                midId,
                RunCondition.OnSuccess,
                JobStatus.Skipped,
                skippedReason: ChainRunConditionRules.RunConditionMismatchReason
            ),
            _RetryMember(
                grandChildId,
                childId,
                RunCondition.OnSuccess,
                JobStatus.Skipped,
                skippedReason: ChainRunConditionRules.AncestorSkippedReason
            ),
        };

        var plan = JobWorkflowOutcomeEvaluator.PlanRetry(members);

        plan.CanRetry.Should().BeTrue();
        plan.RefusalReason.Should().Be(WorkflowRetryRefusalReason.None);
        plan.FrontierRootIds.Should().Equal([midId]);
        plan.SelectedIds.Should().BeEquivalentTo([midId, childId, grandChildId]);
        plan.SelectedIds.Should().NotContain([rootId, siblingCatchId]);
    }

    [Fact]
    public void plan_retry_expands_policy_failed_join_into_unsuccessful_branches_but_keeps_branches_when_join_handler_failed()
    {
        var rootId = Guid.NewGuid();
        var b1Id = Guid.NewGuid();
        var b2Id = Guid.NewGuid();
        var joinId = Guid.NewGuid();
        var afterJoinId = Guid.NewGuid();

        // 1. Join failed by policy (JoinBranchesNotSucceeded) -> failed branch b1 is frontier root; succeeded b2 stays out.
        var policyFailedMembers = new[]
        {
            _RetryMember(rootId, null, null, JobStatus.Succeeded),
            _RetryMember(b1Id, rootId, RunCondition.OnSuccess, JobStatus.Failed, joinId: joinId),
            _RetryMember(b2Id, rootId, RunCondition.OnSuccess, JobStatus.Succeeded, joinId: joinId),
            _RetryMember(
                joinId,
                rootId,
                RunCondition.OnSuccess,
                JobStatus.Failed,
                joinPolicy: JoinPolicy.AllSucceeded,
                failureFingerprint: JobFailureFingerprints.JoinBranchesNotSucceeded
            ),
            _RetryMember(
                afterJoinId,
                joinId,
                RunCondition.OnSuccess,
                JobStatus.Skipped,
                skippedReason: ChainRunConditionRules.RunConditionMismatchReason
            ),
        };

        var policyPlan = JobWorkflowOutcomeEvaluator.PlanRetry(policyFailedMembers);
        policyPlan.CanRetry.Should().BeTrue();
        policyPlan.FrontierRootIds.Should().Equal([b1Id]);
        policyPlan.SelectedIds.Should().BeEquivalentTo([b1Id, joinId, afterJoinId]);
        policyPlan.SelectedIds.Should().NotContain([rootId, b2Id]);

        // 2. Join handler itself failed (non-policy fingerprint) -> join itself is frontier root; all branches stay out.
        var handlerFailedMembers = new[]
        {
            _RetryMember(rootId, null, null, JobStatus.Succeeded),
            _RetryMember(b1Id, rootId, RunCondition.OnSuccess, JobStatus.Succeeded, joinId: joinId),
            _RetryMember(b2Id, rootId, RunCondition.OnSuccess, JobStatus.Succeeded, joinId: joinId),
            _RetryMember(
                joinId,
                rootId,
                RunCondition.OnSuccess,
                JobStatus.Failed,
                joinPolicy: JoinPolicy.AllSucceeded,
                failureFingerprint: "app:JoinHandlerException"
            ),
            _RetryMember(
                afterJoinId,
                joinId,
                RunCondition.OnSuccess,
                JobStatus.Skipped,
                skippedReason: ChainRunConditionRules.RunConditionMismatchReason
            ),
        };

        var handlerPlan = JobWorkflowOutcomeEvaluator.PlanRetry(handlerFailedMembers);
        handlerPlan.CanRetry.Should().BeTrue();
        handlerPlan.FrontierRootIds.Should().Equal([joinId]);
        handlerPlan.SelectedIds.Should().BeEquivalentTo([joinId, afterJoinId]);
        handlerPlan.SelectedIds.Should().NotContain([rootId, b1Id, b2Id]);
    }

    [Fact]
    public void plan_retry_reduces_overlapping_failed_parent_and_failed_catch_to_earliest_frontier_and_excludes_handled_catch()
    {
        var rootId = Guid.NewGuid();
        var failedStepId = Guid.NewGuid();
        var failedCatchId = Guid.NewGuid();
        var afterCatchId = Guid.NewGuid();
        var handledStepId = Guid.NewGuid();
        var handledCatchId = Guid.NewGuid();

        var members = new[]
        {
            _RetryMember(rootId, null, null, JobStatus.Succeeded),
            // Handled branch: failed step + succeeded Catch -> excluded from retry!
            _RetryMember(handledStepId, rootId, RunCondition.OnSuccess, JobStatus.Failed),
            _RetryMember(handledCatchId, handledStepId, RunCondition.OnFailure, JobStatus.Succeeded),
            // Unhandled branch: failed step + failed Catch -> overlapping roots collapse to failedStepId!
            _RetryMember(failedStepId, rootId, RunCondition.OnSuccess, JobStatus.Failed),
            _RetryMember(failedCatchId, failedStepId, RunCondition.OnFailure, JobStatus.Failed),
            _RetryMember(
                afterCatchId,
                failedCatchId,
                RunCondition.OnSuccess,
                JobStatus.Skipped,
                skippedReason: ChainRunConditionRules.RunConditionMismatchReason
            ),
        };

        var plan = JobWorkflowOutcomeEvaluator.PlanRetry(members);

        plan.CanRetry.Should().BeTrue();
        plan.FrontierRootIds.Should().Equal([failedStepId]);
        plan.SelectedIds.Should().BeEquivalentTo([failedStepId, failedCatchId, afterCatchId]);
        plan.SelectedIds.Should().NotContain([rootId, handledStepId, handledCatchId]);
    }

    [Fact]
    public void plan_retry_handles_failed_decider_and_preserves_pruned_decision_paths_when_decider_succeeded()
    {
        var deciderId = Guid.NewGuid();
        var takenStepId = Guid.NewGuid();
        var prunedStepId = Guid.NewGuid();

        // 1. Decider succeeded and chose taken path; taken path failed -> pruned path stays untouched.
        var succeededDeciderMembers = new[]
        {
            _RetryMember(deciderId, null, null, JobStatus.Succeeded),
            _RetryMember(takenStepId, deciderId, RunCondition.OnDecision, JobStatus.Failed),
            _RetryMember(
                prunedStepId,
                deciderId,
                RunCondition.OnDecision,
                JobStatus.Skipped,
                skippedReason: ChainRunConditionRules.DecisionPathNotSelectedReason
            ),
        };

        var takenPlan = JobWorkflowOutcomeEvaluator.PlanRetry(succeededDeciderMembers);
        takenPlan.CanRetry.Should().BeTrue();
        takenPlan.FrontierRootIds.Should().Equal([takenStepId]);
        takenPlan.SelectedIds.Should().BeEquivalentTo([takenStepId]);
        takenPlan.SelectedIds.Should().NotContain([deciderId, prunedStepId]);

        // 2. Decider itself failed -> both decision paths skipped by DecisionPathNotSelectedReason are reset with decider.
        var failedDeciderMembers = new[]
        {
            _RetryMember(deciderId, null, null, JobStatus.Failed),
            _RetryMember(
                takenStepId,
                deciderId,
                RunCondition.OnDecision,
                JobStatus.Skipped,
                skippedReason: ChainRunConditionRules.DecisionPathNotSelectedReason
            ),
            _RetryMember(
                prunedStepId,
                deciderId,
                RunCondition.OnDecision,
                JobStatus.Skipped,
                skippedReason: ChainRunConditionRules.DecisionPathNotSelectedReason
            ),
        };

        var failedDeciderPlan = JobWorkflowOutcomeEvaluator.PlanRetry(failedDeciderMembers);
        failedDeciderPlan.CanRetry.Should().BeTrue();
        failedDeciderPlan.FrontierRootIds.Should().Equal([deciderId]);
        failedDeciderPlan.SelectedIds.Should().BeEquivalentTo([deciderId, takenStepId, prunedStepId]);
    }

    [Fact]
    public void plan_retry_refuses_every_ineligible_selection_reason()
    {
        var rootId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var joinId = Guid.NewGuid();

        // 1. Empty selection (all succeeded)
        JobWorkflowOutcomeEvaluator
            .PlanRetry([_RetryMember(rootId, null, null, JobStatus.Succeeded)])
            .RefusalReason.Should()
            .Be(WorkflowRetryRefusalReason.EmptySelection);

        // 2. Non-terminal member
        JobWorkflowOutcomeEvaluator
            .PlanRetry([
                _RetryMember(rootId, null, null, JobStatus.Failed),
                _RetryMember(childId, rootId, RunCondition.OnSuccess, JobStatus.Idle),
            ])
            .RefusalReason.Should()
            .Be(WorkflowRetryRefusalReason.NonTerminalMember);

        // 3. Reset set includes a Succeeded / DueDone descendant (e.g., OnAny child that succeeded under a failed step)
        JobWorkflowOutcomeEvaluator
            .PlanRetry([
                _RetryMember(rootId, null, null, JobStatus.Failed),
                _RetryMember(childId, rootId, RunCondition.OnAnyCompletedStatus, JobStatus.Succeeded),
            ])
            .RefusalReason.Should()
            .Be(WorkflowRetryRefusalReason.IncludesSuccess);

        // 4. Reset set includes a Cancelled member (e.g., cancelled branch under policy-failed join)
        JobWorkflowOutcomeEvaluator
            .PlanRetry([
                _RetryMember(rootId, null, null, JobStatus.Succeeded),
                _RetryMember(branchId, rootId, RunCondition.OnSuccess, JobStatus.Cancelled, joinId: joinId),
                _RetryMember(
                    joinId,
                    rootId,
                    RunCondition.OnSuccess,
                    JobStatus.Failed,
                    joinPolicy: JoinPolicy.AllSucceeded,
                    failureFingerprint: JobFailureFingerprints.JoinBranchesNotSucceeded
                ),
            ])
            .RefusalReason.Should()
            .Be(WorkflowRetryRefusalReason.IncludesCancellation);

        // 5. Reset set includes a non-run-condition skip (e.g. NodeDeathPolicy.Skip or WaitBranchNotTakenReason)
        JobWorkflowOutcomeEvaluator
            .PlanRetry([
                _RetryMember(rootId, null, null, JobStatus.Failed),
                _RetryMember(
                    childId,
                    rootId,
                    RunCondition.OnSuccess,
                    JobStatus.Skipped,
                    skippedReason: "Node died while running (NodeDeathPolicy.Skip)"
                ),
            ])
            .RefusalReason.Should()
            .Be(WorkflowRetryRefusalReason.IncludesNonRunConditionSkip);

        JobWorkflowOutcomeEvaluator
            .PlanRetry([
                _RetryMember(rootId, null, null, JobStatus.Failed),
                _RetryMember(
                    childId,
                    rootId,
                    RunCondition.OnSuccess,
                    JobStatus.Skipped,
                    skippedReason: ChainRunConditionRules.WaitBranchNotTakenReason
                ),
            ])
            .RefusalReason.Should()
            .Be(WorkflowRetryRefusalReason.IncludesNonRunConditionSkip);

        // 6. Reset set includes a wait that was already armed, consumed, or closed
        JobWorkflowOutcomeEvaluator
            .PlanRetry([
                _RetryMember(
                    rootId,
                    null,
                    null,
                    JobStatus.Failed,
                    isWait: true,
                    waitArmedAt: new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero)
                ),
            ])
            .RefusalReason.Should()
            .Be(WorkflowRetryRefusalReason.IncludesTouchedWait);

        JobWorkflowOutcomeEvaluator
            .PlanRetry(
                [
                    _RetryMember(rootId, null, null, JobStatus.Failed),
                    _RetryMember(
                        childId,
                        rootId,
                        RunCondition.OnSuccess,
                        JobStatus.Skipped,
                        skippedReason: ChainRunConditionRules.RunConditionMismatchReason,
                        isWait: true
                    ),
                ],
                signalKeyStatesByWaitId: new Dictionary<Guid, JobSignalKeyState>
                {
                    [childId] = JobSignalKeyState.Closed,
                }
            )
            .RefusalReason.Should()
            .Be(WorkflowRetryRefusalReason.IncludesTouchedWait);

        // 7. Untouched Reserved wait with WaitArmedAt == null and Reserved key IS accepted
        var untouchedWaitPlan = JobWorkflowOutcomeEvaluator.PlanRetry(
            [
                _RetryMember(rootId, null, null, JobStatus.Failed),
                _RetryMember(
                    childId,
                    rootId,
                    RunCondition.OnSuccess,
                    JobStatus.Skipped,
                    skippedReason: ChainRunConditionRules.RunConditionMismatchReason,
                    isWait: true,
                    waitArmedAt: null
                ),
            ],
            signalKeyStatesByWaitId: new Dictionary<Guid, JobSignalKeyState> { [childId] = JobSignalKeyState.Reserved }
        );
        untouchedWaitPlan.CanRetry.Should().BeTrue();
        untouchedWaitPlan.SelectedIds.Should().BeEquivalentTo([rootId, childId]);
    }

    private static WorkflowMemberProjection _Member(
        Guid id,
        Guid? parentId,
        RunCondition? runCondition,
        JobStatus status,
        Guid? joinId = null,
        JoinPolicy? joinPolicy = null
    ) =>
        new()
        {
            Id = id,
            ParentId = parentId,
            RunCondition = runCondition,
            JoinId = joinId,
            JoinPolicy = joinPolicy,
            Status = status,
        };

    private static WorkflowRetryMember _RetryMember(
        Guid id,
        Guid? parentId,
        RunCondition? runCondition,
        JobStatus status,
        Guid? joinId = null,
        JoinPolicy? joinPolicy = null,
        string? skippedReason = null,
        string? failureFingerprint = null,
        bool isWait = false,
        DateTimeOffset? waitArmedAt = null
    ) =>
        new()
        {
            Id = id,
            ParentId = parentId,
            RunCondition = runCondition,
            JoinId = joinId,
            JoinPolicy = joinPolicy,
            Status = status,
            SkippedReason = skippedReason,
            FailureFingerprint = failureFingerprint,
            Function = isWait ? JobContract.WorkflowWaitFunction : "orders.step",
            WaitArmedAt = waitArmedAt,
        };
}
