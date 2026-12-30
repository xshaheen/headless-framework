// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.Sql.Sqlite;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Tests.Sql;

public sealed class JobsSqlRunnerTests : TestBase
{
    private const string _Operation = "jobs.test";

    [Fact]
    public async Task should_retry_a_transient_fault_raised_while_the_connection_opens()
    {
        var connection = Substitute.For<DbConnection>();
        connection
            .OpenAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new TransientOpenException()), Task.CompletedTask);
        var runner = _Runner(PostgreSqlDialect.Instance, () => connection);
        var bodies = 0;

        var result = await runner.StatementAsync(_Operation, (_, _) => Task.FromResult(++bodies), AbortToken);

        result.Should().Be(1);
        await connection.Received(2).OpenAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_not_repeat_a_statement_that_may_have_committed()
    {
        var runner = _Runner(PostgreSqlDialect.Instance, static () => Substitute.For<DbConnection>());
        var attempts = 0;

        var act = () =>
            runner.StatementAsync<int>(
                _Operation,
                (_, _) =>
                {
                    attempts++;
                    throw new TransientOpenException();
                },
                AbortToken
            );

        await act.Should().ThrowExactlyAsync<TransientOpenException>();
        attempts.Should().Be(1);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(60, 3)]
    public async Task should_retry_a_rolled_back_statement_only_while_the_budget_lasts(int seconds, int expected)
    {
        var runner = _Runner(PostgreSqlDialect.Instance, static () => Substitute.For<DbConnection>());
        var faults = new List<PostgresException>();

        var act = () =>
            runner.StatementWithinAsync<int>(
                _Operation,
                TimeSpan.FromSeconds(seconds),
                (_, _) =>
                {
                    faults.Add(_Deadlock());
                    throw faults[^1];
                },
                AbortToken
            );

        var thrown = await act.Should().ThrowExactlyAsync<PostgresException>();
        faults.Should().HaveCount(expected);
        thrown.Which.Should().BeSameAs(faults[^1]);
    }

    [Fact]
    public async Task should_surface_the_last_rollback_when_the_budget_expires_during_a_retry()
    {
        var runner = _Runner(PostgreSqlDialect.Instance, static () => Substitute.For<DbConnection>());
        var deadlock = _Deadlock();
        var attempts = 0;

        var act = () =>
            runner.StatementWithinAsync<int>(
                _Operation,
                TimeSpan.FromMilliseconds(500),
                async (_, ct) =>
                {
                    if (++attempts == 1)
                    {
                        throw deadlock;
                    }

                    // real-wait: the budget is a real-time deadline, and only its token ends this attempt
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);

                    return attempts;
                },
                AbortToken
            );

        var thrown = await act.Should().ThrowExactlyAsync<PostgresException>();
        thrown.Which.Should().BeSameAs(deadlock);
        attempts.Should().BeLessThanOrEqualTo(2);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(60, 3)]
    public async Task should_hold_sqlite_retries_to_the_budget(int seconds, int expected)
    {
        var runner = _Runner(SqliteDialect.Instance, static () => new SqliteConnection("Data Source=:memory:"));
        var attempts = 0;

        var act = () =>
            runner.StatementWithinAsync<int>(
                _Operation,
                TimeSpan.FromSeconds(seconds),
                (_, _) =>
                {
                    attempts++;
                    throw new SqliteException("database is locked", 5);
                },
                AbortToken
            );

        await act.Should().ThrowExactlyAsync<SqliteException>();
        attempts.Should().Be(expected);
    }

    [Fact]
    public async Task should_not_swallow_a_non_cancellation_fault_after_the_budget_expires()
    {
        var runner = _Runner(PostgreSqlDialect.Instance, static () => Substitute.For<DbConnection>());
        var deadlock = _Deadlock();
        var permanent = new FormatException("unexpected payload");
        var attempts = 0;

        var act = () =>
            runner.StatementWithinAsync<int>(
                _Operation,
                TimeSpan.FromMilliseconds(500),
                async (_, ct) =>
                {
                    if (++attempts == 1)
                    {
                        throw deadlock;
                    }

                    try
                    {
                        // real-wait: the budget is a real-time deadline, and only its token ends this wait
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        throw permanent;
                    }

                    return attempts;
                },
                AbortToken
            );

        var thrown = await act.Should().ThrowExactlyAsync<FormatException>();
        thrown.Which.Should().BeSameAs(permanent);
        attempts.Should().Be(2);
    }

    [Fact]
    public async Task should_not_swallow_a_sqlite_commit_fault_after_the_budget_expires()
    {
        var commitFault = new SqliteException("disk I/O error", 10);
        var runner = _Runner(SqliteDialect.Instance, () => new FailingCommitConnection(commitFault));
        var busy = new SqliteException("database is locked", 5);
        var attempts = 0;

        var act = () =>
            runner.StatementWithinAsync<int>(
                _Operation,
                TimeSpan.FromMilliseconds(500),
                async (_, ct) =>
                {
                    if (++attempts == 1)
                    {
                        throw busy;
                    }

                    try
                    {
                        // real-wait: let the budget expire before returning so CommitAsync runs after budget expiry
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        // Return normally so the runner enters CommitAsync with CommitStarted = true.
                    }

                    return attempts;
                },
                AbortToken
            );

        var thrown = await act.Should().ThrowExactlyAsync<SqliteException>();
        thrown.Which.Should().BeSameAs(commitFault);
        attempts.Should().Be(2);
    }

    [Fact]
    public async Task should_propagate_caller_cancellation_without_retrying()
    {
        var runner = _Runner(PostgreSqlDialect.Instance, static () => Substitute.For<DbConnection>());
        using var cts = new CancellationTokenSource();
        var attempts = 0;

        var act = () =>
            runner.StatementAsync<int>(
                _Operation,
                async (_, ct) =>
                {
                    attempts++;
                    await cts.CancelAsync();
                    ct.ThrowIfCancellationRequested();

                    return 1;
                },
                cts.Token
            );

        await act.Should().ThrowAsync<OperationCanceledException>();
        attempts.Should().Be(1);
    }

    private static JobsSqlRunner _Runner(ISqlDialect dialect, Func<DbConnection> createConnection)
    {
        var provider = new RelationalJobsProvider(
            dialect,
            "UseTest",
            "Headless.Jobs.Test",
            "jobs-storage-test",
            static (_, _, _) => throw new NotSupportedException(),
            static _ => { },
            static (_, _) => throw new NotSupportedException()
        );

        return new JobsSqlRunner(RelationalJobsStorage.Create(provider, createConnection, 30, "jobs"));
    }

    private static PostgresException _Deadlock() => new("deadlock detected", "ERROR", "ERROR", "40P01");

    private sealed class TransientOpenException() : DbException("the server is not reachable")
    {
        public override bool IsTransient => true;
    }

    private sealed class FailingCommitConnection(Exception commitFault) : DbConnection
    {
        private ConnectionState _state = ConnectionState.Closed;

        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => string.Empty;
        public override string DataSource => string.Empty;
        public override string ServerVersion => string.Empty;
        public override ConnectionState State => _state;

        public override void ChangeDatabase(string databaseName) { }

        public override void Close() => _state = ConnectionState.Closed;

        public override void Open() => _state = ConnectionState.Open;

        public override Task OpenAsync(CancellationToken cancellationToken)
        {
            _state = ConnectionState.Open;
            return Task.CompletedTask;
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            new FailingCommitTransaction(this, isolationLevel, commitFault);

        protected override ValueTask<DbTransaction> BeginDbTransactionAsync(
            IsolationLevel isolationLevel,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult<DbTransaction>(new FailingCommitTransaction(this, isolationLevel, commitFault));

        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    }

    private sealed class FailingCommitTransaction(
        DbConnection connection,
        IsolationLevel isolationLevel,
        Exception commitFault
    ) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => isolationLevel;
        protected override DbConnection DbConnection => connection;

        public override void Commit() => throw commitFault;

        public override Task CommitAsync(CancellationToken cancellationToken = default) =>
            Task.FromException(commitFault);

        public override void Rollback() { }

        public override Task RollbackAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
