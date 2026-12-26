// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Sql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Headless.Jobs.Infrastructure;

internal static class JobsSqlDialects
{
    internal const string PostgreSql = HeadlessStorageNaming.NpgsqlEfProviderName;
    internal const string Sqlite = "Microsoft.EntityFrameworkCore.Sqlite";
    internal const string SqlServer = "Microsoft.EntityFrameworkCore.SqlServer";

    /// <summary>
    /// The SQL Server table hint of a statement that deletes the rows it finds and skips a row another transaction has
    /// locked.
    /// </summary>
    /// <remarks>
    /// Unlike the read in <see cref="SqlServerSkipLockedHint"/>, a delete must lock its rows, so
    /// <c>READCOMMITTEDLOCK</c> skips a locked row with read committed snapshot isolation on too.
    /// </remarks>
    internal const string SqlServerSkipLockedDeleteHint = "WITH (READPAST, ROWLOCK, READCOMMITTEDLOCK)";

    internal static bool UsesReturning(DbContext context) => context.Database.ProviderName is PostgreSql or Sqlite;

    /// <summary>
    /// The SQL Server table hint that pins a lookup to a seek on <paramref name="index"/>, or nothing when the model has
    /// no such index.
    /// </summary>
    /// <remarks>
    /// Left to choose, the optimizer reads the whole table while it is small, and that read waits for the rows another
    /// node's claim still holds; two statements doing it to each other deadlock. PostgreSQL and SQLite readers never wait
    /// for a writer's rows, so their statements need no hint.
    /// </remarks>
    internal static string SqlServerSeekHint(string? index)
    {
        return index is null ? string.Empty : $"WITH (INDEX({index}), FORCESEEK)";
    }

    /// <summary>
    /// The SQL Server table hint of a read that skips a row another transaction has locked, pinned to a seek on
    /// <paramref name="index"/> when one is given.
    /// </summary>
    /// <remarks>
    /// <c>ROWLOCK</c>, because <c>READPAST</c> waits for a page lock. <c>READCOMMITTED</c>, because a pooled connection can
    /// keep the isolation level of an earlier transaction, and SQL Server refuses <c>READPAST</c> under a serializable or
    /// snapshot one. Not <c>READCOMMITTEDLOCK</c>: with read committed snapshot isolation the read then sees the last
    /// committed row and skips nothing.
    /// </remarks>
    internal static string SqlServerSkipLockedHint(string? index = null)
    {
        const string skipLocked = "READPAST, ROWLOCK, READCOMMITTED";

        return index is null ? $"WITH ({skipLocked})" : $"WITH (INDEX({index}), FORCESEEK, {skipLocked})";
    }

    /// <summary>
    /// The untracked rows of the jobs <paramref name="table"/>, pinned on SQL Server to a seek on <paramref name="index"/>.
    /// </summary>
    internal static IQueryable<TTimeJob> Seeking<TTimeJob>(DbContext context, string table, string? index)
        where TTimeJob : TimeJobEntity<TTimeJob>, new()
    {
        var jobs = context.Set<TTimeJob>();

        if (index is null || UsesReturning(context))
        {
            return jobs.AsNoTracking();
        }

        var columns = JobsEntityTable.For<TTimeJob>(context).RawQueryColumns;
        var sql = $"SELECT {columns} FROM {table} {SqlServerSeekHint(index)}";

        return jobs.FromSqlRaw(sql).AsNoTracking();
    }

    /// <summary>
    /// The untracked rows of <typeparamref name="TEntity"/> for a search that runs again: the scheduler's look at what is due
    /// next, the retention cleanups, and the list of lease owners. On SQL Server the read skips a row another transaction has
    /// locked.
    /// </summary>
    /// <remarks>
    /// The scheduler looks again while the job it has just claimed starts. That start locks the job's row and then its index
    /// entry; a read that waits holds the index entry while it asks for the row, so the two deadlock, and the scheduler and
    /// the job both stop until SQL Server notices, about five seconds later. A row left out this way is found by the next
    /// look, which a wake or the fallback sweep brings. A cleanup meets the same order when someone requeues or retries the
    /// finished run it is about to delete, and its next pass finds the row. PostgreSQL and SQLite readers never wait for a
    /// writer's rows.
    /// </remarks>
    internal static IQueryable<TEntity> SkippingLocked<TEntity>(DbContext context)
        where TEntity : class
    {
        var rows = context.Set<TEntity>();

        if (!string.Equals(context.Database.ProviderName, SqlServer, StringComparison.Ordinal))
        {
            return rows.AsNoTracking();
        }

        var table = JobsEntityTable.For<TEntity>(context);
        var sql = $"SELECT {table.RawQueryColumns} FROM {table.Name} {SqlServerSkipLockedHint()}";

        return rows.FromSqlRaw(sql).AsNoTracking();
    }

    /// <summary>
    /// The dialect that classifies a failed attempt, or <see langword="null"/> when the context's application services
    /// have none.
    /// </summary>
    /// <remarks>
    /// A context built without <see cref="JobsSqlDialect"/> still runs every statement that needs no dialect of its own;
    /// it only loses the store's deadlock retry. A dialect that does not match the provider is refused, as in
    /// <see cref="Resolve"/>.
    /// </remarks>
    internal static ISqlDialect? ResolveForRetry(DbContext context)
    {
        // EF's GetService throws for a missing service, so look where it looks: EF's own services, then the application's.
        var registered = context.GetInfrastructure().GetService(typeof(JobsSqlDialect))
            ?? context
                .GetService<IDbContextOptions>()
                .FindExtension<CoreOptionsExtension>()
                ?.ApplicationServiceProvider?.GetService(typeof(JobsSqlDialect));

        return registered is null ? null : Resolve(context);
    }

    internal static ISqlDialect Resolve(DbContext context)
    {
        var provider = context.Database.ProviderName;

        if (provider is not (PostgreSql or SqlServer or Sqlite))
        {
            throw new NotSupportedException(
                $"Jobs lease SQL supports PostgreSQL, SQL Server, and SQLite. The context uses '{provider ?? "unknown"}'."
            );
        }

        // A cached EF model can be shared by contexts built with different application services.
        // The DatabaseFacade connection accessor needs a completed model. The relational service
        // exposes the unopened connection during model creation as well as on the write path.
        var dialect = context.GetService<JobsSqlDialect>().Dialect;

        if (!dialect.ConnectionType.IsInstanceOfType(context.GetService<IRelationalConnection>().DbConnection))
        {
            throw new InvalidOperationException(
                $"The {dialect.DisplayName} Jobs dialect does not match the context's '{provider}' provider."
            );
        }

        return dialect;
    }
}
