// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.RabbitMq;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Tests;

public sealed class ConnectionChannelPoolTests : TestBase
{
    private readonly IOptions<RabbitMqMessagingOptions> _rabbitOptions = Options.Create(
        new RabbitMqMessagingOptions
        {
            HostName = "localhost",
            Port = 5672,
            UserName = "test_user",
            Password = "test_pass",
            ExchangeName = "test.exchange",
        }
    );

    private readonly ILogger<ConnectionChannelPool> _logger = NullLogger<ConnectionChannelPool>.Instance;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_configure_confirmation_tracking_to_match_publish_confirms(bool publishConfirms)
    {
        var options = ConnectionChannelPool.BuildChannelOptions(publishConfirms);

        options.PublisherConfirmationsEnabled.Should().Be(publishConfirms);
        options.PublisherConfirmationTrackingEnabled.Should().Be(publishConfirms);
    }

    [Fact]
    public async Task should_check_both_lane_exchanges_when_channel_created()
    {
        var connection = Substitute.For<IConnection>();
        var channel = Substitute.For<IChannel>();
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>()).Returns(channel);
        await using var pool = new ConnectionChannelPool(
            _logger,
            _rabbitOptions,
#pragma warning disable CA2025 // Rent awaits the completed factory task before the pool owns and disposes the connection.
            _ => Task.FromResult(connection)
#pragma warning restore CA2025
        );

        var rented = await ((IConnectionChannelPool)pool).Rent(AbortToken);

