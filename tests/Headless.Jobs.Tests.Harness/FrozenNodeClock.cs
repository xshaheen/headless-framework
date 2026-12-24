// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>
/// A node clock that always reads <paramref name="utcNow"/>. Timers and timestamps keep running on real time, so a host
/// that runs its background services on this clock still wakes, heartbeats, and sweeps.
/// </summary>
public sealed class FrozenNodeClock(DateTimeOffset utcNow) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => utcNow;
}
