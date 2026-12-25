// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Processor;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

/// <summary>
/// The locks a retry pickup takes, as a host registered through the public API names them. Two services that share a
/// lock store never wait for each other unless they poll the same tables.
/// </summary>
public sealed class PostgreSqlRetryLockNameTests : TestBase
{
    private const string _ConnectionString = "Host=db;Database=app;Username=a";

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
        await using var other = _Host("Host=db;Database=other;Username=a", "billing");

        _RetryLocks(app).Should().NotIntersectWith(_RetryLocks(other));
    }

    [Fact]
    public async Task should_use_the_same_retry_locks_when_replicas_differ_only_in_other_connection_settings()
    {
        await using var first = _Host(_ConnectionString, "billing");
        await using var second = _Host(
            "Host=DB;Port=5432;Database=app;Username=b;Pooling=false;Application Name=worker",
            "billing"
        );

        _RetryLocks(second).Should().Equal(_RetryLocks(first));
    }

    [Fact]
    public async Task should_use_the_same_retry_locks_whatever_order_a_replica_lists_the_hosts_in()
    {
        await using var first = _Host("Host=pg1,pg2;Database=app", "billing");
        await using var second = _Host("Host=pg2:5432,pg1;Database=app;Target Session Attributes=primary", "billing");
        await using var otherCluster = _Host("Host=pg3,pg4;Database=app", "billing");

        _RetryLocks(second).Should().Equal(_RetryLocks(first));
        _RetryLocks(otherCluster).Should().NotIntersectWith(_RetryLocks(first));
    }

    [Fact]
    public async Task should_use_the_same_retry_locks_when_a_replica_passes_a_data_source()
    {
        await using var dataSource = new NpgsqlDataSourceBuilder(
            "Host=pg1,pg2;Database=app;Username=a;Password=p;Target Session Attributes=primary"
        ).BuildMultiHost();
        await using var first = _Host("Host=pg1,pg2;Database=app", "billing");
        await using var second = _Host(
            setup => setup.UsePostgreSql(options => options.DataSource = dataSource),
            "billing"
        );

        _RetryLocks(second).Should().Equal(_RetryLocks(first));
    }

    [Fact]
    public async Task should_name_an_additional_outbox_after_its_own_database()
    {
        const string outbox = "Host=db;Database=orders;Username=a";
        await using var owner = _Host(outbox, "billing");
        await using var relay = _Host(_ConnectionString, "billing", outbox);
        await using var otherRelay = _Host("Host=db;Database=other;Username=a", "billing", outbox);

        var relayLock = _OutboxLock(relay);

        relayLock.Should().Be(_OutboxLock(otherRelay), "both relays poll the same tables");
        _RetryLocks(owner).Should().NotContain(relayLock, "a relay must not hold back the service that owns them");
    }

    private static string _OutboxLock(IServiceProvider host) =>
        host.GetRequiredService<MessageNeedToRetryProcessor>()
            .GetLockResourceForTest(MessageType.Publish, MessageLane.Bus, outbox: 1);

    private static ServiceProvider _Host(string connectionString, string schema, string outbox) =>
        _Host(
            setup =>
            {
                setup.UsePostgreSql(connectionString);
                setup.AddOutbox("orders").UsePostgreSql(outbox);
            },
            schema
        );

    private static ServiceProvider _Host(string connectionString, string schema) =>
        _Host(setup => setup.UsePostgreSql(connectionString), schema);

    private static ServiceProvider _Host(Action<MessagingSetupBuilder> useStorage, string schema)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.ConfigureStorage(storage => storage.Schema = schema);
            useStorage(setup);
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
