// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

#pragma warning disable MA0048 // Topic file grouping the signal key entity and its persisted lifecycle state enum.

/// <summary>Lifecycle state of a durable workflow signal key row.</summary>
[PublicAPI]
public enum JobSignalKeyState
{
    /// <summary>An early reply arrived before any wait reserved this key; expires after the early-reply lifetime.</summary>
    Unmatched = 0,

#pragma warning disable CA1700 // False positive: Reserved is the domain lifecycle state of a wait key reserved at enqueue before arming.
    /// <summary>Reserved by an enqueued wait whose parent has not armed it yet (or skipped after parent failure).</summary>
    Reserved = 1,
#pragma warning restore CA1700

    /// <summary>The owning wait is actively waiting for a signal until its stored due time.</summary>
    Armed = 2,

    /// <summary>The signal was delivered and consumed by the owning wait; tombstone kept for redelivery checks.</summary>
    Consumed = 3,

    /// <summary>The wait timed out, was cancelled, pruned, or ended without consuming; tombstone kept for redelivery checks.</summary>
    Closed = 4,
}

/// <summary>
/// Persistent row in <c>JobSignalKeys</c> tracking reservation, early replies, arming, consumption, and tombstones for
/// one canonical <c>(ScopeKey, SignalName, Occurrence)</c> workflow wait key.
/// </summary>
/// <remarks>
/// Uniqueness is enforced on <c>(ScopeKey, SignalName, Occurrence)</c> with ordinal collation across all stores,
/// while <see cref="Id"/> provides a narrow surrogate primary key so maximum-width Unicode keys fit SQL Server's
/// clustered-key limit. Carries no cascading foreign key to <see cref="TimeJobEntity{TTicker}"/> or
/// <see cref="JobWorkflowInstanceEntity"/> because workflow deletion detaches keys while retaining tombstones
/// through the redelivery window.
/// </remarks>
[PublicAPI]
public class JobSignalKeyEntity
{
    /// <summary>Surrogate primary key keeping the clustered index narrow on SQL Server.</summary>
    public virtual Guid Id { get; set; } = Guid.CreateVersion7();

    /// <summary>Canonical non-null scope key (<c>S</c> or <c>T:{tenant-id}</c>), compared ordinally.</summary>
    public virtual string ScopeKey { get; set; } = null!;

    /// <summary>Stable signal name validated against <see cref="JobContract"/> and compared ordinally.</summary>
    public virtual string SignalName { get; set; } = null!;

    /// <summary>Unique business occurrence identity validated against <see cref="JobContract"/> and compared ordinally.</summary>
    public virtual string Occurrence { get; set; } = null!;

    /// <summary>Tenant identifier owning this key, or <see langword="null"/> for system scope.</summary>
    public virtual string? TenantId { get; set; }

    /// <summary>
    /// Identifier of the wait <see cref="TimeJobEntity{TTicker}"/> that owns this key, or <see langword="null"/> for
    /// an unmatched early reply or a tombstone detached by workflow deletion.
    /// </summary>
    public virtual Guid? OwnerJobId { get; set; }

    /// <summary>
    /// Identifier of the workflow instance owning this key, or <see langword="null"/> for an unmatched early reply or
    /// a tombstone detached by workflow deletion.
    /// </summary>
    public virtual Guid? WorkflowId { get; set; }

    /// <summary>
    /// Schema version declared by the owning wait's <see cref="JobSignalKey{T}"/>, or <see langword="null"/> while
    /// unmatched.
    /// </summary>
    public virtual string? ExpectedVersion { get; set; }

    /// <summary>Current lifecycle state of this key.</summary>
    public virtual JobSignalKeyState State { get; set; }

    /// <summary>Schema version of the stored early reply or consumed signal payload, or <see langword="null"/> when none arrived.</summary>
    public virtual string? PayloadVersion { get; set; }

    /// <summary>
    /// Lowercase hex SHA-256 digest of the uncompressed UTF-8 JSON bytes of the stored or consumed signal payload, so
    /// redelivery and conflict checks work identically after payload deletion and regardless of GZip compression.
    /// </summary>
    public virtual string? PayloadDigest { get; set; }

    /// <summary>
    /// Serialized (optionally GZip-compressed) signal payload held while <see cref="State"/> is
    /// <see cref="JobSignalKeyState.Unmatched"/> or <see cref="JobSignalKeyState.Reserved"/>. Cleared to
    /// <see langword="null"/> once consumed (moved to <c>JobValues</c>) or closed.
    /// </summary>
    public virtual byte[]? PendingPayload { get; set; }

    /// <summary>Store-clock UTC instant when the early reply or delivered signal was received.</summary>
    public virtual DateTimeOffset? ReceivedAt { get; set; }

    /// <summary>
    /// Store-clock UTC instant after which an <see cref="JobSignalKeyState.Unmatched"/> early reply expires and may be
    /// swept. Cleared to <see langword="null"/> as soon as workflow enqueue attaches the reply to a wait.
    /// </summary>
    public virtual DateTimeOffset? EarlyReplyExpiresAt { get; set; }

    /// <summary>Store-clock UTC instant when the key moved to <see cref="JobSignalKeyState.Consumed"/> or <see cref="JobSignalKeyState.Closed"/>.</summary>
    public virtual DateTimeOffset? ClosedAt { get; set; }

    /// <summary>Store-clock UTC instant when the owning workflow was deleted or purged.</summary>
    public virtual DateTimeOffset? WorkflowDeletedAt { get; set; }

    /// <summary>
    /// Store-clock UTC instant after which a detached tombstone (<see cref="OwnerJobId"/> is <see langword="null"/>)
    /// may be swept. Set on workflow deletion to <c>max(ClosedAt, WorkflowDeletedAt) + SignalTombstoneRetention</c>.
    /// </summary>
    public virtual DateTimeOffset? TombstoneExpiresAt { get; set; }

    internal JobSignalKeyEntity Clone()
    {
        var clone = (JobSignalKeyEntity)MemberwiseClone();
        clone.PendingPayload = PendingPayload?.ToArray();
        return clone;
    }
}
