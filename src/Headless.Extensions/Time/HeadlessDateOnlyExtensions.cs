// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace System;

public static class HeadlessDateOnlyExtensions
{
    /// <summary>
    /// Converts a <see cref="DateOnly"/> to a <see cref="DateTimeOffset"/> at the start of that calendar day in the
    /// specified <see cref="TimeZoneInfo"/>. When a daylight-saving spring-forward gap skips midnight (for example in
    /// <c>Africa/Cairo</c>), the result advances to the first valid wall-clock time of the day; when a fall-back
    /// transition repeats midnight, the earlier occurrence is selected.
    /// </summary>
    /// <param name="dateOnly">The <see cref="DateOnly"/> to convert.</param>
    /// <param name="timezone">The target <see cref="TimeZoneInfo"/>.</param>
    /// <returns>A <see cref="DateTimeOffset"/> representing the first valid instant of <paramref name="dateOnly"/> in <paramref name="timezone"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="timezone"/> is <see langword="null"/>.</exception>
    [SystemPure]
    public static DateTimeOffset AsTimezone(this DateOnly dateOnly, TimeZoneInfo timezone)
    {
        Argument.IsNotNull(timezone);
        var local = dateOnly.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);

        // Gaps begin and end on whole minutes in the time-zone database, so stepping by a minute finds the first
        // valid local time on that day when DST springs forward across midnight.
        while (timezone.IsInvalidTime(local))
        {
            local = local.AddMinutes(1);
        }

        // On an ambiguous (repeated) midnight, the larger UTC offset corresponds to the earlier occurrence.
        var offset = timezone.IsAmbiguousTime(local)
            ? timezone.GetAmbiguousTimeOffsets(local).Max()
            : timezone.GetUtcOffset(local);

        return new DateTimeOffset(local, offset);
    }
}
