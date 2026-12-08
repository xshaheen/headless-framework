// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.Messaging;
using Headless.Messaging.Redis;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using MessagingHeaders = Headless.Messaging.Headers;

namespace Tests;

/// <summary>
/// Two hosts that compete in one consumer group read it under different consumer names, even when they report the same
/// host name, so a host that starts never takes over an entry the other host is still handling; and a host restarted
/// under the same host name reads under the name it left, so it resumes its own pending entries at once.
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

    [Fact]
    public async Task should_not_hand_an_in_flight_entry_to_a_host_that_starts_with_the_same_host_name()
    {
        // given - the first host holds an entry it has not acknowledged yet
        var name = $"cn{Guid.NewGuid():N}"[..16] + ".created";
        await using var first = await _HostAsync("worker-a", name);
        var messageId = Guid.NewGuid().ToString("N");
        var result = await first.PublishAsync(_Message(name, messageId), AbortToken);
        result.Succeeded.Should().BeTrue(result.Exception?.Message);
        var inFlight = await first.ReceiveAsync(_Receive, AbortToken);
        inFlight.Message.Id.Should().Be(messageId);

        // when - a second process on the same machine joins the group and reads its own pending entries first
        await using var second = await _HostAsync("worker-a", name);

        // then - the default claim idle time (60 s) is far off, so only a shared consumer name could hand it over
        (await second.RemainsEmptyAsync(_Quiet, AbortToken))
            .Should()
            .BeTrue("a second process with the same host name leases the next consumer name");
        var consumers = await _ConsumerNamesAsync(name);
        consumers.Should().BeEquivalentTo($"{name}:worker-a:0", $"{name}:worker-a:1");
        await first.Consumer.CommitAsync(inFlight.SettlementValue, AbortToken);
    }

    [Fact]
    public async Task should_resume_its_own_pending_entry_at_once_when_restarted_under_the_same_host_name()
    {
        // given - a host read an entry and stopped before acknowledging it, with another process of that host running
        var name = $"cn{Guid.NewGuid():N}"[..16] + ".created";
        await using var other = await _HostAsync("worker-a", name);
        await using var earlierRun = await _HostAsync("worker-a", name);
        var messageId = Guid.NewGuid().ToString("N");
        var result = await earlierRun.PublishAsync(_Message(name, messageId), AbortToken);
        result.Succeeded.Should().BeTrue(result.Exception?.Message);
        var (unsettled, holder) = await _ReceiveFromEitherAsync(other, earlierRun);
        unsettled.Message.Id.Should().Be(messageId);
        var bystander = holder == other ? earlierRun : other;
        await holder.DisposeAsync();

        // when - the host restarts under the same host name
        await using var restarted = await _HostAsync("worker-a", name);

        // then - the default claim idle time (60 s) is far off, so only the startup read of its own name delivers it
        var resumed = await restarted.ReceiveAsync(_Receive, AbortToken);
        resumed.Message.Id.Should().Be(messageId);
        await restarted.Consumer.CommitAsync(resumed.SettlementValue, AbortToken);
        (await bystander.RemainsEmptyAsync(_Quiet, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_hold_the_consumer_name_lease_while_running_and_release_it_on_shutdown()
    {
        // given
        var name = $"cn{Guid.NewGuid():N}"[..16] + ".created";
        var leaseKey = RedisPhysicalAddress.ConsumerNameLease("", MessageLane.Queue, $"{name}:worker-a:0");
        var database = (await fixture.GetAdminConnectionAsync()).GetDatabase();
        await using var host = await _HostAsync("worker-a", name);

        // when
        var heldWhileRunning = await database.KeyExistsAsync(leaseKey);
        var expiry = await database.KeyTimeToLiveAsync(leaseKey);
        await host.DisposeAsync();

        // then
        heldWhileRunning.Should().BeTrue();
        expiry.Should().NotBeNull().And.BeLessThanOrEqualTo(RedisConsumerNames.LeaseTime);
        (await database.KeyExistsAsync(leaseKey)).Should().BeFalse();
    }

    [Fact]
    public async Task should_renew_and_release_a_lease_only_for_the_token_that_holds_it()
    {
        // given
        await using var provider = _Services("worker-a").BuildServiceProvider();
        var redis = provider.GetRequiredService<IRedisStreamManager>();
        var database = (await fixture.GetAdminConnectionAsync()).GetDatabase();
        var key = $"lease-{Guid.NewGuid():N}";
        var leaseTime = TimeSpan.FromMinutes(1);

        // when
        var acquired = await redis.TryLeaseConsumerNameAsync(key, "holder", leaseTime, AbortToken);
        var acquiredAgain = await redis.TryLeaseConsumerNameAsync(key, "intruder", leaseTime, AbortToken);
        var renewedByIntruder = await redis.RenewConsumerNameLeaseAsync(
            key,
            "intruder",
            TimeSpan.FromHours(1),
            AbortToken
        );
        var renewedByHolder = await redis.RenewConsumerNameLeaseAsync(key, "holder", leaseTime, AbortToken);
        await redis.ReleaseConsumerNameLeaseAsync(key, "intruder", AbortToken);
        var valueAfterIntruderRelease = await database.StringGetAsync(key);
        await redis.ReleaseConsumerNameLeaseAsync(key, "holder", AbortToken);

        // then
        acquired.Should().BeTrue();
        acquiredAgain.Should().BeFalse();
        renewedByIntruder.Should().BeFalse();
        renewedByHolder.Should().BeTrue();
        valueAfterIntruderRelease.ToString().Should().Be("holder");
        (await database.KeyExistsAsync(key)).Should().BeFalse();
        (await redis.RenewConsumerNameLeaseAsync(key, "holder", leaseTime, AbortToken)).Should().BeFalse();
    }

    private async Task<(
        TransportConformanceDelivery Delivery,
        TransportConsumerConformanceSession Session
    )> _ReceiveFromEitherAsync(TransportConsumerConformanceSession first, TransportConsumerConformanceSession second)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var fromFirst = first.ReceiveAsync(_Receive, cts.Token);
        var fromSecond = second.ReceiveAsync(_Receive, cts.Token);
        var winner = await Task.WhenAny(fromFirst, fromSecond);
        await cts.CancelAsync();
        await ((Task)Task.WhenAll(fromFirst, fromSecond)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        return winner == fromFirst ? (await fromFirst, first) : (await fromSecond, second);
    }

    private async Task<string[]> _ConsumerNamesAsync(string name)
    {
        var database = (await fixture.GetAdminConnectionAsync()).GetDatabase();
        var consumers = await database.StreamConsumerInfoAsync(RedisPhysicalAddress.QueueStream("", name), name);
        return [.. consumers.Select(consumer => (string)consumer.Name!)];
    }

    private ServiceCollection _Services(string hostName)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessHostIdentity(options => options.HostName = hostName);
        services.AddHeadlessMessaging(setup =>
            setup.UseRedis(options => options.Configuration = ConfigurationOptions.Parse(fixture.ConnectionString))
        );
        return services;
    }

    private async Task<TransportConsumerConformanceSession> _HostAsync(string hostName, string name)
    {
        var provider = _Services(hostName).BuildServiceProvider();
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
