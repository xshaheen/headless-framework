// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Internal;

/// <summary>
/// Shared default bounds for step results, checkpoints, group reads, and workflow graphs.
/// </summary>
internal static class JobValueLimits
{
    /// <summary>Default maximum uncompressed UTF-8 JSON size for one step result or checkpoint: 64 KiB.</summary>
    internal const int DefaultMaxJobValueBytes = 64 * 1024;

    /// <summary>Maximum number of distinct checkpoint keys stored per logical job row.</summary>
    internal const int MaxCheckpointsPerRow = 32;

    /// <summary>Default maximum total nodes allowed in a single enqueued <see cref="JobWorkflow"/>.</summary>
    internal const int DefaultMaxWorkflowNodes = 512;

    /// <summary>Default maximum declared decision paths allowed per decider node.</summary>
    internal const int DefaultMaxDecisionPaths = 64;

    /// <summary>Default lifetime of an unmatched early signal reply before expiry: 24 hours.</summary>
    internal static readonly TimeSpan DefaultSignalEarlyReplyLifetime = TimeSpan.FromHours(24);

    /// <summary>Default retention window for a detached closed or consumed signal key tombstone: 30 days.</summary>
    internal static readonly TimeSpan DefaultSignalTombstoneRetention = TimeSpan.FromDays(30);

    /// <summary>Default maximum active unmatched early signal replies per (scope, signal name).</summary>
    internal const int DefaultMaxUnmatchedSignalReplies = 1_000;

    /// <summary>Default maximum rows deleted per bounded signal-key expiry sweep pass.</summary>
    internal const int DefaultSignalSweepBatchSize = 500;

    /// <summary>Default maximum total payload bytes read by a single <c>GetJoinBranchResultsAsync</c> call: 8 MiB.</summary>
    internal const int DefaultMaxGroupReadBytes = 8 * 1024 * 1024;

    /// <summary>Default bounded lifetime for a single compensation undo attempt: 5 minutes.</summary>
    internal static readonly TimeSpan DefaultCompensationAttemptTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Default workflow cancellation grace period enforced on the store clock: 2 minutes.</summary>
    internal static readonly TimeSpan DefaultWorkflowCancellationGrace = TimeSpan.FromMinutes(2);

    /// <summary>Default workflow dispatch grace period before an unclaimed workflow member fails: 10 minutes.</summary>
    internal static readonly TimeSpan DefaultWorkflowDispatchGrace = TimeSpan.FromMinutes(10);

    /// <summary>Default maximum compensation descriptors allowed per workflow step: 32.</summary>
    internal const int DefaultMaxCompensationsPerStep = 32;

    /// <summary>Default maximum compensation descriptors allowed per workflow instance: 512.</summary>
    internal const int DefaultMaxCompensationsPerWorkflow = 512;

    /// <summary>Default maximum uncompressed UTF-8 payload bytes for a single compensation descriptor: 64 KiB.</summary>
    internal const int DefaultMaxCompensationPayloadBytes = 64 * 1024;

    /// <summary>Default maximum total uncompressed payload bytes across all descriptors in one workflow: 8 MiB.</summary>
    internal const int DefaultMaxWorkflowCompensationBytes = 8 * 1024 * 1024;

    /// <summary>Maximum failed undo job IDs embedded in a single <see cref="JobWorkflowRun"/> summary.</summary>
    internal const int DefaultMaxFailedCompensationsInSummary = 50;

    /// <summary>Default page limit for <see cref="IJobScheduler.GetWorkflowEventsAsync"/>.</summary>
    internal const int DefaultWorkflowEventPageLimit = 100;

    /// <summary>Maximum page limit for <see cref="IJobScheduler.GetWorkflowEventsAsync"/>.</summary>
    internal const int MaxWorkflowEventPageLimit = 200;

    /// <summary>Default batch size for the workflow dispatch-grace expiry sweep.</summary>
    internal const int DefaultDispatchGraceSweepBatchSize = 100;

    /// <summary>Default maximum time-job chains, or cron occurrences, deleted per finished-run purge transaction.</summary>
    internal const int DefaultFinishedJobPurgeBatchSize = 500;

    /// <summary>Default maximum full batches of each kind per finished-run purge pass.</summary>
    internal const int DefaultFinishedJobPurgeMaxBatches = 20;

    /// <summary>Soft monotonic time budget per pass for finished-run retention so blocked chains cannot delay timed-out work.</summary>
    internal static readonly TimeSpan DefaultFinishedJobPurgePassTimeBudget = TimeSpan.FromSeconds(5);

    /// <summary>Default maximum expired finished workflows deleted per single workflow-purge call.</summary>
    internal const int DefaultWorkflowPurgeBatchSize = 100;

    /// <summary>Default maximum workflow-purge batches executed per fallback pass (500 workflows max per pass).</summary>
    internal const int DefaultWorkflowPurgeMaxBatches = 5;

    /// <summary>Soft wall-time budget per fallback pass for workflow retention so a slow store never delays timed-out work.</summary>
    internal static readonly TimeSpan DefaultWorkflowPurgePassTimeBudget = TimeSpan.FromSeconds(5);

    /// <summary>Fixed backoff applied when an incompatible host releases a workflow member without touching <c>EligibleAt</c>.</summary>
    internal static readonly TimeSpan DefaultIncompatibleHostBackoff = TimeSpan.FromSeconds(5);

    /// <summary>Sentinel digest stored when a compensation undo job takes no arguments.</summary>
    internal const string EmptyCompensationRequestDigest =
        "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    /// <summary>
    /// Maximum number of parent-link hops walked when resolving workflow predecessor access, matching
    /// <see cref="JobWorkflow.MaxStructuralDepth"/>.
    /// </summary>
    internal const int MaxPredecessorWalkHops = JobWorkflow.MaxStructuralDepth;

    /// <summary>
    /// Validates the owner-level per-value payload bound before compression.
    /// </summary>
    internal static int ResolveMaxJobValueBytes(int configuredMaxBytes)
    {
        return configuredMaxBytes > 0 ? configuredMaxBytes : DefaultMaxJobValueBytes;
    }

    /// <summary>
    /// Resolves the maximum total payload bytes allowed for a single join-branch group read.
    /// </summary>
    internal static int ResolveMaxGroupReadBytes(int maxFanOutWidth, int maxJobValueBytes)
    {
        var effectiveItemMax = Math.Max(1, maxJobValueBytes);
        var cap = Math.Max(DefaultMaxGroupReadBytes, effectiveItemMax);
        var computed = (long)Math.Max(1, maxFanOutWidth) * effectiveItemMax;
        return (int)Math.Min(computed, cap);
    }
}
