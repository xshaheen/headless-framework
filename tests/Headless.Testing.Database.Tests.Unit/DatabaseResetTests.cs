// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Headless.Testing.Database;
using Headless.Testing.Database.Internal;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;

namespace Tests;

public sealed class DatabaseResetTests : TestBase
{
    [Fact]
    public async Task should_throw_when_connection_not_open_on_create()
    {
        var connection = Substitute.For<DbConnection>();
        connection.State.Returns(ConnectionState.Closed);

        var act = async () => await DatabaseReset.CreateAsync(connection, cancellationToken: AbortToken);

        await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("*open*");
    }

    [Fact]
    public async Task should_throw_when_connection_not_open_on_reset()
    {
        await using var connection = await _CreateOpenSqliteAsync();
        var reset = await DatabaseReset.CreateAsync(connection, cancellationToken: AbortToken);
        await connection.CloseAsync();

        var act = async () => await reset.ResetAsync(connection, AbortToken);

        await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("*open*");
    }

    [Fact]
    public async Task should_throw_when_services_are_null_on_create()
    {
        await using var connection = await _CreateOpenSqliteAsync();

        var act = async () =>
            await DatabaseReset.CreateAsync(connection, services: null!, cancellationToken: AbortToken);

        await act.Should().ThrowExactlyAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_cancel_create_when_token_is_cancelled()
    {
        await using var connection = await _CreateOpenSqliteAsync();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var act = async () => await DatabaseReset.CreateAsync(connection, cancellationToken: cancellation.Token);

        await act.Should().ThrowExactlyAsync<OperationCanceledException>();
        connection.State.Should().Be(ConnectionState.Open);
    }

    [Fact]
    public async Task should_cancel_reset_when_token_is_cancelled_without_closing_connection()
    {
        await using var connection = await _CreateOpenSqliteAsync();
        var reset = await DatabaseReset.CreateAsync(connection, cancellationToken: AbortToken);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var act = async () => await reset.ResetAsync(connection, cancellation.Token);

        await act.Should().ThrowExactlyAsync<OperationCanceledException>();
        connection.State.Should().Be(ConnectionState.Open);
    }

    [Fact]
    public void should_reject_invalid_options_and_table_names()
    {
        var options = new DatabaseResetOptions();

        var zeroAttempts = () => options.MaxAttempts = 0;
        zeroAttempts.Should().ThrowExactly<ArgumentOutOfRangeException>();

        var negativeAttempts = () => options.MaxAttempts = -1;
        negativeAttempts.Should().ThrowExactly<ArgumentOutOfRangeException>();

        var nullDelay = () => options.RetryDelay = null!;
        nullDelay.Should().ThrowExactly<ArgumentNullException>();

        var zeroTimeout = () => options.CommandTimeout = TimeSpan.Zero;
        zeroTimeout.Should().ThrowExactly<ArgumentOutOfRangeException>();

        var negativeTimeout = () => options.CommandTimeout = TimeSpan.FromSeconds(-1);
        negativeTimeout.Should().ThrowExactly<ArgumentOutOfRangeException>();

        var emptyTableName = () => new DatabaseTable(" ");
        emptyTableName.Should().ThrowExactly<ArgumentException>();

        var emptySchema = () => new DatabaseTable(" ", "orders");
        emptySchema.Should().ThrowExactly<ArgumentException>();

        new DatabaseTable("orders").ToString().Should().Be("orders");
        new DatabaseTable("app", "orders").ToString().Should().Be("app.orders");
    }

    [Fact]
    public async Task should_auto_detect_sqlite_and_unwrap_wrapped_connections()
    {
        await using var inner = await _CreateOpenSqliteAsync();
        await using var wrapped = new WrappingDbConnection(inner);

        var reset = await DatabaseReset.CreateAsync(wrapped, cancellationToken: AbortToken);

        reset.Engine.Should().Be(DatabaseResetEngine.Sqlite);
        reset.TablesToReset.Should().ContainSingle().Which.Name.Should().Be("Dummy");
    }

    [Fact]
    public async Task should_throw_not_supported_for_unknown_connection_type_under_auto_detection()
    {
        var unknown = Substitute.For<DbConnection>();
        unknown.State.Returns(ConnectionState.Open);

        var act = async () => await DatabaseReset.CreateAsync(unknown, cancellationToken: AbortToken);

        await act.Should().ThrowExactlyAsync<NotSupportedException>().WithMessage("*Engine*");
    }

    [Fact]
    public void should_classify_deadlocks_and_lock_contention_across_engines()
    {
        var pgDeadlock = new FakeDbException(sqlState: "40P01");
        var pgPermission = new FakeDbException(sqlState: "42501");
        var wrappedPgDeadlock = new InvalidOperationException("wrapped", pgDeadlock);
        var sqlServerDeadlock = new Microsoft.Data.SqlClient.SqlException(1205);
        var sqlServerSyntax = new Microsoft.Data.SqlClient.SqlException(102);
        var sqliteBusy = new SqliteException("database is locked", 5);
        var sqliteLocked = new SqliteException("table is locked", 6);
        var sqliteConstraint = new SqliteException("constraint failed", 19);

        DatabaseResetSupport.IsRetryableLockFault(pgDeadlock).Should().BeTrue();
        DatabaseResetSupport.IsRetryableLockFault(wrappedPgDeadlock).Should().BeTrue();
        DatabaseResetSupport.IsRetryableLockFault(pgPermission).Should().BeFalse();
        DatabaseResetSupport.IsRetryableLockFault(sqlServerDeadlock).Should().BeTrue();
        DatabaseResetSupport.IsRetryableLockFault(sqlServerSyntax).Should().BeFalse();
        DatabaseResetSupport.IsRetryableLockFault(sqliteBusy).Should().BeTrue();
        DatabaseResetSupport.IsRetryableLockFault(sqliteLocked).Should().BeTrue();
        DatabaseResetSupport.IsRetryableLockFault(sqliteConstraint).Should().BeFalse();
        DatabaseResetSupport.IsRetryableLockFault(new OperationCanceledException()).Should().BeFalse();
    }

    [Fact]
    public async Task should_retry_deadlock_on_standalone_reset_up_to_max_attempts()
    {
        await using var inner = await _CreateOpenSqliteAsync();
        await using var flaky = new FlakyFirstTransactionConnection(inner, failuresBeforeSuccess: 2);

        var reset = await DatabaseReset.CreateAsync(
            flaky,
            new DatabaseResetOptions { MaxAttempts = 3, RetryDelay = static _ => TimeSpan.Zero },
            AbortToken
        );

        await using (var cmd = inner.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO Dummy (Id) VALUES (1);";
            await cmd.ExecuteNonQueryAsync(AbortToken);
        }

        await reset.ResetAsync(flaky, AbortToken);

        flaky.TransactionBeginCount.Should().Be(3);

        await using var countCmd = inner.CreateCommand();
        countCmd.CommandText = "SELECT COUNT(*) FROM Dummy;";
        ((long)(await countCmd.ExecuteScalarAsync(AbortToken))!).Should().Be(0);
    }

    [Fact]
    public async Task should_not_retry_standalone_reset_when_transient_fault_closes_connection()
    {
        await using var inner = await _CreateOpenSqliteAsync();
        await using var closing = new ClosingOnDeadlockConnection(inner);

        var reset = await DatabaseReset.CreateAsync(
            closing,
            new DatabaseResetOptions { MaxAttempts = 3, RetryDelay = static _ => TimeSpan.Zero },
            AbortToken
        );

        await using (var cmd = inner.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO Dummy (Id) VALUES (1);";
            await cmd.ExecuteNonQueryAsync(AbortToken);
        }

        var act = async () => await reset.ResetAsync(closing, AbortToken);

        var thrown = await act.Should().ThrowExactlyAsync<FakeDbException>();
        thrown.Which.SqlState.Should().Be("40P01");
        closing.TransactionBeginCount.Should().Be(1);
    }

    [Fact]
    public void should_clamp_very_large_command_timeout_to_int_max_value()
    {
        using var command = new SqliteCommand();

        DatabaseResetSupport.ApplyCommandTimeout(command, TimeSpan.MaxValue);
        command.CommandTimeout.Should().Be(int.MaxValue);

        DatabaseResetSupport.ApplyCommandTimeout(command, TimeSpan.FromSeconds((double)int.MaxValue + 10));
        command.CommandTimeout.Should().Be(int.MaxValue);

        DatabaseResetSupport.ApplyCommandTimeout(command, TimeSpan.FromMilliseconds(1));
        command.CommandTimeout.Should().Be(1);
    }

    private static async Task<SqliteConnection> _CreateOpenSqliteAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "CREATE TABLE Dummy (Id INTEGER PRIMARY KEY);";
        await cmd.ExecuteNonQueryAsync(AbortToken);
        return connection;
    }

