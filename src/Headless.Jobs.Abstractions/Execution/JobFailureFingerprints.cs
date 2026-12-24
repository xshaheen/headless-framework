// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// The failure fingerprint a failed time job or cron occurrence stores in <c>FailureFingerprint</c>, and the fixed
/// fingerprints for failures that have no exception to compute one from.
/// </summary>
/// <remarks>
/// <para>
/// A fingerprint groups failures by cause, so a dashboard can show one item per cause instead of one per first
/// exception line, which often carries ids and values. Every fingerprint starts with the algorithm version
/// (<see cref="VersionPrefix"/>); a change to the algorithm is a new version, and rows written under an older one keep
/// their groups until they age out.
/// </para>
/// <para>
/// When a handler throws, the executor computes the fingerprint from the live exception with
/// <c>Headless.FailureFingerprint.Compute</c> (in <c>Headless.Extensions</c>), the algorithm every Headless feature
/// shares: the innermost exception type, after unwrapping <see cref="AggregateException"/> and
/// <see cref="System.Reflection.TargetInvocationException"/>, plus the top three stack frames outside <c>System.*</c>
/// and <c>Microsoft.*</c>, each as a method full name with no line number and with compiler-generated lambda and async
/// state-machine names reduced to the declaring method. The result is the SHA-256 of those lines, truncated to 16 hex
/// characters. The executor carries it on <see cref="JobExecutionState.FailureFingerprint"/>, and the store writes it
/// beside the exception text.
/// </para>
/// <para>
/// A failure the store writes itself has no exception, so it stores one of the fixed values below, one per cause, in
/// the same conditional update that ends the run. A third-party persistence provider writes the same values for the
/// same causes, so every store groups those failures alike. Each value equals
/// <c>Headless.FailureFingerprint.ForCause</c> of its cause name; the values stay constants here because a provider
/// writes them inside an expression tree (an EF Core <c>SetProperty</c>), and this package does not reference
/// <c>Headless.Extensions</c>.
/// </para>
/// </remarks>
[PublicAPI]
public static class JobFailureFingerprints
{
    /// <summary>The prefix every version-1 fingerprint starts with.</summary>
    public const string VersionPrefix = "v1:";

    /// <summary>The longest fingerprint any version may store; the column's maximum length.</summary>
    public const int MaxLength = 64;

    /// <summary>
    /// The dead-node sweep ended a running <c>MarkFailed</c> run because the node that ran it left the cluster.
    /// </summary>
    public const string NodeNotAlive = VersionPrefix + "node-not-alive";

    /// <summary>
    /// The stalled-lease sweep ended a running <c>MarkFailed</c> run because its lease lapsed without renewal.
    /// </summary>
    public const string LeaseLapsed = VersionPrefix + "lease-lapsed";

    /// <summary>
    /// The node that ran a <c>MarkFailed</c> run stopped while the run was still in progress, and settled it as failed.
    /// </summary>
    public const string InterruptedByShutdown = VersionPrefix + "interrupted-by-shutdown";

    /// <summary>
    /// The executor refused to start a run because lease-lapse and node-death reclaims had already spent its retry
    /// budget on interrupted attempts.
    /// </summary>
    public const string RetryBudgetExhaustedByRecovery = VersionPrefix + "retry-budget-exhausted-by-recovery";

    /// <summary>
    /// The executor failed a fan-out's join without running it, because its policy is <c>AllSucceeded</c> and at least
    /// one branch did not succeed.
    /// </summary>
    public const string JoinBranchesNotSucceeded = VersionPrefix + "join-branches-not-succeeded";

    /// <summary>
    /// The handler intentionally ended the run without retries via <see cref="JobContext.Fail(string)"/>.
    /// </summary>
    public const string IntentionalFailure = VersionPrefix + "intentional-failure";

    /// <summary>
    /// The handler attempted an invalid <see cref="JobContext.SetResult{T}"/> call (wrong key, unbound step, duplicate
    /// assignment, oversized payload, or outside a forward workflow step).
    /// </summary>
    public const string InvalidStepOutput = VersionPrefix + "invalid-step-output";

    /// <summary>
    /// The handler attempted an invalid <see cref="JobContext.Decide(JobDecisionPath)"/> call (unknown path,
    /// conflicting choices, non-decider step, or outside a forward workflow step) or a decider step succeeded without
    /// choosing a declared path.
    /// </summary>
    public const string InvalidDecision = VersionPrefix + "invalid-decision";

    /// <summary>
    /// A durable workflow wait reached its due time on the store clock without receiving a matching signal.
    /// </summary>
    public const string WaitTimedOut = VersionPrefix + "wait-timed-out";

    /// <summary>
    /// A compensation undo attempt exceeded its bounded <c>AttemptTimeout</c> on the store clock and spent its retry
    /// budget on reclaim.
    /// </summary>
    public const string CompensationAttemptTimedOut = VersionPrefix + "compensation-attempt-timed-out";

    /// <summary>
    /// A runnable workflow member (forward step or undo job) went unclaimed past the configured workflow dispatch
    /// grace, indicating no compatible host claimed it in time.
    /// </summary>
    public const string DispatchGraceExpired = VersionPrefix + "dispatch-grace-expired";

    /// <summary>
    /// Pending armed compensation descriptors existed, but reverse-graph traversal could not schedule any next round.
    /// </summary>
    public const string CompensationInvariantViolation = VersionPrefix + "compensation-invariant-violation";

    /// <summary>
    /// A job attempt exceeded its configured per-job execution timeout and was terminated with
    /// <see cref="JobTimeoutException"/>.
    /// </summary>
    public const string ExecutionTimedOut = VersionPrefix + "execution-timed-out";
}
