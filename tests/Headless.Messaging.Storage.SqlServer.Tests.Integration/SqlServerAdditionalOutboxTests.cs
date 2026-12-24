// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Dapper;
using Headless.Messaging;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Tests;

[Collection<SqlServerTestFixture>]
public sealed class SqlServerAdditionalOutboxTests(SqlServerTestFixture fixture) : AdditionalOutboxConformanceTests
{
    protected override string NewDatabaseName(string role) => fixture.DerivedDatabaseName(base.NewDatabaseName(role));

    protected override async Task<string> CreateDatabaseAsync(string name)
    {
        await fixture.CreateDatabaseAsync(name, AbortToken);

        // A database recreated under an earlier name must not be refused by a pool still blocking on the login
        // failures of its absence (SqlClient's pool blocking period).
        SqlConnection.ClearAllPools();

        return fixture.ConnectionStringFor(name);
    }

    protected override async Task DropDatabaseAsync(string name)
    {
        // Pooled connections of this process still point at the database; drop them before the server drops it.
        SqlConnection.ClearAllPools();

        // A running relay still polls the database, and forcing it to single-user can deadlock with those
        // sessions. The drop takes deadlock priority, and a rare victim of it retries. A relay whose session the
        // ALTER killed retries at once and can take the one single-user connection before the DROP, which fails the
        // drop as in use and every later ALTER as single-user and occupied; each attempt therefore kills the
        // database's sessions first. A session can end between the SELECT that lists it and its KILL, which fails the
        // batch as not an active process; the next attempt lists the sessions again. Only user sessions are listed:
        // the server runs background tasks of its own in a database it just created, and KILL refuses those with
        // "Only user processes can be killed"; the ROLLBACK IMMEDIATE that follows deals with them.
        const int deadlockVictim = 1205;
        const int databaseInUse = 3702;
        const int singleUserOccupied = 5064;
        const int sessionAlreadyEnded = 6106;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var connection = new SqlConnection(fixture.AdminConnectionString);
                await connection.ExecuteAsync(
                    $"""
                    SET DEADLOCK_PRIORITY HIGH;
                    IF DB_ID(N'{name}') IS NOT NULL
                    BEGIN
                        DECLARE @kill nvarchar(max) = N'';
                        SELECT @kill += N'KILL ' + CONVERT(nvarchar(11), session_id) + N';'
                        FROM sys.dm_exec_sessions
                        WHERE database_id = DB_ID(N'{name}') AND session_id <> @@SPID AND is_user_process = 1;
                        EXEC (@kill);
                        ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                        DROP DATABASE [{name}];
                    END;
                    """
                );

                return;
            }
            catch (SqlException ex)
                when (ex.Errors.Cast<SqlError>()
                        .Any(e =>
                            e.Number is deadlockVictim or databaseInUse or singleUserOccupied or sessionAlreadyEnded
                        )
                    && attempt < 10
                )
            {
                // real-wait: back-off before retrying a drop that SQL Server refused while the database's sessions end
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt));
            }
        }
    }

    protected override void UseDatabase(DbContextOptionsBuilder options, string connectionString) =>
        options.UseSqlServer(connectionString);

    // SqlClient treats a missing database as transient: it holds the connection attempt open for its retry interval,
    // ten seconds by default, and logs in once more. The deploy step and the relay of the host that starts while the
    // database is down come back to it by themselves, so the first refusal is the answer that test waits for.
    protected override string ForDatabaseTakenAway(string connectionString) =>
        new SqlConnectionStringBuilder(connectionString) { ConnectRetryCount = 0 }.ConnectionString;

    protected override void UsePrimaryStorage<TContext>(MessagingSetupBuilder setup) =>
        setup.UseSqlServerEntityFramework<TContext>();

    protected override MessagingSetupBuilder UseOutboxStorage<TContext>(OutboxStorageBuilder outbox) =>
        outbox.UseSqlServerEntityFramework<TContext>();

    protected override MessagingSetupBuilder UseOutboxStorage(OutboxStorageBuilder outbox, string connectionString) =>
        outbox.UseSqlServer(connectionString);

    protected override async Task<IReadOnlyList<PublishedRow>> ReadPublishedAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        var rows = await connection.QueryAsync<(string? Content, string StatusName)>(
            "SELECT [Content], [StatusName] FROM [headless].[MessagingPublished];"
        );

        return rows.Select(row => new PublishedRow(row.Content, row.StatusName)).ToList();
    }

    protected override async Task<bool> HasReceivedTableAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);

        return await connection.ExecuteScalarAsync<bool>(
            "SELECT CAST(CASE WHEN OBJECT_ID(N'headless.MessagingReceived', N'U') IS NULL THEN 0 ELSE 1 END AS bit);"
        );
    }

    protected override async Task ExecuteScriptAsync(string connectionString, string script)
    {
        // GO is a client-side separator that SQL Server itself rejects, so each batch between them is its own command.
        await using var connection = new SqlConnection(connectionString);
        var batch = new StringBuilder();

        foreach (var line in script.Split('\n'))
        {
            if (!string.Equals(line.Trim(), "GO", StringComparison.Ordinal))
            {
                batch.AppendLine(line);
                continue;
            }

            if (!string.IsNullOrWhiteSpace(batch.ToString()))
            {
                await connection.ExecuteAsync(batch.ToString());
            }

            batch.Clear();
        }

        if (!string.IsNullOrWhiteSpace(batch.ToString()))
        {
            await connection.ExecuteAsync(batch.ToString());
        }
    }
}
