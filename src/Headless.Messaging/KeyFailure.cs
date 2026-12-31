// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>
/// What a sequential consumer does with the later messages of a routing affinity key once an earlier one fails for
/// good.
/// </summary>
public enum KeyFailure
{
    /// <summary>The failed message lets go of its key, and the next message of the key runs.</summary>
    Release = 0,

    /// <summary>
    /// The failed message keeps its key. Later messages of the key stay stored, in order, until an operator replays or
    /// discards the failed one; other keys keep running.
    /// </summary>
    Park = 1,
}
