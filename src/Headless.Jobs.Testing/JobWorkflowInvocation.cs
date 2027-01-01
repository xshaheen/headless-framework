// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Jobs.Testing;

/// <summary>
/// One recorded execution attempt observed by <see cref="JobWorkflowTestHarness"/>, whether handled by a registered
/// job handler or intercepted by a harness stub.
/// </summary>
public sealed record JobWorkflowInvocation
{
    /// <summary>Identifier of the executing time job or cron occurrence row.</summary>
    public required Guid JobId { get; init; }

    /// <summary>Identifier of the workflow instance, or <see langword="null"/> for standalone/cron runs.</summary>
    public Guid? WorkflowId { get; init; }

    /// <summary>Identifier of the forward workflow step this compensation attempt undoes, or <see langword="null"/> for forward steps.</summary>
    public Guid? CompensationForStepId { get; init; }

    /// <summary><see langword="true"/> when this invocation ran as a workflow compensation undo job.</summary>
    public bool IsCompensation => CompensationForStepId is not null;

    /// <summary>Registered durable function name executed by this attempt.</summary>
    public required string FunctionName { get; init; }

    /// <summary>Optional display label of this workflow step, or <see langword="null"/>.</summary>
    public string? StepName { get; init; }

    /// <summary>Bound output key name of this workflow step, or <see langword="null"/>.</summary>
    public string? ResultName { get; init; }

    /// <summary>Bound output key version of this workflow step, or <see langword="null"/>.</summary>
    public string? ResultVersion { get; init; }

    /// <summary>Declared decision path name when this step is a decision path root, or <see langword="null"/>.</summary>
    public string? DecisionPath { get; init; }

    /// <summary>
    /// Buffered decision path chosen by this attempt on a successful invocation exit with no fatal verdict, or
    /// <see langword="null"/> otherwise. Use
    /// <see cref="JobWorkflowTestHarness.GetSelectedDecisionAsync(Guid, CancellationToken)"/> to assert durable
    /// settlement.
    /// </summary>
    public string? SelectedDecisionPath { get; init; }

    /// <summary>Zero-based attempt number (<see cref="JobContext.RetryCount"/>).</summary>
    public required int Attempt { get; init; }

    /// <summary>Harness clock instant when the attempt started.</summary>
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>Harness clock instant when the attempt completed or threw.</summary>
    public DateTimeOffset? CompletedAt { get; init; }

    /// <summary><see langword="true"/> when a harness stub replaced the step handler for this attempt.</summary>
    public required bool WasStubbed { get; init; }

    /// <summary>The exception thrown by the attempt, if any.</summary>
    public Exception? Exception { get; init; }

    /// <summary>The error the attempt returned, or <see langword="null"/> when it succeeded or threw.</summary>
    public Error? Error { get; init; }
}
