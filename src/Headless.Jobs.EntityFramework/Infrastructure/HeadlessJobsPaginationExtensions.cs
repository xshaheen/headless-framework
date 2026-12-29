// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;

namespace Microsoft.EntityFrameworkCore;

public static class HeadlessJobsPaginationExtensions
{
    /// <summary>
    /// Converts an IQueryable to a paginated list
    /// </summary>
    public static async Task<PaginationResult<T>> ToPaginatedListAsync<T>(
        this IQueryable<T> source,
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken = default
    )
    {
        // Validate parameters
        pageNumber = Math.Max(1, pageNumber);
        pageSize = Math.Clamp(pageSize, 1, 1000); // Max 1000 items per page

        // Get total count efficiently
        var count = await source.CountAsync(cancellationToken).ConfigureAwait(false);

        // Apply pagination without overflowing 32-bit Skip offsets for large page numbers
        var offset = (long)(pageNumber - 1) * pageSize;
        var items =
            offset >= count
                ? []
                : await source.Skip((int)offset).Take(pageSize).ToListAsync(cancellationToken).ConfigureAwait(false);

        return new PaginationResult<T>
        {
            Items = items,
            TotalCount = count,
            PageNumber = pageNumber,
            PageSize = pageSize,
        };
    }

    /// <summary>
    /// Converts an IQueryable to a paginated list with a projection
    /// </summary>
    public static async Task<PaginationResult<TResult>> ToPaginatedListAsync<TSource, TResult>(
        this IQueryable<TSource> source,
        int pageNumber,
        int pageSize,
        Func<IQueryable<TSource>, IQueryable<TResult>> projection,
        CancellationToken cancellationToken = default
    )
    {
        // Validate parameters
        pageNumber = Math.Max(1, pageNumber);
        pageSize = Math.Clamp(pageSize, 1, 1000); // Max 1000 items per page

        // Get total count from the source query
        var count = await source.CountAsync(cancellationToken).ConfigureAwait(false);

        // Apply pagination without overflowing 32-bit Skip offsets for large page numbers
        var offset = (long)(pageNumber - 1) * pageSize;
        List<TResult> items;
        if (offset >= count)
        {
            items = [];
        }
        else
        {
            var paginatedSource = source.Skip((int)offset).Take(pageSize);
            var projectedQuery = projection(paginatedSource);
            items = await projectedQuery.ToListAsync(cancellationToken).ConfigureAwait(false);
        }

        return new PaginationResult<TResult>
        {
            Items = items,
            TotalCount = count,
            PageNumber = pageNumber,
            PageSize = pageSize,
        };
    }

    /// <summary>
    /// Creates a paginated result without pagination (returns all items)
    /// Useful for backward compatibility
    /// </summary>
    public static async Task<PaginationResult<T>> ToUnpaginatedListAsync<T>(
        this IQueryable<T> source,
        CancellationToken cancellationToken = default
    )
    {
        var items = await source.ToListAsync(cancellationToken).ConfigureAwait(false);
        var count = items.Count;

        return new PaginationResult<T>
        {
            Items = items,
            TotalCount = count,
            PageNumber = 1,
            PageSize = count > 0 ? count : 1,
        };
    }
}
