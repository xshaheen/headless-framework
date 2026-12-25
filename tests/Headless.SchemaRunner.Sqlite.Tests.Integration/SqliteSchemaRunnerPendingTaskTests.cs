// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Sql.Sqlite;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;

namespace Tests;

/// <summary>
/// The SQLite driver waits for another writer on the thread that sent the statement. The runner must do that waiting on
/// the thread pool: a caller that holds the lock itself, or has other work to do, would otherwise be stuck until the
/// command times out.
/// </summary>
public sealed class SqliteSchemaRunnerPendingTaskTests : TestBase
{
    private const string _Schema = "pending";

    [Theory]
    [InlineData(SchemaRunnerMode.Apply)]
    [InlineData(SchemaRunnerMode.Verify)]
    public async Task should_return_to_the_caller_while_a_writer_holds_the_database(SchemaRunnerMode mode)
    {
        await using var database = SqliteTestDatabase.Create();
        // The bound the runner fails at when it blocks the caller; the writer commits long before it otherwise.
        var runner = _Runner(database.ConnectionString, commandTimeout: TimeSpan.FromSeconds(10));
        await runner.ApplyAsync(AbortToken);

        await using var writer = new SqliteConnection(database.ConnectionString);
        await writer.OpenAsync(AbortToken);
        await _ExecuteAsync(writer, "BEGIN EXCLUSIVE;");

        var run = _StartWithInlineContinuations(() => runner.RunAsync(mode, AbortToken));

        run.IsCompleted.Should().BeFalse("the runner waits for the writer, which commits only after this returns");
        await _ExecuteAsync(writer, "COMMIT;");
        (await run).Should().BeEmpty();
    }

    /// <summary>
    /// Starts <paramref name="start"/> where a posted continuation finishes before the poster goes on. That is the order
    /// a thread-pool thread produces when it opens the connection before the caller looks at the task, which a busy
    /// machine does now and then.
    /// </summary>
    private static T _StartWithInlineContinuations<T>(Func<T> start)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new InlineSynchronizationContext());

        try
        {
            return start();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private static async Task _ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(AbortToken);
    }

    private static SchemaRunner _Runner(string connectionString, TimeSpan commandTimeout)
    {
        var contribution = new SchemaContribution(
            "Pending",
            SqliteSchemaDialect.Instance,
            () => new SqliteConnection(connectionString),
            _Schema,
            [
                new SchemaStep(
                    "1",
                    "Creates the pending table.",
                    $"CREATE TABLE IF NOT EXISTS \"{_Schema}_items\" (id INTEGER NOT NULL PRIMARY KEY);"
                ),
            ]
        );

        return new SchemaRunner([contribution], commandTimeout: commandTimeout);
    }

    private sealed class InlineSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            d(state);
        }
    }
}
