// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Redis;
using Headless.Messaging.Transport;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Tests;

// ReSharper disable DisposeOnUsingVariable
/// <summary>
/// Unit tests for <see cref="RedisConsumerClient"/>.
/// </summary>
public sealed class RedisConsumerClientTests : TestBase
{
    private readonly IRedisStreamManager _mockStreamManager = Substitute.For<IRedisStreamManager>();

    private readonly IOptions<RedisMessagingOptions> _options = Options.Create(
        new RedisMessagingOptions { Configuration = ConfigurationOptions.Parse("localhost:6379") }
    );

    [Fact]
    public async Task should_return_correct_broker_address()
    {
        await using var client = _CreateClient("test-group");

        var address = client.BrokerAddress;

        address.Name.Should().Be("redis");
        address.Endpoint.Should().Be("localhost:6379");
    }

    [Fact]
    public async Task should_create_no_consumer_group_when_subscribing_to_the_deployed_topology()
    {
        await using var client = _CreateClient("my-group");

        await client.SubscribeAsync(["messageName-1", "messageName-2"], AbortToken);

        // resources provision creates the groups; the host only reads them
        await _mockStreamManager
            .DidNotReceiveWithAnyArgs()
            .CreateStreamWithConsumerGroupAsync(default!, default!, AbortToken);
    }

    [Theory]
    [InlineData(MessageLane.Queue, "my-group", "headless:messaging:queue:")]
    [InlineData(MessageLane.Bus, "billing", "headless:messaging:bus:")]
    public async Task should_create_lane_qualified_consumer_groups_when_provisioning_topology(
        MessageLane lane,
        string group,
        string expectedPrefix
    )
    {
        await using var client = _CreateClient(group, lane: lane, provisionsTopology: true);

        await client.SubscribeAsync(["messageName-1", "messageName-2"], AbortToken);

        await _mockStreamManager
            .Received(1)
            .CreateStreamWithConsumerGroupAsync($"{expectedPrefix}messageName-1", group, AbortToken);
        await _mockStreamManager
            .Received(1)
            .CreateStreamWithConsumerGroupAsync($"{expectedPrefix}messageName-2", group, AbortToken);
    }

    [Fact]
    public async Task should_be_ready_once_the_first_group_read_reaches_the_server()
    {
        // given a pending read that fails once, then reaches the server
        var firstRead = _Signal();
        var release = _Signal();
        _StubGroupReads(pending: onRead => _ReadsAfterOneFailure(onRead, firstRead, release));
        await using var client = await _SubscribeClientAsync();

        // when & then - a failed read proves nothing about the group; the first one that reaches it does
        await _ListenDuringAsync(client, async () =>
        {
            await firstRead.Task.Bounded();
            var readyBeforeSuccess = client.WaitUntilReadyAsync(AbortToken).AsTask();
            readyBeforeSuccess.IsCompleted.Should().BeFalse();
            release.TrySetResult();
            await readyBeforeSuccess.Bounded();
        });
    }

    [Fact]
    public async Task should_fail_readiness_naming_resources_provision_when_the_consumer_group_is_missing()
    {
        var missing = new ResourceProvisioningException("Run 'resources provision'");
        _StubGroupReads(pending: _ => _FaultingReads(missing));
        await using var client = await _SubscribeClientAsync();

        var listen = () => client.ListeningAsync(TimeSpan.FromMilliseconds(10), AbortToken).Bounded();
        var ready = () => client.WaitUntilReadyAsync(AbortToken).AsTask().Bounded();

        await listen.Should().ThrowExactlyAsync<ResourceProvisioningException>();
        (await ready.Should().ThrowExactlyAsync<ResourceProvisioningException>()).Which.Should().BeSameAs(missing);
    }

    [Fact]
    public async Task should_start_every_instance_reads_at_stream_tails_without_creating_a_consumer_group()
    {
        var tails = new[]
        {
            new StreamPosition("headless:messaging:bus:orders.created", "5-0"),
            new StreamPosition("headless:messaging:bus:orders.cancelled", StreamPosition.Beginning),
        };
        _StubEveryInstanceReads(stream: "", tails: tails);
        await using var client = await _SubscribeEveryInstanceAsync(topics: ["orders.created", "orders.cancelled"]);

        await _ListenDuringAsync(client);

        await _mockStreamManager
            .Received(1)
            .GetStreamTailPositionsAsync(
                Arg.Is<string[]>(x =>
                    x.SequenceEqual(
                        new[] { "headless:messaging:bus:orders.created", "headless:messaging:bus:orders.cancelled" }
                    )
                ),
                Arg.Any<CancellationToken>()
            );
        _mockStreamManager
            .Received(1)
            .PollStreamsFromAsync(
                tails,
                TimeSpan.FromMilliseconds(10),
                Arg.Any<Action<Exception?>?>(),
                Arg.Any<Func<CancellationToken, ValueTask>?>(),
                Arg.Any<CancellationToken>()
            );
        await _mockStreamManager
            .DidNotReceiveWithAnyArgs()
            .CreateStreamWithConsumerGroupAsync(default!, default!, AbortToken);
        _mockStreamManager
            .DidNotReceiveWithAnyArgs()
            .PollStreamsLatestMessagesAsync(default!, default!, default!, default, default, default, AbortToken);
        await client.WaitUntilReadyAsync(AbortToken);
    }

