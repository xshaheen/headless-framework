// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Sql;
using Headless.UnitOfWork;

namespace Headless.Fencing;

/// <summary>What a relational provider package supplies: its dialect, its database, and how it begins an owned unit.</summary>
/// <param name="Dialect">The engine's dialect.</param>
/// <param name="PackageName">The provider package, for messages.</param>
/// <param name="ConnectionString">The connection string of the database that holds the leases.</param>
/// <param name="CommandTimeoutSeconds">The timeout of every command.</param>
/// <param name="Table">The lease table, named by the dialect in the configured schema.</param>
/// <param name="BeginOwnedUnit">
/// Begins an owned unit of work on a new connection at READ COMMITTED, through the provider's typed unit-of-work entry.
/// </param>
/// <param name="ReadDialect">The engine SQL the inspector's reads need.</param>
/// <param name="EnlistedGrantRefusal">
/// Why a grant inside a caller's unit is refused, or <see langword="null" /> when it is accepted.
/// </param>
internal sealed record RelationalFencingStorage(
    ISqlDialect Dialect,
    string PackageName,
    string ConnectionString,
    int CommandTimeoutSeconds,
    FencingTable Table,
    Func<IUnitOfWorkFactory, DbConnection, CancellationToken, ValueTask<IUnitOfWork>> BeginOwnedUnit,
    FencingReadDialect ReadDialect,
    string? EnlistedGrantRefusal = null,
    Func<DbConnection>? CreateConnectionFactory = null
)
{
    public DbConnection CreateConnection() =>
        CreateConnectionFactory is not null ? CreateConnectionFactory() : Dialect.CreateConnection(ConnectionString);
}
