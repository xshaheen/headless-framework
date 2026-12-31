// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Persistence;

/// <summary>
/// An earlier received row of the same consumer and key that a sequential consumer must wait for,
/// as <see cref="IDataStorage.GetSequenceBlockAsync"/> reports it.
/// </summary>
/// <param name="Wait">
/// How long until the blocking row is next due for retry pickup on the store's clock, or <see cref="TimeSpan.Zero"/>
/// when it is queued, running, already due, or parks the key.
/// </param>
public readonly record struct SequenceBlock(TimeSpan Wait)
{
    /// <summary>
    /// Gets whether the blocking row failed for good and parks its key, so nothing but an operator's replay or discard
    /// ends the wait.
    /// </summary>
    public bool IsParked { get; init; }
}
