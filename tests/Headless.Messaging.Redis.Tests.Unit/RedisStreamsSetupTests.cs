// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.Messaging;
using Headless.Messaging.Redis;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Tests;

/// <summary>
/// Unit tests for <see cref="SetupMessagingRedis"/>.
/// </summary>
public sealed class RedisStreamsSetupTests : TestBase
{
    [Fact]
    public async Task should_register_redis_services_with_connection_string()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(opt => opt.UseRedis("localhost:6379"));

        // when
        await using var provider = services.BuildServiceProvider();

        // then
        provider.GetService<IQueueTransport>().Should().BeOfType<RedisTransport>();
        provider.GetService<IBusTransport>().Should().BeOfType<RedisBusTransport>();
        provider.GetService<IConsumerClientFactory>().Should().BeOfType<RedisConsumerClientFactory>();
        provider.GetService<IRedisStreamManager>().Should().NotBeNull();
        provider.GetService<IRedisConnectionPool>().Should().NotBeNull();
        provider.GetService<IHostIdentityAccessor>().Should().NotBeNull();
    }

    [Fact]
    public async Task should_keep_the_host_identity_the_app_registered_before_messaging()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessHostIdentity(options => options.HostName = "orders-worker-1");
        services.AddHeadlessMessaging(opt => opt.UseRedis("localhost:6379"));

        // when
        await using var provider = services.BuildServiceProvider();

        // then
        provider.GetRequiredService<IHostIdentityAccessor>().HostName.Should().Be("orders-worker-1");
    }

    [Fact]
    public async Task should_declare_every_instance_support_on_the_transport_capability()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(opt => opt.UseRedis("localhost:6379"));
        await using var provider = services.BuildServiceProvider();

        provider
            .GetServices<MessagingProviderCapabilities>()
            .Single(x => x.Role == MessagingProviderRole.Transport)
            .SupportsEveryInstance.Should()
            .BeTrue();
    }

    [Fact]
    public async Task should_register_redis_services_with_configure_action()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(opt =>
            opt.UseRedis(redisOpt =>
            {
                redisOpt.Configuration = ConfigurationOptions.Parse("redis.example.com:6380");
                redisOpt.ConnectionPoolSize = 15;
                redisOpt.StreamEntriesCount = 50;
            })
        );

        // when
        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<RedisMessagingOptions>>().Value;

        // then
        options.ConnectionPoolSize.Should().Be(15);
        options.StreamEntriesCount.Should().Be(50);
    }

    [Fact]
    public async Task should_apply_default_values_via_post_configure()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(opt => opt.UseRedis(_ => { }));

        // when
        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<RedisMessagingOptions>>().Value;

        // then - defaults should be applied
        options.StreamEntriesCount.Should().Be(100);
        options.ConnectionPoolSize.Should().Be(1);
        options.ConnectionMultiplexer.Should().BeNull();
        options.Configuration.Should().NotBeNull();
        options.Configuration!.EndPoints.Should().NotBeEmpty();
    }

    [Fact]
    public async Task should_share_the_registered_multiplexer_when_no_connection_is_configured()
    {
        // given
        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(multiplexer);
        services.AddHeadlessMessaging(opt => opt.UseRedis());

        // when
        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<RedisMessagingOptions>>().Value;
        var connection = await provider.GetRequiredService<IRedisConnectionPool>().ConnectAsync(AbortToken);

        // then
        options.ConnectionMultiplexer.Should().BeSameAs(multiplexer);
        options.Configuration.Should().BeNull();
        connection.Should().BeSameAs(multiplexer);
    }

    [Fact]
    public async Task should_keep_its_own_connection_when_a_connection_string_is_configured()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.AddHeadlessMessaging(opt => opt.UseRedis("redis.example.com:6380"));

        // when
        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<RedisMessagingOptions>>().Value;

        // then
        options.ConnectionMultiplexer.Should().BeNull();
        options.Configuration!.EndPoints.Should().ContainSingle();
    }

    [Fact]
    public async Task should_register_message_queue_marker_service()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(opt => opt.UseRedis());

        // when
        await using var provider = services.BuildServiceProvider();
        var marker = provider.GetService<MessageQueueMarkerService>();

        // then
        marker.Should().NotBeNull();
        marker!.Name.Should().Be("Redis");
    }

    [Fact]
    public async Task should_route_both_consumer_lanes_through_streams()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(opt => opt.UseRedis());

        // A competing client leases its consumer name in Redis when created; no server runs here.
        services.AddSingleton(new InMemoryConsumerNameLeases().Streams());

        // when
        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IConsumerClientFactory>();

        // then
        await using var queueClient = await factory.CreateAsync(
            new ConsumerClientRequest("queue-group", 1, MessageLane.Queue),
            AbortToken
        );

        await using var busClient = await factory.CreateAsync(
            new ConsumerClientRequest("bus-group", 1, MessageLane.Bus),
            AbortToken
        );

        queueClient.Should().BeOfType<RedisConsumerClient>();
        busClient.Should().BeOfType<RedisConsumerClient>();
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_propagate_factory_cancellation_through_lane_selector(MessageLane lane)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(opt => opt.UseRedis());
        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IConsumerClientFactory>();
        var cancellationToken = new CancellationToken(canceled: true);

        var act = async () =>
            await factory.CreateAsync(new ConsumerClientRequest("test-group", 1, lane), cancellationToken);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void should_throw_when_configure_action_is_null()
    {
        // given
        var services = new ServiceCollection();
        Action<RedisMessagingOptions>? nullAction = null;

        // when & then
        var action = () => services.AddHeadlessMessaging(opt => opt.UseRedis(nullAction!));
        action.Should().ThrowExactly<ArgumentNullException>();
    }

    [Fact]
    public async Task should_preserve_explicitly_set_options()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(opt =>
            opt.UseRedis(redisOpt =>
            {
                redisOpt.Configuration = ConfigurationOptions.Parse("custom-host:1234");
                redisOpt.ConnectionPoolSize = 25;
                redisOpt.StreamEntriesCount = 100;
            })
        );

        // when
        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<RedisMessagingOptions>>().Value;

        // then - explicit values should not be overwritten by defaults
        options.ConnectionPoolSize.Should().Be(25);
        options.StreamEntriesCount.Should().Be(100);
        options.Configuration!.EndPoints.Should().Contain(e => e.ToString()!.Contains("custom-host:1234"));
    }

    [Fact]
    public void should_have_unique_logger_message_event_ids_across_the_redis_assembly()
    {
        var eventIds = typeof(RedisStreamManager)
            .Assembly.GetTypes()
            .SelectMany(static type =>
                type.GetMethods(
                    System.Reflection.BindingFlags.Static
                        | System.Reflection.BindingFlags.NonPublic
                        | System.Reflection.BindingFlags.Public
                )
            )
            .Select(static method =>
                (
                    Method: $"{method.DeclaringType?.Name}.{method.Name}",
                    Attribute: method
                        .GetCustomAttributes(typeof(Microsoft.Extensions.Logging.LoggerMessageAttribute), false)
                        .OfType<Microsoft.Extensions.Logging.LoggerMessageAttribute>()
                        .FirstOrDefault()
                )
            )
            .Where(static entry => entry.Attribute is not null)
            .ToList();

        var duplicates = eventIds
            .GroupBy(static entry => entry.Attribute!.EventId)
            .Where(static group => group.Skip(1).Any())
            .Select(static group => $"{group.Key}: {string.Join(", ", group.Select(static x => x.Method))}")
            .ToList();

        duplicates.Should().BeEmpty("every LoggerMessage EventId in an assembly must be unique");
    }

    [Fact]
    public async Task should_ignore_app_time_provider_for_minid_trimming_and_poll_waits()
    {
        // given - an app TimeProvider frozen far in the future (year 2099)
        var frozenAppClock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(
            new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero)
        );
        var database = Substitute.For<IDatabase>();
        StreamAddOptions? capturedAddOptions = null;
        database
            .StreamGroupInfoAsync("orders-stream", Arg.Any<CommandFlags>())
            .Returns(Task.FromResult(new StreamGroupInfo[1]));
        database
            .StreamAddAsync(
                Arg.Any<RedisKey>(),
                Arg.Any<NameValueEntry[]>(),
                Arg.Any<StreamAddOptions>(),
                Arg.Any<CommandFlags>()
            )
            .Returns(call =>
            {
                capturedAddOptions = call.Arg<StreamAddOptions>();
                return new RedisValue("1-0");
            });

        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(database);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(frozenAppClock);
        services.AddSingleton(multiplexer);
        services.AddHeadlessMessaging(opt =>
            opt.UseRedis(redis =>
            {
                redis.StreamMaxAge = TimeSpan.FromHours(1);
                redis.WakeConsumersOnPublish = false;
            })
        );

        await using var provider = services.BuildServiceProvider();
        var manager = provider.GetRequiredService<IRedisStreamManager>();

        // when
        await manager.PublishAsync("orders-stream", [new("headers", "{}")], AbortToken);

        // then - MINID must reflect real UTC time, far below the frozen year-2099 app clock
        capturedAddOptions.Should().NotBeNull();
        var minIdMs = long.Parse(
            capturedAddOptions!.Value.MinId.ToString().Split('-')[0],
            CultureInfo.InvariantCulture
        );
        var lowerBoundMs = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var upperBoundMs = new DateTimeOffset(2090, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        minIdMs.Should().BeInRange(lowerBoundMs, upperBoundMs);
    }
}
