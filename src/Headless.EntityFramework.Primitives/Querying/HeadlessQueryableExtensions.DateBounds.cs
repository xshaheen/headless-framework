// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Microsoft.EntityFrameworkCore;

public static partial class HeadlessQueryableExtensions
{
    /// <summary>
    /// The bounds of a month-count query (<c>Start</c> inclusive, <c>End</c> exclusive). The predicate reads them from
    /// this captured object so EF Core extracts them as query parameters: inline constants would compile and cache a
    /// separate query for every range.
    /// </summary>
    private sealed class DateBounds<TDate>(TDate start, TDate end)
    {
        public TDate Start { get; } = start;

        public TDate End { get; } = end;
    }

    /// <summary>
    /// Inclusive lower bound for month-count queries whose upper range reaches the maximum representable month
    /// (December 9999), where an exclusive upper bound cannot be represented.
    /// </summary>
    private sealed class DateLowerBound<TDate>(TDate start)
    {
        public TDate Start { get; } = start;
    }
}
