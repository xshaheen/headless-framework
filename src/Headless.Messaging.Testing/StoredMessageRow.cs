// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Testing;

/// <summary>A snapshot of one physical row, including the serialized envelope as stored.</summary>
[PublicAPI]
public sealed record StoredMessageRow
{
    /// <summary>The storage row identifier.</summary>
    public required Guid StorageId { get; init; }

    /// <summary>The message identifier shared by the publish and its deliveries.</summary>
    public required string MessageId { get; init; }

    /// <summary>The topic or queue name.</summary>
    public required string MessageName { get; init; }

    /// <summary>The delivery lane.</summary>
    public required MessageLane Lane { get; init; }

    /// <summary>The persisted status.</summary>
    public required StatusName Status { get; init; }

    /// <summary>The stored envelope without deserialization or redaction. It may contain sensitive data.</summary>
    public required string? Content { get; init; }

    /// <summary>The insertion time used for backlog age.</summary>
    public required DateTimeOffset AddedAt { get; init; }

    /// <summary>When retry pickup can claim the row, if scheduled for retry.</summary>
    public DateTimeOffset? NextRetryAt { get; init; }

    /// <summary>The consumer that owns this received row, or null for a published row.</summary>
    public string? ConsumerIdentity { get; init; }

    /// <summary>The inbox generation number, if the delivery was admitted to the inbox.</summary>
    public long? Generation { get; init; }

    /// <summary>The identity of this inbox generation.</summary>
    public Guid? IncarnationId { get; init; }

    /// <summary>The previous generation's incarnation for a replay.</summary>
    public Guid? ReplayParentIncarnationId { get; init; }

    /// <summary>Whether this is the current generation, or null for a row without an inbox generation.</summary>
    public bool? IsCurrentGeneration { get; init; }

    /// <inheritdoc />
    public override string ToString() => $"{MessageName} ({StorageId}, {Status})";
}