        rented.Should().BeSameAs(channel);
        // The deployment's resources provision created them; a publisher only proves they exist.
        await channel.Received(1).ExchangeDeclarePassiveAsync("test.exchange.bus", AbortToken);
        await channel.Received(1).ExchangeDeclarePassiveAsync("test.exchange.queue", AbortToken);
        ((IConnectionChannelPool)pool).Return(rented);
    }

    [Fact]
    public void should_initialize_with_correct_host_address()
    {
        // given, When
        using var pool = new ConnectionChannelPool(_logger, _rabbitOptions);

        // then
        pool.HostAddress.Should().Be("localhost:5672");
    }

    [Fact]
    public void should_use_the_configured_exchange_name_without_a_suffix()
    {
        // when
        using var pool = new ConnectionChannelPool(_logger, _rabbitOptions);

        // then
        pool.Exchange.Should().Be("test.exchange");
    }

    [Fact]
    public void should_parse_cluster_hostnames()
    {
        // given
        var options = Options.Create(
            new RabbitMqMessagingOptions
            {
                HostName = "rabbit1.local,rabbit2.local",
                Port = 5672,
                UserName = "test_user",
                Password = "test_pass",
                ExchangeName = "test.exchange",
            }
        );

        // when
        using var pool = new ConnectionChannelPool(_logger, options);

        // then
        pool.HostAddress.Should().Be("rabbit1.local,rabbit2.local:5672");
    }

    [Theory]
    [InlineData(null, ConnectionFactory.DefaultMaxInboundMessageBodySize)]
    [InlineData(1024u, 1024u)]
    public void should_take_the_largest_body_from_the_connection_factory(uint? configured, uint expected)
    {
        // given
        var options = Options.Create(
            new RabbitMqMessagingOptions
            {
                HostName = "localhost",
                UserName = "test_user",
                Password = "test_pass",
                ConnectionFactoryOptions = factory =>
                {
                    if (configured is { } limit)
                    {
                        factory.MaxInboundMessageBodySize = limit;
                    }
                },
            }
        );

        // when
        using var pool = new ConnectionChannelPool(_logger, options);

        // then
        pool.MaxMessageBodySize.Should().Be(expected);
    }

    [Theory]
    [InlineData(ShutdownInitiator.Library, 541)] // the socket closed: a network blip or a broker that went away
    [InlineData(ShutdownInitiator.Peer, 320)] // CONNECTION_FORCED: a broker restart or an operator's close
    public async Task should_keep_the_shared_connection_while_the_client_recovers_it(
        ShutdownInitiator initiator,
        ushort replyCode
    )
    {
        // given
        var connection = Substitute.For<IConnection>();
        connection.IsOpen.Returns(true);
        var activations = 0;
        await using var pool = new ConnectionChannelPool(_logger, _rabbitOptions, _ =>
        {
            activations++;
#pragma warning disable CA2025 // False positive: the pool awaits the completed task before it owns and disposes the connection.
            return Task.FromResult(connection);
#pragma warning restore CA2025
        });
        var opened = await pool.GetConnectionAsync(AbortToken);

        // when — the client recovers this connection, and disposing it would cancel the recovery of every consumer on it
        connection.IsOpen.Returns(false);
        connection.CloseReason.Returns(new ShutdownEventArgs(initiator, replyCode, "connection lost"));
        var duringRecovery = await pool.GetConnectionAsync(AbortToken);

        // then
        duringRecovery.Should().BeSameAs(opened);
        activations.Should().Be(1);
        connection.DidNotReceive().Dispose();
        await connection.DidNotReceive().DisposeAsync();
    }

    [Theory]
    [InlineData(ShutdownInitiator.Application, 200)] // closed by this process, which the client never recovers
    [InlineData(ShutdownInitiator.Peer, 403)] // ACCESS_REFUSED, which the client does not recover either
    public async Task should_replace_the_shared_connection_when_the_client_does_not_recover_it(
        ShutdownInitiator initiator,
        ushort replyCode
    )
    {
        // given
        var lost = Substitute.For<IConnection>();
        lost.IsOpen.Returns(true);
        var replacement = Substitute.For<IConnection>();
        replacement.IsOpen.Returns(true);
        var connections = new Queue<IConnection>([lost, replacement]);
        await using var pool = new ConnectionChannelPool(_logger, _rabbitOptions, _ =>
            Task.FromResult(connections.Dequeue())
        );
        await pool.GetConnectionAsync(AbortToken);

        // when
        lost.IsOpen.Returns(false);
        lost.CloseReason.Returns(new ShutdownEventArgs(initiator, replyCode, "connection closed"));
        var current = await pool.GetConnectionAsync(AbortToken);

        // then
        current.Should().BeSameAs(replacement);
        lost.Received(1).Dispose();
    }

    [Fact]
    public async Task should_replace_a_connection_the_client_has_not_recovered_within_the_recovery_window()
    {
        // given: a lost connection the client is recovering
        var clock = new FakeTimeProvider();
        var lost = Substitute.For<IConnection>();
        lost.IsOpen.Returns(true);
        var replacement = Substitute.For<IConnection>();
        replacement.IsOpen.Returns(true);
        var connections = new Queue<IConnection>([lost, replacement]);
        await using var pool = new ConnectionChannelPool(
            _logger,
            _rabbitOptions,
            _ => Task.FromResult(connections.Dequeue()),
            clock
        );
        await pool.GetConnectionAsync(AbortToken);
        lost.IsOpen.Returns(false);
        lost.CloseReason.Returns(new ShutdownEventArgs(ShutdownInitiator.Library, 541, "connection lost"));
        (await pool.GetConnectionAsync(AbortToken)).Should().BeSameAs(lost);

        // when: the recovery has not brought it back within the window
        clock.Advance(ConnectionChannelPool.RecoveryWindow - TimeSpan.FromSeconds(1));
        var stillRecovering = await pool.GetConnectionAsync(AbortToken);
        clock.Advance(TimeSpan.FromSeconds(2));
        var afterWindow = await pool.GetConnectionAsync(AbortToken);

        // then
        stillRecovering.Should().BeSameAs(lost);
        afterWindow.Should().BeSameAs(replacement);
        lost.Received(1).Dispose();
    }

    [Fact]
    public async Task should_restart_the_recovery_window_when_the_connection_recovers()
    {
        // given: a connection that was lost, recovered, and is lost again
        var clock = new FakeTimeProvider();
        var connection = Substitute.For<IConnection>();
        connection.IsOpen.Returns(true);
        await using var pool = new ConnectionChannelPool(
            _logger,
            _rabbitOptions,
#pragma warning disable CA2025 // False positive: the pool awaits the completed task before it owns and disposes the connection.
            _ => Task.FromResult(connection),
#pragma warning restore CA2025
            clock
        );
        await pool.GetConnectionAsync(AbortToken);
        connection.IsOpen.Returns(false);
        connection.CloseReason.Returns(new ShutdownEventArgs(ShutdownInitiator.Library, 541, "connection lost"));
        await pool.GetConnectionAsync(AbortToken);
        clock.Advance(ConnectionChannelPool.RecoveryWindow - TimeSpan.FromSeconds(1));
        connection.IsOpen.Returns(true);
        await pool.GetConnectionAsync(AbortToken);

        // when: lost again, the earlier outage does not count against the new one
        connection.IsOpen.Returns(false);
        await pool.GetConnectionAsync(AbortToken);
        clock.Advance(TimeSpan.FromSeconds(2));
        var current = await pool.GetConnectionAsync(AbortToken);

        // then
        current.Should().BeSameAs(connection);
        connection.DidNotReceive().Dispose();
    }

    [Fact]
    public async Task should_return_channel_to_pool_when_open()
    {
        // given
        await using var pool = new ConnectionChannelPool(_logger, _rabbitOptions);
        var channel = Substitute.For<IChannel>();
        channel.IsOpen.Returns(true);

        // when
        var result = pool.Return(channel);

        // then
        result.Should().BeTrue();
        await channel.DidNotReceive().DisposeAsync();
    }

    [Fact]
    public async Task should_dispose_channel_when_closed()
    {
        // given
        await using var pool = new ConnectionChannelPool(_logger, _rabbitOptions);
        var channel = Substitute.For<IChannel>();
        channel.IsOpen.Returns(false);

        // when
        pool.Return(channel);

        // then - Return() uses sync Dispose(), not DisposeAsync()
        channel.Received(1).Dispose();
    }

    [Fact]
    public void should_dispose_all_channels_on_pool_dispose()
    {
        // given
        var pool = new ConnectionChannelPool(_logger, _rabbitOptions);
        var channel1 = Substitute.For<IChannel>();
        var channel2 = Substitute.For<IChannel>();
        channel1.IsOpen.Returns(true);
        channel2.IsOpen.Returns(true);

        pool.Return(channel1);
        pool.Return(channel2);

        // when
        pool.Dispose();

        // then
        channel1.Received(1).Dispose();
        channel2.Received(1).Dispose();
    }

    [Fact]
    public async Task should_release_semaphore_when_get_connection_throws()
    {
        // given
        var options = Options.Create(
            new RabbitMqMessagingOptions
            {
                HostName = "invalid-host-that-does-not-exist",
                Port = 9999,
                UserName = "test_user",
                Password = "test_pass",
                ExchangeName = "test.exchange",
            }
        );

        await using var pool = new ConnectionChannelPool(_logger, options);
        var sut = (IConnectionChannelPool)pool;

        // when/Then - both should fail but semaphore should be released
        await sut.Invoking(p => p.Rent()).Should().ThrowAsync<Exception>();
        await sut.Invoking(p => p.Rent()).Should().ThrowAsync<Exception>();

        // Verify pool is not exhausted - can still attempt rentals
        await sut.Invoking(p => p.Rent()).Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task should_release_semaphore_when_create_channel_throws()
    {
        // given
        var options = Options.Create(
            new RabbitMqMessagingOptions
            {
                HostName = "localhost",
                Port = 5672,
                UserName = "test_user",
                Password = "test_pass",
                ExchangeName = "test.exchange",
                ConnectionFactoryOptions = factory =>
                {
                    // Configure factory to fail on connection
                    factory.AutomaticRecoveryEnabled = false;
                },
            }
        );

        await using var pool = new ConnectionChannelPool(_logger, options);
        var sut = (IConnectionChannelPool)pool;

        // when/Then - should fail but not exhaust semaphore
        await sut.Invoking(p => p.Rent()).Should().ThrowAsync<Exception>();
        await sut.Invoking(p => p.Rent()).Should().ThrowAsync<Exception>();

        // Verify pool is not exhausted after exceptions
        await sut.Invoking(p => p.Rent()).Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task should_not_exhaust_pool_after_multiple_exceptions()
    {
        // given - use a loopback port that nothing listens on so the connect fails with
        // ECONNREFUSED in microseconds. The previous host "invalid-host" went through DNS,
        // which under load (search-domain timeouts) easily exceeded the 5s budget because
        // ConnectionChannelPool serializes the underlying connect via _connectionLock.
        var options = Options.Create(
            new RabbitMqMessagingOptions
            {
                HostName = "127.0.0.1",
                Port = 1,
                UserName = "test_user",
                Password = "test_pass",
                ExchangeName = "test.exchange",
            }
        );

        await using var pool = new ConnectionChannelPool(_logger, options);
        var sut = (IConnectionChannelPool)pool;

        // when - force multiple exceptions (up to pool size of 15)
        var rentTasks = Enumerable.Range(0, 20).Select(_ => sut.Rent(AbortToken)).ToList();
        var allRentTasks = Task.WhenAll(rentTasks);

        // then - all should complete (with failures) without deadlock within timeout
        var failure = await allRentTasks.Invoking(static task => task.Bounded()).Should().ThrowAsync<Exception>();
        failure.Which.Should().NotBeOfType<TimeoutException>("every rent must fail on its own instead of hanging");

        // Verify pool is still usable
        await sut.Invoking(p => p.Rent()).Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task should_not_over_release_semaphore_when_rented_and_returned_through_interface()
    {
        // given - a channel pre-seeded into the pool so interface Rent() can hand it out without a
        // real broker. The interface Rent acquires _poolSemaphore; the interface Return releases it.
        // Each rent/return cycle must be balanced.
        await using var pool = new ConnectionChannelPool(_logger, _rabbitOptions);
        var sut = (IConnectionChannelPool)pool;
        var channel = Substitute.For<IChannel>();
        channel.IsOpen.Returns(true);

        // seed the pool so Rent() dequeues this channel instead of opening a connection
        pool.Return(channel);

        // when - cycle Rent+Return more times than the pool size (_DefaultPoolSize = 15).
        // Pre-fix, Return released the semaphore without Rent acquiring it, so after 15 returns the
        // semaphore over-released and threw SemaphoreFullException.
        var act = async () =>
        {
            for (var i = 0; i < 30; i++)
            {
                var rented = await sut.Rent(AbortToken);
                sut.Return(rented);
            }
        };

        // then - no over-release, and the pool stays usable for one more cycle
        await act.Should().NotThrowAsync();

        var last = await sut.Rent(AbortToken);
        sut.Return(last).Should().BeTrue();
    }

    [Fact]
    public async Task should_hand_out_no_more_channels_at_once_than_the_configured_pool_size()
    {
        // given - a pool of one with a channel seeded so Rent needs no broker
        var options = Options.Create(
            new RabbitMqMessagingOptions
            {
                HostName = "localhost",
                Port = 5672,
                UserName = "test_user",
                Password = "test_pass",
                ExchangeName = "test.exchange",
                ChannelPoolSize = 1,
            }
        );
        await using var pool = new ConnectionChannelPool(_logger, options);
        var sut = (IConnectionChannelPool)pool;
        var channel = Substitute.For<IChannel>();
        channel.IsOpen.Returns(true);
        pool.Return(channel);

        var first = await sut.Rent(AbortToken);

        // when
        var second = sut.Rent(AbortToken);
        sut.Return(first);

        // then: a pool that handed out a second channel while the first was out would open a connection instead of
        // waiting for the returned one
        var rented = await second.Bounded();
        rented.Should().BeSameAs(first);
        sut.Return(rented);
    }

    [Fact]
    public void should_not_pool_more_idle_channels_than_the_configured_pool_size()
    {
        // given
        var options = Options.Create(
            new RabbitMqMessagingOptions
            {
                HostName = "localhost",
                Port = 5672,
                UserName = "test_user",
                Password = "test_pass",
                ExchangeName = "test.exchange",
                ChannelPoolSize = 2,
            }
        );
        using var pool = new ConnectionChannelPool(_logger, options);
        var channels = Enumerable
            .Range(0, 3)
            .Select(_ =>
            {
                var channel = Substitute.For<IChannel>();
                channel.IsOpen.Returns(true);

                return channel;
            })
            .ToList();

        // when
        var results = channels.ConvertAll(pool.Return);

        // then
        results.Should().Equal(true, true, false);
    }

    [Fact]
    public async Task should_complete_async_disposal()
    {
        // given
        var pool = new ConnectionChannelPool(_logger, _rabbitOptions);

        // when & then - dispose asynchronously, then verify no exceptions
        await pool.DisposeAsync();
    }

    [Fact]
    public async Task should_dispose_channels_on_async_disposal()
    {
        // given
        await using var pool = new ConnectionChannelPool(_logger, _rabbitOptions);
        var channel1 = Substitute.For<IChannel>();
        var channel2 = Substitute.For<IChannel>();
        channel1.IsOpen.Returns(true);
        channel2.IsOpen.Returns(true);

        pool.Return(channel1);
        pool.Return(channel2);

        // when
        await pool.DisposeAsync();

        // then
        await channel1.Received(1).DisposeAsync();
        await channel2.Received(1).DisposeAsync();
    }

    [Fact]
    public void should_not_return_channel_to_pool_when_max_size_exceeded()
    {
        // given
        var pool = new ConnectionChannelPool(_logger, _rabbitOptions);

        // Dispose sets _maxSize to 0
        pool.Dispose();

        var channel = Substitute.For<IChannel>();
        channel.IsOpen.Returns(true);

        // when
        var result = pool.Return(channel);

        // then
        result.Should().BeFalse();
        channel.Received(1).Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_dispose_a_channel_returned_after_the_pool_was_disposed_without_throwing(
        bool disposeAsynchronously
    )
    {
        // given - a publish rented a channel, then the host stopped and disposed the pool while the publish ran
        var pool = new ConnectionChannelPool(_logger, _rabbitOptions);
        var sut = (IConnectionChannelPool)pool;
        var channel = Substitute.For<IChannel>();
        channel.IsOpen.Returns(true);
        pool.Return(channel);
        var rented = await sut.Rent(AbortToken);

        if (disposeAsynchronously)
        {
            await pool.DisposeAsync();
        }
        else
        {
            pool.Dispose();
        }

        // when - the publish returns its channel
        var returned = true;
        var act = () => returned = sut.Return(rented);

        // then - the caller sees no disposal error, and the channel is closed instead of pooled
        act.Should().NotThrow();
        returned.Should().BeFalse();
        rented.Received(1).Dispose();
    }

    [Fact]
    public void should_not_enqueue_closed_channel_on_return()
    {
        // given
        using var pool = new ConnectionChannelPool(_logger, _rabbitOptions);
        var channel = Substitute.For<IChannel>();
        channel.IsOpen.Returns(false);

        // when
        var result = pool.Return(channel);

        // then - closed channel should not be returned to pool
        result.Should().BeFalse();
    }

    [Fact]
    public void should_expose_correct_exchange_name()
    {
        // given
        var options = Options.Create(
            new RabbitMqMessagingOptions
            {
                HostName = "localhost",
                Port = 5672,
                UserName = "test_user",
                Password = "test_pass",
                ExchangeName = "custom.exchange",
            }
        );

        // when
        using var pool = new ConnectionChannelPool(_logger, options);

        // then
        pool.Exchange.Should().Be("custom.exchange");
    }

    [Fact]
    public void should_apply_configured_port_to_cluster_hosts_without_inline_ports_and_preserve_inline_ports()
    {
        var factory = new ConnectionFactory { Port = 5673 };

        var endpoints = ConnectionChannelPool.ParseClusterEndpoints(
            factory,
            "192.168.1.111, 192.168.1.112:5674, [::1], [::2]:5675"
        );

        endpoints.Should().HaveCount(4);
        endpoints[0].HostName.Should().Be("192.168.1.111");
        endpoints[0].Port.Should().Be(5673);
        endpoints[1].HostName.Should().Be("192.168.1.112");
        endpoints[1].Port.Should().Be(5674);
        endpoints[2].HostName.Should().Be("::1");
        endpoints[2].Port.Should().Be(5673);
        endpoints[3].HostName.Should().Be("::2");
        endpoints[3].Port.Should().Be(5675);
    }

    [Fact]
    public async Task should_evict_faulted_publish_queue_check_when_sole_waiter_cancels_before_it_fails()
    {
        var checkStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failFirstCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;

        var connection = Substitute.For<IConnection>();
        connection.IsOpen.Returns(true);
        connection
            .CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var attempt = Interlocked.Increment(ref attempts);
                var channel = Substitute.For<IChannel>();
                if (attempt == 1)
                {
                    channel
                        .ExchangeDeclarePassiveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                        .Returns(async _ =>
                        {
                            checkStarted.TrySetResult();
                            await failFirstCheck.Task;
                            throw new InvalidOperationException("transient broker failure");
                        });
                }

#pragma warning disable CA2025 // False positive: the pool awaits the completed task before it owns and disposes the channel.
                return Task.FromResult(channel);
#pragma warning restore CA2025
            });

#pragma warning disable CA2025 // False positive: the pool awaits the completed factory task before it owns and disposes the connection.
        await using var pool = new ConnectionChannelPool(_logger, _rabbitOptions, _ => Task.FromResult(connection));
#pragma warning restore CA2025

        using var cts = new CancellationTokenSource();
        var first = pool.EnsureQueueForPublishAsync("orders", cts.Token);
        await checkStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        pool.TryGetInFlightPublishQueueCheck("orders", out var inFlight).Should().BeTrue();
        await cts.CancelAsync();

        await FluentActions.Awaiting(() => first).Should().ThrowAsync<OperationCanceledException>();

        // Fail the orphaned check after the sole waiter already gave up, and wait for it to finish.
        failFirstCheck.SetResult();
        await FluentActions.Awaiting(() => inFlight!).Should().ThrowAsync<InvalidOperationException>();

        // Next caller must start a fresh check and succeed instead of joining the stale faulted task.
        await pool.EnsureQueueForPublishAsync("orders", AbortToken);
        Volatile.Read(ref attempts).Should().Be(2);
    }

    [Fact]
    public async Task should_dispose_newly_created_channel_when_lane_exchange_check_fails()
    {
        var connection = Substitute.For<IConnection>();
        connection.IsOpen.Returns(true);
        var channel = Substitute.For<IChannel>();
        channel
            .ExchangeDeclarePassiveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => Task.FromException(new TimeoutException("exchange check timed out")));
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>()).Returns(channel);

#pragma warning disable CA2025 // False positive: the pool awaits the completed factory task before it owns and disposes the connection.
        await using var pool = new ConnectionChannelPool(_logger, _rabbitOptions, _ => Task.FromResult(connection));
#pragma warning restore CA2025
        var sut = (IConnectionChannelPool)pool;

        await sut.Invoking(p => p.Rent(AbortToken)).Should().ThrowAsync<TimeoutException>();

        await channel.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task should_not_hand_out_closed_pooled_channel_on_rent()
    {
        var closedChannel = Substitute.For<IChannel>();
        closedChannel.IsOpen.Returns(true);
        var freshChannel = Substitute.For<IChannel>();
        freshChannel.IsOpen.Returns(true);

        var connection = Substitute.For<IConnection>();
        connection.IsOpen.Returns(true);
        connection
            .CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(freshChannel);

#pragma warning disable CA2025 // False positive: the pool awaits the completed factory task before it owns and disposes the connection.
        await using var pool = new ConnectionChannelPool(_logger, _rabbitOptions, _ => Task.FromResult(connection));
#pragma warning restore CA2025
        var sut = (IConnectionChannelPool)pool;

        pool.Return(closedChannel).Should().BeTrue();
        closedChannel.IsOpen.Returns(false);

        var rented = await sut.Rent(AbortToken);

        rented.Should().BeSameAs(freshChannel);
        await closedChannel.Received(1).DisposeAsync();
        sut.Return(rented);
    }

    [Fact]
    public async Task should_not_hide_rent_failure_behind_object_disposed_when_pool_disposes_concurrently()
    {
        var connectStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failConnect = new TaskCompletionSource<IConnection>(TaskCreationOptions.RunContinuationsAsynchronously);

        var pool = new ConnectionChannelPool(_logger, _rabbitOptions, _ =>
        {
            connectStarted.TrySetResult();
            return failConnect.Task;
        });
        var sut = (IConnectionChannelPool)pool;

        var rentTask = sut.Rent(AbortToken);
        await connectStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        await pool.DisposeAsync();
        failConnect.SetException(new InvalidOperationException("primary connect failure"));

        await FluentActions
            .Awaiting(() => rentTask)
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("primary connect failure");
    }

    [Fact]
    public async Task should_dispose_in_flight_connection_without_throwing_from_lock_release_when_pool_disposes_concurrently()
    {
        var connectStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completeConnect = new TaskCompletionSource<IConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateConnection = Substitute.For<IConnection>();
        lateConnection.IsOpen.Returns(true);

        var pool = new ConnectionChannelPool(_logger, _rabbitOptions, _ =>
        {
            connectStarted.TrySetResult();
            return completeConnect.Task;
        });

        var connectTask = pool.GetConnectionAsync(AbortToken);
        await connectStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        await pool.DisposeAsync();
        completeConnect.SetResult(lateConnection);

        await FluentActions.Awaiting(() => connectTask).Should().ThrowAsync<ObjectDisposedException>();
        await lateConnection.Received(1).DisposeAsync();
    }
}
