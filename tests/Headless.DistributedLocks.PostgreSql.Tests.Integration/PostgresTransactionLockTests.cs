// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.DistributedLocks;
using Headless.DistributedLocks.PostgreSql;
using Headless.Testing;
using Headless.Testing.Tests;
using Npgsql;

namespace Tests;

[Collection<PostgreSqlDistributedLockFixture>]
public sealed class PostgresTransactionLockTests(PostgreSqlDistributedLockFixture fixture) : TestBase
{
    private const int _MonitoringCommandTimeoutSeconds = 30;
    private static readonly PostgresAdvisoryLock _ExclusiveStrategy = new(isShared: false, TimeProvider.System);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_release_transaction_lock_when_transaction_ends(bool commit)
    {
        var key = new PostgreSqlAdvisoryLockKey(Faker.Random.Long());

        await using var connection = await _OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        await PostgreSqlDistributedLock.AcquireWithTransactionAsync(key, transaction, AbortToken);

        (await _CountAdvisoryLocksAsync(key)).Should().BePositive();

        if (commit)
        {
            await transaction.CommitAsync(AbortToken);
        }
        else
        {
            await transaction.RollbackAsync(AbortToken);
        }

        // Assert while the holding connection is still open so connection-close cannot be what drops the lock.
        (await _CountAdvisoryLocksAsync(key)).Should().Be(0);
    }

    [Fact]
    public async Task should_fail_try_acquire_when_held_by_another_transaction()
    {
        var key = new PostgreSqlAdvisoryLockKey(Faker.Random.Long());

        await using var holderConnection = await _OpenAsync();
        await using var holderTransaction = await holderConnection.BeginTransactionAsync(AbortToken);
        await PostgreSqlDistributedLock.AcquireWithTransactionAsync(key, holderTransaction, AbortToken);

        await using var contenderConnection = await _OpenAsync();
        await using var contenderTransaction = await contenderConnection.BeginTransactionAsync(AbortToken);

        var acquired = await PostgreSqlDistributedLock.TryAcquireWithTransactionAsync(
            key,
            contenderTransaction,
            AbortToken
        );

        acquired.Should().BeFalse();

        // After the holder commits, a fresh transaction can take the lock.
        await holderTransaction.CommitAsync(AbortToken);

        await using var nextConnection = await _OpenAsync();
        await using var nextTransaction = await nextConnection.BeginTransactionAsync(AbortToken);

        (await PostgreSqlDistributedLock.TryAcquireWithTransactionAsync(key, nextTransaction, AbortToken))
            .Should()
            .BeTrue();
    }

    [Fact]
    public async Task should_leave_the_transaction_usable_when_a_blocking_acquire_is_cancelled()
    {
        // given — another session holds the key, so the transaction-scoped acquire blocks until cancelled
        var key = new PostgreSqlAdvisoryLockKey(Faker.Random.Long());
        await using var holderConnection = await _HoldSessionLockAsync(key);

        await using var connection = await _OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(300));

        // when
        var act = async () =>
            await PostgreSqlDistributedLock.AcquireWithTransactionAsync(key, transaction, cancellation.Token);

