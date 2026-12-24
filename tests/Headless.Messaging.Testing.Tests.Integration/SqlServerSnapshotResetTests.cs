// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Messaging;
using Microsoft.Data.SqlClient;

namespace Tests;

/// <summary>
/// The reset tests on a SQL Server database with <c>READ_COMMITTED_SNAPSHOT</c> on, where a plain read returns a row an
/// open transaction holds as last committed instead of waiting for it.
/// </summary>
[Collection<SqlServerHarnessFixture>]
public sealed class SqlServerSnapshotResetTests(SqlServerHarnessFixture fixture) : RelationalResetTestsBase
{
    protected override async Task<string> CreateDatabaseAsync(string suffix)
    {
        var database = fixture.DerivedDatabaseName("rcsi_" + suffix);
        await fixture.CreateDatabaseAsync(database, AbortToken);

        await using var connection = new SqlConnection(fixture.AdminConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
        // The database is new and has no other session, so the switch needs no ROLLBACK IMMEDIATE.
        command.CommandText = $"ALTER DATABASE [{database}] SET READ_COMMITTED_SNAPSHOT ON;";
        await command.ExecuteNonQueryAsync(AbortToken);

        return fixture.ConnectionStringFor(database);
    }

    protected override void UseStorage(MessagingSetupBuilder setup, string connectionString) =>
        setup.UseSqlServer(connectionString);

    protected override DbConnection CreateConnection(string connectionString) => new SqlConnection(connectionString);

    protected override string ColumnName(string pascalName) => $"[{pascalName}]";
}
