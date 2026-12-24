// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Headless.Messaging;
using Npgsql;

namespace Tests;

[Collection<PostgreSqlInboxCollection>]
public sealed class PostgreSqlInboxStorageConformanceTests(PostgreSqlTestFixture fixture) : InboxStorageConformanceTests
{
    protected override void ConfigureStorage(MessagingSetupBuilder setup)
    {
        setup.Options.MinimumInboxGuarantee = InboxGuarantee.Durable;
        setup.ConfigureStorage(storage => storage.Schema = $"inbox_conformance_{Guid.NewGuid():N}");
        setup.UsePostgreSql(fixture.ConnectionString);
    }

    protected override async Task<DateTimeOffset> GetStoreUtcNowAsync(IServiceProvider provider)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        var now = await connection.ExecuteScalarAsync<DateTime>("SELECT clock_timestamp()");

        return new DateTimeOffset(now, TimeSpan.Zero);
    }
}
