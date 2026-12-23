// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.EntityFramework.Internal;
using Headless.EntityFramework.SqlServer;

namespace Microsoft.EntityFrameworkCore;

/// <summary>Enables SQL Server row-lock queries on a context.</summary>
[PublicAPI]
public static class HeadlessSqlServerRowLockOptionsExtensions
{
    // One instance for every context: EF Core keys its internal service provider on it.
    private static readonly RowLockQueryInterceptor _QueryInterceptor = new(
        "SQL Server",
        typeof(SqlServerRowLockSqlGeneratorFactory),
        RowLockStrength.Update,
        RowLockStrength.Share
    );

    /// <summary>
    /// Enables <c>ForUpdate</c> and <c>ForShare</c> queries. Call it beside <c>UseSqlServer</c>.
    /// </summary>
    /// <remarks>
    /// It replaces EF Core's <c>IQuerySqlGeneratorFactory</c>. A context that another package also replaces it on
    /// throws on the first row-lock query.
    /// </remarks>
    /// <param name="optionsBuilder">The options of a context that connects to SQL Server.</param>
    /// <returns><paramref name="optionsBuilder" />.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="optionsBuilder" /> is <see langword="null" />.</exception>
    public static DbContextOptionsBuilder UseSqlServerRowLocks(this DbContextOptionsBuilder optionsBuilder)
    {
        Argument.IsNotNull(optionsBuilder);

        RowLockOptions.Enable<SqlServerRowLockSqlGeneratorFactory>(optionsBuilder, _QueryInterceptor);

        return optionsBuilder;
    }

    /// <inheritdoc cref="UseSqlServerRowLocks(DbContextOptionsBuilder)" />
    /// <typeparam name="TContext">The context the options configure.</typeparam>
    public static DbContextOptionsBuilder<TContext> UseSqlServerRowLocks<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder
    )
        where TContext : DbContext
    {
        ((DbContextOptionsBuilder)optionsBuilder).UseSqlServerRowLocks();

        return optionsBuilder;
    }
}