    [Fact]
    public async Task should_hand_every_instance_delivery_to_the_core_and_never_acknowledge_it()
    {
        const string stream = "headless:messaging:bus:orders.created";
        _StubEveryInstanceReads(stream, message: new RedisStreamMessages(stream, [_ValidEntry("1-0")]));
        var delivered = _Signal<object?>();
        await using var client = await _SubscribeEveryInstanceAsync(
            onMessage: (_, s) =>
            {
                delivered.TrySetResult(s);
                return Task.CompletedTask;
            }
        );

        var sender = await _ListenAndWaitAsync(client, async () =>
        {
            var delivery = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
            await client.CommitAsync(delivery, AbortToken);
            await client.RejectAsync(delivery, AbortToken);
            return delivery;
        });

        sender.Should().Be(new RedisEveryInstanceDelivery(stream, "1-0"));
        await _mockStreamManager.DidNotReceiveWithAnyArgs().Ack(default!, default!, default!, AbortToken);
    }

    [Fact]
    public async Task should_stamp_stream_key_as_transport_address_when_wire_header_spoofs_it()
    {
        const string stream = "headless:messaging:bus:orders.created";
        var spoofedEntry = new StreamEntry(
            "1-0",
            [
                new NameValueEntry(
                    "headers",
                    $$"""{"{{Headers.MessageId}}":"{{Guid.NewGuid():N}}","{{Headers.MessageName}}":"orders.created","{{Headers.TransportAddress}}":"wire-spoofed"}"""
                ),
                new NameValueEntry("body", "payload"u8.ToArray()),
            ]
        );
        _StubEveryInstanceReads(stream, message: new RedisStreamMessages(stream, [spoofedEntry]));
        var delivered = _Signal<TransportMessage>();
        await using var client = await _SubscribeEveryInstanceAsync(
            onMessage: (m, _) =>
            {
                delivered.TrySetResult(m);
                return Task.CompletedTask;
            }
        );

        var message = await _ListenAndWaitAsync(client, () =>
            delivered.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken)
        );

