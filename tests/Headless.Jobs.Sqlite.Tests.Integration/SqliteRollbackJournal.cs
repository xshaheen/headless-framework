// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing;
using Microsoft.Data.Sqlite;

namespace Tests;

/// <summary>Reads that hold up the commits of a SQLite file in rollback-journal mode.</summary>
internal static class SqliteRollbackJournal
{
    private const int _Busy = 5;

    /// <summary>Opens a connection that keeps a read of the file open until it is disposed.</summary>
    public static async Task<SqliteConnection> StartReadAsync(
        string connectionString,
        CancellationToken cancellationToken
    )
    {
        var connection = new SqliteConnection(_Unpooled(connectionString));
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        // In WAL mode a read never holds up a commit.
        command.CommandText = "PRAGMA journal_mode;";
        (await command.ExecuteScalarAsync(cancellationToken)).Should().Be("delete");
        command.CommandText = "BEGIN DEFERRED; SELECT COUNT(*) FROM sqlite_master;";
        await command.ExecuteScalarAsync(cancellationToken);

        return connection;
    }

    /// <summary>
    /// Waits until <paramref name="writing" /> either finished or waits for the open reads before it can commit. A writer
    /// in that state refuses every new reader.
    /// </summary>
    public static Task WaitUntilTheWriteWaitsToCommitAsync(
        string connectionString,
        Task writing,
        CancellationToken cancellationToken
    ) =>
        Eventually.UntilAsync(
            async token =>
            {
                if (writing.IsCompleted)
                {
                    return true;
                }

                await using var probe = new SqliteConnection(_Unpooled(connectionString));
                await probe.OpenAsync(token);
                await using var command = probe.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM sqlite_master;";

                try
                {
                    await command.ExecuteScalarAsync(token);

                    return false;
                }
                catch (SqliteException exception) when (exception.SqliteErrorCode == _Busy)
                {
                    return true;
                }
            },
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(20),
            cancellationToken: cancellationToken,
            conditionExpression: "the write to wait for the open read"
        );

    // A pooled connection would keep its read open past its disposal. The probe gives up after one second of being
    // refused, which is how it observes the refusal.
    private static string _Unpooled(string connectionString) =>
        new SqliteConnectionStringBuilder(connectionString) { Pooling = false, DefaultTimeout = 1 }.ConnectionString;
}