        // then — the cancelled statement did not abort the caller's transaction, which still runs and commits
        await act.Should().ThrowAsync<OperationCanceledException>();
        (await _CurrentSettingAsync(connection, "lock_timeout", AbortToken)).Should().Be("0");
        (await _CountAdvisoryLocksAsync(key)).Should().Be(1);
        await transaction.CommitAsync(AbortToken);
    }

    [Fact]
    public async Task should_leave_the_transaction_usable_when_acquire_is_called_with_a_pre_cancelled_token()
    {
        // given — a healthy active transaction and an already-cancelled token
        var key = new PostgreSqlAdvisoryLockKey(Faker.Random.Long());
        await using var connection = await _OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        var cancelled = new CancellationToken(canceled: true);

        // when
        var act = async () =>
            await PostgreSqlDistributedLock.TryAcquireWithTransactionAsync(key, transaction, cancelled);

        // then — cancellation happens before SAVEPOINT, so the healthy transaction stays usable and commits cleanly
        await act.Should().ThrowAsync<OperationCanceledException>();
        (await _CurrentSettingAsync(connection, "lock_timeout", AbortToken)).Should().Be("0");
        await transaction.CommitAsync(AbortToken);
    }

    [Fact]
    public async Task should_not_let_connection_command_timeout_abort_longer_bounded_transaction_lock_wait()
    {
        // given — another session holds the lock and the contender's connection has Command Timeout=1s, shorter than
        // the 2s bounded lock wait
        var key = new PostgreSqlAdvisoryLockKey(Faker.Random.Long());
        await using var holderConnection = await _HoldSessionLockAsync(key);

        var shortTimeoutConnectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            CommandTimeout = 1,
        }.ConnectionString;
        await using var connection = new NpgsqlConnection(shortTimeoutConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);

        // when
        var acquired = await PostgreSqlDistributedLock.AcquireInSavepointAsync(
            key,
            transaction,
            TimeSpan.FromSeconds(2),
            isShared: false,
            AbortToken
        );

        // then — PostgreSQL's 2s lock_timeout expires cleanly (no Npgsql 1s timeout error) and the transaction commits
        acquired.Should().BeFalse();
        await transaction.CommitAsync(AbortToken);
    }

    [Fact]
    public async Task should_leave_the_transaction_usable_when_the_callers_lock_timeout_expires()
    {
        // given — the caller bounds its own waits; the acquire runs under that lock_timeout
        var key = new PostgreSqlAdvisoryLockKey(Faker.Random.Long());
        await using var holderConnection = await _HoldSessionLockAsync(key);

        await using var connection = await _OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        await _ExecuteAsync(connection, "SET LOCAL lock_timeout = 300", AbortToken);

        // when
        var act = async () => await PostgreSqlDistributedLock.AcquireWithTransactionAsync(key, transaction, AbortToken);

        // then — the expiry surfaces, any grant that raced it is rolled back, and the caller's setting is intact
        await act.Should()
            .ThrowAsync<PostgresException>()
            .Where(x => x.SqlState == PostgresErrorCodes.LockNotAvailable);
        (await _CurrentSettingAsync(connection, "lock_timeout", AbortToken)).Should().Be("300ms");
        (await _CountAdvisoryLocksAsync(key)).Should().Be(1);
        await transaction.CommitAsync(AbortToken);
    }

    [Fact]
    public async Task should_report_the_aborted_transaction_when_the_acquire_could_not_set_its_savepoint()
    {
        // given — a caller transaction already aborted by an earlier failed statement
        var key = new PostgreSqlAdvisoryLockKey(Faker.Random.Long());

        await using var connection = await _OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        await _CauseTransactionFailureAsync(connection);

        // when
        var act = async () =>
            await PostgreSqlDistributedLock.TryAcquireWithTransactionAsync(key, transaction, AbortToken);

        // then — the caller's own state is the error, not a failed savepoint rollback
        await act.Should()
            .ThrowAsync<PostgresException>()
            .Where(x => x.SqlState == PostgresErrorCodes.InFailedSqlTransaction);
    }

    [Fact]
    public async Task should_propagate_a_terminated_backend_without_attempting_a_rollback()
    {
        // given — the transaction-scoped acquire waits behind another session's hold
        var key = new PostgreSqlAdvisoryLockKey(Faker.Random.Long());
        await using var holderConnection = await _HoldSessionLockAsync(key);

        await using var connection = await _OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        var backendId = connection.ProcessID;

        // when — the server ends the waiting backend, which takes its locks with it
        var acquire = PostgreSqlDistributedLock.AcquireWithTransactionAsync(key, transaction, AbortToken).AsTask();
        await _WaitUntilWaitingOnAdvisoryLockAsync(backendId);
        await using (var terminate = holderConnection.CreateCommand())
        {
            terminate.CommandText = "SELECT pg_catalog.pg_terminate_backend(@pid)";
            terminate.Parameters.AddWithValue("pid", backendId);
            await terminate.ExecuteNonQueryAsync(AbortToken);
        }

        // then — the connection failure itself is reported
        await acquire.Awaiting(x => x).Should().ThrowAsync<NpgsqlException>();
        connection.State.Should().NotBe(ConnectionState.Open);
    }

    [Fact]
    public async Task should_succeed_when_the_transaction_already_holds_the_lock()
    {
        // given
        var key = new PostgreSqlAdvisoryLockKey(Faker.Random.Long());

        await using var connection = await _OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        await PostgreSqlDistributedLock.AcquireWithTransactionAsync(key, transaction, AbortToken);

        // when — the transaction is the owner, so a second acquire on it is granted instead of waiting
        await PostgreSqlDistributedLock.AcquireWithTransactionAsync(key, transaction, AbortToken);
        var acquiredAgain = await PostgreSqlDistributedLock.TryAcquireWithTransactionAsync(
            key,
            transaction,
            AbortToken
        );

        // then — one commit releases every acquire
        acquiredAgain.Should().BeTrue();
        await transaction.CommitAsync(AbortToken);
        (await _CountAdvisoryLocksAsync(key)).Should().Be(0);
    }

    [Fact]
    public async Task should_throw_when_transaction_has_no_connection()
    {
        await using var connection = await _OpenAsync();
        var transaction = await connection.BeginTransactionAsync(AbortToken);
        await transaction.CommitAsync(AbortToken);
        await transaction.DisposeAsync();

        var key = new PostgreSqlAdvisoryLockKey(Faker.Random.Long());

        var act = async () => await PostgreSqlDistributedLock.AcquireWithTransactionAsync(key, transaction, AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task should_acquire_and_release_synchronously_through_db_transaction()
    {
        // The synchronous DbTransaction overload is the shape an EF Core SavingChanges interceptor holds.
        var key = new PostgreSqlAdvisoryLockKey(Faker.Random.Long());

        await using var connection = await _OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        DbTransaction abstractTransaction = transaction;

        PostgreSqlDistributedLock.AcquireWithTransaction(key, abstractTransaction);

        (await _CountAdvisoryLocksAsync(key)).Should().BePositive();

        await using var contenderConnection = await _OpenAsync();
        await using var contenderTransaction = await contenderConnection.BeginTransactionAsync(AbortToken);
        PostgreSqlDistributedLock
            .TryAcquireWithTransaction(key, (DbTransaction)contenderTransaction)
            .Should()
            .BeFalse();

        await transaction.CommitAsync(AbortToken);

        (await _CountAdvisoryLocksAsync(key)).Should().Be(0);
        PostgreSqlDistributedLock.TryAcquireWithTransaction(key, contenderTransaction).Should().BeTrue();
    }

    [Fact]
    public async Task should_leave_the_transaction_usable_when_a_synchronous_acquire_fails()
    {
        // given — the caller's statement_timeout cancels the blocked synchronous acquire
        var key = new PostgreSqlAdvisoryLockKey(Faker.Random.Long());
        await using var holderConnection = await _HoldSessionLockAsync(key);

        await using var connection = await _OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        await _ExecuteAsync(connection, "SET LOCAL statement_timeout = 300", AbortToken);

        // when
        var act = () => PostgreSqlDistributedLock.AcquireWithTransaction(key, (DbTransaction)transaction);

        // then
        act.Should().Throw<PostgresException>().Where(x => x.SqlState == PostgresErrorCodes.QueryCanceled);
        (await _CurrentSettingAsync(connection, "statement_timeout", AbortToken)).Should().Be("300ms");
        PostgreSqlDistributedLock.TryAcquireWithTransaction(key, transaction).Should().BeFalse();
        await transaction.CommitAsync(AbortToken);
    }

    [Fact]
    public void should_reject_a_db_transaction_that_is_not_npgsql()
    {
        var key = new PostgreSqlAdvisoryLockKey(Faker.Random.Long());
        var foreign = Substitute.For<DbTransaction>();

        var act = () => PostgreSqlDistributedLock.AcquireWithTransaction(key, foreign);

        act.Should().Throw<ArgumentException>().WithParameterName("transaction");
    }

    [Fact]
    public async Task should_restore_timeout_settings_when_strategy_uses_invisible_external_transaction()
    {
        var resourceName = _CreateResourceName();

        await using var connection = await _OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        await using var databaseConnection = _WrapConnection(connection);

        // PostgreSQL reports these back in their largest whole unit ('30s', '1d'), not in milliseconds.
        await _ExecuteAsync(connection, "SET LOCAL statement_timeout = 30000", AbortToken);
        await _ExecuteAsync(connection, "SET LOCAL lock_timeout = '1d'", AbortToken);

        var cookie = await _ExclusiveStrategy.TryAcquireAsync(
            databaseConnection,
            resourceName,
            TimeSpan.Zero,
            AbortToken
        );

        try
        {
            cookie.Should().NotBeNull();
            (await _CurrentSettingAsync(connection, "statement_timeout", AbortToken)).Should().Be("30s");
            (await _CurrentSettingAsync(connection, "lock_timeout", AbortToken)).Should().Be("1d");
        }
        finally
        {
            if (cookie is not null)
            {
                await _ExclusiveStrategy.ReleaseAsync(databaseConnection, resourceName, cookie);
            }

            await transaction.RollbackAsync(AbortToken);
        }
    }

    [Fact]
    public async Task should_acquire_when_strategy_uses_external_connection_without_transaction()
    {
        var resourceName = _CreateResourceName();

        await using var connection = await _OpenAsync();
        await using var databaseConnection = _WrapConnection(connection);

        var cookie = await _ExclusiveStrategy.TryAcquireAsync(
            databaseConnection,
            resourceName,
            TimeSpan.Zero,
            AbortToken
        );

        try
        {
            cookie.Should().NotBeNull();
        }
        finally
        {
            if (cookie is not null)
            {
                await _ExclusiveStrategy.ReleaseAsync(databaseConnection, resourceName, cookie);
            }
        }
    }

    [Fact]
    public async Task should_acquire_when_strategy_uses_internally_owned_transaction()
    {
        var resourceName = _CreateResourceName();
        var key = PostgreSqlAdvisoryLockKey.FromString(resourceName, allowHashing: true);

        await using (var databaseConnection = _CreateOwnedConnection())
        {
            await databaseConnection.OpenAsync(AbortToken);
            await databaseConnection.BeginTransactionAsync(AbortToken);

            var cookie = await _ExclusiveStrategy.TryAcquireAsync(
                databaseConnection,
                resourceName,
                TimeSpan.Zero,
                AbortToken
            );

            cookie.Should().NotBeNull();
            (await _CountAdvisoryLocksAsync(key)).Should().BePositive();
        }

        (await _CountAdvisoryLocksAsync(key)).Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_propagate_failed_transaction_on_strategy_acquire(bool externallyOwnedTransaction)
    {
        var resourceName = _CreateResourceName();

        if (externallyOwnedTransaction)
        {
            await using var connection = await _OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync(AbortToken);
            await using var databaseConnection = _WrapConnection(connection);
            await _CauseTransactionFailureAsync(connection);

            var act = async () =>
                await _ExclusiveStrategy.TryAcquireAsync(databaseConnection, resourceName, TimeSpan.Zero, AbortToken);

            await act.Should()
                .ThrowAsync<PostgresException>()
                .Where(x => x.SqlState == PostgresErrorCodes.InFailedSqlTransaction);
            return;
        }

        await using var ownedConnection = _CreateOwnedConnection();
        await ownedConnection.OpenAsync(AbortToken);
        await ownedConnection.BeginTransactionAsync(AbortToken);
        await _CauseTransactionFailureAsync(ownedConnection);

        var ownedAct = async () =>
            await _ExclusiveStrategy.TryAcquireAsync(ownedConnection, resourceName, TimeSpan.Zero, AbortToken);

        await ownedAct
            .Should()
            .ThrowAsync<PostgresException>()
            .Where(x => x.SqlState == PostgresErrorCodes.InFailedSqlTransaction);
    }

    [Fact]
    public async Task should_propagate_external_savepoint_failure_when_sqlstate_is_not_no_active_transaction()
    {
        await using var databaseConnection = new ThrowingSavePointDatabaseConnection();

        var act = async () =>
            await _ExclusiveStrategy.TryAcquireAsync(
                databaseConnection,
                _CreateResourceName(),
                TimeSpan.Zero,
                AbortToken
            );

        await act.Should()
            .ThrowAsync<PostgresException>()
            .Where(x => x.SqlState == PostgresErrorCodes.InFailedSqlTransaction);
    }

    private async Task<NpgsqlConnection> _OpenAsync()
    {
        var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        return connection;
    }

    private async Task<NpgsqlConnection> _HoldSessionLockAsync(PostgreSqlAdvisoryLockKey key)
    {
        var connection = await _OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT pg_catalog.pg_advisory_lock({key.AddKeyParameters(command)})";
        await command.ExecuteNonQueryAsync(AbortToken);

        return connection;
    }

    private async Task _WaitUntilWaitingOnAdvisoryLockAsync(int backendId)
    {
        await using var connection = await _OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM pg_catalog.pg_locks WHERE pid = @pid AND locktype = 'advisory' AND NOT granted";
        command.Parameters.AddWithValue("pid", backendId);

        await Eventually.UntilAsync(
            async cancellationToken => (long)(await command.ExecuteScalarAsync(cancellationToken))!,
            ungrantedAdvisoryLocks => ungrantedAdvisoryLocks > 0,
            interval: TimeSpan.FromMilliseconds(50)
        );
    }

    private string _CreateResourceName()
    {
        return "postgres-transaction-lock-tests:" + Faker.Random.Guid();
    }

    private static async Task<string> _CurrentSettingAsync(
        NpgsqlConnection connection,
        string settingName,
        CancellationToken cancellationToken
    )
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT current_setting('{settingName}')";

        return (string)(await command.ExecuteScalarAsync(cancellationToken) ?? string.Empty);
    }

    private static async Task _ExecuteAsync(
        NpgsqlConnection connection,
        string commandText,
        CancellationToken cancellationToken
    )
    {
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task _ExecuteAsync(
        DatabaseConnection connection,
        string commandText,
        CancellationToken cancellationToken
    )
    {
        using var command = connection.CreateCommand();
        command.SetCommandText(commandText);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static PostgresDatabaseConnection _WrapConnection(NpgsqlConnection connection) =>
        new(connection, TimeProvider.System, _MonitoringCommandTimeoutSeconds);

    private PostgresDatabaseConnection _CreateOwnedConnection() =>
        new(fixture.ConnectionString, TimeProvider.System, _MonitoringCommandTimeoutSeconds);

    private Task _CauseTransactionFailureAsync(NpgsqlConnection connection) =>
        _ExpectTransactionFailureAsync(() => _ExecuteAsync(connection, "SELECT 1 / 0", AbortToken));

    private Task _CauseTransactionFailureAsync(DatabaseConnection connection) =>
        _ExpectTransactionFailureAsync(() => _ExecuteAsync(connection, "SELECT 1 / 0", AbortToken));

    private static async Task _ExpectTransactionFailureAsync(Func<Task> execute)
    {
        try
        {
            await execute();
        }
        catch (PostgresException)
        {
            return;
        }

        throw new InvalidOperationException("The test setup query should have failed the active transaction.");
    }

    private async Task<long> _CountAdvisoryLocksAsync(PostgreSqlAdvisoryLockKey key)
    {
        var (key1, key2) = key.Keys;

        await using var connection = await _OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM pg_catalog.pg_locks l
            JOIN pg_catalog.pg_database d ON d.oid = l.database
            WHERE l.locktype = 'advisory'
              AND l.granted
              AND d.datname = pg_catalog.current_database()
              AND l.classid = @classId
              AND l.objid = @objId
              AND l.objsubid = @objSubId
            """;
        command.Parameters.AddWithValue("classId", key1);
        command.Parameters.AddWithValue("objId", key2);
        command.Parameters.AddWithValue("objSubId", (short)(key.HasSingleKey ? 1 : 2));

        return (long)(await command.ExecuteScalarAsync(AbortToken) ?? 0L);
    }

    // isExternallyOwned MUST stay true: the savepoint-failure path under test only runs when the connection is
    // externally owned; flipping it to false skips the SAVEPOINT entirely and the wrong exception surfaces.
    private sealed class ThrowingSavePointDatabaseConnection()
        : DatabaseConnection(new ThrowingSavePointDbConnection(), isExternallyOwned: true, TimeProvider.System)
    {
        public override bool ShouldPrepareCommands => false;

        protected override void ClearPool() => throw new NotSupportedException();

        public override bool IsCommandCancellationException(Exception exception) => false;

        public override Task WaitWhileIdleAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class ThrowingSavePointDbConnection : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;

        public override string Database => "fake";
        public override string DataSource => "fake";
        public override string ServerVersion => "fake";
        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName) { }

        public override void Close() { }

        public override void Open() { }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            throw new NotSupportedException();

        protected override DbCommand CreateDbCommand() => new ThrowingSavePointDbCommand(this);
    }

    private sealed class ThrowingSavePointDbCommand(DbConnection connection) : DbCommand
    {
        private readonly NpgsqlCommand _backingCommand = new();

        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;

        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; } = connection;
        protected override DbParameterCollection DbParameterCollection => _backingCommand.Parameters;
        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel() { }

        public override int ExecuteNonQuery() => throw _CreateSavePointException();

        public override object ExecuteScalar() => 0L;

        public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken) =>
            CommandText?.StartsWith("SAVEPOINT ", StringComparison.Ordinal) == true
                ? Task.FromException<int>(_CreateSavePointException())
                : Task.FromResult(0);

        public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken) =>
            Task.FromResult<object?>(0L);

        public override void Prepare() { }

        protected override DbParameter CreateDbParameter() => new NpgsqlParameter();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
            throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _backingCommand.Dispose();
            }

            base.Dispose(disposing);
        }

        private static PostgresException _CreateSavePointException() =>
            new("current transaction is aborted", "ERROR", "ERROR", PostgresErrorCodes.InFailedSqlTransaction);
    }
}
