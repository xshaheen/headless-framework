// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

#pragma warning disable MA0048 // Topic file grouping the forward retry planning projection, plan, and refusal reason.

/// <summary>
/// Why <see cref="JobWorkflowOutcomeEvaluator.PlanRetry"/> refused to reopen a failed workflow.
/// </summary>
[PublicAPI]
public enum WorkflowRetryRefusalReason
{
    /// <summary>The workflow retry selection is valid and eligible.</summary>
    None = 0,

    /// <summary>No unhandled failures (or no unsuccessful branches of a policy-failed join) were selected.</summary>
    EmptySelection = 1,

    /// <summary>A selected workflow member is not in a terminal status.</summary>
    NonTerminalMember = 2,

    /// <summary>The causal reset set includes a step that ended <c>Succeeded</c> or <c>DueDone</c>.</summary>
    IncludesSuccess = 3,

    /// <summary>The causal reset set includes a step that ended <c>Cancelled</c>.</summary>
    IncludesCancellation = 4,

    /// <summary>The causal reset set includes a <c>Skipped</c> step whose skip was not caused by a run condition.</summary>
    IncludesNonRunConditionSkip = 5,

    /// <summary>The causal reset set includes a wait whose signal occurrence was already armed, consumed, or closed.</summary>
    IncludesTouchedWait = 6,
}

/// <summary>
/// Minimal forward-member projection read under lock by <see cref="JobWorkflowOutcomeEvaluator.PlanRetry"/> to
/// compute the causal frontier and reset set for <see cref="IJobScheduler.RetryWorkflowAsync"/>.
/// </summary>
[PublicAPI]
public sealed record WorkflowRetryMember
{
    /// <summary>Gets the member job's identifier.</summary>
    public required Guid Id { get; init; }

    /// <summary>Gets the member job's parent identifier, or <see langword="null"/> for the root step.</summary>
    public Guid? ParentId { get; init; }

    /// <summary>Gets the member job's run condition relative to its parent.</summary>
    public RunCondition? RunCondition { get; init; }

    /// <summary>Gets the join identifier when this member is a fan-out branch.</summary>
    public Guid? JoinId { get; init; }

    /// <summary>Gets the join policy when this member is a fan-out join.</summary>
    public JoinPolicy? JoinPolicy { get; init; }

    /// <summary>Gets the member job's current lifecycle status.</summary>
    public required JobStatus Status { get; init; }

    /// <summary>Gets the persisted skip reason when <see cref="Status"/> is <see cref="JobStatus.Skipped"/>, if any.</summary>
    public string? SkippedReason { get; init; }

    /// <summary>Gets the persisted failure fingerprint when <see cref="Status"/> is <see cref="JobStatus.Failed"/>, if any.</summary>
    public string? FailureFingerprint { get; init; }

    /// <summary>Gets the member job's registered or reserved function name.</summary>
    public string? Function { get; init; }

    /// <summary>Gets the store-clock instant when a wait member was armed, or <see langword="null"/> if never armed.</summary>
    public DateTimeOffset? WaitArmedAt { get; init; }
}

/// <summary>
/// Authoritative selection and eligibility result produced by <see cref="JobWorkflowOutcomeEvaluator.PlanRetry"/>.
/// </summary>
[PublicAPI]
public sealed record WorkflowRetryPlan
{
    /// <summary>Gets whether the retry selection is valid and may be applied.</summary>
    public bool CanRetry => RefusalReason == WorkflowRetryRefusalReason.None && SelectedIds.Count > 0;

    /// <summary>Gets why retry was refused, or <see cref="WorkflowRetryRefusalReason.None"/> when eligible.</summary>
    public required WorkflowRetryRefusalReason RefusalReason { get; init; }

    /// <summary>Gets the stably ordered identifiers of the earliest causal frontier roots that become due now.</summary>
    public required IReadOnlyList<Guid> FrontierRootIds { get; init; }

    /// <summary>Gets the stably ordered identifiers of every forward member to reset (frontier roots plus all descendants).</summary>
    public required IReadOnlyList<Guid> SelectedIds { get; init; }

    internal static WorkflowRetryPlan Refused(WorkflowRetryRefusalReason reason) =>
        new()
        {
            RefusalReason = reason,
            FrontierRootIds = [],
            SelectedIds = [],
        };
}
