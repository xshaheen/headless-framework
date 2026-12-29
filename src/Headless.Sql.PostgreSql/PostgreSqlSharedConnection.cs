// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Npgsql;

namespace Headless.Sql;

/// <summary>
/// The shared PostgreSQL connection registered by <c>AddPostgreSqlSql</c>: either a caller-owned
/// <see cref="NpgsqlDataSource"/> or a raw Npgsql connection string.
/// </summary>
public readonly record struct PostgreSqlSharedConnection
{
    /// <summary>
    /// Gets the shared <see cref="NpgsqlDataSource"/>, or <see langword="null"/> when registered from a connection
    /// string.
    /// </summary>
    public NpgsqlDataSource? DataSource { get; init; }

    /// <summary>
    /// Gets the shared connection string, or <see langword="null"/> when registered from an
    /// <see cref="NpgsqlDataSource"/>.
    /// </summary>
    public string? ConnectionString { get; init; }
}
