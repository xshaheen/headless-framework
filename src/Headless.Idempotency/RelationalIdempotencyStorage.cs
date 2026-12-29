// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Sql;
using Headless.UnitOfWork;

namespace Headless.Idempotency;

/// <summary>What a relational provider package supplies: its dialect, its database, and how it begins an owned unit.</summary>
/// <param name="Dialect">The engine's dialect.</param>
/// <param name="PackageName">The provider package, for messages.</param>
/// <param name="ConnectionString">The connection string of the database that holds the records.</param>
/// <param name="CommandTimeoutSeconds">The timeout of every command.</param>
/// <param name="Table">The record table, named by the dialect in the configured schema.</param>
/// <param name="BeginOwnedUnit">
/// Begins an owned unit of work on a new connection at READ COMMITTED, through the provider's typed unit-of-work entry.
/// </param>
/// <param name="ByteLengthFunction">
/// The engine's function that measures a binary column in bytes: <c>octet_length</c>, <c>DATALENGTH</c>, or
/// <c>length</c> on a SQLite <c>BLOB</c>.
/// </param>
/// <param name="EnlistedAdmissionRefusal">
/// Why an admission inside a caller's unit is refused, or <see langword="null" /> when it is accepted.
/// </param>
internal sealed record RelationalIdempotencyStorage(
    ISqlDialect Dialect,
    string PackageName,
    string ConnectionString,
    int CommandTimeoutSeconds,
    IdempotencyTable Table,
    Func<IUnitOfWorkFactory, DbConnection, CancellationToken, ValueTask<IUnitOfWork>> BeginOwnedUnit,
    string ByteLengthFunction,
    string? EnlistedAdmissionRefusal = null,
    Func<DbConnection>? CreateConnectionFactory = null
)
{
    public DbConnection CreateConnection() =>
        CreateConnectionFactory is not null ? CreateConnectionFactory() : Dialect.CreateConnection(ConnectionString);
}
