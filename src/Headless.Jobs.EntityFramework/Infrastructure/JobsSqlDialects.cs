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
