// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>
/// A node clock that always reads <paramref name="utcNow"/>. Timers and timestamps keep running on real time, so a host
/// that runs its background services on this clock still heartbeats and sweeps.
/// </summary>
/// <remarks>
/// For a node that disagrees with its store, take the instant from the store through
/// <see cref="FrozenNodeClockExtensions.CreateSkewedNodeClockAsync"/>; the test host's own clock can drift from a
/// containerized store's by more than the skew under test.
/// </remarks>
public sealed class FrozenNodeClock(DateTimeOffset utcNow) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => utcNow;
}

public static class FrozenNodeClockExtensions
{
    /// <summary>A node clock <paramref name="skew"/> away from the store's current instant.</summary>
    public static async Task<FrozenNodeClock> CreateSkewedNodeClockAsync(
        this IJobsCoordinationFixture fixture,
        TimeSpan skew,
        CancellationToken cancellationToken
    ) => new(new DateTimeOffset(await fixture.ReadStoreUtcNowAsync(cancellationToken)) + skew);
}