    private sealed class FakeDbException(string sqlState) : DbException("fake")
    {
        public override string? SqlState => sqlState;
    }

    private sealed class WrappingDbConnection(DbConnection inner) : DbConnection
    {
        public DbConnection InnerConnection { get; } = inner;

        [AllowNull]
        public override string ConnectionString
        {
            get => InnerConnection.ConnectionString;
            set => InnerConnection.ConnectionString = value ?? string.Empty;
        }

        public override string Database => InnerConnection.Database;
        public override string DataSource => InnerConnection.DataSource;
        public override string ServerVersion => InnerConnection.ServerVersion;
        public override ConnectionState State => InnerConnection.State;

        public override void ChangeDatabase(string databaseName) => InnerConnection.ChangeDatabase(databaseName);

        public override void Close() => InnerConnection.Close();

        public override void Open() => InnerConnection.Open();

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            InnerConnection.BeginTransaction(isolationLevel);

        protected override DbCommand CreateDbCommand() => InnerConnection.CreateCommand();
    }

    private sealed class FlakyFirstTransactionConnection(DbConnection inner, int failuresBeforeSuccess) : DbConnection
    {
        public DbConnection InnerConnection { get; } = inner;
        public int TransactionBeginCount { get; private set; }

        [AllowNull]
        public override string ConnectionString
        {
            get => InnerConnection.ConnectionString;
            set => InnerConnection.ConnectionString = value ?? string.Empty;
        }

