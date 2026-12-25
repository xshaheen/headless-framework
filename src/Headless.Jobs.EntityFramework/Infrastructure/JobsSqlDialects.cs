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
    private const string _SqlServer = "Microsoft.EntityFrameworkCore.SqlServer";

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

        var sql = $"SELECT * FROM {table} {SqlServerSeekHint(index)}";

        return jobs.FromSqlRaw(sql).AsNoTracking();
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

        if (provider is not (PostgreSql or _SqlServer or Sqlite))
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
