// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.EntityFrameworkCore;

namespace Headless.AuditLog.PostgreSql.EntityFramework;

/// <summary>
/// Creates the missing months of a partitioned audit log in the <c>seed</c> step. A migration creates months only once,
/// so a database migrated long ago, or restored from a backup, may have none for the seeders that write audited rows.
/// </summary>
internal sealed class PostgreSqlEfAuditLogPartitionsSeeder<TContext>(
    IAuditLogPartitions<TContext> partitions,
    PostgreSqlEfAuditLogPartitionCatalog<TContext> catalog
) : ISeeder
    where TContext : DbContext
{
    public string Name => SetupAuditLogPostgreSqlEntityFramework.PartitionsSeederName;

    public async Task SeedAsync(CancellationToken cancellationToken)
    {
        if (await catalog.IsPartitionedAsync(cancellationToken).ConfigureAwait(false) is true)
        {
            await partitions.EnsureAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<SeedState> VerifyAsync(CancellationToken cancellationToken)
    {
        return await catalog.IsPartitionedAsync(cancellationToken).ConfigureAwait(false) switch
        {
            // The migrations have not run, and only they decide whether the table has partitions.
            null => SeedState.Unknown,
            false => SeedState.Current,
            true => await catalog.HasEveryMonthAsync(cancellationToken).ConfigureAwait(false)
                ? SeedState.Current
                : SeedState.Stale,
        };
    }
}
