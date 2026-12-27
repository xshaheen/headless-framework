// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Redis;
using Headless.Testing.Tests;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Tests;

/// <summary>
/// Unit tests for <see cref="RedisConnectionPool"/>.
/// These tests verify connection pool construction and disposal behavior without requiring a Redis server.
/// </summary>
public sealed class RedisConnectionPoolTests : TestBase
{
    /// <summary>
    /// Verifies that the constructor does not eagerly connect to Redis.
    /// </summary>
    [Fact]
    public void should_not_block_when_constructor_initializing_pool()
    {
        // given
        var options = Options.Create(
            new RedisMessagingOptions
            {
                Configuration = ConfigurationOptions.Parse("localhost:6379"),
                ConnectionPoolSize = 5,
            }
        );

        // when
        using var pool = new RedisConnectionPool(options, LoggerFactory);

        // then - connections open on first use, so the constructor starts none and cannot block on Redis
        pool.CreatedConnectionCount.Should().Be(0, "constructor should not start Redis connections");
    }

    [Fact]
    public void should_create_pool_with_configured_size()
    {
        // given
        const int poolSize = 5;
        var options = Options.Create(
            new RedisMessagingOptions
            {
                Configuration = ConfigurationOptions.Parse("localhost:6379"),
                ConnectionPoolSize = poolSize,
            }
        );

        // when
        using var pool = new RedisConnectionPool(options, LoggerFactory);

        // then - pool is created (internal connections are lazy-initialized)
        pool.Should().NotBeNull();
    }

    [Fact]
    public void should_dispose_without_error_when_no_connections_created()
    {
        // given
        var options = Options.Create(
            new RedisMessagingOptions
            {
                Configuration = ConfigurationOptions.Parse("localhost:6379"),
                ConnectionPoolSize = 3,
            }
        );

        using var pool = new RedisConnectionPool(options, LoggerFactory);

        // when & then - dispose should not throw
        var action = () => pool.Dispose();
        action.Should().NotThrow();
    }

    [Fact]
    public void should_allow_multiple_dispose_calls()
    {
        // given
        var options = Options.Create(
            new RedisMessagingOptions
            {
                Configuration = ConfigurationOptions.Parse("localhost:6379"),
                ConnectionPoolSize = 2,
            }
        );

        using var pool = new RedisConnectionPool(options, LoggerFactory);

        // when & then - multiple dispose calls should not throw
        var action = () =>
        {
            pool.Dispose();
            pool.Dispose();
            pool.Dispose();
        };

        action.Should().NotThrow();
    }

