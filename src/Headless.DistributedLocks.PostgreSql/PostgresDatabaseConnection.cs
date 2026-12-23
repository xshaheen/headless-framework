// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Npgsql;

namespace Headless.DistributedLocks.PostgreSql;

/// <summary>
/// <see cref="DatabaseConnection"/> over Npgsql. Commands are prepared (per the Npgsql preparation guidance), the
/// PostgreSQL cancellation SqlState (<c>57014</c>) is mapped to <see cref="OperationCanceledException"/>, and the
/// monitoring wait reads the idle socket through <see cref="NpgsqlConnection.WaitAsync(TimeSpan, CancellationToken)"/>.
/// </summary>
internal sealed class PostgresDatabaseConnection : DatabaseConnection
{
    /// <summary>The PostgreSQL <c>query_canceled</c> SqlState (https://www.postgresql.org/docs/current/errcodes-appendix.html).</summary>
    private const string _QueryCanceledSqlState = "57014";

    // Kept so a destroy can clear the pool the connection came from: NpgsqlConnection.ClearPool looks pools up by
    // connection string and never finds a data source's own pool.
    private readonly NpgsqlDataSource? _dataSource;

    // Read from the connection string once; zero when Npgsql's keepalive is off.
    private TimeSpan? _keepAlive;

    /// <summary>Constructs an instance over an externally-owned <see cref="NpgsqlConnection"/>.</summary>
    /// <param name="connection">The caller-owned connection. Not disposed by this instance.</param>
    /// <param name="timeProvider">Time source used by the base class for monitoring sleeps.</param>
    /// <param name="monitoringCommandTimeoutSeconds">Timeout in seconds for monitoring probe commands.</param>
    public PostgresDatabaseConnection(
        NpgsqlConnection connection,
        TimeProvider timeProvider,
        int monitoringCommandTimeoutSeconds
    )
        : base(connection, isExternallyOwned: true, timeProvider, monitoringCommandTimeoutSeconds) { }

    /// <summary>Constructs an internally-owned instance from <paramref name="dataSource"/>.</summary>
    /// <param name="dataSource">
    /// The data source used to create the connection. Must not be <see langword="null"/>. The created
    /// connection is owned and disposed by the base class.
    /// </param>
    /// <param name="timeProvider">Time source used by the base class for monitoring sleeps.</param>
    /// <param name="monitoringCommandTimeoutSeconds">Timeout in seconds for monitoring probe commands.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="dataSource"/> is <see langword="null"/>.</exception>
    public PostgresDatabaseConnection(
        NpgsqlDataSource dataSource,
        TimeProvider timeProvider,
        int monitoringCommandTimeoutSeconds
    )
        : base(
            Argument.IsNotNull(dataSource).CreateConnection(),
            isExternallyOwned: false,
            timeProvider,
            monitoringCommandTimeoutSeconds
        )
    {
        _dataSource = dataSource;
    }

    /// <summary>Constructs an internally-owned instance from <paramref name="connectionString"/>.</summary>
    /// <param name="connectionString">
    /// The Npgsql connection string. The created <see cref="NpgsqlConnection"/> is owned and disposed
    /// by the base class.
    /// </param>
    /// <param name="timeProvider">Time source used by the base class for monitoring sleeps.</param>
    /// <param name="monitoringCommandTimeoutSeconds">Timeout in seconds for monitoring probe commands.</param>
#pragma warning disable CA2000 // False positive: the base DatabaseConnection owns the connection and disposes it.
    public PostgresDatabaseConnection(
        string connectionString,
        TimeProvider timeProvider,
        int monitoringCommandTimeoutSeconds
    )
        : base(
            new NpgsqlConnection(connectionString),
            isExternallyOwned: false,
            timeProvider,
            monitoringCommandTimeoutSeconds
        ) { }
#pragma warning restore CA2000

    // See https://www.npgsql.org/doc/prepare.html
    public override bool ShouldPrepareCommands => true;

    protected override void ClearPool()
    {
        if (_dataSource is not null)
        {
            _dataSource.Clear();

            return;
        }

        NpgsqlConnection.ClearPool((NpgsqlConnection)InnerConnection);
    }

    public override bool IsCommandCancellationException(Exception exception)
    {
        return exception is PostgresException { SqlState: _QueryCanceledSqlState };
    }

    /// <summary>
    /// Waits on the socket for an asynchronous server message, so a session the server ends is seen at once. Cancelling it
    /// only stops the local read: no cancel request goes to the server and an idle connection stays usable. The wait never
    /// outlasts the connection string's <c>Keepalive</c>, because Npgsql then sends its keepalive inside the wait, and a
    /// cancellation during that round trip breaks the connection. Npgsql also breaks it when the cancellation lands while
    /// part of an asynchronous server message is still in transit; that session is then reported lost.
    /// </summary>
    /// <param name="timeout">The longest time to wait.</param>
    /// <param name="cancellationToken">Token that ends the wait.</param>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> fires.</exception>
    public override async Task WaitWhileIdleAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var connection = (NpgsqlConnection)InnerConnection;
        _keepAlive ??= TimeSpan.FromSeconds(new NpgsqlConnectionStringBuilder(connection.ConnectionString).KeepAlive);

        if (_keepAlive > TimeSpan.Zero && _keepAlive < timeout)
        {
            timeout = _keepAlive.Value;
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Npgsql discards a cancellation that lands after the wait starts but before its socket read is pending: starting
        // the read replaces the cancelled source, and the wait then runs its full time. The call returns once that read is
        // pending, so the caller's token is linked only after it.
        using var waitSource = new CancellationTokenSource();
        var wait = connection.WaitAsync(timeout, waitSource.Token);

        await using var registration = cancellationToken
            .UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), waitSource)
            .ConfigureAwait(false);

        await wait.ConfigureAwait(false);
    }
}
