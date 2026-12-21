// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Determines when a child time job is eligible to run relative to its parent's terminal status.
/// Set on <c>TimeJobEntity.RunCondition</c> when a <see cref="JobWorkflow"/> is persisted —
/// <c>Then</c> maps to <see cref="OnSuccess"/> and <c>Catch</c> to <see cref="OnFailure"/>.
/// </summary>
/// <remarks>
/// New members may be added in future versions; consumers assign this enum rather than
/// <see langword="switch"/>-ing on incoming values, so existing members and their explicit values remain stable.
/// </remarks>
[PublicAPI]
public enum RunCondition
{
    /// <summary>
    /// Run only if the parent completed successfully
    /// (status is <c>Succeeded</c> or <c>DueDone</c>).
    /// </summary>
    OnSuccess = 0,

    /// <summary>Run only if the parent reached the <c>Failed</c> terminal state.</summary>
    OnFailure = 1,

    /// <summary>Run only if the parent reached the <c>Cancelled</c> terminal state.</summary>
    OnCancelled = 2,

    /// <summary>Run if the parent reached either <c>Failed</c> or <c>Cancelled</c>.</summary>
    OnFailureOrCancelled = 3,

    /// <summary>
    /// Run after the parent reaches any terminal state except <c>Skipped</c>
    /// (<c>Succeeded</c>, <c>DueDone</c>, <c>Failed</c>, <c>Cancelled</c>). Equivalent to
    /// <see langword="finally"/> semantics that excludes intentional skips.
    /// </summary>
    OnAnyCompletedStatus = 4,

    /// <summary>
    /// Run concurrently with the parent while the parent is <c>InProgress</c>. The child is
    /// dispatched at the same time as the parent rather than waiting for a terminal state.
    /// </summary>
    InProgress = 5,

    /// <summary>
    /// Run only if the parent completed successfully (<c>Succeeded</c> or <c>DueDone</c>) and recorded a non-null
    /// <c>SelectedDecisionPath</c> equal (ordinally) to this child's non-null <c>DecisionPath</c>. Every other case
    /// for a terminal parent is a mismatch that skips this child and prunes its subtree.
    /// </summary>
    OnDecision = 6,
}
