// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

#pragma warning disable MA0048 // Topic file grouping the immutable SPI transfer records for workflow waits and signals.

/// <summary>Validated signal payload and policy parameters handed to the persistence provider by the scheduler.</summary>
[PublicAPI]
public sealed record JobSignalSendRequest
{
    /// <summary>Resolved target tenant identifier, or <see langword="null"/> for system scope.</summary>
    public string? TenantId { get; init; }

    /// <summary>Stable signal name validated against <see cref="JobContract"/>.</summary>
    public required string SignalName { get; init; }

    /// <summary>Schema version of the sender's <see cref="JobSignalKey{T}"/>.</summary>
    public required string Version { get; init; }

    /// <summary>Unique occurrence identity validated against <see cref="JobContract"/>.</summary>
    public required string Occurrence { get; init; }

    /// <summary>Lowercase hex SHA-256 digest of the uncompressed UTF-8 JSON payload bytes.</summary>
    public required string PayloadDigest { get; init; }

    /// <summary>Serialized payload bytes (optionally GZip-compressed with the Jobs sentinel).</summary>
    public required byte[] Payload { get; init; }

    /// <summary>Lifetime applied to a newly stored unmatched early reply.</summary>
    public required TimeSpan EarlyReplyLifetime { get; init; }

    /// <summary>Maximum number of active unmatched early replies allowed for this scope and signal name.</summary>
    public required int MaxUnmatchedReplies { get; init; }
}

/// <summary>Result returned by the persistence provider after handling a workflow signal send.</summary>
[PublicAPI]
public sealed record JobSignalSendResult
{
    /// <summary>Classified outcome of the signal send.</summary>
    public required JobSignalOutcome Outcome { get; init; }

    /// <summary>Earliest UTC due time of any successor or completion row released by this signal, for scheduler wake-up.</summary>
    public DateTimeOffset? EarliestWakeAt { get; init; }

    /// <summary>Time-job row identifiers modified by this signal, for post-commit change-marker restamping.</summary>
    public IReadOnlyList<Guid> ChangedJobIds { get; init; } = [];

    /// <summary>
    /// Non-<see langword="null"/> when this send replaced an already-expired unmatched early reply that the sweep had
    /// not yet removed, so the manager can log the warning and increment the metric.
    /// </summary>
    public ExpiredUnmatchedSignalReply? ReplacedExpiredReply { get; init; }

    /// <summary>
    /// Non-<see langword="null"/> when an attached early reply on a chained wait had a schema version mismatch and was
    /// discarded during atomic successor arming, so the manager can emit a structured warning log.
    /// </summary>
    public IReadOnlyList<DiscardedWaitEarlyReply> DiscardedVersionMismatches { get; init; } = [];
}

/// <summary>Outcome of the wait system handler attempting to time out a claimed wait row.</summary>
[PublicAPI]
public enum WorkflowWaitTimeoutOutcome
{
    /// <summary>The wait was still armed and past its due time; it settled <see cref="JobStatus.Failed"/> with <see cref="JobFailureFingerprints.WaitTimedOut"/>.</summary>
    TimedOut = 0,

    /// <summary>The wait is not yet due on the store clock (or still reserved); its lease was released back to <see cref="JobStatus.Idle"/>.</summary>
    Waiting = 1,

    /// <summary>A signal or cancellation already settled the wait; nothing changed.</summary>
    AlreadySettled = 2,

    /// <summary>The wait's lease fence was lost before settlement.</summary>
    Lost = 3,

    /// <summary>Cancellation had been requested on the wait row, so it settled <see cref="JobStatus.Cancelled"/> and closed its key.</summary>
    Cancelled = 4,
}

/// <summary>Result of <see cref="IJobPersistenceProvider{TTimeJob,TCronJob}.TimeoutWorkflowWaitAsync"/>.</summary>
[PublicAPI]
public sealed record WorkflowWaitTimeoutResult
{
    /// <summary>What the timeout attempt did.</summary>
    public required WorkflowWaitTimeoutOutcome Outcome { get; init; }

    /// <summary>Earliest UTC due time of any released <c>Catch</c> step or completion row, for scheduler wake-up.</summary>
    public DateTimeOffset? EarliestWakeAt { get; init; }

    /// <summary>The wait's UTC due time when <see cref="Outcome"/> is <see cref="WorkflowWaitTimeoutOutcome.Waiting"/>.</summary>
    public DateTimeOffset? NextDueAt { get; init; }

    public static WorkflowWaitTimeoutResult Lost { get; } = new() { Outcome = WorkflowWaitTimeoutOutcome.Lost };

