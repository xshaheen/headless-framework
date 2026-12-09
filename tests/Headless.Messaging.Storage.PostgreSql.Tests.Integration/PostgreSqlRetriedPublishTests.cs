// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Tests;

[Collection<PostgreSqlTestFixture>]
public sealed class PostgreSqlRetriedPublishTests(PostgreSqlTestFixture fixture) : RetriedPublishConformanceTests
{
    private readonly string _schema = $"retried_publish_{Guid.NewGuid():N}";

    protected override string DatabaseHost => fixture.Container.Hostname;

    protected override int DatabaseHostPort => fixture.Container.GetMappedPublicPort(PostgreSqlBuilder.PostgreSqlPort);

    protected override void ConfigureStorageThrough(MessagingSetupBuilder setup, string host, int port)
    {
        setup.ConfigureStorage(storage => storage.Schema = _schema);
        setup.UsePostgreSql(
            new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
            {
                Host = host,
                Port = port,
                Timeout = 5,
            }.ConnectionString
        );
    }
}
