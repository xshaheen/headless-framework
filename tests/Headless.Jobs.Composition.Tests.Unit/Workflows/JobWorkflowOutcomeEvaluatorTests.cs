// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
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
}
