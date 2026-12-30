// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Supplies excluded dates, such as public holidays, to the schedule policies that name it. The dates are read when a
/// policy is written (by <c>seed</c> or an upsert) and stored with it; scheduling never calls the provider.
/// </summary>
public interface IScheduleDateProvider
{
    /// <summary>Gets the case-sensitive name a policy refers to.</summary>
    string Name { get; }

    /// <summary>Returns the excluded dates between <paramref name="from"/> and <paramref name="through"/>.</summary>
    /// <param name="from">The first date to return, inclusive.</param>
    /// <param name="through">The last date to return, inclusive.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    ValueTask<IReadOnlyCollection<DateOnly>> GetExcludedDatesAsync(
        DateOnly from,
        DateOnly through,
        CancellationToken cancellationToken
    );
}
