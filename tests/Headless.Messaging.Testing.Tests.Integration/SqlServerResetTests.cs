// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Messaging;
using Microsoft.Data.SqlClient;

namespace Tests;

[Collection<SqlServerHarnessFixture>]
public sealed class SqlServerResetTests(SqlServerHarnessFixture fixture) : RelationalResetTestsBase
{
    protected override async Task<string> CreateDatabaseAsync(string suffix)
    {
        var database = fixture.DerivedDatabaseName(suffix);
        await fixture.CreateDatabaseAsync(database, AbortToken);

        return fixture.ConnectionStringFor(database);
    }

    protected override void UseStorage(MessagingSetupBuilder setup, string connectionString) =>
        setup.UseSqlServer(connectionString);

    protected override DbConnection CreateConnection(string connectionString) => new SqlConnection(connectionString);

    protected override string ColumnName(string pascalName) => $"[{pascalName}]";
}
