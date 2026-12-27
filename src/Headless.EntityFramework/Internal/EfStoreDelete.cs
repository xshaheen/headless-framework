// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore;

namespace Headless.EntityFramework.Internal;

/// <summary>
/// Stages deletes for rows that still exist in storage, under the caller's scope hold, so a concurrent delete does not
/// abort the rest of the batch while EF Core change tracking and save interceptors still observe every deleted row.
/// </summary>
internal static class EfStoreDelete
{
    // Stays below SQLite's historical 999-parameter ceiling and SQL Server's 2,100-parameter ceiling even when a
    // provider translates Contains as individual parameters instead of a JSON or table parameter.
    private const int _MaxIdsPerQuery = 500;

    public static async Task RemoveStoredAsync<TEntity>(
        DbContext db,
        IEnumerable<Guid> ids,
        Func<Guid[], IQueryable<TEntity>> queryChunk,
        CancellationToken cancellationToken
    )
        where TEntity : class
    {
        var distinctIds = ids as HashSet<Guid> ?? [.. ids];

        if (distinctIds.Count == 0)
        {
            return;
        }

        var set = db.Set<TEntity>();

        foreach (var chunk in distinctIds.Chunk(_MaxIdsPerQuery))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var stored = await queryChunk(chunk).ToListAsync(cancellationToken).ConfigureAwait(false);

            if (stored.Count != 0)
            {
                set.RemoveRange(stored);
            }
        }
    }
}
