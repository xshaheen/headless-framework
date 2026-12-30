// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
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
}
