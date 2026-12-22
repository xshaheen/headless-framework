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
        var computed = (long)Math.Max(1, maxFanOutWidth) * Math.Max(1, maxJobValueBytes);
        return (int)Math.Min(computed, DefaultMaxGroupReadBytes);
    }
}
