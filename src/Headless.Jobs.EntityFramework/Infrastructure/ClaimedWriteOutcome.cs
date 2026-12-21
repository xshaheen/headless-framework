// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Infrastructure;

internal enum ClaimedWriteOutcome
{
    /// <summary>The lease fence refused the write (reclaimed, revoked, or lost).</summary>
    Rejected = 0,

    /// <summary>The write transitioned the row freshly on this call.</summary>
    Applied = 1,

    /// <summary>
    /// The write matched an already-settled or already-released generation: the caller's write succeeded earlier and
    /// is being replayed, so side effects (attempt close, step result persistence, checkpoint clear) must not re-run.
    /// </summary>
    Replayed = 2,
}
