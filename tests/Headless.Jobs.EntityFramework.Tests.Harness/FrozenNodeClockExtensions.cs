// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

public static class FrozenNodeClockExtensions
{
    /// <summary>
    /// A node clock <paramref name="skew"/> away from the store's current instant. It is anchored to the store because
    /// the test host's own clock can drift from a containerized store's by more than the skew under test.
    /// </summary>
    /// <remarks>
    /// The clock stands still while the store's runs on, so a positive skew shrinks by however long the host takes to
    /// start. Pick one that stays well past the instants under test after a slow start.
    /// </remarks>
    public static async Task<FrozenNodeClock> CreateSkewedNodeClockAsync(
        this IJobsCoordinationFixture fixture,
        TimeSpan skew,
        CancellationToken cancellationToken
    ) => new(new DateTimeOffset(await fixture.ReadStoreUtcNowAsync(cancellationToken)) + skew);
}
