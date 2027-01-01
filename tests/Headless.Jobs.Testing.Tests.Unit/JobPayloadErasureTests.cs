// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Jobs.Testing;
using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>Payload erasure over the state only a running scheduler writes: workflows, undo data, and signals.</summary>
public sealed class JobPayloadErasureTests : TestBase
{
    private sealed record ForwardArgs(string OrderId);

    private sealed record ChargeArgs(string OrderId);

    private sealed record UndoArgs(string OrderId);

    private sealed record Reservation(string HoldId);

    private static readonly JobStepKey<Reservation> _ReserveKey = new("erasure.reserve", "v1");
    private static readonly JobSignalKey<string> _ApprovalKey = new("erasure.approval", "v1");

    [Fact]
    public async Task should_erase_every_payload_surface_of_a_finished_workflow_and_an_early_reply()
    {
        await using var harness = _Harness(undoFails: false);
        var workflowId = await harness.Scheduler.EnqueueAsync(_Saga("ord-1"), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);
        (await harness.GetWorkflowAsync(workflowId, AbortToken))!.Status.Should().Be(JobWorkflowStatus.Compensated);
        await harness.Scheduler.SignalAsync(_ApprovalKey, "nobody-waits", "secret", AbortToken);
        var stepsWithRequest = await _CountRequestsAsync(harness, workflowId);

        var scoped = await harness.Scheduler.ErasePayloadsAsync(
            new JobPayloadErasureQuery { JobIds = [workflowId] },
            AbortToken
        );

        scoped.TimeJobRequestsErased.Should().Be(stepsWithRequest).And.BePositive();
        scoped.JobValuesDeleted.Should().BePositive();
        scoped.CompensationRequestsErased.Should().Be(1);
        scoped.SignalPayloadsErased.Should().Be(0, "a reply no wait owns belongs to no job identifier");
        scoped.HasMore.Should().BeFalse();
        (await _CountRequestsAsync(harness, workflowId)).Should().Be(0);

        var rest = await harness.Scheduler.ErasePayloadsAsync(new JobPayloadErasureQuery(), AbortToken);

        rest.Should().Be(new JobPayloadErasureResult { SignalPayloadsErased = 1 });
        (await harness.Scheduler.ErasePayloadsAsync(new JobPayloadErasureQuery(), AbortToken))
            .TotalAffected.Should()
            .Be(0);

        // The removed reply no longer counts as stored, so sending it again keeps it for a later wait.
        var resent = await harness.Scheduler.SignalAsync(_ApprovalKey, "nobody-waits", "secret", AbortToken);
        resent.Should().Be(JobSignalOutcome.Stored);
    }

    [Fact]
    public async Task should_keep_payloads_of_a_waiting_workflow_until_it_finishes()
    {
        await using var harness = _Harness(undoFails: false);
        var builder = JobWorkflow.Named("waiting").Start(new ForwardArgs("ord-2"));
        builder.Root.Named(_ReserveKey).WaitFor(_ApprovalKey, "ord-2", TimeSpan.FromDays(1));
        var workflowId = await harness.Scheduler.EnqueueAsync(builder.Build(), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);
        (await harness.GetWorkflowAsync(workflowId, AbortToken))!.Status.Should().Be(JobWorkflowStatus.Running);
        var requests = await _CountRequestsAsync(harness, workflowId);

        var whileWaiting = await harness.Scheduler.ErasePayloadsAsync(new JobPayloadErasureQuery(), AbortToken);

        whileWaiting.TotalAffected.Should().Be(0);
        (await _CountRequestsAsync(harness, workflowId)).Should().Be(requests).And.BePositive();

        await harness.Scheduler.SignalAsync(_ApprovalKey, "ord-2", "approved", AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);
        (await harness.GetWorkflowAsync(workflowId, AbortToken))!.Status.Should().Be(JobWorkflowStatus.Succeeded);

        var finished = await harness.Scheduler.ErasePayloadsAsync(new JobPayloadErasureQuery(), AbortToken);

        finished.TimeJobRequestsErased.Should().Be(requests);
        finished.JobValuesDeleted.Should().BePositive();
        (await _CountRequestsAsync(harness, workflowId)).Should().Be(0);
    }

    [Fact]
    public async Task should_keep_payloads_of_a_workflow_whose_compensation_failed()
    {
        await using var harness = _Harness(undoFails: true);
        var workflowId = await harness.Scheduler.EnqueueAsync(_Saga("ord-3"), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);
        (await harness.GetWorkflowAsync(workflowId, AbortToken))!
            .Status.Should()
            .Be(JobWorkflowStatus.CompensationFailed);
        var requests = await _CountRequestsAsync(harness, workflowId);

        var result = await harness.Scheduler.ErasePayloadsAsync(new JobPayloadErasureQuery(), AbortToken);

        result.TotalAffected.Should().Be(0);
        (await _CountRequestsAsync(harness, workflowId)).Should().Be(requests).And.BePositive();
    }

    private static JobWorkflowTestHarness _Harness(bool undoFails)
    {
        return JobWorkflowTestHarness
            .Create()
            .AddJob<ForwardArgs>("erasure.reserve", (context, _) =>
            {
                context.SetResult(_ReserveKey, new Reservation($"hold-{context.Request.OrderId}"));

                return ValueTask.FromResult(Result.Success);
            })
            .AddJob<ChargeArgs>("erasure.charge", (_, _) => throw new InvalidOperationException("charge declined"))
            .AddJob<UndoArgs>("erasure.release", (_, _) =>
                undoFails ? throw new InvalidOperationException("release failed") : ValueTask.FromResult(Result.Success)
            )
            .Build();
    }

    private static JobWorkflow _Saga(string orderId)
    {
        var builder = JobWorkflow.Named("saga").Start(new ForwardArgs(orderId), new JobOptions { Retries = 0 });
        builder
            .Root.Named(_ReserveKey)
            .CompensateWith(new UndoArgs(orderId), new JobCompensationOptions { Retries = 0 })
            .Then(new ChargeArgs(orderId), new JobOptions { Retries = 0 })
            .Named("charge");

        return builder.Build();
    }

    private async Task<int> _CountRequestsAsync(JobWorkflowTestHarness harness, Guid workflowId)
    {
        var steps = await harness.GetWorkflowStepsAsync(workflowId, AbortToken);
        var count = 0;

        foreach (var step in steps)
        {
            if ((await harness.GetTimeJobAsync(step.Id, AbortToken))?.Request is not null)
            {
                count++;
            }
        }

        return count;
    }
}
