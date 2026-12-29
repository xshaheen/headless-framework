// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Hosting.Schema;
using Headless.Sql.Sqlite;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;

namespace Tests;

/// <summary>
/// Another connection that holds a SQLite write transaction makes the driver wait inside the lock statement, so the
/// runner's lock wait has to bound that statement as well as its polls.
/// </summary>
public sealed class SqliteSchemaRunnerLockTimeoutTests : TestBase
{
    private const string _Schema = "contended";

    [Fact]
    public async Task should_fail_at_the_lock_timeout_while_another_connection_holds_a_write_transaction()
    {
        // given
        await using var database = SqliteTestDatabase.Create();
        var commandTimeout = TimeSpan.FromSeconds(8);
        var runner = _Runner(database.ConnectionString, TimeSpan.FromSeconds(1), commandTimeout);
        await using var writer = await _BeginImmediateAsync(database.ConnectionString);
        // wall-clock: the bound under test is the driver's own command timeout, which no fake clock drives.
        var started = TimeProvider.System.GetTimestamp();

        // when
        var act = () => runner.ApplyAsync(AbortToken);

        // then
        var thrown = (await act.Should().ThrowAsync<SchemaRunnerException>()).Which;
        thrown.Message.Should().Contain("timed out").And.Contain("write transaction");
        thrown.InnerException.Should().BeOfType<SqliteException>().Which.SqliteErrorCode.Should().Be(5);
        TimeProvider.System.GetElapsedTime(started).Should().BeLessThan(commandTimeout);
    }

    [Fact]
    public async Task should_poll_past_the_busy_error_and_apply_once_the_write_transaction_commits()
    {
        // given
        await using var database = SqliteTestDatabase.Create();
        var dialect = new BusySignalingDialect();
        // The one-second command timeout makes the driver give up while the writer still holds the database.
        var runner = _Runner(database.ConnectionString, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1), dialect);
        await using var writer = await _BeginImmediateAsync(database.ConnectionString);

        // when
        var run = runner.ApplyAsync(AbortToken);
        await dialect.Busy.Bounded();
        await _ExecuteAsync(writer, "COMMIT;");

        // then
        (await run).AppliedSteps.Should().ContainSingle();
    }

    private static async Task<SqliteConnection> _BeginImmediateAsync(string connectionString)
    {
        var writer = new SqliteConnection(connectionString);
        await writer.OpenAsync(AbortToken);
        await _ExecuteAsync(writer, "BEGIN IMMEDIATE;");

        return writer;
    }

    private static async Task _ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(AbortToken);
    }

    private static SchemaRunner _Runner(
        string connectionString,
        TimeSpan lockTimeout,
        TimeSpan commandTimeout,
        ISchemaDialect? dialect = null
    )
    {
        var contribution = new SchemaContribution(
            "Contended",
            dialect ?? SqliteSchemaDialect.Instance,
            () => new SqliteConnection(connectionString),
            _Schema,
            [
                new SchemaStep(
                    "1",
                    "Creates the contended table.",
                    $"CREATE TABLE IF NOT EXISTS \"{_Schema}_items\" (id INTEGER NOT NULL PRIMARY KEY);"
                ),
            ]
        );

        return new SchemaRunner([contribution], lockTimeout: lockTimeout, commandTimeout: commandTimeout);
    }

    /// <summary>The SQLite dialect, reporting the first busy error the runner classifies.</summary>
    private sealed class BusySignalingDialect : ISchemaDialect
    {
        private readonly SqliteSchemaDialect _inner = SqliteSchemaDialect.Instance;
        private readonly TaskCompletionSource _busy = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Busy => _busy.Task;

        public string Name => _inner.Name;

        public string? ScriptBatchSeparator => _inner.ScriptBatchSeparator;

        public string TryAcquireLockSql => _inner.TryAcquireLockSql;

        public string ReleaseLockSql => _inner.ReleaseLockSql;

        public string DatabaseIdentity(DbConnection connection) => _inner.DatabaseIdentity(connection);

        public DbParameter CreateStringParameter(string name, string value) =>
            _inner.CreateStringParameter(name, value);

        public string HistoryTableSql(string schema) => _inner.HistoryTableSql(schema);

        public string HistoryTableName(string schema) => _inner.HistoryTableName(schema);

        public string ReadHistorySql(string schema) => _inner.ReadHistorySql(schema);

        public string HistoryTableExistsSql(string schema) => _inner.HistoryTableExistsSql(schema);

        public string InsertHistorySql(string schema) => _inner.InsertHistorySql(schema);

        public bool IsAlreadyCreatedRace(Exception exception) => _inner.IsAlreadyCreatedRace(exception);

        public bool IsObjectNotFound(Exception exception) => _inner.IsObjectNotFound(exception);

        public bool IsLockBusy(Exception exception)
        {
            var busy = _inner.IsLockBusy(exception);

            if (busy)
            {
                _busy.TrySetResult();
            }

            return busy;
        }

        public string DeleteRowsSql(string schema, string table) => _inner.DeleteRowsSql(schema, table);

        public string DropObjectSql(string schema, SchemaObject schemaObject) =>
            _inner.DropObjectSql(schema, schemaObject);

        public string DeleteFeatureHistorySql(string schema) => _inner.DeleteFeatureHistorySql(schema);
    }
}
