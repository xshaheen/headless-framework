// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Processor;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Tests.Helpers;

namespace Tests.Internal;

public sealed class MessagingKeysTests : TestBase
{
    [Theory]
    [InlineData(MessageLane.Bus, "billing.invoices", "messaging.sequential-intake-bus-v1-billing.invoices")]
    [InlineData(MessageLane.Queue, "orders.placed", "messaging.sequential-intake-queue-v1-orders.placed")]
    public void should_keep_the_sequential_intake_name_of_the_earlier_releases(
        MessageLane lane,
        string subscription,
        string expected
    )
    {
        MessagingKeys.SequentialIntakeResource(lane, subscription).Should().Be(expected);
    }

    [Fact]
    public async Task should_not_share_a_retry_lock_between_two_hosts_that_store_messages_in_memory()
    {
        await using var first = _InMemoryHost();
        await using var second = _InMemoryHost();

        _RetryLocks(first).Should().OnlyHaveUniqueItems().And.NotIntersectWith(_RetryLocks(second));
    }

    [Fact]
    public void should_keep_one_storage_key_for_one_database_and_schema()
    {
        var key = MessagingKeys.StorageKey(AdditionalOutboxDoubles.CreateRelationalStorage("billing"));
        var sameHost = AdditionalOutboxDoubles.CreateRelationalStorage("billing", dataSource: "DB-HOST:5432");
        var otherDatabase = AdditionalOutboxDoubles.CreateRelationalStorage("shipping");
        var otherSchema = AdditionalOutboxDoubles.CreateRelationalStorage("billing", schema: "shipping");

        MessagingKeys.StorageKey(sameHost).Should().Be(key).And.HaveLength(16);
        MessagingKeys.StorageKey(otherDatabase).Should().NotBe(key);
        MessagingKeys.StorageKey(otherSchema).Should().NotBe(key);
    }

    [Theory]
    [InlineData("", "billing")]
    [InlineData("db-host:5432", "")]
    public void should_give_a_storage_that_names_no_host_or_database_a_key_of_its_own(
        string dataSource,
        string database
    )
    {
        var storage = AdditionalOutboxDoubles.CreateRelationalStorage(database, dataSource);

        MessagingKeys.StorageKey(storage).Should().NotBe(MessagingKeys.StorageKey(storage));
    }

    private static ServiceProvider _InMemoryHost()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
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
