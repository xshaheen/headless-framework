// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// A <see cref="FakeTimeProvider"/> whose wall clock (<see cref="GetUtcNow"/>) can jump forward or backward
/// independently of its monotonic timestamp (<see cref="TimeProvider.GetTimestamp"/>).
/// </summary>
internal sealed class WallClockJumpableFakeTimeProvider(DateTimeOffset startTime) : FakeTimeProvider(startTime)
{
    private long _wallClockOffsetTicks;

    public void JumpWallClock(TimeSpan delta) => Interlocked.Add(ref _wallClockOffsetTicks, delta.Ticks);

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddTicks(Volatile.Read(ref _wallClockOffsetTicks));

    // FakeTimeProvider.GetTimestamp() dispatches through virtual GetUtcNow(); read base.GetUtcNow() directly
    // so monotonic timestamps advance only on Advance() and ignore wall-clock jumps.
    public override long GetTimestamp() => base.GetUtcNow().Ticks;
}
