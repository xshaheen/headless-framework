// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.EntityFramework;

/// <summary>What a row-lock query does when another transaction already holds a conflicting lock on a row.</summary>
[PublicAPI]
public enum RowLockWait
{
    /// <summary>Waits until the other transaction ends, or until the engine's own lock or command timeout.</summary>
    Wait = 0,

    /// <summary>Leaves the locked rows out of the result. Use it to claim work from a queue, never to read a full set.</summary>
    SkipLocked = 1,

    /// <summary>
    /// Fails the query at once. Recognize the failure with <see cref="RelationalFaults.IsLockNotAvailable" />.
    /// </summary>
    NoWait = 2,
}