        public override string Database => InnerConnection.Database;
        public override string DataSource => InnerConnection.DataSource;
        public override string ServerVersion => InnerConnection.ServerVersion;
        public override ConnectionState State => InnerConnection.State;

        public override void ChangeDatabase(string databaseName) => InnerConnection.ChangeDatabase(databaseName);

        public override void Close() => InnerConnection.Close();

        public override void Open() => InnerConnection.Open();

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
        {
            TransactionBeginCount++;

            if (TransactionBeginCount <= failuresBeforeSuccess)
            {
                throw new FakeDbException("40P01");
            }

            return InnerConnection.BeginTransaction(isolationLevel);
        }

        protected override DbCommand CreateDbCommand() => InnerConnection.CreateCommand();
    }

    private sealed class ClosingOnDeadlockConnection(DbConnection inner) : DbConnection
    {
        public DbConnection InnerConnection { get; } = inner;
        public int TransactionBeginCount { get; private set; }

        [AllowNull]
        public override string ConnectionString
        {
            get => InnerConnection.ConnectionString;
            set => InnerConnection.ConnectionString = value ?? string.Empty;
        }

        public override string Database => InnerConnection.Database;
        public override string DataSource => InnerConnection.DataSource;
        public override string ServerVersion => InnerConnection.ServerVersion;
        public override ConnectionState State => InnerConnection.State;

        public override void ChangeDatabase(string databaseName) => InnerConnection.ChangeDatabase(databaseName);

        public override void Close() => InnerConnection.Close();

        public override void Open() => InnerConnection.Open();

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
        {
            TransactionBeginCount++;

            if (TransactionBeginCount == 1)
            {
                InnerConnection.Close();
                throw new FakeDbException("40P01");
            }

            return InnerConnection.BeginTransaction(isolationLevel);
        }

        protected override DbCommand CreateDbCommand() => InnerConnection.CreateCommand();
    }
}
