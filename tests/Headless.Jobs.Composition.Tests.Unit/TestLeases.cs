// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;

namespace Tests;

/// <summary>Builds the lease a seeded job row carries.</summary>
internal static class TestLeases
{
    /// <summary>
    /// A row seeded as held by <paramref name="holder"/> until <paramref name="expiresAt"/>: its first grant, still
    /// active. A deadline in the past seeds a lapsed lease. With neither a holder nor a deadline the row was never
    /// granted, so this returns <see langword="default"/>, which lets a seed that decides ownership per case pass
    /// both through one call.
    /// </summary>
    public static RowLeaseSnapshot Held(string? holder, DateTimeOffset? expiresAt, long generation = 1) =>
        holder is null && expiresAt is null
            ? default
            : new RowLeaseSnapshot(generation, RowLeaseState.Active, expiresAt, holder, TakeoverCount: 0);
}
