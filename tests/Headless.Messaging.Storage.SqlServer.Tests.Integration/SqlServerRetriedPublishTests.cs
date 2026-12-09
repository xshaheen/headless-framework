// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Microsoft.Data.SqlClient;

namespace Tests;

[Collection<SqlServerServerWideStateCollection>]
public sealed class SqlServerRetriedPublishTests(SqlServerTestFixture fixture) : RetriedPublishConformanceTests
{
    private readonly string _schema = $"retried_publish_{Guid.NewGuid():N}";

    protected override string DatabaseHost => fixture.Container.Hostname;

    protected override int DatabaseHostPort => fixture.HostPort;

    protected override void ConfigureStorageThrough(MessagingSetupBuilder setup, string host, int port)
    {
        setup.ConfigureStorage(storage => storage.Schema = _schema);
        setup.UseSqlServer(
            new SqlConnectionStringBuilder(fixture.ConnectionString)
            {
                DataSource = $"{host},{port}",
                ConnectTimeout = 5,
                // After a failed open, the default pool replays the cached error for seconds, so the read that
                // follows the route coming back would fail without reaching the server.
                PoolBlockingPeriod = PoolBlockingPeriod.NeverBlock,
            }.ConnectionString
        );
    }
}
