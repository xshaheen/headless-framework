// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

#pragma warning disable MA0048 // Topic file grouping the small immutable SPI value-transfer records used by IJobPersistenceProvider.

/// <summary>
/// Serialized step output buffered during an attempt and persisted atomically with a fresh fenced
/// <see cref="JobStatus.Succeeded"/> or <see cref="JobStatus.DueDone"/> transition.
/// </summary>
[PublicAPI]
public sealed record JobPendingStepResult
{
    /// <summary>Stable output key name.</summary>
    public required string Name { get; init; }

    /// <summary>Schema version of the output.</summary>
    public required string Version { get; init; }

    /// <summary>Serialized payload bytes ready for storage in <see cref="JobValueEntity.Payload"/>.</summary>
    public required byte[] Payload { get; init; }
}

/// <summary>
/// Raw stored checkpoint row returned by <see cref="IJobPersistenceProvider{TTimeJob,TCronJob}.GetJobCheckpointAsync"/>.
/// </summary>
[PublicAPI]
public sealed record JobStoredCheckpoint
{
    /// <summary>Stored schema version compared ordinally against the requested key before deserializing.</summary>
    public required string Version { get; init; }

    /// <summary>Stored serialized payload bytes.</summary>
    public required byte[] Payload { get; init; }

    /// <summary>Store-stamped UTC instant when the checkpoint was saved.</summary>
    public required DateTimeOffset SavedAt { get; init; }
}

/// <summary>
/// Raw result of reading one workflow step output from storage before client-side deserialization.
/// </summary>
[PublicAPI]
public sealed record JobStoredStepResult
{
    /// <summary>
    /// <see langword="true"/> when the executing row is authorized to read the producer step (strict predecessor, or
    /// the executing branch itself for its own typed fan-out key).
    /// </summary>
    public required bool Authorized { get; init; }

    /// <summary>The producer step's status when <see cref="Authorized"/> is <see langword="true"/>.</summary>
    public JobStatus? ProducerStatus { get; init; }

    /// <summary>Stored schema version when a result row exists; otherwise <see langword="null"/>.</summary>
    public string? Version { get; init; }

    /// <summary>Stored payload bytes when a result row exists; otherwise <see langword="null"/>.</summary>
    public byte[]? Payload { get; init; }

    /// <summary>Store-stamped UTC instant when the step result was saved, or <see langword="null"/> when absent.</summary>
    public DateTimeOffset? SavedAt { get; init; }

    /// <summary>Unauthorized or unknown producer sentinel.</summary>
    public static JobStoredStepResult Unauthorized { get; } = new() { Authorized = false };
}

/// <summary>
/// Raw row returned for one branch from a single bounded left join in
/// <see cref="IJobPersistenceProvider{TTimeJob,TCronJob}.ReadWorkflowJoinBranchResultsAsync"/>.
/// </summary>
[PublicAPI]
public sealed record JobStoredJoinBranchResult
{
    /// <summary>Identifier of the branch's time job.</summary>
    public required Guid Id { get; init; }

    /// <summary>Registered function name of the branch.</summary>
    public required string Function { get; init; }

    /// <summary>Optional display label assigned to the branch.</summary>
    public string? Label { get; init; }

    /// <summary>Branch status when read.</summary>
    public required JobStatus Status { get; init; }

    /// <summary>Stored schema version when the branch persisted an output; otherwise <see langword="null"/>.</summary>
    public string? Version { get; init; }

    /// <summary>Stored payload bytes when the branch persisted an output; otherwise <see langword="null"/>.</summary>
    public byte[]? Payload { get; init; }
}
