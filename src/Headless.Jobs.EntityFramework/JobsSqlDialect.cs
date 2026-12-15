// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Sql;

namespace Headless.Jobs;

/// <summary>Identifies the dialect for Jobs leases independently of other stores in the host.</summary>
/// <remarks>
/// Jobs registers this service when you select a claim strategy. When building a model outside the host,
/// register it alongside <see cref="JobsStorageOptions"/> in the context's application service provider.
/// </remarks>
[PublicAPI]
public sealed class JobsSqlDialect
{
    /// <summary>Specifies the dialect matching the Jobs context's EF Core provider.</summary>
    /// <param name="dialect">The PostgreSQL, SQL Server, or SQLite dialect for the context.</param>
    /// <exception cref="ArgumentNullException"><paramref name="dialect"/> is null.</exception>
    public JobsSqlDialect(ISqlDialect dialect)
    {
        Argument.IsNotNull(dialect);
        Dialect = dialect;
    }

    /// <summary>The SQL dialect for this Jobs store.</summary>
    public ISqlDialect Dialect { get; }
}