    [Fact]
    public async Task should_dispose_async_without_error_when_no_connections_created()
    {
        // given
        var options = Options.Create(
            new RedisMessagingOptions
            {
                Configuration = ConfigurationOptions.Parse("localhost:6379"),
                ConnectionPoolSize = 3,
            }
        );

        await using var pool = new RedisConnectionPool(options, LoggerFactory);

        // when & then - async dispose should not throw
        var action = async () => await pool.DisposeAsync();
        await action.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_allow_multiple_dispose_async_calls()
    {
        // given
        var options = Options.Create(
            new RedisMessagingOptions
            {
                Configuration = ConfigurationOptions.Parse("localhost:6379"),
                ConnectionPoolSize = 2,
            }
        );

        await using var pool = new RedisConnectionPool(options, LoggerFactory);

        // when & then - multiple async dispose calls should not throw
        var action = async () =>
        {
            await pool.DisposeAsync();
            await pool.DisposeAsync();
            await pool.DisposeAsync();
        };

        await action.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_replace_a_pool_slot_whose_connect_attempt_failed()
    {
        // given — a loopback port with nothing listening refuses immediately, so the first attempt faults
        var configuration = ConfigurationOptions.Parse("127.0.0.1:1");
        configuration.ConnectTimeout = 250;
        configuration.ConnectRetry = 1;
        configuration.AbortOnConnectFail = true;

        var options = Options.Create(
            new RedisMessagingOptions { Configuration = configuration, ConnectionPoolSize = 2 }
        );

        await using var pool = new RedisConnectionPool(options, LoggerFactory);
        var connect = async () => await pool.ConnectAsync(AbortToken);

        // when
        var first = (await connect.Should().ThrowAsync<Exception>()).Which;
        var second = (await connect.Should().ThrowAsync<Exception>()).Which;

        // then — a cached faulted task rethrows the very same exception instance to every later caller,
        // which is what used to poison the transport until the process restarted
        second.Should().NotBeSameAs(first, "the faulted slot must be replaced so the next caller retries");
    }

    [Fact]
    public async Task should_return_the_shared_multiplexer_and_leave_it_open_on_dispose()
    {
        // given
        var shared = Substitute.For<IConnectionMultiplexer>();
        var options = Options.Create(
            new RedisMessagingOptions { ConnectionMultiplexer = shared, ConnectionPoolSize = 3 }
        );
        var pool = new RedisConnectionPool(options, LoggerFactory);

        // when
        var first = await pool.ConnectAsync(AbortToken);
        var second = await pool.ConnectAsync(AbortToken);
        await pool.DisposeAsync();

        // then
        first.Should().BeSameAs(shared);
        second.Should().BeSameAs(shared);
        shared.DidNotReceive().Dispose();
        await shared.DidNotReceive().DisposeAsync();
    }

    [Fact]
    public async Task should_throw_when_connect_called_after_sync_dispose()
    {
        // given
        var options = Options.Create(
            new RedisMessagingOptions
            {
                Configuration = ConfigurationOptions.Parse("localhost:6379"),
                ConnectionPoolSize = 2,
            }
        );

        var pool = new RedisConnectionPool(options, LoggerFactory);
        pool.Dispose();

        // when
        var action = async () => await pool.ConnectAsync(AbortToken);

        // then
        await action.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task should_throw_when_connect_called_after_async_dispose()
    {
        // given
        var options = Options.Create(
            new RedisMessagingOptions
            {
                Configuration = ConfigurationOptions.Parse("localhost:6379"),
                ConnectionPoolSize = 2,
            }
        );

        await using var pool = new RedisConnectionPool(options, LoggerFactory);
        await pool.DisposeAsync();

        // when
        var action = async () => await pool.ConnectAsync(AbortToken);

        // then
        await action.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task should_evict_faulted_slot_when_sole_waiter_cancels_before_connect_fails()
    {
        var connectStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failFirst = new TaskCompletionSource<IConnectionMultiplexer>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var secondMux = Substitute.For<IConnectionMultiplexer>();
        secondMux.IsConnected.Returns(true);
        var attempts = 0;

        var options = Options.Create(
            new RedisMessagingOptions
            {
                Configuration = ConfigurationOptions.Parse("localhost:6379"),
                ConnectionPoolSize = 1,
            }
        );

        await using var pool = new RedisConnectionPool(
            options,
            LoggerFactory,
            timeProvider: null,
            connectAsync: (_, _) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    connectStarted.TrySetResult();
                    return failFirst.Task;
                }

#pragma warning disable CA2025 // False positive: the pool awaits the completed factory task before owning and disposing the multiplexer.
                return Task.FromResult(secondMux);
#pragma warning restore CA2025
            }
        );

        using var cts = new CancellationTokenSource();
        var firstTask = pool.ConnectAsync(cts.Token);
        await connectStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        var inFlight = pool.GetInFlightConnectTask(0);
        inFlight.Should().NotBeNull();
        await cts.CancelAsync();

        await FluentActions.Awaiting(() => firstTask).Should().ThrowAsync<OperationCanceledException>();

        // Fail the orphaned connect after the sole caller cancelled and wait for eviction to complete.
        failFirst.SetException(new InvalidOperationException("transient connect error"));
        await FluentActions.Awaiting(() => inFlight!).Should().ThrowAsync<InvalidOperationException>();

        // Next caller must retry cleanly and receive the new connected multiplexer.
        var result = await pool.ConnectAsync(AbortToken);
        result.Should().BeSameAs(secondMux);
        Volatile.Read(ref attempts).Should().Be(2);
    }

    [Fact]
    public async Task should_dispose_in_flight_multiplexer_when_pool_disposes_synchronously()
    {
        var connectStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completeConnect = new TaskCompletionSource<IConnectionMultiplexer>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var lateMux = Substitute.For<IConnectionMultiplexer>();
        lateMux.IsConnected.Returns(true);
        var lateMuxDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lateMux.When(static m => m.Dispose()).Do(_ => lateMuxDisposed.TrySetResult());
        lateMux
            .DisposeAsync()
            .Returns(_ =>
            {
                lateMuxDisposed.TrySetResult();
                return ValueTask.CompletedTask;
            });

        var options = Options.Create(
            new RedisMessagingOptions
            {
                Configuration = ConfigurationOptions.Parse("localhost:6379"),
                ConnectionPoolSize = 1,
            }
        );

        var pool = new RedisConnectionPool(options, LoggerFactory, timeProvider: null, connectAsync: (_, _) =>
        {
            connectStarted.TrySetResult();
            return completeConnect.Task;
        });

        var connectTask = pool.ConnectAsync(AbortToken);
        await connectStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        pool.Dispose();
        completeConnect.SetResult(lateMux);

        await FluentActions.Awaiting(() => connectTask).Should().ThrowAsync<ObjectDisposedException>();
        await lateMuxDisposed.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
    }

    [Fact]
    public async Task should_dispose_remaining_slots_when_one_slot_faults_unexpectedly_on_dispose_async()
    {
        var secondMux = Substitute.For<IConnectionMultiplexer>();
        secondMux.IsConnected.Returns(true);
        var attempts = 0;

        var options = Options.Create(
            new RedisMessagingOptions
            {
                Configuration = ConfigurationOptions.Parse("localhost:6379"),
                ConnectionPoolSize = 2,
            }
        );

        var pool = new RedisConnectionPool(options, LoggerFactory, timeProvider: null, connectAsync: (_, _) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                return Task.FromException<IConnectionMultiplexer>(
                    new System.Security.Authentication.AuthenticationException("TLS handshake failed")
                );
            }

            return Task.FromResult(secondMux);
        });

        // Slot 0 faults with AuthenticationException; slot 1 connects.
        await FluentActions
            .Awaiting(() => pool.ConnectAsync(AbortToken))
            .Should()
            .ThrowAsync<System.Security.Authentication.AuthenticationException>();
        var connected = await pool.ConnectAsync(AbortToken);
        connected.Should().BeSameAs(secondMux);

        // DisposeAsync must not abort on slot 0's exception and must still dispose slot 1.
        await pool.DisposeAsync();
        secondMux.Received(1).Dispose();
    }

    [Fact]
    public async Task should_cancel_in_flight_connect_retry_immediately_on_dispose_async()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var connectStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnectedMux = Substitute.For<IConnectionMultiplexer>();
        disconnectedMux.IsConnected.Returns(false);

        var options = Options.Create(
            new RedisMessagingOptions
            {
                Configuration = ConfigurationOptions.Parse("localhost:6379,abortConnect=false"),
                ConnectionPoolSize = 1,
            }
        );

        var pool = new RedisConnectionPool(options, LoggerFactory, timeProvider: clock, connectAsync: (_, _) =>
        {
            connectStarted.TrySetResult();
            return Task.FromResult(disconnectedMux);
        });

        var connectTask = pool.ConnectAsync(AbortToken);
        await connectStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // Pool is now parked inside the 2s retry delay on the frozen FakeTimeProvider.
        // DisposeAsync must cancel that retry immediately instead of blocking forever.
        await pool.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await FluentActions.Awaiting(() => connectTask).Should().ThrowAsync<ObjectDisposedException>();
    }
}
