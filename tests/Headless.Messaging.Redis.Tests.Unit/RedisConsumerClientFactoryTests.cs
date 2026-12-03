// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.Messaging;
using Headless.Messaging.Redis;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Tests;

/// <summary>
/// Unit tests for <see cref="RedisConsumerClientFactory"/>.
/// </summary>
public sealed class RedisConsumerClientFactoryTests : TestBase
{
    [Fact]
    public async Task should_preserve_factory_cancellation()
    {
        var factory = new RedisConsumerClientFactory(
            Options.Create(new RedisMessagingOptions { Configuration = ConfigurationOptions.Parse("localhost:6379") }),
            Substitute.For<IRedisStreamManager>(),
            _HostIdentity("host-a"),
            LoggerFactory.CreateLogger<RedisConsumerClient>()
        );
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = async () =>
            await factory.CreateAsync(new ConsumerClientRequest("test-group", 1, MessageLane.Queue), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_create_consumer_client_with_specified_group()
    {
        // given
        var mockStreamManager = Substitute.For<IRedisStreamManager>();
        var options = Options.Create(
            new RedisMessagingOptions { Configuration = ConfigurationOptions.Parse("localhost:6379") }
        );
        var logger = LoggerFactory.CreateLogger<RedisConsumerClient>();

        var factory = new RedisConsumerClientFactory(options, mockStreamManager, _HostIdentity("host-a"), logger);

        // when
        var client = await factory.CreateAsync(
            new ConsumerClientRequest("my-consumer-group", 5, MessageLane.Queue),
            AbortToken
        );

        // then
        client.Should().NotBeNull();
        client.Should().BeOfType<RedisConsumerClient>();
        client.BrokerAddress.Name.Should().Be("redis");
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task should_create_the_consumer_group_only_for_a_request_that_provisions_its_topology(
        bool provisionsTopology,
        int expectedCreates
    )
    {
        // given
        var mockStreamManager = Substitute.For<IRedisStreamManager>();
        var options = Options.Create(
            new RedisMessagingOptions { Configuration = ConfigurationOptions.Parse("localhost:6379") }
        );
        var factory = new RedisConsumerClientFactory(
            options,
            mockStreamManager,
            _HostIdentity("host-a"),
            LoggerFactory.CreateLogger<RedisConsumerClient>()
        );
        await using var client = await factory.CreateAsync(
            new ConsumerClientRequest("orders", 1, MessageLane.Queue) { ProvisionsTopology = provisionsTopology },
            AbortToken
        );

        // when
        await client.SubscribeAsync(["orders"], AbortToken);

        // then
        await mockStreamManager
            .Received(expectedCreates)
            .CreateStreamWithConsumerGroupAsync(
                "headless:messaging:queue:orders",
                "orders",
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_create_client_with_zero_concurrency()
    {
        // given
        var mockStreamManager = Substitute.For<IRedisStreamManager>();
        var options = Options.Create(
            new RedisMessagingOptions { Configuration = ConfigurationOptions.Parse("localhost:6379") }
        );
        var logger = LoggerFactory.CreateLogger<RedisConsumerClient>();

        var factory = new RedisConsumerClientFactory(options, mockStreamManager, _HostIdentity("host-a"), logger);

        // when
        var client = await factory.CreateAsync(
            new ConsumerClientRequest("group-name", 0, MessageLane.Queue),
            AbortToken
        );

        // then
        client.Should().NotBeNull();
    }

    [Fact]
    public async Task should_create_multiple_independent_clients()
    {
        // given
        var mockStreamManager = Substitute.For<IRedisStreamManager>();
        var options = Options.Create(
            new RedisMessagingOptions { Configuration = ConfigurationOptions.Parse("localhost:6379") }
        );
        var logger = LoggerFactory.CreateLogger<RedisConsumerClient>();

        var factory = new RedisConsumerClientFactory(options, mockStreamManager, _HostIdentity("host-a"), logger);

        // when
        var client1 = await factory.CreateAsync(new ConsumerClientRequest("group-1", 1, MessageLane.Queue), AbortToken);
        var client2 = await factory.CreateAsync(new ConsumerClientRequest("group-2", 2, MessageLane.Queue), AbortToken);

        // then
        client1.Should().NotBeSameAs(client2);
    }

    [Fact]
    public async Task should_create_bus_consumer_lane()
    {
        // given
        var mockStreamManager = Substitute.For<IRedisStreamManager>();
        var options = Options.Create(
            new RedisMessagingOptions { Configuration = ConfigurationOptions.Parse("localhost:6379") }
        );
        var logger = LoggerFactory.CreateLogger<RedisConsumerClient>();

        var factory = new RedisConsumerClientFactory(options, mockStreamManager, _HostIdentity("host-a"), logger);

        // when
        var client = await factory.CreateAsync(new ConsumerClientRequest("group-name", 1, MessageLane.Bus), AbortToken);

        // then
        client.Should().BeOfType<RedisConsumerClient>();
        await client.DisposeAsync();
    }

    [Fact]
    public async Task should_give_each_live_client_of_one_group_its_own_stable_consumer_name()
    {
        // given
        var mockStreamManager = Substitute.For<IRedisStreamManager>();
        var options = Options.Create(
            new RedisMessagingOptions { Configuration = ConfigurationOptions.Parse("localhost:6379") }
        );
        var factory = new RedisConsumerClientFactory(
            options,
            mockStreamManager,
            _HostIdentity("host-a"),
            LoggerFactory.CreateLogger<RedisConsumerClient>()
        );
        var request = new ConsumerClientRequest("orders", 1, MessageLane.Queue);

        // when
        var first = await factory.CreateAsync(request, AbortToken);
        var second = await factory.CreateAsync(request, AbortToken);
        await _ListenOnceAsync(first);
        await _ListenOnceAsync(second);
        await first.DisposeAsync();
        var replacement = await factory.CreateAsync(request, AbortToken);
        await _ListenOnceAsync(replacement);

        // then
        var names = _PendingReadNames(mockStreamManager);
        const string prefix = "orders:host-a";
        names.Should().Equal($"{prefix}:0", $"{prefix}:1", $"{prefix}:0");

        await second.DisposeAsync();
        await replacement.DisposeAsync();
    }

    [Theory]
    [InlineData("orders-worker-1", "orders:orders-worker-1:0")]
    [InlineData("shop/orders-7d9f", "orders:shop/orders-7d9f:0")]
    public async Task should_read_under_the_host_identity_name_instead_of_the_machine_name(
        string hostName,
        string expectedName
    )
    {
        // given
        var mockStreamManager = Substitute.For<IRedisStreamManager>();
        var factory = new RedisConsumerClientFactory(
            Options.Create(new RedisMessagingOptions { Configuration = ConfigurationOptions.Parse("localhost:6379") }),
            mockStreamManager,
            _HostIdentity(hostName),
            LoggerFactory.CreateLogger<RedisConsumerClient>()
        );

        // when
        await using var client = await factory.CreateAsync(
            new ConsumerClientRequest("orders", 1, MessageLane.Queue),
            AbortToken
        );
        await _ListenOnceAsync(client);

        // then
        _ = mockStreamManager
            .Received(1)
            .PollStreamsPendingMessagesAsync(
                Arg.Any<string[]>(),
                "orders",
                expectedName,
                Arg.Any<TimeSpan>(),
                Arg.Any<Action<Exception?>?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_give_two_processes_on_one_machine_different_names_when_their_host_names_differ()
    {
        // given - two factories stand in for two processes, each with its own in-memory slot set
        var firstStreams = Substitute.For<IRedisStreamManager>();
        var secondStreams = Substitute.For<IRedisStreamManager>();
        var options = Options.Create(
            new RedisMessagingOptions { Configuration = ConfigurationOptions.Parse("localhost:6379") }
        );
        var first = new RedisConsumerClientFactory(
            options,
            firstStreams,
            _HostIdentity("worker-a"),
            LoggerFactory.CreateLogger<RedisConsumerClient>()
        );
        var second = new RedisConsumerClientFactory(
            options,
            secondStreams,
            _HostIdentity("worker-b"),
            LoggerFactory.CreateLogger<RedisConsumerClient>()
        );
        var request = new ConsumerClientRequest("orders", 1, MessageLane.Queue);

        // when
        await using var firstClient = await first.CreateAsync(request, AbortToken);
        await using var secondClient = await second.CreateAsync(request, AbortToken);
        await _ListenOnceAsync(firstClient);
        await _ListenOnceAsync(secondClient);

        // then
        _PendingReadNames(firstStreams).Should().Equal("orders:worker-a:0");
        _PendingReadNames(secondStreams).Should().Equal("orders:worker-b:0");
    }

    private static IHostIdentityAccessor _HostIdentity(string hostName)
    {
        var hostIdentity = Substitute.For<IHostIdentityAccessor>();
        hostIdentity.HostName.Returns(hostName);
        return hostIdentity;
    }

    private static List<string> _PendingReadNames(IRedisStreamManager streams)
    {
        return
        [
            .. streams
                .ReceivedCalls()
                .Where(call =>
                    string.Equals(
                        call.GetMethodInfo().Name,
                        nameof(IRedisStreamManager.PollStreamsPendingMessagesAsync),
                        StringComparison.Ordinal
                    )
                )
                .Select(call => (string)call.GetArguments()[2]!),
        ];
    }

    private async Task _ListenOnceAsync(IConsumerClient client)
    {
        await client.SubscribeAsync(["orders"], AbortToken);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var listening = client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token);
        await cts.CancelAsync();
        await listening;
    }
}
