// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using Headless.Checks;
using Headless.EntityFramework;

namespace Microsoft.EntityFrameworkCore;

public static partial class HeadlessQueryableExtensions
{
    private static readonly DateTimeOffset _December9999Utc = new(9999, 12, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Count number of entities per each month in the interval from <paramref name="start"/>
    /// to <paramref name="end"/> months backward.
    /// </summary>
    /// <remarks>
    /// The day of <paramref name="start"/> and <paramref name="end"/> will be ignored
    /// and assume that the two is at the same day. Rows are filtered and grouped in
    /// <paramref name="start"/>'s offset.
    /// </remarks>
    public static async Task<IEnumerable<EntityPerDateTimeOffset>> CountPerMonthAsync<T>(
        this IQueryable<T> queryable,
        Expression<Func<T, DateTimeOffset>> propSelector,
        DateTimeOffset start,
        DateTimeOffset end,
        CancellationToken token = default
    )
    {
        Argument.IsNotNull(queryable);
        Argument.IsNotNull(propSelector);
        Argument.Range(start, end);

        end = _ToOffsetClamped(end, start.Offset);

        // Assuming the day of the month is irrelevant (i.e. the diff between 2020.1.1 and 2019.12.31 is one month also)
        var months = ((end.Year - start.Year) * 12) + end.Month - start.Month;

        if (months == 0)
        {
            return [];
        }

        var last = new DateTimeOffset(end.Year, end.Month, 1, 0, 0, 0, start.Offset);
        var firstBucket = last.AddMonths(-(months - 1));

        var parameter = propSelector.Parameters[0];
        var propertyAccessor = propSelector.Body;

        // The bounds go out in UTC: they are the same instants, and the PostgreSQL driver writes no other offset to a
        // timestamptz column.
        var firstInstant = firstBucket.ToUniversalTime();
        Expression predicateBody;

        if (last is { Year: 9999, Month: 12 })
        {
            var bounds = Expression.Constant(new DateLowerBound<DateTimeOffset>(firstInstant));
            var startBound = Expression.Property(bounds, nameof(DateLowerBound<>.Start));
            predicateBody = Expression.GreaterThanOrEqual(left: propertyAccessor, right: startBound);
        }
        else
        {
            var endInstant = last.AddMonths(1).ToUniversalTime();
            var bounds = Expression.Constant(new DateBounds<DateTimeOffset>(firstInstant, endInstant));
            var startBound = Expression.Property(bounds, nameof(DateBounds<>.Start));
            var endBound = Expression.Property(bounds, nameof(DateBounds<>.End));
            predicateBody = Expression.AndAlso(
                Expression.GreaterThanOrEqual(left: propertyAccessor, right: startBound),
                Expression.LessThan(left: propertyAccessor, right: endBound)
            );
        }

        var predicate = Expression.Lambda<Func<T, bool>>(predicateBody, parameter);

        var filteredDates = queryable.Where(predicate).Select(propSelector);
        var offsetMinutes = start.Offset.TotalMinutes;

        try
        {
            // Shift each UTC instant into start.Offset before extracting Year/Month so grouping matches the
            // start.Offset range bounds regardless of whether the store reads UTC (PostgreSQL) or the row offset (SQL Server).
            // When the open-ended 9999-12 range uses a positive offset, clamp rows already in December 9999 UTC to
            // (9999, 12) so adding the offset cannot overflow SQL Server, EF InMemory, or PostgreSQL year 10000.
            var december9999Utc = _December9999Utc;
            var yearMonthQuery =
                last is { Year: 9999, Month: 12 } && offsetMinutes > 0
                    ? filteredDates.Select(date => new
                    {
                        Year = date >= december9999Utc ? 9999 : date.UtcDateTime.AddMinutes(offsetMinutes).Year,
                        Month = date >= december9999Utc ? 12 : date.UtcDateTime.AddMinutes(offsetMinutes).Month,
                    })
                    : filteredDates
                        .Select(date => date.UtcDateTime.AddMinutes(offsetMinutes))
                        .Select(static date => new { date.Year, date.Month });

            var counts = await yearMonthQuery
                .GroupBy(static date => new { date.Year, date.Month })
                .Select(static group => new
                {
                    group.Key.Year,
                    group.Key.Month,
                    Count = group.Count(),
                })
                .ToDictionaryAsync(
                    x => new DateTimeOffset(x.Year, x.Month, 1, 0, 0, 0, start.Offset),
                    static x => x.Count,
                    cancellationToken: token
                )
                .ConfigureAwait(false);

            return from n in Enumerable.Range(0, months)
                let month = firstBucket.AddMonths(n)
                select new EntityPerDateTimeOffset(month, counts.GetValueOrDefault(month));
        }
        catch (InvalidOperationException exception) when (_IsQueryTranslationFailure(exception))
        {
            var counts = new Dictionary<DateTimeOffset, int>();

            await foreach (var date in filteredDates.AsAsyncEnumerable().WithCancellation(token).ConfigureAwait(false))
            {
                var shifted = _ToOffsetClamped(date, start.Offset);
                var month = new DateTimeOffset(shifted.Year, shifted.Month, 1, 0, 0, 0, start.Offset);
                counts[month] = counts.GetValueOrDefault(month) + 1;
            }

            return from n in Enumerable.Range(0, months)
                let month = firstBucket.AddMonths(n)
                select new EntityPerDateTimeOffset(month, counts.GetValueOrDefault(month));
        }
    }

    private static DateTimeOffset _ToOffsetClamped(DateTimeOffset value, TimeSpan offset)
    {
        if (offset > TimeSpan.Zero && value.UtcTicks > DateTime.MaxValue.Ticks - offset.Ticks)
        {
            return new DateTimeOffset(DateTime.MaxValue.Ticks, offset);
        }

        if (offset < TimeSpan.Zero && value.UtcTicks < DateTime.MinValue.Ticks - offset.Ticks)
        {
            return new DateTimeOffset(DateTime.MinValue.Ticks, offset);
        }

        return value.ToOffset(offset);
    }
}
