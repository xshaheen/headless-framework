// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Redis;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using Tests.Helpers;

namespace Tests;

/// <summary>
/// An entry a non-.NET producer writes with its own Redis client, carrying only a <c>body</c> field, reaches a consumer
/// whose contract accepts raw payloads.
/// </summary>
[Collection<RedisMessagingFixture>]
public sealed class RedisRawPayloadTests(RedisMessagingFixture fixture) : TestBase
{
    private static readonly TimeSpan _DeliveryTimeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task should_consume_a_headerless_entry_once_and_poison_a_malformed_body()
    {
        // given
        var name = $"raw-{Guid.NewGuid():N}";
        var stream = RedisPhysicalAddress.QueueStream("", name);
        var database = (await fixture.GetAdminConnectionAsync()).GetDatabase();
        await using var provider = await _StartHostAsync(name);
        var consumer = provider.GetRequiredService<RawProbeConsumer>();
        var group = await _WaitForConsumerGroupAsync(database, stream);

        // when: a foreign producer appends an entry with no headers field
        var entryId = (await database.StreamAddAsync(stream, "body", """{"value":"from-python"}""")).ToString();
        var received = await consumer.NextAsync(_DeliveryTimeout, AbortToken);

        // then
        received.Value.Should().Be("from-python");
        received.MessageId.Should().Be($"redis:{stream}:{entryId}");
        await _WaitForEmptyPendingAsync(database, stream, group);

        // when: the group is rewound, so Redis delivers the same entry again
        await database.ExecuteAsync("XGROUP", "SETID", stream, group, "0");
        await Eventually.UntilAsync(
            async _ =>
                string.Equals(
                    (await database.StreamGroupInfoAsync(stream)).Single().LastDeliveredId,
                    entryId,
                    StringComparison.Ordinal
                )
                && (await database.StreamPendingAsync(stream, group)).PendingMessageCount == 0,
            cancellationToken: AbortToken
        );

        // then: the inbox recognizes the message id and a sentinel appended behind it proves no second run happened
        await database.StreamAddAsync(stream, "body", """{"value":"sentinel-after-redelivery"}""");
        (await consumer.NextAsync(_DeliveryTimeout, AbortToken)).Value.Should().Be("sentinel-after-redelivery");
        consumer.Count.Should().Be(2);

        // when: a foreign producer appends an entry whose body is not JSON
        var malformedId = (await database.StreamAddAsync(stream, "body", "not-json")).ToString();

        // then: it is stored as poisoned, settled, and never handled
        var storage = provider.GetRequiredService<IDataStorage>();
        await Eventually.UntilAsync(
            _ => _CountFailedAsync(storage, name),
            count => count == 1,
            cancellationToken: AbortToken
        );
        await _WaitForEmptyPendingAsync(database, stream, group);
        await database.StreamAddAsync(stream, "body", """{"value":"sentinel-after-poison"}""");
        (await consumer.NextAsync(_DeliveryTimeout, AbortToken)).Value.Should().Be("sentinel-after-poison");
        consumer.Count.Should().Be(3);
        (await _CountFailedAsync(storage, name)).Should().Be(1);
        malformedId.Should().NotBe(entryId);
    }

    private async Task<ServiceProvider> _StartHostAsync(string name)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<RawProbeConsumer>();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseRedis(fixture.ConnectionString);
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
            setup.Options.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging
                .Message(SignalTopic.FromRuntimeName<RawProbe>(name), MessageLanes.Queue)
                .OnQueue(queue => queue.RawPayload());
            messaging.AddModule<RawProbeModule>();
        });

        var provider = services.BuildServiceProvider();
        await provider.SetupResourcesAndBootstrapAsync(AbortToken);
        return provider;
    }

    private static Task _WaitForEmptyPendingAsync(IDatabase database, string stream, string group) =>
        Eventually.UntilAsync(
            _ => database.StreamPendingAsync(stream, group),
            p => p.PendingMessageCount == 0,
            cancellationToken: AbortToken
        );

    private static async Task<string> _WaitForConsumerGroupAsync(IDatabase database, string stream)
    {
        var group = await Eventually.UntilAsync(
            async _ =>
                await database.KeyExistsAsync(stream)
                    ? (await database.StreamGroupInfoAsync(stream)).FirstOrDefault().Name
                    : null,
            name => name is not null,
            cancellationToken: AbortToken
        );

        return group!;
    }

    private static async Task<long> _CountFailedAsync(IDataStorage storage, string name)
    {
        var page = await storage
            .GetMonitoringApi()
            .GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Subscribe,
                    Name = name,
                    StatusName = StatusName.Failed,
                    CurrentPage = 0,
                    PageSize = 10,
                },
                AbortToken
            );

        return page.TotalItems;
    }

    public sealed record RawProbe(string Value);

    public sealed record RawDelivery(string Value, string MessageId);

    public sealed class RawProbeConsumer : IConsume<RawProbe>, IDisposable
    {
        private readonly ConcurrentQueue<RawDelivery> _deliveries = new();
        private readonly SemaphoreSlim _arrived = new(0);

        public int Count => _deliveries.Count;

        public void Dispose() => _arrived.Dispose();

        public ValueTask<Result> ConsumeAsync(ConsumeContext<RawProbe> context, CancellationToken cancellationToken)
        {
            _deliveries.Enqueue(new RawDelivery(context.Message.Value, context.MessageId));
            _arrived.Release();
            return ValueTask.FromResult(Result.Success);
        }

        public async Task<RawDelivery> NextAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            (await _arrived.WaitAsync(timeout, cancellationToken)).Should().BeTrue("the raw entry should be consumed");
            return _deliveries.Last();
        }
    }

    public sealed class RawProbeModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog) =>
            catalog.AddQueueConsumer<RawProbeConsumer, RawProbe>(
                "tests.redis.raw-probe",
                TestConsumerDispatch.FromServices<RawProbeConsumer, RawProbe>()
            );
    }
}
