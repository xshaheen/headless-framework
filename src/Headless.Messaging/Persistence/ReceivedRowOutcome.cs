// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Persistence;

/// <summary>What one write of a bulk received-row operation did to its row.</summary>
/// <remarks>Only <see cref="Applied"/> means the write won; every other value means the row was left as it was.</remarks>
[PublicAPI]
public enum ReceivedRowOutcome
{
    /// <summary>The write applied: the row now holds what the caller asked for.</summary>
    Applied = 0,

    /// <summary>No row has the storage id.</summary>
    NotFound = 1,

    /// <summary>The row already finished: it is <see cref="StatusName.Succeeded"/>, or <see cref="StatusName.Failed"/> with no retry due.</summary>
    Terminal = 2,

    /// <summary>
    /// Another attempt holds the row under a live lease, or another writer had the row locked when the write reached
    /// it. The row is left for whoever holds it, or for retry pickup.
    /// </summary>
    Held = 3,

    /// <summary>
    /// The row is no longer as the caller holds it: its retry counters moved, or the caller's lease generation or inbox
    /// attempt is no longer the row's live one.
    /// </summary>
    Stale = 4,
}
