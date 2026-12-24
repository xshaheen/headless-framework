// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>
/// Fixed instants for a row that only has to be due or not due, lapsed or live, whichever clock the store runs on.
/// </summary>
/// <remarks>
/// Use a reading of the store's clock instead when the instant must fall inside a window (the scheduler peek drops a row
/// more than a second overdue), or between the store's clock and a skewed node's: these constants lie on the same side
/// of both clocks, so such a test would pass whichever clock the code read.
/// </remarks>
public static class FixedInstants
{
    /// <summary>Long due, or long lapsed.</summary>
    public static readonly DateTimeOffset LongPast = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Not due, or still live.</summary>
    public static readonly DateTimeOffset FarFuture = new(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary><see cref="LongPast"/> as a UTC <see cref="DateTime"/>.</summary>
    public static DateTime LongPastUtc => LongPast.UtcDateTime;

    /// <summary><see cref="FarFuture"/> as a UTC <see cref="DateTime"/>.</summary>
    public static DateTime FarFutureUtc => FarFuture.UtcDateTime;
}
