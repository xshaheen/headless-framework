// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using Headless.Checks;
using Headless.EntityFramework;

namespace Microsoft.EntityFrameworkCore;

public static partial class HeadlessQueryableExtensions
{
    /// <summary>
    /// Count number of entities per each month in the interval from <paramref name="start"/>
    /// to <paramref name="end"/> months backward.
    /// </summary>
    /// <remarks>
    /// The day of <paramref name="start"/> and <paramref name="end"/> will be ignored
    /// and assume that the two is at the same day.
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

        end =
            start.Offset > TimeSpan.Zero && end.UtcTicks > DateTime.MaxValue.Ticks - start.Offset.Ticks
                ? new DateTimeOffset(DateTime.MaxValue.Ticks, start.Offset)
                : end.ToOffset(start.Offset);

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

        Expression predicateBody;

        if (last is { Year: 9999, Month: 12 })
        {
            var bounds = Expression.Constant(new DateLowerBound<DateTimeOffset>(firstBucket));
            var startBound = Expression.Property(bounds, nameof(DateLowerBound<>.Start));
            predicateBody = Expression.GreaterThanOrEqual(left: propertyAccessor, right: startBound);
        }
        else
        {
            var bounds = Expression.Constant(new DateBounds<DateTimeOffset>(firstBucket, last.AddMonths(1)));
            var startBound = Expression.Property(bounds, nameof(DateBounds<>.Start));
            var endBound = Expression.Property(bounds, nameof(DateBounds<>.End));
            predicateBody = Expression.AndAlso(
                Expression.GreaterThanOrEqual(left: propertyAccessor, right: startBound),
                Expression.LessThan(left: propertyAccessor, right: endBound)
            );
        }

        var predicate = Expression.Lambda<Func<T, bool>>(predicateBody, parameter);

        var filteredDates = queryable.Where(predicate).Select(propSelector);

        try
        {
            var counts = await filteredDates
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
            var query = filteredDates.Select(date => new
            {
                At = date,
                Month = new DateTimeOffset(date.Year, date.Month, 1, 0, 0, 0, start.Offset),
            });

            var lookup = await query
                .ToLookupAsync(x => x.Month, x => x.At, cancellationToken: token)
                .ConfigureAwait(false);

            return from n in Enumerable.Range(0, months)
                let month = firstBucket.AddMonths(n)
                select new EntityPerDateTimeOffset(month, lookup[month].Count());
        }
    }
}