    public static WorkflowWaitTimeoutResult AlreadySettled { get; } =
        new() { Outcome = WorkflowWaitTimeoutOutcome.AlreadySettled };
}

/// <summary>Metadata of one unmatched early signal reply that expired before any wait claimed it.</summary>
[PublicAPI]
public sealed record ExpiredUnmatchedSignalReply
{
    /// <summary>Signal name.</summary>
    public required string SignalName { get; init; }

    /// <summary>Occurrence identity.</summary>
    public required string Occurrence { get; init; }

    /// <summary>Tenant identifier, or <see langword="null"/> for system scope.</summary>
    public string? TenantId { get; init; }

    /// <summary>Payload schema version.</summary>
    public string? Version { get; init; }

    /// <summary>Store-clock UTC instant when the early reply was received.</summary>
    public DateTimeOffset? ReceivedAt { get; init; }
}

/// <summary>Metadata of an attached early reply discarded at arming because its version did not match the wait's declared version.</summary>
[PublicAPI]
public sealed record DiscardedWaitEarlyReply
{
    /// <summary>Owning workflow identifier.</summary>
    public required Guid WorkflowId { get; init; }

    /// <summary>Owning wait job identifier.</summary>
    public required Guid WaitJobId { get; init; }

    /// <summary>Signal name.</summary>
    public required string SignalName { get; init; }

    /// <summary>Occurrence identity.</summary>
    public required string Occurrence { get; init; }

    /// <summary>Version declared on the wait.</summary>
    public required string ExpectedVersion { get; init; }

    /// <summary>Version carried by the discarded early reply.</summary>
    public required string ActualVersion { get; init; }
}

/// <summary>Result of one bounded sweep pass over expired unmatched signal replies and expired detached tombstones.</summary>
[PublicAPI]
public sealed record JobSignalSweepResult
{
    /// <summary>Unmatched early replies removed by this sweep pass (metadata only, never payloads).</summary>
    public IReadOnlyList<ExpiredUnmatchedSignalReply> ExpiredUnmatchedReplies { get; init; } = [];

    /// <summary>Number of expired detached tombstones removed by this sweep pass.</summary>
    public int DeletedTombstones { get; init; }

    public static JobSignalSweepResult Empty { get; } = new();
}

/// <summary>Keyset cursor for paging active unmatched early signal replies newest-first.</summary>
[PublicAPI]
public sealed record JobUnmatchedSignalCursor
{
    /// <summary>Store-clock UTC instant when the last row on the previous page was received.</summary>
    public required DateTimeOffset ReceivedAt { get; init; }

    /// <summary>Canonical scope key (<c>system</c> or <c>tenant:{id}</c>) tie-breaker.</summary>
    public required string ScopeKey { get; init; }

    /// <summary>Ordinal signal name tie-breaker.</summary>
    public required string SignalName { get; init; }

    /// <summary>Ordinal occurrence tie-breaker.</summary>
    public required string Occurrence { get; init; }
}

/// <summary>Dashboard projection of one active unmatched early signal reply (payload intentionally excluded).</summary>
[PublicAPI]
public sealed record JobUnmatchedSignalReply
{
    /// <summary>Signal name.</summary>
    public required string SignalName { get; init; }

    /// <summary>Occurrence identity.</summary>
    public required string Occurrence { get; init; }

    /// <summary>Schema version carried by the reply.</summary>
    public required string Version { get; init; }

    /// <summary>Tenant identifier, or <see langword="null"/> for system scope.</summary>
    public string? TenantId { get; init; }

    /// <summary>Store-clock UTC instant when the reply was received.</summary>
    public required DateTimeOffset ReceivedAt { get; init; }

    /// <summary>Store-clock UTC instant when the reply expires if still unmatched.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>Raw result of reading a workflow wait's consumed signal payload before client-side deserialization.</summary>
[PublicAPI]
public sealed record JobStoredSignalValue
{
    /// <summary><see langword="true"/> when an ancestor wait with the requested signal name exists and the caller is authorized.</summary>
    public required bool Authorized { get; init; }

    /// <summary>Stored schema version when a consumed signal payload exists; otherwise <see langword="null"/>.</summary>
    public string? Version { get; init; }

    /// <summary>Stored payload bytes when a consumed signal payload exists; otherwise <see langword="null"/>.</summary>
    public byte[]? Payload { get; init; }

    /// <summary>Store-stamped UTC instant when the signal payload was stored, or <see langword="null"/> when absent.</summary>
    public DateTimeOffset? SavedAt { get; init; }

    public static JobStoredSignalValue Missing { get; } = new() { Authorized = false };
}