        message.Headers[Headers.TransportAddress].Should().Be(stream);
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(2, false)]
    public async Task should_raise_the_reestablished_signal_before_dispatch_when_an_every_instance_read_gap_reaches_half_the_stream_age(
        int gapMinutes,
        bool expectSignal
    )
    {
        // given a read, then a failed read, then a successful one after the gap (EveryInstanceStreamMaxAge is 5 minutes)
        const string stream = "headless:messaging:bus:orders.created";
        var timeProvider = new FakeTimeProvider();
        _StubEveryInstanceReads(stream, reads: onRead =>
            _ReadsAfterGap(
                onRead,
                timeProvider,
                TimeSpan.FromMinutes(gapMinutes),
                new RedisStreamMessages(stream, [_ValidEntry("2-0")])
            )
        );
        var events = new ConcurrentQueue<string>();
        var delivered = _Signal();
        await using var client = await _SubscribeEveryInstanceAsync(
            onMessage: (_, _) =>
            {
                events.Enqueue("delivered");
                delivered.TrySetResult();
                return Task.CompletedTask;
            },
            timeProvider: timeProvider
        );
        client.AttachReestablishedCallback(_ =>
        {
            events.Enqueue("reestablished");
            return Task.CompletedTask;
        });

        await _ListenDuringAsync(client, () => delivered.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken));

        events.Should().Equal(expectSignal ? ["reestablished", "delivered"] : ["delivered"]);
    }

    [Fact]
    public async Task should_propagate_exact_token_when_subscribing()
    {
        await using var client = _CreateClient("my-group", provisionsTopology: true);
        using var cts = new CancellationTokenSource();

        await client.SubscribeAsync(["orders"], cts.Token);

        await _mockStreamManager
            .Received(1)
            .CreateStreamWithConsumerGroupAsync("headless:messaging:queue:orders", "my-group", cts.Token);
    }

    [Fact]
    public async Task should_throw_when_subscribing_to_null_topics()
    {
        await using var client = _CreateClient("test-group");

        var action = async () => await client.SubscribeAsync(null!, AbortToken);
        await action.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_acknowledge_message_on_commit()
    {
        await using var client = _CreateClient("test-group");
        var sender = ("test-stream", "test-group", "1234567-0");

        await client.CommitAsync(sender, AbortToken);

        await _mockStreamManager
            .Received(1)
            .Ack("test-stream", "test-group", "1234567-0", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_complete_reject_and_leave_entries_pending_for_the_claim_pass()
    {
        await using var client = _CreateClient("test-group");
        var sender = new RedisConsumerDelivery("test-stream", "test-group", "1234567-0");

        await client.RejectAsync(null, AbortToken);
        await client.RejectAsync(sender, AbortToken);
        await client
            .RejectAsync(sender, TimeSpan.FromMinutes(5), AbortToken)
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // rejected entries stay pending for PendingClaimMinIdleTime; delayed reject releases immediately
        _mockStreamManager.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_read_under_the_leased_name_and_claim_after_the_configured_min_idle_time()
    {
        var options = Options.Create(
            new RedisMessagingOptions
            {
                Configuration = ConfigurationOptions.Parse("localhost:6379"),
                PendingClaimMinIdleTime = TimeSpan.FromSeconds(42),
            }
        );
        var lease = await _Names(new InMemoryConsumerNameLeases())
            .AcquireAsync(MessageLane.Queue, "orders", AbortToken);
        _StubGroupReads();
        await using var client = await _SubscribeClientAsync(options: options, consumerName: lease);

        await _ListenDuringAsync(client);

        _mockStreamManager
            .Received(1)
            .PollStreamsPendingMessagesAsync(
                Arg.Any<string[]>(),
                "orders",
                "orders:host-a:0",
                Arg.Any<TimeSpan>(),
                Arg.Any<Action<Exception?>?>(),
                Arg.Any<CancellationToken>()
            );
        _mockStreamManager
            .Received(1)
            .PollStreamsStalePendingMessagesAsync(
                Arg.Any<string[]>(),
                "orders",
                "orders:host-a:0",
                TimeSpan.FromSeconds(42),
                Arg.Any<TimeSpan>(),
                Arg.Any<Action<Exception?>?>(),
                Arg.Any<Func<CancellationToken, ValueTask>?>(),
                Arg.Any<CancellationToken>()
            );
        _mockStreamManager
            .Received(1)
            .PollStreamsLatestMessagesAsync(
                Arg.Any<string[]>(),
                "orders",
                "orders:host-a:0",
                Arg.Any<TimeSpan>(),
                Arg.Any<Action<Exception?>?>(),
                Arg.Any<Func<CancellationToken, ValueTask>?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_release_the_consumer_name_once_shut_down()
    {
        var names = _Names(new InMemoryConsumerNameLeases());
        await using var client = _CreateClient(
            consumerName: await names.AcquireAsync(MessageLane.Queue, "orders", AbortToken)
        );

        await using var whileLive = await names.AcquireAsync(MessageLane.Queue, "orders", AbortToken);
        await client.ShutdownAsync(TimeSpan.FromSeconds(1), AbortToken);
        await using var afterShutdown = await names.AcquireAsync(MessageLane.Queue, "orders", AbortToken);

        whileLive.Name.Should().Be("orders:host-a:1");
        afterShutdown.Name.Should().Be("orders:host-a:0");
    }

    [Fact]
    public async Task should_stop_reading_and_fail_listening_when_another_client_takes_its_name()
    {
        var leases = new InMemoryConsumerNameLeases();
        var time = new FakeTimeProvider();
        var staleStopped = _Signal();
        var newStopped = _Signal();
        _StubGroupReads(
            stale: _ => _ReadsUntilCancelled(staleStopped, AbortToken),
            latest: _ => _ReadsUntilCancelled(newStopped, AbortToken)
        );
        await using var client = await _SubscribeClientAsync(
            consumerName: await _Names(leases, time).AcquireAsync(MessageLane.Queue, "orders", AbortToken)
        );
        var listening = client.ListeningAsync(TimeSpan.FromMilliseconds(10), AbortToken).AsTask();

        // the lease expired during an outage and another process took the name
        leases.GiveToAnotherClient("headless:messaging:consumers:queue:orders:host-a:0");
        time.Advance(RedisConsumerNames.RenewEvery);

        await FluentActions
            .Awaiting(() => listening.Bounded())
            .Should()
            .ThrowExactlyAsync<InvalidOperationException>()
            .WithMessage("*orders:host-a:0*lost the lease*");
        await staleStopped.Task.Bounded();
        await newStopped.Task.Bounded();
    }

    [Fact]
    public async Task should_drain_an_in_flight_handler_before_shutdown_completes()
    {
        var handlerStarted = _Signal();
        var releaseHandler = _Signal();
        var handlerFinished = false;
        _StubGroupReads(pendingMessage: _QueueBatch());
        await using var client = await _SubscribeClientAsync(
            onMessage: async (_, _) =>
            {
                handlerStarted.TrySetResult();
                await releaseHandler.Task.Bounded();
                handlerFinished = true;
            }
        );
        await _ListenDuringAsync(client, () => handlerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken));

        var shutdown = client.ShutdownAsync(TimeSpan.FromSeconds(5), AbortToken).AsTask();
        var completedBeforeRelease = shutdown.IsCompleted;
        releaseHandler.SetResult();
        await shutdown.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        completedBeforeRelease.Should().BeFalse();
        handlerFinished.Should().BeTrue();
    }

    [Fact]
    public async Task should_stop_the_read_loop_before_disposing_when_shutdown_begins_without_cancellation()
    {
        var readEntered = _Signal();
        var completeRead = _Signal();
        var handled = false;
        _StubGroupReads(latest: _ => _DelayedMessages(readEntered, completeRead.Task, _QueueBatch()));
        var logger = new CapturingLogger<RedisConsumerClient>();
        var timeProvider = new TimerSignalingFakeTimeProvider();
        await using var client = await _SubscribeClientAsync(
            onMessage: (_, _) =>
            {
                handled = true;
                return Task.CompletedTask;
            },
            logger: logger,
            timeProvider: timeProvider
        );
        var listening = client.ListeningAsync(TimeSpan.FromMilliseconds(10), AbortToken).AsTask();
        await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        var shutdown = client.ShutdownAsync(TimeSpan.FromSeconds(30), AbortToken).AsTask();

        // A shutdown that waits for the read loop arms the drain's timeout timer and then stays pending; one that does
        // not finishes without ever arming it. Exactly one of the two happens, so no wait is needed to tell them apart.
        var drainWaiting = timeProvider.WaitForTimerAsync(dueTime => dueTime != Timeout.InfiniteTimeSpan, AbortToken);
        var completedBeforeRead = await Task.WhenAny(shutdown, drainWaiting) == shutdown;
        completeRead.SetResult();
        await shutdown.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await listening.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        completedBeforeRead.Should().BeFalse("shutdown waits for the read loop before it disposes the semaphore");
        handled.Should().BeFalse("an entry read after shutdown began stays pending for the claim");
        logger.Entries.Should().NotContain(log => log.EventId == 3007, "the loop never touches a disposed semaphore");
    }

    [Fact]
    public async Task should_bound_shutdown_when_a_handler_never_finishes()
    {
        var handlerStarted = _Signal();
        var neverReleased = _Signal();
        _StubGroupReads(pendingMessage: _QueueBatch());
        var logger = new CapturingLogger<RedisConsumerClient>();
        await using var client = await _SubscribeClientAsync(
            onMessage: async (_, _) =>
            {
                handlerStarted.TrySetResult();
                await neverReleased.Task.Bounded();
            },
            logger: logger
        );
        await _ListenDuringAsync(client, () => handlerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken));

        try
        {
            await client
                .ShutdownAsync(TimeSpan.FromMilliseconds(100), AbortToken)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

            logger.Entries.Should().Contain(log => log.EventId == 3008);
        }
        finally
        {
            neverReleased.SetResult();
        }
    }

    [Fact]
    public async Task should_not_report_an_incomplete_close_when_the_consumer_name_holds_no_lease()
    {
        var logger = new CapturingLogger<RedisConsumerClient>();
        await using var client = _CreateClient(logger: logger, consumerName: RedisConsumerNameLease.Unleased("host-a"));

        await client.ShutdownAsync(TimeSpan.Zero, AbortToken);

        logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task should_return_within_the_timeout_when_releasing_the_consumer_name_hangs()
    {
        // given: a server that never answers the release of the consumer's name
        var time = new TimerSignalingFakeTimeProvider();
        var serverAnswered = _Signal();
        var releasing = _Signal();
        var streams = new InMemoryConsumerNameLeases().Streams();
        streams
            .ReleaseConsumerNameLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                releasing.TrySetResult();
                return serverAnswered.Task;
            });
        var names = new RedisConsumerNames("host-a", "", streams, Logger, time);
        var logger = new CapturingLogger<RedisConsumerClient>();
        await using var client = _CreateClient(
            logger: logger,
            timeProvider: time,
            consumerName: await names.AcquireAsync(MessageLane.Queue, "orders", AbortToken)
        );
        var timeout = TimeSpan.FromSeconds(5);
        var budgetArmed = time.WatchForTimer(timeout);

        // when
        var shutdown = client.ShutdownAsync(timeout, AbortToken).AsTask();
        await releasing.Task.Bounded();

        // then
        try
        {
            await budgetArmed.Bounded();
            time.Advance(timeout);
            await shutdown.Bounded();
            logger.Entries.Should().ContainSingle(log => log.EventId == 3025);
        }
        finally
        {
            serverAnswered.SetResult();
        }
    }

    [Theory]
    [InlineData("latest")]
    [InlineData("stale")]
    [InlineData("every-instance")]
    public async Task should_end_listening_with_the_fault_and_stop_sibling_reads_when_a_read_loop_faults(string loop)
    {
        var siblingStopped = _Signal();
        var fault = new InvalidOperationException($"{loop} read failed");

        if (string.Equals(loop, "latest", StringComparison.Ordinal))
        {
            _StubGroupReads(
                stale: _ => _ReadsUntilCancelled(siblingStopped, AbortToken),
                latest: _ => _FaultingReads(fault)
            );
        }
        else if (string.Equals(loop, "stale", StringComparison.Ordinal))
        {
            _StubGroupReads(
                stale: _ => _FaultingReads(fault),
                latest: _ => _ReadsUntilCancelled(siblingStopped, AbortToken)
            );
        }
        else
        {
            _StubEveryInstanceReads("headless:messaging:bus:orders.created", reads: _ => _FaultingReads(fault));
        }

        var isEveryInstance = string.Equals(loop, "every-instance", StringComparison.Ordinal);
        await using var client = isEveryInstance ? await _SubscribeEveryInstanceAsync() : await _SubscribeClientAsync();

        var act = () => client.ListeningAsync(TimeSpan.FromMilliseconds(10), AbortToken).Bounded();

        await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage(fault.Message);
        if (!isEveryInstance)
        {
            await siblingStopped.Task.Bounded();
        }
    }

    [Fact]
    public async Task should_stop_listening_when_the_reads_end_without_being_cancelled()
    {
        _StubGroupReads();
        await using var client = await _SubscribeClientAsync();

        await client.ListeningAsync(TimeSpan.FromMilliseconds(10), AbortToken).AsTask().Bounded();

        // listening returns while its token is not cancelled, which the consumer register reads as a failure
        AbortToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task should_stop_both_reads_and_report_no_fault_when_listening_is_cancelled()
    {
        var staleStopped = _Signal();
        var newStopped = _Signal();
        _StubGroupReads(
            stale: _ => _ReadsUntilCancelled(staleStopped, AbortToken),
            latest: _ => _ReadsUntilCancelled(newStopped, AbortToken)
        );
        var logger = new CapturingLogger<RedisConsumerClient>();
        await using var client = await _SubscribeClientAsync(logger: logger);

        await _ListenDuringAsync(client);

        await staleStopped.Task.Bounded();
        await newStopped.Task.Bounded();
        logger.Entries.Should().NotContain(log => log.Exception != null);
    }

    [Fact]
    public async Task should_sanitize_malformed_entry_across_diagnostic_surfaces()
    {
        const string secret = "sentinel-secret-value";
        var entry = new StreamEntry(
            "1234567-0",
            [new NameValueEntry("headers", $"{{\"secret\":\"{secret}"), new NameValueEntry("body", secret)]
        );
        _StubGroupReads(pendingMessage: new RedisStreamMessages("test-stream", [entry]));

        var consumeError = _Signal<RedisMessagingOptions.ConsumeErrorContext>();
        var transportLog = _Signal<LogMessageEventArgs>();
        var options = Options.Create(
            new RedisMessagingOptions
            {
                Configuration = ConfigurationOptions.Parse("localhost:6379"),
                OnConsumeError = ctx =>
                {
                    consumeError.TrySetResult(ctx);
                    return Task.CompletedTask;
                },
            }
        );
        var logger = new CapturingLogger<RedisConsumerClient>();
        await using var client = await _SubscribeClientAsync(
            topics: ["test-stream"],
            onLog: args => transportLog.TrySetResult(args),
            subscriptionName: "test-group",
            concurrency: 0,
            options: options,
            logger: logger
        );

        var (context, logArgs) = await _ListenAndWaitAsync(
            client,
            async () =>
                (
                    await consumeError.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken),
                    await transportLog.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken)
                ),
            TimeSpan.Zero
        );

        context.Entry.Should().NotBeNull();
        context.Entry.Value.Id.Should().Be(entry.Id);
        context.Entry.Value.Values.Should().BeEmpty();
        context.Exception.ToString().Should().NotContain(secret);
        logArgs.Reason.Should().NotContain(secret);
        logger.Entries.Should().NotBeEmpty();
        logger.Entries.Select(log => log.Message).Should().AllSatisfy(message => message.Should().NotContain(secret));
        var malformedEntryLog = logger.Entries.Should().ContainSingle(log => log.EventId == 3004).Which;
        malformedEntryLog.Exception.Should().NotBeNull();
        malformedEntryLog.Exception!.ToString().Should().NotContain(secret);
        await _mockStreamManager
            .Received(1)
            .Ack("test-stream", "test-group", entry.Id.ToString(), CancellationToken.None);
    }

    [Fact]
    public async Task should_acknowledge_and_report_an_entry_past_its_delivery_budget_without_handling_it()
    {
        // given: a claim returned one entry past its budget beside one still within it
        var withinBudget = _ValidEntry("2-0");
        _StubGroupReads(stale: _ =>
            _Messages(
                new RedisStreamMessages(
                    "test-stream",
                    [withinBudget],
                    [new RedisExhaustedEntry("1-0", DeliveryCount: 11)]
                )
            )
        );
        var reports = new ConcurrentQueue<RedisMessagingOptions.ConsumeErrorContext>();
        var handled = new ConcurrentQueue<object?>();
        var withinBudgetHandled = _Signal();
        var options = Options.Create(
            new RedisMessagingOptions
            {
                Configuration = ConfigurationOptions.Parse("localhost:6379"),
                OnConsumeError = context =>
                {
                    reports.Enqueue(context);
                    return Task.CompletedTask;
                },
            }
        );
        var logger = new CapturingLogger<RedisConsumerClient>();
        await using var client = await _SubscribeClientAsync(
            topics: ["test-stream"],
            onMessage: (_, sender) =>
            {
                handled.Enqueue(sender);
                withinBudgetHandled.TrySetResult();
                return Task.CompletedTask;
            },
            subscriptionName: "test-group",
            concurrency: 0,
            options: options,
            logger: logger
        );

        // when
        await _ListenDuringAsync(client, () => withinBudgetHandled.Task.Bounded(), TimeSpan.Zero);

        // then: the exhausted entry is settled, reported once by id only, and never reaches a handler
        await _mockStreamManager.Received(1).Ack("test-stream", "test-group", "1-0", CancellationToken.None);
        var report = reports.Should().ContainSingle().Which;
        report.Entry!.Value.Id.Should().Be((RedisValue)"1-0");
        report.Entry.Value.Values.Should().BeEmpty();
        report.Exception.Message.Should().Contain("1-0").And.Contain("11 times");
        handled.Should().ContainSingle().Which.Should().BeOfType<RedisConsumerDelivery>().Which.Id.Should().Be("2-0");
        logger
            .Entries.Should()
            .ContainSingle(log => log.EventId == 3023)
            .Which.Message.Should()
            .Contain("1-0")
            .And.Contain("11 times");
    }

    [Fact]
    public async Task should_keep_reading_and_leave_an_entry_pending_when_acknowledging_it_past_its_budget_fails()
    {
        // given: a claim returned one entry past its budget, and acknowledging it fails
        _StubGroupReads(stale: _ =>
            _Messages(
                new RedisStreamMessages(
                    "test-stream",
                    [_ValidEntry("2-0")],
                    [new RedisExhaustedEntry("1-0", DeliveryCount: 11)]
                )
            )
        );
        _mockStreamManager
            .Ack("test-stream", "test-group", "1-0", CancellationToken.None)
            .Returns(
                Task.FromException(
                    new RedisConnectionException(
                        ConnectionFailureType.SocketFailure,
                        CommandFlags.None,
                        "XACK failed",
                        innerException: null
                    )
                )
            );
        var reports = new ConcurrentQueue<RedisMessagingOptions.ConsumeErrorContext>();
        var withinBudgetHandled = _Signal();
        var options = Options.Create(
            new RedisMessagingOptions
            {
                Configuration = ConfigurationOptions.Parse("localhost:6379"),
                OnConsumeError = context =>
                {
                    reports.Enqueue(context);
                    return Task.CompletedTask;
                },
            }
        );
        var logger = new CapturingLogger<RedisConsumerClient>();
        await using var client = await _SubscribeClientAsync(
            topics: ["test-stream"],
            onMessage: (_, _) =>
            {
                withinBudgetHandled.TrySetResult();
                return Task.CompletedTask;
            },
            subscriptionName: "test-group",
            concurrency: 0,
            options: options,
            logger: logger
        );

        // when
        await _ListenDuringAsync(client, () => withinBudgetHandled.Task.Bounded(), TimeSpan.Zero);

        // then: the read went on, and the entry was neither reported nor logged as given up on
        reports.Should().BeEmpty();
        logger.Entries.Should().NotContain(log => log.EventId == 3023);
        logger.Entries.Should().ContainSingle(log => log.EventId == 3024).Which.Message.Should().Contain("1-0");
    }

    // -------------------------------------------------------------------------
    // PauseAsync / ResumeAsync
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("PP")]
    [InlineData("R")]
    [InlineData("PR")]
    public async Task pause_and_resume_transitions_complete_without_error(string steps)
    {
        await using var client = _CreateClient("test-group");

        foreach (var step in steps)
        {
            await (step is 'P' ? client.PauseAsync(AbortToken) : client.ResumeAsync(AbortToken));
        }
    }

    [Fact]
    public async Task should_not_acknowledge_exhausted_entries_while_paused()
    {
        // given: a paused consumer receives a batch with an exhausted entry
        var batchYielded = _Signal();
        var ackCalled = _Signal();
        _mockStreamManager
            .Ack(default!, default!, default!, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                ackCalled.TrySetResult();
                return Task.CompletedTask;
            });

        async IAsyncEnumerable<IEnumerable<RedisStreamMessages>> staleWithExhausted()
        {
            batchYielded.TrySetResult();
            yield return
            [
                new RedisStreamMessages(
                    "headless:messaging:queue:orders.created",
                    [],
                    [new RedisExhaustedEntry("1-0", 11)]
                ),
            ];
            await Task.CompletedTask;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        _StubGroupReads(stale: _ => staleWithExhausted(), latest: _ => _ReadsUntilCancelled(_Signal(), cts.Token));
        await using var client = await _SubscribeClientAsync();
        await client.PauseAsync(AbortToken);

        // when: listening runs while paused
        var listening = client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask();
        try
        {
            // Let the consumer reach the exhausted entry while still paused.
            await batchYielded.Task.Bounded();
            ackCalled.Task.IsCompleted.Should().BeFalse();
            await _mockStreamManager.DidNotReceiveWithAnyArgs().Ack(default!, default!, default!, AbortToken);

            // Resuming allows the exhausted entry to be acknowledged.
            await client.ResumeAsync(AbortToken);
            await ackCalled.Task.Bounded();
        }
        finally
        {
            await cts.CancelAsync();
            await listening.Bounded();
        }
    }

    [Fact]
    public async Task should_exit_listening_cleanly_when_zero_timeout_shutdown_disposes_stop_reading_before_linking()
    {
        // given: ShutdownAsync(TimeSpan.Zero) runs right after ListeningAsync tracks itself and disposes _stopReading
        _StubGroupReads();
        await using var client = await _SubscribeClientAsync();
        client.ListeningTrackedHookForTest = () => client.ShutdownAsync(TimeSpan.Zero, AbortToken).AsTask();

        // when
        var act = () => client.ListeningAsync(TimeSpan.FromMilliseconds(10), AbortToken).AsTask();

        // then: exits cleanly instead of throwing ObjectDisposedException
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_keep_listening_when_acknowledging_a_malformed_entry_fails_on_sequential_consumer()
    {
        // given: concurrency 0 (sequential inline consumeAsync), malformed entry whose Ack fails, then a valid entry
        var malformed = new StreamEntry(
            "1-0",
            [new NameValueEntry("headers", "not-json"), new NameValueEntry("body", "x")]
        );
        var valid = _ValidEntry("2-0");
        var secondDelivered = _Signal();
        var logger = new CapturingLogger<RedisConsumerClient>();

        _mockStreamManager
            .Ack(default!, default!, "1-0", AbortToken)
            .ReturnsForAnyArgs(
                Task.FromException(
                    new RedisConnectionException(
                        ConnectionFailureType.SocketClosed,
                        CommandFlags.None,
                        "connection lost",
                        innerException: null,
                        CommandStatus.Unknown
                    )
                )
            );
        _StubGroupReads(
            pendingMessage: new RedisStreamMessages("headless:messaging:queue:orders.created", [malformed, valid])
        );

        await using var client = await _SubscribeClientAsync(
            concurrency: 0,
            onMessage: (_, _) =>
            {
                secondDelivered.TrySetResult();
                return Task.CompletedTask;
            },
            logger: logger
        );

        // when & then: the transient Ack failure must not kill ListeningAsync before the valid entry is delivered
        await _ListenDuringAsync(client, () => secondDelivered.Task.Bounded());
        logger.Entries.Should().ContainSingle(entry => entry.EventId == 3031);
    }

    [Fact]
    public async Task should_skip_null_stream_entries_and_deliver_following_entries()
    {
        // given: Redis 6.2 XAUTOCLAIM can return StreamEntry.Null for a deleted entry before a valid entry
        var valid = _ValidEntry("2-0");
        var validDelivered = _Signal();
        _StubGroupReads(
            pendingMessage: new RedisStreamMessages(
                "headless:messaging:queue:orders.created",
                [StreamEntry.Null, valid]
            )
        );

        await using var client = await _SubscribeClientAsync(concurrency: 0, onMessage: (_, _) =>
        {
            validDelivered.TrySetResult();
            return Task.CompletedTask;
        });

        // when & then: StreamEntry.Null is skipped instead of aborting _ConsumeMessages
        await _ListenDuringAsync(client, () => validDelivered.Task.Bounded());
    }

    [Fact]
    public async Task should_report_failed_reads_as_broker_unreachable_and_the_recovery_once_as_reachable()
    {
        // given a read loop that cannot reach Redis twice, then reads it on every later poll
        var allReadsConsumed = _Signal();
        var unreachable = new RedisConnectionException(
            ConnectionFailureType.UnableToConnect,
            CommandFlags.None,
            "No connection is available",
            innerException: null,
            CommandStatus.Unknown
        );
        _StubGroupReads(latest: onRead =>
            _ReadsWithOutcomes(onRead, allReadsConsumed, unreachable, unreachable, null, null)
        );
        var reports = new ConcurrentQueue<MqLogType>();
        await using var client = await _SubscribeClientAsync(
            topics: ["orders"],
            onLog: log => reports.Enqueue(log.LogType),
            subscriptionName: "test-group"
        );

        // The reads run in order, so every outcome, the repeated success included, has been reported or not by the
        // time the loop asks for the batch after the last one.
        await _ListenDuringAsync(client, () => allReadsConsumed.Task.Bounded(), TimeSpan.FromSeconds(1));

        // the later successful read is not reported again
        reports.Should().Equal(MqLogType.BrokerUnreachable, MqLogType.BrokerUnreachable, MqLogType.BrokerReachable);
    }

    [Fact]
    public async Task should_not_report_server_refusals_as_broker_unreachable_and_should_clear_outage_when_server_answers()
    {
        // given: NOPERM refusal -> connectivity outage -> OOM refusal (proves server answered again)
        var allReadsConsumed = _Signal();
        var noPerm = new RedisServerException(RedisErrorKind.NoPermission, CommandFlags.None, "NOPERM");
        var unreachable = new RedisConnectionException(
            ConnectionFailureType.UnableToConnect,
            CommandFlags.None,
            "No connection is available",
            innerException: null,
            CommandStatus.Unknown
        );
        var outOfMemory = new RedisServerException(RedisErrorKind.OutOfMemory, CommandFlags.None, "OOM");
        _StubGroupReads(latest: onRead =>
            _ReadsWithOutcomes(onRead, allReadsConsumed, noPerm, unreachable, outOfMemory)
        );
        var reports = new ConcurrentQueue<MqLogType>();
        await using var client = await _SubscribeClientAsync(
            topics: ["orders"],
            onLog: log => reports.Enqueue(log.LogType),
            subscriptionName: "test-group"
        );

        // when
        await _ListenDuringAsync(client, () => allReadsConsumed.Task.Bounded(), TimeSpan.FromSeconds(1));

        // then: only the connectivity outage tripped BrokerUnreachable, and the later server reply restored reachability
        reports.Should().Equal(MqLogType.BrokerUnreachable, MqLogType.BrokerReachable);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private RedisConsumerClient _CreateClient(
        string subscriptionName = "orders",
        byte concurrency = 1,
        IOptions<RedisMessagingOptions>? options = null,
        ILogger<RedisConsumerClient>? logger = null,
        MessageLane lane = MessageLane.Queue,
        TimeProvider? timeProvider = null,
        ConsumerSubscriptionKind kind = ConsumerSubscriptionKind.Competing,
        RedisConsumerNameLease? consumerName = null,
        bool provisionsTopology = false
    ) =>
        new(
            subscriptionName,
            concurrency,
            _mockStreamManager,
            options ?? _options,
            logger ?? LoggerFactory.CreateLogger<RedisConsumerClient>(),
            lane,
            timeProvider,
            kind,
            consumerName,
            provisionsTopology: provisionsTopology
        );

    private async Task<RedisConsumerClient> _SubscribeClientAsync(
        string[]? topics = null,
        Func<TransportMessage, object?, Task>? onMessage = null,
        Action<LogMessageEventArgs>? onLog = null,
        string subscriptionName = "orders",
        byte concurrency = 1,
        IOptions<RedisMessagingOptions>? options = null,
        ILogger<RedisConsumerClient>? logger = null,
        MessageLane lane = MessageLane.Queue,
        TimeProvider? timeProvider = null,
        ConsumerSubscriptionKind kind = ConsumerSubscriptionKind.Competing,
        RedisConsumerNameLease? consumerName = null
    )
    {
        var client = _CreateClient(
            subscriptionName,
            concurrency,
            options,
            logger,
            lane,
            timeProvider,
            kind,
            consumerName
        );
        try
        {
            client.AttachCallbacks(onMessage ?? ((_, _) => Task.CompletedTask), onLog);
            await client.SubscribeAsync(topics ?? ["orders.created"], AbortToken);
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    private Task<RedisConsumerClient> _SubscribeEveryInstanceAsync(
        string[]? topics = null,
        Func<TransportMessage, object?, Task>? onMessage = null,
        TimeProvider? timeProvider = null
    ) =>
        _SubscribeClientAsync(
            topics: topics,
            onMessage: onMessage,
            subscriptionName: "billing.cache",
            lane: MessageLane.Bus,
            timeProvider: timeProvider,
            kind: ConsumerSubscriptionKind.EveryInstance
        );

    private RedisConsumerNames _Names(InMemoryConsumerNameLeases leases, TimeProvider? time = null) =>
        new("host-a", "", leases.Attach(_mockStreamManager), Logger, time);

    private void _StubGroupReads(
        RedisStreamMessages? pendingMessage = null,
        Func<Action<Exception?>?, IAsyncEnumerable<IEnumerable<RedisStreamMessages>>>? pending = null,
        Func<Action<Exception?>?, IAsyncEnumerable<IEnumerable<RedisStreamMessages>>>? stale = null,
        Func<Action<Exception?>?, IAsyncEnumerable<IEnumerable<RedisStreamMessages>>>? latest = null
    )
    {
        _mockStreamManager
            .PollStreamsPendingMessagesAsync(default!, default!, default!, default, default, AbortToken)
            .ReturnsForAnyArgs(call =>
                pending?.Invoke(call.ArgAt<Action<Exception?>?>(4))
                ?? (pendingMessage is { } msg ? _Messages(msg) : _Messages())
            );
        _mockStreamManager
            .PollStreamsStalePendingMessagesAsync(
                default!,
                default!,
                default!,
                default,
                default,
                default,
                default,
                AbortToken
            )
            .ReturnsForAnyArgs(call => stale?.Invoke(call.ArgAt<Action<Exception?>?>(5)) ?? _Messages());
        _mockStreamManager
            .PollStreamsLatestMessagesAsync(default!, default!, default!, default, default, default, AbortToken)
            .ReturnsForAnyArgs(call => latest?.Invoke(call.ArgAt<Action<Exception?>?>(4)) ?? _Messages());
    }

    private void _StubEveryInstanceReads(
        string stream,
        RedisStreamMessages? message = null,
        Func<Action<Exception?>?, IAsyncEnumerable<IEnumerable<RedisStreamMessages>>>? reads = null,
        StreamPosition[]? tails = null
    )
    {
        _mockStreamManager
            .GetStreamTailPositionsAsync(default!, AbortToken)
            .ReturnsForAnyArgs(tails ?? [new StreamPosition(stream, StreamPosition.Beginning)]);

        if (reads is not null || message is not null)
        {
            _mockStreamManager
                .PollStreamsFromAsync(default!, default, default, default, AbortToken)
                .ReturnsForAnyArgs(call =>
                    reads is not null ? reads(call.ArgAt<Action<Exception?>?>(2)) : _Messages(message!.Value)
                );
        }
    }

    private static Task _ListenDuringAsync(
        RedisConsumerClient client,
        Func<Task>? action = null,
        TimeSpan? timeout = null
    ) =>
        _ListenAndWaitAsync(
            client,
            async () =>
            {
                if (action is not null)
                {
                    await action();
                }

                return true;
            },
            timeout
        );

    private static async Task<T> _ListenAndWaitAsync<T>(
        RedisConsumerClient client,
        Func<Task<T>> action,
        TimeSpan? timeout = null
    )
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var listening = client.ListeningAsync(timeout ?? TimeSpan.FromMilliseconds(10), cts.Token).AsTask();
        try
        {
            return await action();
        }
        finally
        {
            await cts.CancelAsync();
            await listening.Bounded();
        }
    }

    private static TaskCompletionSource _Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource<T> _Signal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static RedisStreamMessages _QueueBatch(string id = "1-0") =>
        new("headless:messaging:queue:orders.created", [_ValidEntry(id)]);

    private static StreamEntry _ValidEntry(string id) =>
        new(
            id,
            [
                new NameValueEntry(
                    "headers",
                    $$"""{"{{Headers.MessageId}}":"{{Guid.NewGuid():N}}","{{Headers.MessageName}}":"orders.created"}"""
                ),
                new NameValueEntry("body", "payload"u8.ToArray()),
            ]
        );

    private static async IAsyncEnumerable<IEnumerable<RedisStreamMessages>> _Messages(
        params RedisStreamMessages[] batch
    )
    {
        if (batch.Length > 0)
        {
            yield return batch;
        }

        await Task.CompletedTask;
    }

    private static async IAsyncEnumerable<IEnumerable<RedisStreamMessages>> _ReadsAfterOneFailure(
        Action<Exception?>? onRead,
        TaskCompletionSource firstRead,
        TaskCompletionSource release
    )
    {
        onRead?.Invoke(new RedisException("No connection is available"));
        firstRead.TrySetResult();
        yield return [];
        await release.Task;
        onRead?.Invoke(null);
    }

    private static async IAsyncEnumerable<IEnumerable<RedisStreamMessages>> _ReadsAfterGap(
        Action<Exception?>? onRead,
        FakeTimeProvider timeProvider,
        TimeSpan gap,
        RedisStreamMessages afterGap
    )
    {
        onRead?.Invoke(null);
        yield return [];
        onRead?.Invoke(new RedisException("No connection is available"));
        yield return [];
        timeProvider.Advance(gap);
        onRead?.Invoke(null);
        yield return [afterGap];
        await Task.CompletedTask;
    }

    private static async IAsyncEnumerable<IEnumerable<RedisStreamMessages>> _ReadsUntilCancelled(
        TaskCompletionSource stopped,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        yield return [];
        var cancelled = _Signal();
        await using (cancellationToken.Register(() => cancelled.TrySetResult()))
        {
            await cancelled.Task;
        }

        stopped.TrySetResult();
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static async IAsyncEnumerable<IEnumerable<RedisStreamMessages>> _FaultingReads(Exception fault)
    {
        yield return [];
        await Task.CompletedTask;
        throw fault;
    }

    private static async IAsyncEnumerable<IEnumerable<RedisStreamMessages>> _DelayedMessages(
        TaskCompletionSource readEntered,
        Task completeRead,
        RedisStreamMessages stream
    )
    {
        readEntered.TrySetResult();
        await completeRead;
        yield return [stream];
    }

    private static async IAsyncEnumerable<IEnumerable<RedisStreamMessages>> _ReadsWithOutcomes(
        Action<Exception?>? onRead,
        TaskCompletionSource allConsumed,
        params Exception?[] outcomes
    )
    {
        foreach (var outcome in outcomes)
        {
            onRead?.Invoke(outcome);
            yield return [];
        }

        allConsumed.TrySetResult();
        await Task.CompletedTask;
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => Entries.Add(new LogEntry(eventId.Id, formatter(state, exception), exception));
    }

    private sealed record LogEntry(int EventId, string Message, Exception? Exception);
}
