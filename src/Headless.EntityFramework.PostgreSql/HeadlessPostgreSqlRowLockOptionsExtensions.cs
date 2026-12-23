// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.EntityFramework.Internal;
using Headless.EntityFramework.PostgreSql;

namespace Microsoft.EntityFrameworkCore;

/// <summary>Enables PostgreSQL row-lock queries on a context.</summary>
[PublicAPI]
public static class HeadlessPostgreSqlRowLockOptionsExtensions
{
    // One instance for every context: EF Core keys its internal service provider on it.
    private static readonly RowLockQueryInterceptor _QueryInterceptor = new(
        "PostgreSQL",
        typeof(PostgreSqlRowLockSqlGeneratorFactory),
        RowLockStrength.Update,
        RowLockStrength.NoKeyUpdate,
        RowLockStrength.Share
    );

    /// <summary>
    /// Enables <c>ForUpdate</c>, <c>ForNoKeyUpdate</c>, and <c>ForShare</c> queries. Call it beside <c>UseNpgsql</c>.
    /// </summary>
    /// <remarks>
    /// It replaces EF Core's <c>IQuerySqlGeneratorFactory</c>. A context that another package also replaces it on
    /// throws on the first row-lock query.
    /// </remarks>
    /// <param name="optionsBuilder">The options of a context that connects to PostgreSQL.</param>
    /// <returns><paramref name="optionsBuilder" />.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="optionsBuilder" /> is <see langword="null" />.</exception>
    public static DbContextOptionsBuilder UsePostgreSqlRowLocks(this DbContextOptionsBuilder optionsBuilder)
    {
        Argument.IsNotNull(optionsBuilder);

        RowLockOptions.Enable<PostgreSqlRowLockSqlGeneratorFactory>(optionsBuilder, _QueryInterceptor);

        return optionsBuilder;
    }

    /// <inheritdoc cref="UsePostgreSqlRowLocks(DbContextOptionsBuilder)" />
    /// <typeparam name="TContext">The context the options configure.</typeparam>
    public static DbContextOptionsBuilder<TContext> UsePostgreSqlRowLocks<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder
    )
        where TContext : DbContext
    {
        ((DbContextOptionsBuilder)optionsBuilder).UsePostgreSqlRowLocks();

        return optionsBuilder;
    }
}
