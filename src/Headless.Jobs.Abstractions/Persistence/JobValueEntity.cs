// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Persistent row in the shared <c>JobValues</c> table storing either an immutable workflow step result or a
/// replaceable per-job checkpoint.
/// </summary>
/// <remarks>
/// Keyed by <c>(OwnerKind, OwnerId, ValueKind, Name)</c>. Each owner type enforces its own ownership, fencing, and
/// deletion in the same transaction as the owning row's transition. Setters are public so third-party
/// <see cref="IJobPersistenceProvider{TTimeJob,TCronJob}"/> implementations can hydrate and write rows without
/// internal access.
/// </remarks>
[PublicAPI]
public class JobValueEntity
{
    /// <summary>The owner table kind (<see cref="JobValueOwnerKind.TimeJob"/> or <see cref="JobValueOwnerKind.CronJobOccurrence"/>).</summary>
    public virtual JobValueOwnerKind OwnerKind { get; set; }

    /// <summary>The logical row identifier of the owning time job or cron occurrence.</summary>
    public virtual Guid OwnerId { get; set; }

    /// <summary>Whether this row stores a step result or a checkpoint.</summary>
    public virtual JobValueKind ValueKind { get; set; }

    /// <summary>Stable key name validated against <see cref="JobContract"/> and compared ordinally.</summary>
    public virtual string Name { get; set; } = null!;

    /// <summary>Schema version validated against <see cref="JobContract"/> and compared ordinally.</summary>
    public virtual string Version { get; set; } = null!;

    /// <summary>Serialized JSON payload bytes (optionally GZip-compressed with the Jobs sentinel).</summary>
    public virtual byte[] Payload { get; set; } = null!;

    /// <summary>UTC timestamp stamped by the store clock when the value was written.</summary>
    public virtual DateTimeOffset SavedAt { get; set; }
}
