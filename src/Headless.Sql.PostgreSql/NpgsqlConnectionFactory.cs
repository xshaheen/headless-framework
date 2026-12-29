// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Checks;
using Npgsql;

namespace Headless.Sql.PostgreSql;

/// <summary>
/// <see cref="ISqlConnectionFactory"/> implementation that creates open <see cref="NpgsqlConnection"/> instances from
/// either a raw Npgsql connection string or a caller-owned <see cref="NpgsqlDataSource"/>.
/// </summary>
/// <remarks>
/// When backed by an <see cref="NpgsqlDataSource"/>, this factory does not own the data source and never disposes it;
/// the caller (or the DI container registration that created it) retains lifetime ownership.
/// </remarks>
public sealed class NpgsqlConnectionFactory : ISqlConnectionFactory
{
    private readonly string? _connectionString;

    /// <summary>Initializes a factory that opens connections from <paramref name="connectionString"/>.</summary>
    /// <param name="connectionString">The Npgsql connection string used for every created connection.</param>
    /// <exception cref="ArgumentNullException"><paramref name="connectionString"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="connectionString"/> is empty or whitespace.</exception>
    public NpgsqlConnectionFactory(string connectionString)
    {
        _connectionString = Argument.IsNotNullOrWhiteSpace(connectionString);
    }

    /// <summary>
    /// Initializes a factory that opens connections from a caller-owned <paramref name="dataSource"/>.
    /// </summary>
    /// <param name="dataSource">
    /// The <see cref="NpgsqlDataSource"/> used for every created connection. The factory does not own or dispose it.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="dataSource"/> is <see langword="null"/>.</exception>
    public NpgsqlConnectionFactory(NpgsqlDataSource dataSource)
    {
        DataSource = Argument.IsNotNull(dataSource);
    }

    /// <summary>
    /// Gets the caller-owned <see cref="NpgsqlDataSource"/> backing this factory, or <see langword="null"/> when
    /// configured from a raw connection string.
    /// </summary>
    public NpgsqlDataSource? DataSource { get; }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">
    /// Thrown when this factory is backed by an <see cref="NpgsqlDataSource"/>, because Npgsql strips credentials
    /// from <see cref="NpgsqlDataSource.ConnectionString"/> by default; opening a new connection from that string
    /// fails authentication. Use <see cref="DataSource"/>, <see cref="CreateUnopenedConnection"/>,
    /// <see cref="CreateNewConnectionAsync"/>, or
    /// <see cref="HeadlessPostgreSqlSharedConnectionExtensions"/>.<c>GetPostgreSqlDataSourceOrConnectionString()</c>.
    /// </exception>
    public string GetConnectionString()
    {
        return _connectionString
            ?? throw new InvalidOperationException(
                $"This {nameof(NpgsqlConnectionFactory)} is backed by an {nameof(NpgsqlDataSource)} and does not "
                    + "expose a reusable raw connection string. Use DataSource, CreateUnopenedConnection(), "
                    + "CreateNewConnectionAsync(), or GetPostgreSqlDataSourceOrConnectionString() instead."
            );
    }

    /// <summary>
    /// Creates an unopened <see cref="NpgsqlConnection"/> from the backing <see cref="NpgsqlDataSource"/> or
    /// connection string. The caller is responsible for disposing it.
    /// </summary>
    public NpgsqlConnection CreateUnopenedConnection()
    {
        return DataSource is not null ? DataSource.CreateConnection() : new NpgsqlConnection(_connectionString);
    }

    /// <summary>
    /// Creates and opens a new <see cref="NpgsqlConnection"/>.
    /// </summary>
    /// <param name="cancellationToken">Token to cancel the open operation.</param>
    /// <returns>
    /// An already-open <see cref="NpgsqlConnection"/>. The caller is responsible for disposing it.
    /// </returns>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is cancelled before the connection opens.
    /// </exception>
    /// <exception cref="NpgsqlException">
    /// Thrown when the server is unreachable or authentication fails.
    /// </exception>
    public async ValueTask<NpgsqlConnection> CreateNewConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (DataSource is not null)
        {
            return await DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        }

        var connection = new NpgsqlConnection(_connectionString);

        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);

            throw;
        }
    }

    async ValueTask<DbConnection> ISqlConnectionFactory.CreateNewConnectionAsync(CancellationToken cancellationToken)
    {
        return await CreateNewConnectionAsync(cancellationToken).ConfigureAwait(false);
    }
}
