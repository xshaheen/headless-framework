// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Processor;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// The locks a retry pickup takes, as a host registered through the public API names them. Two services that share a
/// lock store never wait for each other unless they poll the same tables.
/// </summary>
public sealed class SqlServerRetryLockNameTests : TestBase
{
    private const string _ConnectionString = "Server=db;Database=app;User ID=a;Password=p;TrustServerCertificate=True";

    [Fact]
    public async Task should_use_different_retry_locks_when_two_services_on_one_database_have_their_own_schemas()
    {
        await using var billing = _Host(_ConnectionString, "billing");
        await using var shipping = _Host(_ConnectionString, "shipping");

        _RetryLocks(billing).Should().OnlyHaveUniqueItems().And.NotIntersectWith(_RetryLocks(shipping));
    }

    [Fact]
    public async Task should_use_different_retry_locks_when_the_same_schema_is_in_two_databases()
    {
        await using var app = _Host(_ConnectionString, "billing");
        await using var other = _Host(
            "Server=db;Database=other;User ID=a;Password=p;TrustServerCertificate=True",
            "billing"
        );

        _RetryLocks(app).Should().NotIntersectWith(_RetryLocks(other));
    }

    [Fact]
    public async Task should_use_the_same_retry_locks_when_replicas_differ_only_in_other_connection_settings()
    {
        await using var first = _Host(_ConnectionString, "billing");
        await using var second = _Host(
            "Data Source=DB;Initial Catalog=app;Integrated Security=true;Application Name=worker;Pooling=false",
            "billing"
        );

        _RetryLocks(second).Should().Equal(_RetryLocks(first));
    }

    private static ServiceProvider _Host(string connectionString, string schema)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.ConfigureStorage(storage => storage.Schema = schema);
            setup.UseSqlServer(connectionString);
        });

        return services.BuildServiceProvider();
    }

    private static IReadOnlyList<string> _RetryLocks(IServiceProvider host)
    {
        var processor = host.GetRequiredService<MessageNeedToRetryProcessor>();

        return
        [
            processor.GetLockResourceForTest(MessageType.Publish, MessageLane.Bus),
            processor.GetLockResourceForTest(MessageType.Publish, MessageLane.Queue),
            processor.GetLockResourceForTest(MessageType.Subscribe, MessageLane.Bus),
            processor.GetLockResourceForTest(MessageType.Subscribe, MessageLane.Queue),
        ];
    }
}
