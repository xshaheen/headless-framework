// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.Messaging;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using MessagingHeaders = Headless.Messaging.Headers;

namespace Tests;

/// <summary>
/// Two hosts on one machine that compete in one consumer group read it under the consumer names their host identities
/// give them, so a host that starts never takes over an entry the other host is still handling.
/// </summary>
[Collection<RedisMessagingFixture>]
public sealed class RedisConsumerNameIsolationTests(RedisMessagingFixture fixture) : TestBase
{
    private static readonly TimeSpan _Receive = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _Quiet = TimeSpan.FromSeconds(2);

    [Fact]
    public async Task should_not_hand_an_in_flight_entry_to_a_host_that_starts_with_another_host_name()
    {
        // given - the first host holds an entry it has not acknowledged yet
        var name = $"cn{Guid.NewGuid():N}"[..16] + ".created";
        await using var first = await _HostAsync("worker-a", name);
        var messageId = Guid.NewGuid().ToString("N");
        var result = await first.PublishAsync(_Message(name, messageId), AbortToken);
        result.Succeeded.Should().BeTrue(result.Exception?.Message);
        var inFlight = await first.ReceiveAsync(_Receive, AbortToken);
        inFlight.Message.Id.Should().Be(messageId);

        // when - a second host joins the group on the same machine and reads its own pending entries first
        await using var second = await _HostAsync("worker-b", name);

        // then - the default claim idle time (60 s) is far off, so only a shared consumer name could hand it over
        (await second.RemainsEmptyAsync(_Quiet, AbortToken))
            .Should()
            .BeTrue("a host with another host name reads the group under its own consumer name");
        await first.Consumer.CommitAsync(inFlight.SettlementValue, AbortToken);
    }

    private async Task<TransportConsumerConformanceSession> _HostAsync(string hostName, string name)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessHostIdentity(options => options.HostName = hostName);
        services.AddHeadlessMessaging(setup =>
            setup.UseRedis(options => options.Configuration = ConfigurationOptions.Parse(fixture.ConnectionString))
        );
        var provider = services.BuildServiceProvider();
        TransportConsumerConformanceSession? session = null;
        try
        {
            var consumer = await provider
                .GetRequiredService<IConsumerClientFactory>()
                .CreateAsync(
                    new ConsumerClientRequest(name, 1, MessageLane.Queue) { ProvisionsTopology = true },
                    AbortToken
                );
            await consumer.SubscribeAsync(await consumer.FetchMessageNamesAsync([name], AbortToken), AbortToken);
            session = new TransportConsumerConformanceSession(
                name,
                provider.GetRequiredService<IQueueTransport>(),
                consumer,
                _Quiet,
                async () => await provider.DisposeAsync()
            );
            await session.StartAsync(cancellationToken: AbortToken);
            return session;
        }
        catch
        {
            if (session is not null)
            {
                await session.DisposeAsync();
            }
            else
            {
                await provider.DisposeAsync();
            }

            throw;
        }
    }

    private static TransportMessage _Message(string name, string messageId)
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [MessagingHeaders.MessageId] = messageId,
            [MessagingHeaders.MessageName] = name,
            [MessagingHeaders.Intent] = nameof(MessageLane.Queue),
        };
        return new TransportMessage(headers, "{}"u8.ToArray());
    }
}
