// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;

namespace Headless.Messaging.Persistence;

/// <summary>The outcome of one row of a bulk received-row operation.</summary>
/// <remarks>
/// A bulk operation returns one result per row it was given, in the order it was given them. Act only on rows whose
/// result <see cref="IsApplied"/>: the store wrote nothing to the others.
/// </remarks>
[PublicAPI]
public sealed record ReceivedRowResult
{
    /// <summary>Gets the storage id of the row.</summary>
    public required Guid StorageId { get; init; }

    /// <summary>Gets what the write did to the row.</summary>
    public required ReceivedRowOutcome Outcome { get; init; }

    /// <summary>
    /// Gets the lease the row holds after an applied write that grants, renews, or writes under a lease, as the store
    /// stamped it; <see langword="null"/> when the write was refused or ended the lease without reporting it.
    /// </summary>
    public RowLeaseSnapshot? Lease { get; init; }

    /// <summary>Gets whether the write applied.</summary>
    public bool IsApplied => Outcome == ReceivedRowOutcome.Applied;
}
