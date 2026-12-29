// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Storage projection used by the Jobs dashboard cron-occurrence graph. Regular entries carry a UTC date,
/// lifecycle status, and count; range-boundary entries identify the exact inclusive graph window without
/// requiring providers to materialize occurrence entities for empty dates.
/// </summary>
public sealed record CronOccurrenceStatusCount
{
    /// <summary>The UTC calendar date represented by this entry.</summary>
    public required DateTime Date { get; init; }

    /// <summary>The lifecycle status counted by this entry.</summary>
    public JobStatus Status { get; init; }

    /// <summary>Number of occurrences with <see cref="Status"/> on <see cref="Date"/>.</summary>
    public int Count { get; init; }

    /// <summary>
    /// <see langword="true"/> when this entry only marks an inclusive graph-range boundary. Boundary entries
    /// have a zero <see cref="Count"/> and their <see cref="Status"/> value must be ignored.
    /// </summary>
    public bool IsRangeBoundary { get; init; }
}

internal readonly record struct CronOccurrenceGraphRange(DateTime StartDate, DateTime EndDate);

internal static class CronOccurrenceGraphRangeSelector
{
    public const int MaxTotalDays = 14;

    public static CronOccurrenceGraphRange Select(IEnumerable<DateTime> occurrenceDates, DateTime today)
    {
        today = today.Date;
        var dates = occurrenceDates.Select(x => x.Date).Distinct().ToArray();
        var pastDates = dates.Where(x => x < today).Order().ToArray();
        var futureDates = dates.Where(x => x > today).Order().ToArray();

        const int remainingSlots = MaxTotalDays - 1;
        var maxPastSlots = Math.Max(remainingSlots / 2, remainingSlots - futureDates.Length);
        var selectedPast = pastDates.Length > maxPastSlots ? pastDates[^maxPastSlots..] : pastDates;
        var maxFutureSlots = remainingSlots - selectedPast.Length;
        var selectedFuture = futureDates.Length > maxFutureSlots ? futureDates[..maxFutureSlots] : futureDates;

        var emptyPastSlots = Math.Max(0, ((remainingSlots - selectedFuture.Length) / 2) - selectedPast.Length);
        var emptyFutureSlots = Math.Max(
            0,
            remainingSlots - selectedPast.Length - selectedFuture.Length - emptyPastSlots
        );

        var pastAnchor = selectedPast.Length > 0 ? selectedPast[0] : today;
        var futureAnchor = selectedFuture.Length > 0 ? selectedFuture[^1] : today;

        return new CronOccurrenceGraphRange(
            _AddDaysClamped(pastAnchor, -emptyPastSlots),
            _AddDaysClamped(futureAnchor, emptyFutureSlots)
        );
    }

    private static DateTime _AddDaysClamped(DateTime date, int days)
    {
        if (days >= 0)
        {
            var maxDays = (DateTime.MaxValue.Date - date).Days;

            return date.AddDays(Math.Min(days, maxDays));
        }

        var minDays = (date - DateTime.MinValue.Date).Days;

        return date.AddDays(-(int)Math.Min(-(long)days, minDays));
    }

    public static CronOccurrenceStatusCount[] AddRangeBoundaries(
        IEnumerable<CronOccurrenceStatusCount> counts,
        CronOccurrenceGraphRange range
    )
    {
        return
        [
            .. counts,
            new CronOccurrenceStatusCount { Date = range.StartDate, IsRangeBoundary = true },
            new CronOccurrenceStatusCount { Date = range.EndDate, IsRangeBoundary = true },
        ];
    }
}
