// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sql.Sqlite;
using Microsoft.Data.Sqlite;

namespace Tests;

/// <summary>
/// A SQLite database in its own temporary directory, deleted on dispose. A file rather than <c>:memory:</c>, so every
/// connection a test opens reaches the same database, as separate processes would.
/// </summary>
public sealed class SqliteTestDatabase : IAsyncDisposable
{
    private readonly string _directory;

    private SqliteTestDatabase(string directory, string connectionString)
    {
        _directory = directory;
        ConnectionString = connectionString;
    }

    /// <summary>The connection string; its data source is the file's resolved path.</summary>
    public string ConnectionString { get; }

    /// <summary>Creates the database file in a new temporary directory.</summary>
    public static SqliteTestDatabase Create()
    {
        var directory = Path.Combine(Path.GetTempPath(), "headless-sqlite-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var requested = new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "test.db") };

        // SQLite reports the path with symbolic links resolved (/var is /private/var on macOS); the unit-of-work
        // database check compares data sources, so every connection string the test builds names that same path.
        string resolved;

        using (var connection = new SqliteConnection(requested.ConnectionString))
        {
            connection.Open();
            resolved = connection.DataSource;
            connection.Close();
            SqliteConnection.ClearPool(connection);
        }

        return new SqliteTestDatabase(
            directory,
            new SqliteConnectionStringBuilder { DataSource = resolved }.ToString()
        );
    }

    /// <summary>
    /// Drops every table prefixed with <paramref name="schema" /> (leaving the runner's lock table intact) and clears
    /// the connection pool. Clearing the pool evicts handles whose cached SQLite schema lacks tables that the next
    /// test recreates: otherwise a concurrent writer holding the commit lock makes <c>sqlite3_prepare_v2</c> fail
    /// immediately with <c>SQLite Error 1: 'no such table'</c> instead of waiting for <c>busy_timeout</c>.
    /// </summary>
    public async Task DropSchemaAsync(string schema, CancellationToken cancellationToken)
    {
        var unpooled = new SqliteConnectionStringBuilder(ConnectionString) { Pooling = false }.ToString();

        await using (var connection = new SqliteConnection(unpooled))
        {
            await connection.OpenAsync(cancellationToken);

            var prefix = schema + "_";
            var tables = new List<string>();

            await using (var select = connection.CreateCommand())
            {
                select.CommandText =
                    "SELECT name FROM sqlite_schema WHERE type = 'table' AND substr(name, 1, length(@prefix)) = @prefix AND name <> @lockTable";
                select.Parameters.AddWithValue("prefix", prefix);
                select.Parameters.AddWithValue("lockTable", SqliteSchemaDialect.LockTableName);

                await using var reader = await select.ExecuteReaderAsync(cancellationToken);

                while (await reader.ReadAsync(cancellationToken))
                {
                    tables.Add(reader.GetString(0));
                }
            }

            // Dropping a table drops its indexes and triggers with it.
            foreach (var table in tables)
            {
                await using var drop = connection.CreateCommand();
#pragma warning disable CA2100 // Test cleanup SQL over quoted sqlite_schema table names.
                drop.CommandText = $"DROP TABLE IF EXISTS {SqliteDialect.Instance.Quote(table)};";
#pragma warning restore CA2100
                await drop.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        await using var pool = new SqliteConnection(ConnectionString);
        SqliteConnection.ClearPool(pool);
    }

    public async ValueTask DisposeAsync()
    {
        await using (var connection = new SqliteConnection(ConnectionString))
        {
            SqliteConnection.ClearPool(connection);
        }

        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A connection a failed test leaked still holds the file; the directory is in the temp area regardless.
        }
    }
}
