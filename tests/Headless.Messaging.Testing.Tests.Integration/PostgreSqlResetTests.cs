// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Text.Json;
using Headless.Messaging;
using Npgsql;

namespace Tests;

[Collection<PostgreSqlHarnessFixture>]
public sealed class PostgreSqlResetTests(PostgreSqlHarnessFixture fixture) : RelationalResetTestsBase
{
    protected override async Task<string> CreateDatabaseAsync(string suffix)
    {
        var database = fixture.DerivedDatabaseName(suffix);
        await fixture.CreateDatabaseAsync(database, AbortToken);

        return fixture.ConnectionStringFor(database);
    }

    protected override void UseStorage(MessagingSetupBuilder setup, string connectionString) =>
        setup.UsePostgreSql(connectionString);

    protected override DbConnection CreateConnection(string connectionString) => new NpgsqlConnection(connectionString);

    // The PostgreSQL storage names its columns in snake case: "StatusName" is status_name.
    protected override string ColumnName(string pascalName) =>
        $"\"{JsonNamingPolicy.SnakeCaseLower.ConvertName(pascalName)}\"";
}
