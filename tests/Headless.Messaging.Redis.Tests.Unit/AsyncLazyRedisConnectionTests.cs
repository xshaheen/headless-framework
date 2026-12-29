// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Redis;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Tests;

/// <summary>
/// Unit tests for <see cref="AsyncLazyRedisConnection"/>.
/// </summary>
public sealed class AsyncLazyRedisConnectionTests : TestBase
{
    [Fact]
    public void should_not_create_connection_immediately()
    {
        // given
        var options = new RedisMessagingOptions { Configuration = ConfigurationOptions.Parse("localhost:6379") };
        var logger = LoggerFactory.CreateLogger<AsyncLazyRedisConnection>();

        // when
        var lazy = new AsyncLazyRedisConnection(options, logger);

        // then - connection should not be created yet
        lazy.IsValueCreated.Should().BeFalse();
    }

    [Fact]
    public void should_be_null_when_created_connection_not_created()
    {
        // given
        var options = new RedisMessagingOptions { Configuration = ConfigurationOptions.Parse("localhost:6379") };
        var logger = LoggerFactory.CreateLogger<AsyncLazyRedisConnection>();
        var lazy = new AsyncLazyRedisConnection(options, logger);

        // when
        var connection = lazy.CreatedConnection;

        // then
        connection.Should().BeNull();
    }

    [Fact]
    public void should_have_awaiter_for_async_access()
    {
        // given
        var options = new RedisMessagingOptions { Configuration = ConfigurationOptions.Parse("localhost:6379") };
        var logger = LoggerFactory.CreateLogger<AsyncLazyRedisConnection>();
        var lazy = new AsyncLazyRedisConnection(options, logger);

        // when
        var awaiter = lazy.GetAwaiter();

        // then - should have a valid awaiter
        awaiter.Should().NotBeNull();
    }

    [Fact]
    public async Task should_dispose_all_five_disconnected_attempts_and_throw_after_exhausting_retries()
    {
        // given
        var clock = new FakeTimeProvider();
        var options = new RedisMessagingOptions
        {
            Configuration = ConfigurationOptions.Parse("localhost:6379,abortConnect=false"),
        };
        var logger = LoggerFactory.CreateLogger<AsyncLazyRedisConnection>();
        var created = new List<IConnectionMultiplexer>();
        var lazy = new AsyncLazyRedisConnection(
            options,
            logger,
            clock,
            (_, _) =>
            {
                var mux = Substitute.For<IConnectionMultiplexer>();
                mux.IsConnected.Returns(false);
                created.Add(mux);
                return Task.FromResult(mux);
            },
            AbortToken
        );

        // when
        var connectTask = lazy.GetValueAsync(AbortToken);
        for (var i = 0; i < 4; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(2));
        }

        // then
        await FluentActions
            .Awaiting(() => connectTask)
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*[5] attempts*");
        created.Should().HaveCount(5);
        foreach (var mux in created)
        {
            await mux.Received(1).DisposeAsync();
        }
    }
}
