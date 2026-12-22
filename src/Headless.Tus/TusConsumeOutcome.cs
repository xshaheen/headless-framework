// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tus;

/// <summary>What a consume call did with the upload it was asked for.</summary>
[PublicAPI]
public enum TusConsumeOutcome
{
    /// <summary>
    /// The callback never ran: the upload is missing, unfinished, busy, claimed by cleanup, or not the caller's.
    /// </summary>
    Unavailable = 0,

    /// <summary>The callback processed the upload and chose to remove it, and it is gone.</summary>
    Removed = 1,

    /// <summary>The callback processed the upload and chose to keep it, so it can be consumed again.</summary>
    Kept = 2,
}
