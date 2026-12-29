// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Nats;
using Headless.Messaging.Transport;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using INatsConnectionPool = Headless.Messaging.Nats.INatsConnectionPool;
using MsOptions = Microsoft.Extensions.Options;

namespace Tests;

public sealed class NatsConsumerClientTests : TestBase
{
    private readonly MsOptions.IOptions<NatsMessagingOptions> _options = MsOptions.Options.Create(
        new NatsMessagingOptions { Servers = "nats://localhost:4222" }
    );

    private readonly IServiceProvider _serviceProvider = new ServiceCollection().BuildServiceProvider();

    [Fact]
    public async Task should_have_correct_broker_address()
    {
        await using var client = _CreateClient();
        client.BrokerAddress.Name.Should().Be("nats");
        client.BrokerAddress.Endpoint.Should().Be("nats://localhost:4222");
    }

    [Fact]
    public async Task should_keep_listening_until_canceled_when_no_durable_is_subscribed()
    {
        // A client subscribed to no message, so it has no durable to pull from.
        await using var client = _CreateClient(onMessage: (_, _) => Task.CompletedTask, onLog: _ => { });

        await using var listening = await _StartListeningAsync(client, []);
        await client.WaitUntilReadyAsync(AbortToken);

        // The loop lives until its token is canceled, then ends cleanly.
        listening.Task.IsCompleted.Should().BeFalse("a listener returns only when its token is canceled");
        await listening.CancelAsync();
        await listening.Task.Bounded(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task should_redact_credentials_from_broker_address()
    {
        await using var client = _CreateClient(
            options: _Options(o => o.Servers = "nats://user:password@localhost:4222")
        );

        client.BrokerAddress.Endpoint.Should().Be("nats://localhost:4222");
    }

    [Fact]
    public async Task should_open_its_own_connection_from_the_supplied_connection_options_when_use_connection()
    {
        // The app supplied its connection; the consumer must copy its servers onto a socket of its own.
        var appConnection = Substitute.For<INatsConnection>();
        var pool = Substitute.For<INatsConnectionPool>();
        pool.ConnectionOpts.Returns(NatsOpts.Default with { Url = "nats://app-host:4222" });
        pool.ServersAddress.Returns("nats://app-host:4222");
        pool.GetConnection().Returns(appConnection);
        await using var serviceProvider = new ServiceCollection().AddSingleton(pool).BuildServiceProvider();
        var options = MsOptions.Options.Create(new NatsMessagingOptions().UseConnection(_ => appConnection));
        NatsOpts? connectedOpts = null;

        await using var client = _CreateClient(
            options: options,
            serviceProvider: serviceProvider,
            connect: connection =>
            {
                connectedOpts = connection.Opts;
                return Task.CompletedTask;
            }
        );

        await client.ConnectAsync(AbortToken);

        connectedOpts.Should().NotBeNull();
        connectedOpts!.Url.Should().Be("nats://app-host:4222");
        connectedOpts.MaxReconnectRetry.Should().Be(0);
        client.BrokerAddress.Endpoint.Should().Be("nats://app-host:4222");
    }

    [Theory]
    [InlineData(null, 1_000)] // NATS.Net's own default, five seconds
    [InlineData(10_000, 1_000)]
    [InlineData(1_000, 1_000)]
    [InlineData(250, 250)]
    [InlineData(-1, 1_000)] // Timeout.InfiniteTimeSpan, which compares below any positive cap
    public async Task should_cap_the_drain_ping_timeout_of_the_consumer_connection(int? configuredMs, int expectedMs)
    {
        // given
        var options = _Options(o =>
            o.ConfigureConnection = opts =>
                configuredMs is { } ms ? opts with { DrainPingTimeout = TimeSpan.FromMilliseconds(ms) } : opts
        );
        NatsOpts? connectedOpts = null;

        await using var client = _CreateClient(options: options, connect: connection =>
        {
            connectedOpts = connection.Opts;
            return Task.CompletedTask;
        });

        // when
        await client.ConnectAsync(AbortToken);

        // then
        connectedOpts.Should().NotBeNull();
        connectedOpts!.DrainPingTimeout.Should().Be(TimeSpan.FromMilliseconds(expectedMs));
    }

    [Fact]
    public void should_throw_when_options_value_is_null()
    {
        var nullOptions = Substitute.For<MsOptions.IOptions<NatsMessagingOptions>>();
        nullOptions.Value.Returns((NatsMessagingOptions)null!);

        var act = () => _CreateClient(options: nullOptions);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task should_accept_callback_assignment()
    {
        await using var client = _CreateClient();

        client.OnMessageCallback = (_, _) => Task.CompletedTask;
        client.OnLogCallback = _ => { };

        client.OnMessageCallback.Should().NotBeNull();
        client.OnLogCallback.Should().NotBeNull();
    }

    [Fact]
    public async Task should_throw_when_subscribing_with_null_topics()
    {
        await using var client = _CreateClient();

        var act = async () => await client.SubscribeAsync(null!, AbortToken);
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_return_topics_as_collection_from_fetch()
    {
        await using var client = _CreateClient();
        var messageNames = new[] { "topic1", "topic2", "topic3" };

        var result = await client.FetchMessageNamesAsync(messageNames, AbortToken);
        result.Should().BeEquivalentTo(messageNames);
    }

    [Fact]
    public void should_include_exact_and_sharded_descendant_subjects_for_sharded_message_when_build_consumer_subjects()
    {
        NatsConsumerClient
            .BuildConsumerSubjects(["orders"], new HashSet<string>(StringComparer.Ordinal) { "orders" })
            .Should()
            .BeEquivalentTo(["orders", "orders.>"]);
    }

    [Fact]
    public void should_not_include_wildcard_for_unsharded_message_when_build_consumer_subjects()
    {
        NatsConsumerClient
            .BuildConsumerSubjects(["orders"], new HashSet<string>(StringComparer.Ordinal))
            .Should()
            .BeEquivalentTo(["orders"]);
    }

    [Fact]
    public void should_subscribe_every_instance_client_to_the_bus_subjects_of_its_message_names()
    {
        NatsEveryInstanceListener
            .BuildEveryInstanceSubjects(["payments.captured", "orders"], names => new HashSet<string>(
                names.Where(x => string.Equals(x, "orders", StringComparison.Ordinal)),
                StringComparer.Ordinal
            ))
            .Should()
            .Equal("headless.bus.payments.captured", "headless.bus.orders", "headless.bus.orders.>");
    }

    [Fact]
    public void should_drop_every_instance_subjects_a_sharded_wildcard_already_covers()
    {
        // A sharded "orders" subscribes "orders.>", which also matches every "orders.created" publish.
        NatsEveryInstanceListener
            .BuildEveryInstanceSubjects(["orders", "orders.created"], names => names.ToHashSet(StringComparer.Ordinal))
            .Should()
            .Equal("headless.bus.orders", "headless.bus.orders.>");
    }

    [Fact]
    public void should_prune_subjects_covered_by_single_token_and_multi_token_wildcards()
    {
        NatsConsumerClient
            .PruneOverlappingSubjects(["orders.*", "orders.placed", "events.>", "events.*", "bare", "bare.>"])
            .Should()
            .Equal("orders.*", "events.>", "bare", "bare.>");
    }

    [Fact]
    public void should_name_one_bus_durable_per_consumer_identity()
    {
        NatsPhysicalAddress.BusDurable("", "payments").Should().Be("bus_payments");
    }

    [Fact]
    public void should_build_valid_stable_bus_durable_name_when_consumer_identity_contains_dots()
    {
        var name = NatsPhysicalAddress.BusDurable("", "billing.invoice-projection");

        name.Should().StartWith("bus_billing-invoice-projection-");
        name.Should().HaveLength("bus_billing-invoice-projection-".Length + 12);
        name.IndexOfAny([' ', '.', '*', '>', '/', '\\']).Should().Be(-1);
        NatsPhysicalAddress.BusDurable("", "billing.invoice-projection").Should().Be(name);
        NatsPhysicalAddress
            .BusDurable("", "billing-invoice-projection")
            .Should()
            .NotBe(name, "a dotted and a dashed identity must not share one durable consumer");
    }

    [Fact]
    public void should_bound_bus_durable_name_to_nats_limit_when_identity_is_long()
    {
        var name = NatsPhysicalAddress.BusDurable("", "billing." + new string('a', 260));

        name.Should().HaveLength(255);
        name.Should().StartWith("bus_billing-aaa");
    }

    [Fact]
    public void should_keep_the_per_subject_name_of_a_legacy_bus_durable()
    {
        // The hand-off finds the durables earlier releases created by these names, so they must not change.
        NatsPhysicalAddress
            .LegacyBusDurable("", "payments", "orders.created")
            .Should()
            .StartWith("bus-payments-orders-created-");
        NatsPhysicalAddress
            .LegacyBusDurable("", "billing." + new string('a', 190), "orders." + new string('x', 60))
            .Should()
            .HaveLength(255);
    }

    [Theory]
    [InlineData("notifications", "email")]
    [InlineData("billing.invoice", "orders.created")]
    public void should_never_name_a_bus_durable_like_another_identitys_legacy_durable(string identity, string message)
    {
        // The hand-off deletes the legacy names, so another identity's durable must never carry one of them.
        NatsPhysicalAddress
            .BusDurable("", $"{identity}-{message}")
            .Should()
            .NotBe(NatsPhysicalAddress.LegacyBusDurable("", identity, message));
    }

    [Fact]
    public void should_share_destination_for_queue_intent_when_build_durable_name()
    {
        NatsPhysicalAddress.QueueDurable("", "orders.created").Should().StartWith("queue-orders_created_");
    }

    [Fact]
    public void should_disambiguate_stream_and_durable_names_changed_by_normalization()
    {
        NatsPhysicalAddress
            .Stream("", MessageLane.Bus, "orders.created")
            .Should()
            .NotBe(NatsPhysicalAddress.Stream("", MessageLane.Bus, "orders_created"));
        NatsPhysicalAddress
            .BusDurable("", "sales.east")
            .Should()
            .NotBe(NatsPhysicalAddress.BusDurable("", "sales_east"));
    }

    [Fact]
    public async Task should_bind_one_bus_durable_per_stream_that_filters_on_every_subject_of_the_identity()
    {
        // orders.* share the derived "orders" stream, payments.settled has its own.
        await using var client = _CreateClient("billing.projection");

        var orders = client.ConsumerBindings(["orders.created", "orders.updated"]);
        var payments = client.ConsumerBindings(["payments.settled"]);

        var binding = orders.Should().ContainSingle().Subject;
        binding.Durable.Should().Be(NatsPhysicalAddress.BusDurable("", "billing.projection"));
        binding.Filters.Should().Equal("headless.bus.orders.created", "headless.bus.orders.updated");
        binding
            .LegacyDurables.Should()
            .Equal(
                NatsPhysicalAddress.LegacyBusDurable("", "billing.projection", "orders.created"),
                NatsPhysicalAddress.LegacyBusDurable("", "billing.projection", "orders.updated")
            );
        payments.Should().ContainSingle().Which.Durable.Should().Be(binding.Durable);
    }

    [Fact]
    public async Task should_keep_one_durable_per_subject_on_the_queue_lane()
    {
        await using var client = _CreateClient("billing.projection", lane: MessageLane.Queue);

        var bindings = client.ConsumerBindings(["orders.created", "orders.updated"]);

        bindings
            .Should()
            .BeEquivalentTo([
                new NatsDurableBinding(
                    NatsPhysicalAddress.QueueDurable("", "orders.created"),
                    ["headless.queue.orders.created"],
                    []
                ),
                new NatsDurableBinding(
                    NatsPhysicalAddress.QueueDurable("", "orders.updated"),
                    ["headless.queue.orders.updated"],
                    []
                ),
            ]);
    }

    // NextBackoff tests
    //
    // NextBackoff subtracts up to 25% jitter from the doubled/capped value (never adds), so every assertion
    // here checks a [0.75x, 1x] range against the ideal (unjittered) value rather than an exact TimeSpan —
    // the prior exact-value assertions were flaky by construction since the function always applies jitter.

    [Fact]
    public void should_never_return_below_the_floor_and_should_still_spread_above_it_when_next_backoff()
    {
        // The floor is a HARD guarantee: callers pass it to promise a minimum wait (JetStream API errors), so
        // jitter must not undercut it. But the floor path is itself a herd — an API error hits every consumer at
        // once — so it must still spread. When the floor pins the delay, jitter therefore goes UP, not down.
        var results = Enumerable
            .Range(0, 200)
            .Select(_ => NatsConsumerClient.NextBackoff(TimeSpan.FromSeconds(1), floor: TimeSpan.FromSeconds(5)))
            .ToList();

        results.Should().OnlyContain(r => r >= TimeSpan.FromSeconds(5), "the floor must never be undercut");
        results.Should().OnlyContain(r => r <= TimeSpan.FromSeconds(6.25), "the upward spread is 25% of the floor");
        results.Distinct().Should().HaveCountGreaterThan(1, "the floor path must not collapse to a lockstep value");
    }

    [Fact]
    public void should_stay_within_jitter_budget_of_the_ideal_doubling_curve_at_every_rung_when_next_backoff()
    {
        // Feed the theoretical (unjittered) doubling curve as input at each rung instead of chaining the
        // previous jittered output — chaining would compound each step's 25% uncertainty into an
        // ever-widening range and make the per-rung assertions meaningless a few steps in.
        (TimeSpan Current, TimeSpan ExpectedNext)[] rungs =
        [
            (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)),
            (TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)),
            (TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8)),
            (TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(16)),
            (TimeSpan.FromSeconds(16), TimeSpan.FromSeconds(30)), // capped
            (TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30)), // stays capped
        ];

        foreach (var (current, expectedNext) in rungs)
        {
            var result = NatsConsumerClient.NextBackoff(current);
            result.Should().BeLessThanOrEqualTo(expectedNext);
            result.Should().BeGreaterThanOrEqualTo(expectedNext * 0.75);
        }
    }

    [Fact]
    public void should_stay_within_jitter_budget_at_every_rung_when_next_backoff_with_floor()
    {
        var floor = TimeSpan.FromSeconds(5);

        // Rung 1 is the floor-pinned case: max(2s, 5s) = 5s leaves no room to jitter downward without breaching
        // the floor, so the band spreads upward to [5s, 6.25s]. Every later rung has the exponential value above
        // the floor, so the band spreads downward as usual to [0.75x, 1x].
        (TimeSpan Current, TimeSpan Lower, TimeSpan Upper)[] rungs =
        [
            (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(6.25)),
            (TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(7.5), TimeSpan.FromSeconds(10)),
            (TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(20)),
            (TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(22.5), TimeSpan.FromSeconds(30)),
        ];

        foreach (var (current, lower, upper) in rungs)
        {
            var result = NatsConsumerClient.NextBackoff(current, floor);
            result.Should().BeGreaterThanOrEqualTo(lower);
            result.Should().BeLessThanOrEqualTo(upper);
            result.Should().BeGreaterThanOrEqualTo(floor, "the floor is a hard guarantee at every rung");
        }
    }

    [Fact]
    public void should_produce_a_spread_of_values_instead_of_collapsing_to_a_constant_at_the_ceiling_when_next_backoff()
    {
        var results = Enumerable
            .Range(0, 200)
            .Select(_ => NatsConsumerClient.NextBackoff(TimeSpan.FromSeconds(60)))
            .ToHashSet();

        results
            .Should()
            .HaveCountGreaterThan(
                1,
                "jitter must keep spreading retries across a fleet even once the backoff saturates at the ceiling"
            );
        results.Should().OnlyContain(r => r <= TimeSpan.FromSeconds(30) && r >= TimeSpan.FromSeconds(22.5));
    }

    [Fact]
    public async Task should_dispose_without_connection()
    {
        await using var client = _CreateClient();

        var act = async () => await client.DisposeAsync();
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_defer_connection_disposal_until_canceled_connect_attempt_settles()
    {
        var connectStarted = _Tcs();
        var connectCompletion = _Tcs();
        var connectionDisposed = _Tcs();
        await using var client = _CreateClient(
            connect: _ =>
            {
                connectStarted.SetResult();
                return connectCompletion.Task;
            },
            disposeConnection: _ =>
            {
                connectionDisposed.SetResult();
                return ValueTask.CompletedTask;
            }
        );
        using var cts = new CancellationTokenSource();

        var connectTask = client.ConnectAsync(cts.Token);
        await connectStarted.Task.Bounded();
        await cts.CancelAsync();

        var act = async () => await connectTask;
        await act.Should().ThrowAsync<OperationCanceledException>();
        await client.DisposeAsync();
        connectionDisposed.Task.IsCompleted.Should().BeFalse();

        connectCompletion.SetResult();
        await connectionDisposed.Task.Bounded();
    }

    [Fact]
    public async Task should_return_within_the_timeout_and_close_in_the_background_when_the_connection_close_hangs()
    {
        var time = new TimerSignalingFakeTimeProvider();
        var closeStarted = _Tcs();
        var serverAnswered = _Tcs();
        var logs = new ConcurrentQueue<LogMessageEventArgs>();
        await using var client = _CreateClient(
            timeProvider: time,
            connect: _ => Task.CompletedTask,
            disposeConnection: _ =>
            {
                closeStarted.SetResult();
                return new ValueTask(serverAnswered.Task);
            },
            onLog: logs.Enqueue
        );
        await client.ConnectAsync(AbortToken);
        var timeout = TimeSpan.FromSeconds(5);
        var budgetArmed = time.WatchForTimer(timeout);

        var shutdown = client.ShutdownAsync(timeout, AbortToken).AsTask();
        await closeStarted.Task.Bounded();

        try
        {
            await budgetArmed.Bounded();
            time.Advance(timeout);
            await shutdown.Bounded();
            logs.Should().ContainSingle(x => x.Reason!.Contains("did not close", StringComparison.Ordinal));
        }
        finally
        {
            serverAnswered.SetResult();
        }
    }

    [Fact]
    public async Task should_report_a_close_that_fails_after_the_shutdown_stopped_waiting()
    {
        // given
        var brokerAnswered = _Tcs();
        var reported = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient(
            connect: _ => Task.CompletedTask,
            disposeConnection: _ => new ValueTask(brokerAnswered.Task),
            onLog: log =>
            {
                if (log.Reason!.Contains("after shutdown stopped waiting", StringComparison.Ordinal))
                {
                    reported.TrySetResult(log.Reason);
                }
            }
        );
        await client.ConnectAsync(AbortToken);

        // when: no time is left for the close, which then fails in the background
        await client.ShutdownAsync(TimeSpan.Zero, AbortToken);
        brokerAnswered.SetException(new InvalidOperationException("the broker's own failure"));

        // then
        (await reported.Task.Bounded()).Should().Contain("the broker's own failure");
    }

    // Pause/Resume tests

    [Theory]
    [InlineData("pause,pause")]
    [InlineData("resume")]
    [InlineData("pause,resume")]
    [InlineData("pause,resume,resume")]
    [InlineData("dispose,pause")]
    [InlineData("dispose,resume")]
    public async Task pause_and_resume_sequences_are_safe_noops(string sequence)
    {
        await using var client = _CreateClient();

        foreach (var step in sequence.Split(','))
        {
            await (
                step switch
                {
                    "pause" => client.PauseAsync(AbortToken),
                    "resume" => client.ResumeAsync(AbortToken),
                    "dispose" => client.DisposeAsync(),
                    _ => throw new ArgumentOutOfRangeException(nameof(sequence), step, null),
                }
            );
        }
    }

    // CommitAsync / RejectAsync tests

    [Fact]
    public async Task should_ack_valid_nats_message_when_commit_async()
    {
        await using var client = _CreateClient();
        var msg = _Message();

        await client.CommitAsync(msg, AbortToken);

        await msg.Received(1)
            .AckAsync(
                Arg.Is<AckOpts?>(options => options.HasValue && options.Value.DoubleAck == true),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_terminate_without_a_reason_when_the_server_version_is_unknown()
    {
        // No connection yet, so the server cannot be shown to parse "+TERM reason".
        await using var client = _CreateClient();
        var msg = _Message();

        await client.DeadLetterAsync(msg, "SubscriberNotFound", "no consumer", AbortToken);

        // A terminate, so JetStream stops redelivering and publishes a MSG_TERMINATED advisory.
        await msg.Received(1)
            .AckTerminateAsync(
                Arg.Is<AckOpts?>(options =>
                    options.HasValue && options.Value.DoubleAck == true && options.Value.TerminateReason == null
                ),
                Arg.Any<CancellationToken>()
            );
        await msg.DidNotReceiveWithAnyArgs().AckAsync(default, AbortToken);
    }

    [Fact]
    public async Task should_log_and_not_throw_when_dead_letter_terminate_fails()
    {
        await using var client = _CreateClient();
        var logs = new List<LogMessageEventArgs>();
        client.AttachCallbacks(null, logs.Add);
        var msg = _Message();
        msg.AckTerminateAsync(default, AbortToken)
            .ReturnsForAnyArgs(ValueTask.FromException(new NatsException("terminate failed")));

        var act = async () => await client.DeadLetterAsync(msg, "ReceiveFailed", null, AbortToken);

        await act.Should().NotThrowAsync();
        logs.Should().ContainSingle(log => log.Reason!.Contains("terminate failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_nak_with_a_redelivery_delay_when_reject_async()
    {
        await using var client = _CreateClient();
        var msg = _Message();

        await client.RejectAsync(msg, AbortToken);

        // A plain NAK redelivers on the next pull, so an open circuit would spin on the same message.
        await msg.Received(1)
            .NakAsync(
                Arg.Is<AckOpts?>(options => options.HasValue && options.Value.NakDelay > TimeSpan.Zero),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_nak_with_the_core_delay_when_it_is_longer_than_the_delivery_count_delay()
    {
        await using var client = _CreateClient();
        var msg = _Message();

        // JetStream holds the message back itself, so the delivery is released at once with the longer delay.
        await client.RejectAsync(msg, TimeSpan.FromSeconds(20), AbortToken);

        await msg.Received(1)
            .NakAsync(
                Arg.Is<AckOpts?>(options => options.HasValue && options.Value.NakDelay == TimeSpan.FromSeconds(20)),
                CancellationToken.None
            );
    }

    [Theory]
    [InlineData(0UL, 1)]
    [InlineData(1UL, 1)]
    [InlineData(2UL, 2)]
    [InlineData(3UL, 4)]
    [InlineData(5UL, 16)]
    [InlineData(6UL, 30)]
    [InlineData(ulong.MaxValue, 30)]
    public void should_grow_the_nak_delay_with_the_delivery_count_up_to_30_seconds(
        ulong numDelivered,
        int nominalSeconds
    )
    {
        var nominal = TimeSpan.FromSeconds(nominalSeconds);

        var delays = Enumerable
            .Range(0, 200)
            .Select(seed => NatsConsumerClient.NakDelay(numDelivered, new Random(seed)));

        // Jittered down by at most a quarter, so rejections of one open circuit do not return together.
        delays.Should().OnlyContain(delay => delay <= nominal && delay >= nominal * 0.75);
        delays.Distinct().Should().HaveCountGreaterThan(1);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(true, "not a nats message")]
    [InlineData(false, "not a nats message")]
    public async Task should_not_throw_for_invalid_sender_when_settling(bool commit, object? sender)
    {
        await using var client = _CreateClient();

        var act = async () =>
            await (commit ? client.CommitAsync(sender, AbortToken) : client.RejectAsync(sender, AbortToken));

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_log_on_ack_failure_when_commit_async()
    {
        LogMessageEventArgs? loggedArgs = null;
        await using var client = _CreateClient(onLog: args => loggedArgs = args);
        using var failures = new SettlementFailureRecorder();

        var msg = _Message();
        msg.AckAsync(default, AbortToken).ReturnsForAnyArgs(_ => throw new InvalidOperationException("ack failed"));

        var act = async () => await client.CommitAsync(msg, AbortToken);

        // A lost ack only means JetStream redelivers, which the inbox deduplicates, so the commit must not fail.
        await act.Should().NotThrowAsync();
        loggedArgs.Should().NotBeNull();
        loggedArgs!.LogType.Should().Be(MqLogType.SettlementFailed);
        loggedArgs.Reason.Should().Contain("ack failed");
        failures
            .Measurements.Should()
            .ContainSingle()
            .Which.Should()
            .BeEquivalentTo(
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["messaging.system"] = "nats",
                    ["messaging.operation.name"] = "ack",
                    ["error.type"] = "System.InvalidOperationException",
                }
            );
    }

    [Fact]
    public async Task should_log_on_nak_failure_when_reject_async()
    {
        LogMessageEventArgs? loggedArgs = null;
        await using var client = _CreateClient(onLog: args => loggedArgs = args);

        var msg = _Message();
        msg.NakAsync(default, AbortToken).ReturnsForAnyArgs(_ => throw new InvalidOperationException("nak failed"));

        await client.RejectAsync(msg, AbortToken);

        loggedArgs.Should().NotBeNull();
        loggedArgs!.LogType.Should().Be(MqLogType.AsyncErrorEvent);
        loggedArgs.Reason.Should().Contain("nak failed");
    }

    [Fact]
    public async Task should_nak_without_ack_when_custom_headers_builder_throws()
    {
        var options = _Options(o =>
            o.CustomHeadersBuilder = (_, _, _) => throw new InvalidOperationException("bad header builder")
        );
        var msg = _Message();
        var nakCalled = _SignalOnNak(msg);

        await using var client = _CreateClient(
            groupConcurrent: 0,
            options: options,
            consumer: _Consumer(msg),
            onMessage: (_, _) => Task.CompletedTask,
            onLog: _ => { }
        );

        await using var listening = await _StartListeningAsync(client, ["orders.created"]);
        await nakCalled.Bounded(TimeSpan.FromSeconds(5));

        await msg.Received(1)
            .NakAsync(
                Arg.Is<AckOpts?>(o => o.HasValue && o.Value.NakDelay > TimeSpan.Zero),
                Arg.Any<CancellationToken>()
            );
        await msg.DidNotReceiveWithAnyArgs().AckAsync(default, AbortToken);
    }

    [Fact]
    public async Task should_stamp_the_arrival_subject_as_transport_address_over_a_wire_value()
    {
        // A producer that tries to plant its own address.
        var headers = _CreateHeaders();
        headers[Headers.TransportAddress] = "forged.subject";
        var msg = _Message(headers, "headless.bus.orders.created.tenant-a");
        var received = _Tcs<TransportMessage>();

        await using var client = _CreateClient(
            groupConcurrent: 0,
            consumer: _Consumer(msg),
            onMessage: (message, _) =>
            {
                received.TrySetResult(message);
                return Task.CompletedTask;
            },
            onLog: _ => { }
        );

        await using var listening = await _StartListeningAsync(client, ["orders.created"]);
        var message = await received.Task.Bounded(TimeSpan.FromSeconds(5));

        message.Headers[Headers.TransportAddress].Should().Be("headless.bus.orders.created.tenant-a");
    }

    [Fact]
    public async Task should_terminate_without_ack_when_required_header_is_missing()
    {
        var options = _Options(o =>
            o.CustomHeadersBuilder = (_, _, _) => [new KeyValuePair<string, string>(Headers.MessageId, string.Empty)]
        );
        var msg = _Message();
        var callbackInvoked = false;
        var ackCalled = _Tcs();
        msg.AckTerminateAsync(default, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                ackCalled.TrySetResult();
                return ValueTask.CompletedTask;
            });

        LogMessageEventArgs? loggedArgs = null;
        await using var client = _CreateClient(
            groupConcurrent: 0,
            options: options,
            consumer: _Consumer(msg),
            onMessage: (_, _) =>
            {
                callbackInvoked = true;
                return Task.CompletedTask;
            },
            onLog: args =>
            {
                if (args.LogType == MqLogType.ConsumeError)
                {
                    loggedArgs = args;
                }
            }
        );

        await using var listening = await _StartListeningAsync(client, ["orders.created"]);
        await ackCalled.Task.Bounded(TimeSpan.FromSeconds(5));

        // Malformed input is terminated, so consumer stats and advisories show it, and never reaches user code.
        callbackInvoked.Should().BeFalse();
        await msg.Received(1)
            .AckTerminateAsync(Arg.Is<AckOpts?>(o => o.HasValue && o.Value.DoubleAck == true), CancellationToken.None);
        await msg.DidNotReceiveWithAnyArgs().AckAsync(default, AbortToken);
        loggedArgs.Should().NotBeNull();
        loggedArgs!.Reason.Should().Contain("terminally acknowledged").And.NotContain("Messaging header");
    }

    [Fact]
    public async Task should_not_fetch_messages_until_resumed_when_listening_async()
    {
        var nextCallCount = 0;
        var fetched = _Tcs();
        ListeningScope? listening = null;

        // The consume idles until the listener stops, not until the pull's own token ends: a loop that ignored the pause
        // would otherwise find that token already cancelled and pull again in a tight loop on the thread that bound it.
        var consumer = _Consumer(
            (_, _) =>
            {
                Interlocked.Increment(ref nextCallCount);
                fetched.TrySetResult();
                return _Deliver(listening!.Token);
            }
        );

        // The loop binds its consumer and then reaches the pause gate in the same synchronous run, so completing the
        // bind inline on this thread returns only after the loop has either parked on the gate or fetched. The default
        // TaskCompletionSource runs its continuations inline for exactly that reason.
        var bound = new TaskCompletionSource<INatsJSConsumer>();
        var bindsStarted = 0;
        var bindStarted = _Tcs();

        await using var client = _CreateClient(
            consumerFactory: (_, _, _) =>
            {
                Interlocked.Increment(ref bindsStarted);
                bindStarted.TrySetResult();
                return bound.Task;
            }
        );
        await client.SubscribeAsync(["orders.created", "orders.updated"], AbortToken);
        await client.PauseAsync(AbortToken);

        await using var scope = await _StartListeningAsync(client);
        listening = scope;
        await bindStarted.Task.Bounded();
        bound.SetResult(consumer);

        // Both names share the one consume loop that was parked, so none is left to fetch.
        Volatile.Read(ref bindsStarted).Should().Be(1);
        nextCallCount.Should().Be(0);

        await client.ResumeAsync(AbortToken);
        await fetched.Task.Bounded();
    }

    [Fact]
    public async Task should_stop_the_consume_when_pause_async()
    {
        var nextStarted = _Tcs();
        var fetchCanceled = _Tcs();
        var consumer = _Consumer((_, token) => _Deliver(token, idled: nextStarted, drained: fetchCanceled));

        await using var client = _CreateClient(consumer: consumer);
        await using var listening = await _StartListeningAsync(client, ["orders.created"]);
        await nextStarted.Task.Bounded(TimeSpan.FromSeconds(5));
        await client.PauseAsync(AbortToken);

        await fetchCanceled.Task.Bounded(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task should_count_a_paused_pull_as_open_until_its_drain_ends()
    {
        // A consume whose drain, after the pause cancels it, lasts until the test releases it.
        var idled = _Tcs();
        var draining = _Tcs();
        var drainEnds = _Tcs();
        var resumed = _Tcs();
        var consumer = _Consumer(
            (call, token) =>
                call == 0 ? _DrainUntil(drainEnds.Task, idled, draining, token) : _Deliver(token, idled: resumed)
        );

        await using var client = _CreateClient(consumer: consumer);
        await using var listening = await _StartListeningAsync(client, ["orders.created"], releaseOnDispose: drainEnds);
        await idled.Task.Bounded(TimeSpan.FromSeconds(5));
        client.OpenPullCount.Should().Be(1);

        await client.PauseAsync(AbortToken);
        await draining.Task.Bounded(TimeSpan.FromSeconds(5));

        // Cancelled but still draining, so the server may still deliver to it.
        client.OpenPullCount.Should().Be(1);

        // The pull is not counted twice once the loop pulls again: the new pull exists only after the drained one
        // ended and left the count.
        drainEnds.TrySetResult();
        await client.ResumeAsync(AbortToken);
        await resumed.Task.Bounded(TimeSpan.FromSeconds(5));
        client.OpenPullCount.Should().Be(1);
    }

    [Fact]
    public async Task should_exit_and_report_connect_error_when_listening_async_receive_connection_fails()
    {
        var connectionFailure = new NatsConnectionFailedException("connection failed after startup");
        var failedConsumer = _Consumer((_, _) => _Fail(connectionFailure));
        var siblingCanceled = _Tcs();
        var siblingConsumer = _Consumer((_, token) => _Deliver(token, drained: siblingCanceled));
        var connectError = _Tcs<LogMessageEventArgs>();

        await using var client = _CreateClient(
            consumerFactory: (_, config, _) =>
                Task.FromResult(
                    string.Equals(config.FilterSubject, "headless.bus.orders.created", StringComparison.Ordinal)
                        ? failedConsumer
                        : siblingConsumer
                ),
            onLog: args =>
            {
                if (args.LogType == MqLogType.ConnectError)
                {
                    connectError.TrySetResult(args);
                }
            }
        );

        // Two streams, so two durables and two loops.
        await client.SubscribeAsync(["orders.created", "payments.settled"], AbortToken);

        var act = async () =>
            await client.ListeningAsync(TimeSpan.FromMilliseconds(50), AbortToken).Bounded(TimeSpan.FromSeconds(5));

        await act.Should().ThrowAsync<NatsConnectionFailedException>();
        var logged = await connectError.Task.Bounded(TimeSpan.FromSeconds(5));
        logged.Reason.Should().Contain("orders");
        logged.Reason.Should().Contain("connection failed after startup");
        await siblingCanceled.Task.Bounded(TimeSpan.FromSeconds(5));
        failedConsumer
            .ReceivedWithAnyArgs(1)
            .ConsumeAsync(NatsRawSerializer<ReadOnlyMemory<byte>>.Default, default, AbortToken);
    }

    [Fact]
    public async Task should_retry_protocol_timeout_without_terminating_listener_when_listening_async()
    {
        var timeProvider = new FakeTimeProvider();
        var protocolFailure = new NatsJSProtocolException(408, NatsHeaders.Messages.RequestTimeout, "Request Timeout");
        var transientLogged = _Tcs();
        var secondAttempt = _Tcs();
        var consumer = _Consumer(
            (index, token) => index == 0 ? _Fail(protocolFailure) : _Deliver(token, idled: secondAttempt)
        );
        await using var client = _CreateClient(consumer: consumer, timeProvider: timeProvider, onLog: args =>
        {
            if (_MatchesLog(args, MqLogType.ExceptionReceived, "Request Timeout"))
            {
                transientLogged.TrySetResult();
            }
        });

        await using var listening = await _StartListeningAsync(client, ["orders"]);
        var firstOutcome = await Task.WhenAny(transientLogged.Task, listening.Task).WaitAsync(AbortToken).Bounded();
        firstOutcome.Should().Be(transientLogged.Task, "protocol timeouts retry within the subject loop");

        timeProvider.Advance(TimeSpan.FromSeconds(2));
        await secondAttempt.Task.Bounded();
        listening.Task.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task should_restart_the_consume_with_a_fresh_receive_token_when_pause_async_and_resume_async()
    {
        var startedSignals = new[] { _Tcs(), _Tcs() };
        var canceledSignals = new[] { _Tcs(), _Tcs() };
        var seenTokens = new List<CancellationToken>();
        var consumer = _Consumer(
            (callIndex, token) =>
            {
                lock (seenTokens)
                {
                    seenTokens.Add(token);
                }

                return callIndex < startedSignals.Length
                    ? _Deliver(token, idled: startedSignals[callIndex], drained: canceledSignals[callIndex])
                    : _Deliver(token);
            }
        );

        await using var client = _CreateClient(consumer: consumer);
        await using var listening = await _StartListeningAsync(client, ["orders.created"]);
        await startedSignals[0].Task.Bounded(TimeSpan.FromSeconds(5));
        await client.PauseAsync(AbortToken);
        await canceledSignals[0].Task.Bounded(TimeSpan.FromSeconds(5));

        await client.ResumeAsync(AbortToken);
        await startedSignals[1].Task.Bounded(TimeSpan.FromSeconds(5));
        await client.PauseAsync(AbortToken);
        await canceledSignals[1].Task.Bounded(TimeSpan.FromSeconds(5));

        seenTokens.Should().HaveCountGreaterThanOrEqualTo(2);
        seenTokens[0].Should().NotBe(seenTokens[1]);
    }

    [Fact]
    public async Task should_filter_on_the_shard_wildcard_when_the_host_contract_shards_the_subject()
    {
        // The host's own contract shards orders.created, and the consumer declares nothing about shards.
        var contract = new MessageContractBuilder<ShardedOrder>(
            SignalTopic.FromRuntimeName<ShardedOrder>("orders.created"),
            MessageLanes.Bus,
            "v1"
        );
        contract.OnBus(bus => bus.UseNats(nats => nats.SubjectShard(static order => order.TenantId)));
        var metadata = Substitute.For<IMessageMetadataRegistry>();
        metadata
            .GetAll()
            .Returns([
                new MessageMetadata(
                    new MessageRouteKey(typeof(ShardedOrder), "orders.created", MessageLane.Bus),
                    typeof(ShardedOrder),
                    "v1",
                    correlationSelector: null,
                    contract.Build().Bus.ProviderConfigs
                ),
            ]);
        await using var services = new ServiceCollection().AddSingleton(metadata).BuildServiceProvider();

        var config = await _CaptureBoundConfigAsync(services, ["orders.created", "orders.updated"]);

        // One durable filters on the sharded message's exact subject, every shard beneath it, and the other message.
        config.FilterSubject.Should().BeNull();
        config
            .FilterSubjects.Should()
            .Equal("headless.bus.orders.created", "headless.bus.orders.created.>", "headless.bus.orders.updated");
    }

    [Fact]
    public async Task dispose_async_drains_in_flight_concurrent_handler_before_completing()
    {
        // Concurrent path (groupConcurrent > 0) -> handler runs via Task.Run.
        var (onMessage, handlerStarted, releaseHandler) = _BlockingHandler();
        var time = new TimerSignalingFakeTimeProvider();

        await using var client = _CreateClient(
            consumer: _Consumer(_Message()),
            timeProvider: time,
            onMessage: onMessage
        );
        await using var listening = await _StartListeningAsync(
            client,
            ["orders.created"],
            ignoreOutcome: true,
            releaseOnDispose: releaseHandler
        );
        await handlerStarted.Task.Bounded(TimeSpan.FromSeconds(5));

        // The drain arms its 30 s timer only while a handler is still running, proving disposal waits on the handler.
        var drainArmed = time.WatchForTimer(TimeSpan.FromSeconds(30));
        var disposeTask = client.DisposeAsync().AsTask();
        var first = await Task.WhenAny(disposeTask, drainArmed).Bounded();
        first.Should().NotBe(disposeTask, "DisposeAsync must not complete while a handler is in flight");

        releaseHandler.TrySetResult();
        await disposeTask.Bounded(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task should_drain_the_inline_handler_before_completing_when_shutdown_async()
    {
        // A sequential client (no concurrency) runs its handler inline in the consume loop.
        var (onMessage, handlerStarted, releaseHandler) = _BlockingHandler();
        var time = new TimerSignalingFakeTimeProvider();

        await using var client = _CreateClient(
            groupConcurrent: 0,
            consumer: _Consumer(_Message()),
            timeProvider: time,
            onMessage: onMessage,
            onLog: _ => { }
        );

        // The core cancels the listener and shuts the client down without awaiting the listening task.
        await using var listening = await _StartListeningAsync(
            client,
            ["orders.created"],
            ignoreOutcome: true,
            releaseOnDispose: releaseHandler
        );
        await handlerStarted.Task.Bounded(TimeSpan.FromSeconds(5));

        await listening.CancelAsync();
        // The drain arms its 30 s timer only while a handler is still running, proving shutdown waits on the handler.
        var drainArmed = time.WatchForTimer(TimeSpan.FromSeconds(30));
        var shutdownTask = client.ShutdownAsync(TimeSpan.FromSeconds(30), AbortToken).AsTask();
        var first = await Task.WhenAny(shutdownTask, drainArmed).Bounded();

        // Shutdown waits for the inline handler instead of disposing the connection under it.
        first.Should().NotBe(shutdownTask, "ShutdownAsync must not complete while the inline handler runs");

        releaseHandler.TrySetResult();
        await shutdownTask.Bounded(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task should_hand_back_a_delivery_waiting_for_a_handler_slot_when_shutdown_async()
    {
        // One handler holds the only slot while the loop has already read a second message.
        var running = _Message();
        var waiting = _Message();
        var released = _SignalOnNak(waiting);
        var (blockHandler, handlerStarted, releaseHandler) = _BlockingHandler();
        var dispatched = 0;

        await using var client = _CreateClient(
            consumer: _Consumer(running, waiting),
            onMessage: (message, sender) =>
            {
                Interlocked.Increment(ref dispatched);
                return blockHandler(message, sender);
            },
            onLog: _ => { }
        );

        // The listener token stays live: the core cancels it, but a slot wait must not depend on that.
        await using var listening = await _StartListeningAsync(
            client,
            ["orders.created"],
            ignoreOutcome: true,
            releaseOnDispose: releaseHandler
        );
        await handlerStarted.Task.Bounded(TimeSpan.FromSeconds(5));

        var shutdownTask = client.ShutdownAsync(TimeSpan.FromSeconds(30), AbortToken).AsTask();
        await released.Bounded(TimeSpan.FromSeconds(5));
        releaseHandler.TrySetResult();
        await shutdownTask.Bounded(TimeSpan.FromSeconds(5));

        // The waiting delivery went back to the stream and never reached a handler.
        Volatile.Read(ref dispatched).Should().Be(1);
        await waiting.Received(1).NakAsync(null, CancellationToken.None);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public async Task should_not_start_a_handler_when_dispatched_after_shutdown(byte groupConcurrent, bool jetStream)
    {
        // A delivery read just before shutdown must not invoke a handler once the drain has started.
        var msg = jetStream ? _Message() : null;
        var dispatched = false;
        await using var client = _CreateClient(
            groupConcurrent: groupConcurrent,
            onMessage: (_, _) =>
            {
                dispatched = true;
                return Task.CompletedTask;
            },
            onLog: _ => { }
        );
        await client.ShutdownAsync(TimeSpan.FromSeconds(5), AbortToken);

        await client.DispatchEnvelopeAsync(
            "orders.created",
            msg?.Headers ?? _CreateHeaders(),
            msg?.Data ?? new ReadOnlyMemory<byte>("test"u8.ToArray()),
            jsMsg: msg,
            settlement: (object?)msg ?? new object(),
            AbortToken,
            TimeSpan.FromSeconds(30)
        );

        dispatched.Should().BeFalse();
        if (msg is not null)
        {
            // JetStream delivery goes straight back to the stream.
            await msg.Received(1).NakAsync(null, CancellationToken.None);
        }
    }

    [Fact]
    public async Task should_cap_in_flight_drain_to_remaining_shared_budget_when_shutdown_async()
    {
        var timeProvider = new FakeTimeProvider();
        var stuckHandler = _Tcs();
        await using var client = _CreateClient(timeProvider: timeProvider);
        var inFlightHandlers = (InFlightHandlerTracker)
            typeof(NatsConsumerClient)
                .GetField(
                    "_inFlightHandlers",
                    BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
                )!
                .GetValue(client)!;
        inFlightHandlers.Track(stuckHandler.Task);

        var shutdown = client.ShutdownAsync(TimeSpan.FromSeconds(2), AbortToken).AsTask();
        shutdown.IsCompleted.Should().BeFalse();

        timeProvider.Advance(TimeSpan.FromSeconds(2));
        await shutdown.Bounded(TimeSpan.FromSeconds(5));

        stuckHandler.TrySetResult();
    }

    [Theory]
    [InlineData(false, "boom", 5)]
    [InlineData(true, "bind failed", 2)]
    public async Task should_terminate_after_max_consecutive_failures_when_listening_async(
        bool failOnBind,
        string errorMessage,
        int backoffAdvanceSeconds
    )
    {
        // Unclassified consume or bind errors must escalate to a supervised restart after the consecutive-failure cap.
        var timeProvider = new FakeTimeProvider();
        var options = _Options(o => o.MaxConsecutiveConsumeFailures = 2);
        var firstFailureLogged = _Tcs();
        var terminationLogged = _Tcs();
        var failure = new InvalidOperationException(errorMessage);

        await using var client = _CreateClient(
            options: options,
            consumer: failOnBind ? null : _Consumer((_, _) => _Fail(failure)),
            consumerFactory: failOnBind ? (_, _, _) => Task.FromException<INatsJSConsumer>(failure) : null,
            timeProvider: timeProvider,
            onLog: args =>
            {
                if (_MatchesLog(args, MqLogType.ExceptionReceived, errorMessage))
                {
                    firstFailureLogged.TrySetResult();
                }

                if (_MatchesLog(args, MqLogType.ConnectError, "consecutively"))
                {
                    terminationLogged.TrySetResult();
                }
            }
        );

        await using var listening = await _StartListeningAsync(client, ["orders"], ignoreOutcome: true);
        await firstFailureLogged.Task.Bounded(TimeSpan.FromSeconds(5));
        timeProvider.Advance(TimeSpan.FromSeconds(backoffAdvanceSeconds));
        await terminationLogged.Task.Bounded(TimeSpan.FromSeconds(5));

        var act = async () => await listening.Task.Bounded(TimeSpan.FromSeconds(5));
        await act.Should()
            .ThrowAsync<BrokerConnectionException>()
            .WithInnerException<BrokerConnectionException, InvalidOperationException>();
        listening.Task.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task should_reset_failure_count_and_backoff_after_a_delivered_message_when_listening_async()
    {
        // Fail, deliver a message then fail: with a reset on the delivered message the streak never reaches
        // the cap of 2, so the listener must keep running instead of terminating.
        var timeProvider = new FakeTimeProvider();
        var options = _Options(o => o.MaxConsecutiveConsumeFailures = 2);
        var firstFailureLogged = _Tcs();
        var secondFailureLogged = _Tcs();
        var idled = _Tcs();
        var prematureTermination = _Tcs();
        var consumer = _Consumer(
            (index, token) =>
                index switch
                {
                    0 => _Fail(new InvalidOperationException("boom-1")),
                    1 => _Fail(new InvalidOperationException("boom-2"), _Message()),
                    _ => _Deliver(token, idled: idled),
                }
        );

        await using var client = _CreateClient(
            options: options,
            consumer: consumer,
            timeProvider: timeProvider,
            onMessage: (_, _) => Task.CompletedTask,
            onLog: args =>
            {
                if (_MatchesLog(args, MqLogType.ExceptionReceived, "boom-1"))
                {
                    firstFailureLogged.TrySetResult();
                }
                else if (_MatchesLog(args, MqLogType.ExceptionReceived, "boom-2"))
                {
                    secondFailureLogged.TrySetResult();
                }

                if (_MatchesLog(args, MqLogType.ConnectError, "consecutively"))
                {
                    prematureTermination.TrySetResult();
                }
            }
        );

        await using var listening = await _StartListeningAsync(client, ["orders"]);
        // First failure, then release its backoff so the delivered message and second failure run.
        await firstFailureLogged.Task.Bounded(TimeSpan.FromSeconds(5));
        timeProvider.Advance(TimeSpan.FromSeconds(5));
        await secondFailureLogged.Task.Bounded(TimeSpan.FromSeconds(5));
        timeProvider.Advance(TimeSpan.FromSeconds(2));

        // The loop reached the idle third consume after only the initial backoff, proving both the
        // failure streak and the retry delay reset on the delivered message.
        await idled.Task.Bounded(TimeSpan.FromSeconds(5));
        prematureTermination.Task.IsCompleted.Should().BeFalse("the streak reset on the delivered message");
        listening.Task.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task should_apply_tuned_consumer_limits_over_consumer_options_and_keep_the_provider_identity()
    {
        // A host-wide ConsumerOptions callback and a consumer tuned with its own limits.
        var options = _Options(o =>
            o.ConsumerOptions = config =>
            {
                config.AckWait = TimeSpan.FromSeconds(10);
                config.MaxAckPending = 10;
                config.NumReplicas = 3;
            }
        );
        var registry = Substitute.For<IConsumerRegistry>();
        registry
            .GetAll()
            .Returns([
                new ConsumerMetadata(
                    typeof(object),
                    typeof(object),
                    "orders.created",
                    1,
                    MessageLane.Bus,
                    "orders-projection",
                    "v1"
                )
                {
                    ProviderConfigs = new Dictionary<Type, object>
                    {
                        [typeof(NatsConsumerConfig)] = new NatsConsumerConfig(
                            IsSharded: false,
                            AckWait: TimeSpan.FromMinutes(2),
                            MaxDeliver: 5,
                            InactiveThreshold: TimeSpan.FromDays(1)
                        ),
                    },
                },
            ]);
        await using var services = new ServiceCollection().AddSingleton(registry).BuildServiceProvider();

        var config = await _CaptureBoundConfigAsync(services, ["orders.created"], "orders-projection", options);

        // The consumer's own limits win, the callback fills the rest, and the identity stays the provider's.
        config.AckWait.Should().Be(TimeSpan.FromMinutes(2));
        config.MaxDeliver.Should().Be(5);
        config.InactiveThreshold.Should().Be(TimeSpan.FromDays(1));
        config.MaxAckPending.Should().Be(10);
        config.NumReplicas.Should().Be(3);
        config.FilterSubject.Should().Be("headless.bus.orders.created");
        config.DeliverPolicy.Should().Be(ConsumerConfigDeliverPolicy.New);
    }

    [Theory]
    [InlineData(0, 1, 0)]
    [InlineData(1, 1, 0)]
    [InlineData(8, 8, 4)]
    public void should_never_prefetch_more_messages_than_the_handlers_take_at_once(
        int concurrency,
        int maxMsgs,
        int thresholdMsgs
    )
    {
        var opts = NatsConsumerClient.BuildConsumeOpts(concurrency, notificationHandler: null);

        opts.MaxMsgs.Should().Be(maxMsgs);
        opts.ThresholdMsgs.Should().Be(thresholdMsgs);
        opts.Expires.Should().Be(TimeSpan.FromSeconds(30));
        opts.IdleHeartbeat.Should().Be(TimeSpan.FromSeconds(5));
        opts.DrainOnCancel.Should().BeTrue();
    }

    [Fact]
    public async Task should_terminate_for_a_rebuild_when_pulls_keep_missing_their_heartbeats()
    {
        // NATS.Net reports missed heartbeats and keeps re-pulling, so the consume itself never fails.
        var options = _Options(o => o.MaxConsecutiveConsumeFailures = 2);
        var consumer = Substitute.For<INatsJSConsumer>();
        consumer
            .ConsumeAsync(NatsRawSerializer<ReadOnlyMemory<byte>>.Default, default, AbortToken)
            .ReturnsForAnyArgs(call => _MissHeartbeats(call.Arg<NatsJSConsumeOpts?>()!, call.Arg<CancellationToken>()));

        await using var client = _CreateClient(options: options, consumer: consumer, onLog: _ => { });
        await using var listening = await _StartListeningAsync(client, ["orders"], ignoreOutcome: true);

        // The second missed heartbeat trips the cap, as a consume failure would.
        var act = async () => await listening.Task.Bounded(TimeSpan.FromSeconds(5));
        await act.Should()
            .ThrowAsync<BrokerConnectionException>()
            .WithInnerException<BrokerConnectionException, TimeoutException>();
    }

    [Fact]
    public async Task should_hand_back_a_message_drained_after_pause_without_dispatching_it()
    {
        // A message NATS.Net had buffered arrives after the pause cancelled the consume.
        var msg = _Message();
        var consumeStarted = _Tcs();
        var released = _SignalOnNak(msg);
        var consumer = _Consumer(
            (index, token) => index == 0 ? _DeliverAfterCancel(msg, consumeStarted, token) : _Deliver(token)
        );

        var dispatched = false;
        await using var client = _CreateClient(
            consumer: consumer,
            onMessage: (_, _) =>
            {
                dispatched = true;
                return Task.CompletedTask;
            },
            onLog: _ => { }
        );

        await using var listening = await _StartListeningAsync(client, ["orders.created"]);
        await consumeStarted.Task.Bounded(TimeSpan.FromSeconds(5));

        await client.PauseAsync(AbortToken);
        await released.Bounded(TimeSpan.FromSeconds(5));

        // Released at once with a plain NAK, so it redelivers now rather than after AckWait.
        await msg.Received(1).NakAsync(null, CancellationToken.None);
        dispatched.Should().BeFalse();
    }

    [Fact]
    public async Task should_report_a_running_delivery_in_progress_until_it_settles()
    {
        // A handler that outlasts half the default 30 s AckWait.
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var msg = _Message();
        var progressCount = 0;
        msg.AckProgressAsync(default, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                Interlocked.Increment(ref progressCount);
                return ValueTask.CompletedTask;
            });

        var (blockHandler, handlerStarted, releaseHandler) = _BlockingHandler();
        var settled = _Tcs();
        await using var client = _CreateClient(
            groupConcurrent: 0,
            consumer: _Consumer(msg),
            timeProvider: timeProvider
        );
        client.AttachCallbacks(
            async (message, sender) =>
            {
                await blockHandler(message, sender);
                await client.CommitAsync(sender, CancellationToken.None);
                settled.TrySetResult();
            },
            _ => { }
        );

        await using var listening = await _StartListeningAsync(
            client,
            ["orders.created"],
            releaseOnDispose: releaseHandler
        );
        await handlerStarted.Task.Bounded(TimeSpan.FromSeconds(5));

        // The clock passes half the AckWait while the handler runs.
        await timeProvider.AdvanceUntilAsync(
            () => Volatile.Read(ref progressCount) > 0,
            TimeSpan.FromSeconds(30),
            AbortToken
        );

        releaseHandler.TrySetResult();
        await settled.Task.Bounded(TimeSpan.FromSeconds(5));
        var progressAtSettlement = Volatile.Read(ref progressCount);

        // A progress loop that outlived the acknowledgement reports on this advance: the fake clock fires its due
        // timer inline, and the loop reaches the delivery without yielding.
        timeProvider.Advance(TimeSpan.FromMinutes(2));

        // Progress stopped with the acknowledgement, which reached the delivery behind the token.
        Volatile.Read(ref progressCount).Should().Be(progressAtSettlement);
        await msg.ReceivedWithAnyArgs(1).AckAsync(default, AbortToken);
    }

    [Theory]
    [InlineData(MessageLane.Bus, ConsumerConfigAckPolicy.All)]
    [InlineData(MessageLane.Bus, ConsumerConfigAckPolicy.None)]
    [InlineData(MessageLane.Queue, ConsumerConfigAckPolicy.All)]
    [InlineData(MessageLane.Queue, ConsumerConfigAckPolicy.None)]
    public async Task should_reject_consumer_options_ack_policy_override(
        MessageLane lane,
        ConsumerConfigAckPolicy ackPolicy
    )
    {
        var options = _Options(o => o.ConsumerOptions = config => config.AckPolicy = ackPolicy);
        using var cts = new CancellationTokenSource();
        await using var client = _CreateClient(
            options: options,
            consumerFactory: (_, _, _) =>
            {
                cts.Cancel();
                return Task.FromResult(_Consumer());
            },
            lane: lane
        );
        await client.SubscribeAsync(["orders.created"], AbortToken);

        var act = async () => await client.ListeningAsync(TimeSpan.FromSeconds(1), cts.Token);

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*provider-owned*AckPolicy*")
            .Where(ex => !ex.Message.Contains("may configure acknowledgement,", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("custom-durable")]
    public async Task should_reject_consumer_options_durable_name_override(string? durableName)
    {
        var options = _Options(o => o.ConsumerOptions = config => config.DurableName = durableName);
        using var cts = new CancellationTokenSource();
        await using var client = _CreateClient(options: options, consumerFactory: (_, _, _) =>
        {
            cts.Cancel();
            return Task.FromResult(_Consumer());
        });
        await client.SubscribeAsync(["orders.created"], AbortToken);

        var act = async () => await client.ListeningAsync(TimeSpan.FromSeconds(1), cts.Token);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*provider-owned*");
    }

    [Fact]
    public async Task should_format_broker_address_from_configure_connection_url_override()
    {
        var options = _Options(o =>
        {
            o.Servers = "nats://127.0.0.1:4222";
            o.ConfigureConnection = opts => opts with { Url = "nats://prod-broker:4222" };
        });
        await using var client = _CreateClient(options: options);

        client.BrokerAddress.Name.Should().Be("nats");
        client.BrokerAddress.Endpoint.Should().Be("nats://prod-broker:4222");
    }

    [Fact]
    public async Task should_exit_listening_async_promptly_when_cancelled_during_initial_bind_backoff()
    {
        var timeProvider = new TimerSignalingFakeTimeProvider();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        await using var client = _CreateClient(
            consumerFactory: (_, _, _) =>
                Task.FromException<INatsJSConsumer>(
                    new NatsJSProtocolException(408, NatsHeaders.Messages.RequestTimeout, "Request Timeout")
                ),
            timeProvider: timeProvider
        );
        await client.SubscribeAsync(["orders.created"], AbortToken);

        var listenTask = client.ListeningAsync(TimeSpan.FromMilliseconds(50), cts.Token).AsTask();
        await timeProvider.WaitForTimerAsync(AbortToken).Bounded(TimeSpan.FromSeconds(5));

        await cts.CancelAsync();

        await FluentActions
            .Awaiting(() => listenTask.Bounded(TimeSpan.FromSeconds(5)))
            .Should()
            .ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_exit_listening_async_promptly_when_client_is_already_disposed()
    {
        var client = _CreateClient(consumer: _Consumer());
        await client.SubscribeAsync(["orders.created"], AbortToken);
        await client.DisposeAsync();

        var act = () =>
            client.ListeningAsync(TimeSpan.FromMilliseconds(50), AbortToken).AsTask().Bounded(TimeSpan.FromSeconds(5));

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_not_count_pause_cancellation_as_consume_failure_when_resume_runs_before_unwind()
    {
        var firstConsumeEntered = _Tcs();
        var releaseFirstUnwind = _Tcs();
        var secondConsumeEntered = _Tcs();
        var exceptionLogs = new ConcurrentQueue<LogMessageEventArgs>();

        var consumer = _Consumer(
            (callIndex, token) =>
            {
                if (callIndex == 0)
                {
                    return _SlowUnwindOnCancel(token, firstConsumeEntered, releaseFirstUnwind.Task);
                }

                secondConsumeEntered.TrySetResult();
                return _Deliver(token);
            }
        );

        await using var client = _CreateClient(consumer: consumer, onLog: args =>
        {
            if (args.LogType == MqLogType.ExceptionReceived)
            {
                exceptionLogs.Enqueue(args);
            }
        });

        await using var listening = await _StartListeningAsync(client, ["orders.created"]);
        await firstConsumeEntered.Task.Bounded(TimeSpan.FromSeconds(5));

        await client.PauseAsync(AbortToken);
        // Resume flips PauseGate.IsPaused to false before the cancelled ConsumeAsync finishes unwinding.
        await client.ResumeAsync(AbortToken);
        releaseFirstUnwind.TrySetResult();

        await secondConsumeEntered.Task.Bounded(TimeSpan.FromSeconds(5));
        exceptionLogs.Should().BeEmpty();

        static async IAsyncEnumerable<INatsJSMsg<ReadOnlyMemory<byte>>> _SlowUnwindOnCancel(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token,
            TaskCompletionSource entered,
            Task release
        )
        {
            entered.TrySetResult();
            await release.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            yield break;
        }
    }

    [Fact]
    public async Task should_not_throw_object_disposed_when_shutdown_disposes_stopping_cts_during_concurrent_consume()
    {
        var msg1 = _Message(
            new NatsHeaders { [Headers.MessageId] = "msg-1", [Headers.MessageName] = "orders.created" }
        );
        var msg2 = _Message(
            new NatsHeaders { [Headers.MessageId] = "msg-2", [Headers.MessageName] = "orders.created" }
        );
        var msg3 = _Message(
            new NatsHeaders { [Headers.MessageId] = "msg-3", [Headers.MessageName] = "orders.created" }
        );
        var handler1Started = _Tcs();
        var handler2Started = _Tcs();
        var releaseHandlers = _Tcs();
        var allowConsumeExit = _Tcs();
        var pullCancelled = _Tcs();
        var exceptionLogs = new ConcurrentQueue<LogMessageEventArgs>();

        var consumer = _Consumer(
            (callIndex, token) =>
            {
                if (callIndex == 0)
                {
                    _ = token.Register(() => pullCancelled.TrySetResult());
                    return _BackpressureThenWaitForShutdown([msg1, msg2, msg3], allowConsumeExit.Task);
                }

                return _Deliver(token);
            }
        );

        var client = _CreateClient(groupConcurrent: 2, consumer: consumer, onLog: args =>
        {
            if (args.LogType == MqLogType.ExceptionReceived)
            {
                exceptionLogs.Enqueue(args);
            }
        });
        client.OnMessageCallback = async (message, _) =>
        {
            if (string.Equals(message.Id, "msg-1", StringComparison.Ordinal))
            {
                handler1Started.TrySetResult();
            }
            else if (string.Equals(message.Id, "msg-2", StringComparison.Ordinal))
            {
                handler2Started.TrySetResult();
            }

            await releaseHandlers.Task.ConfigureAwait(false);
        };

        await client.SubscribeAsync(["orders.created"], AbortToken);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var listenTask = client.ListeningAsync(TimeSpan.FromMilliseconds(50), cts.Token).AsTask();
        await client.WaitUntilReadyAsync(AbortToken).AsTask().Bounded(TimeSpan.FromSeconds(5));

        await handler1Started.Task.Bounded(TimeSpan.FromSeconds(5));
        await handler2Started.Task.Bounded(TimeSpan.FromSeconds(5));
        await pullCancelled.Task.Bounded(TimeSpan.FromSeconds(5));

        // Release handlers and complete ShutdownAsync (which disposes _stopping) before ConsumeAsync returns to
        // _ConsumeWithBackpressureAsync, so the post-backpressure exit observes disposed state cleanly.
        var shutdownTask = client.ShutdownAsync(TimeSpan.FromSeconds(5), AbortToken).AsTask();
        releaseHandlers.TrySetResult();
        await shutdownTask.Bounded(TimeSpan.FromSeconds(5));
        allowConsumeExit.TrySetResult();

        await cts.CancelAsync();
        await listenTask.Bounded(TimeSpan.FromSeconds(5));

        exceptionLogs
            .Should()
            .NotContain(l =>
                l.Reason != null && l.Reason.Contains(nameof(ObjectDisposedException), StringComparison.Ordinal)
            );

        static async IAsyncEnumerable<INatsJSMsg<ReadOnlyMemory<byte>>> _BackpressureThenWaitForShutdown(
            INatsJSMsg<ReadOnlyMemory<byte>>[] messages,
            Task allowExit
        )
        {
            foreach (var msg in messages)
            {
                yield return msg;
            }

            await allowExit.ConfigureAwait(false);
        }
    }

    [Fact]
    public async Task should_exit_every_instance_core_subscription_loop_cleanly_on_shutdown()
    {
        await using var client = _CreateClient();
        await using var connection = new NatsConnection(NatsOpts.Default);
        var listener = new NatsEveryInstanceListener(client, "test-group", TimeProvider.System, connection);

        var channel = System.Threading.Channels.Channel.CreateUnbounded<NatsMsg<ReadOnlyMemory<byte>>>();
        var subscription = Substitute.For<INatsSub<ReadOnlyMemory<byte>>>();
        subscription.Subject.Returns("orders.created");
        subscription.Msgs.Returns(channel.Reader);

        using var listenCts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var consumeTask = listener.ConsumeCoreSubscriptionAsync(subscription, listenCts.Token);

        await client.ShutdownAsync(TimeSpan.FromSeconds(5), AbortToken);

        // Must exit promptly on shutdown without waiting for listenCts or throwing ObjectDisposedException.
        await consumeTask.Bounded(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task should_still_invoke_on_reestablished_when_every_instance_reconnect_ping_fails()
    {
        var reestablished = _Tcs();
        var logs = new ConcurrentQueue<LogMessageEventArgs>();
        await using var client = _CreateClient(onLog: logs.Enqueue);
        client.AttachReestablishedCallback(_ =>
        {
            reestablished.TrySetResult();
            return Task.CompletedTask;
        });
        client.Ready.TrySetResult();

        var connection = Substitute.For<INatsConnection>();
        connection
            .PingAsync(Arg.Any<CancellationToken>())
            .Returns<ValueTask<TimeSpan>>(_ => ValueTask.FromException<TimeSpan>(new NatsTimeoutException()));

        var listener = new NatsEveryInstanceListener(client, "test-group", TimeProvider.System, connection);

        var onDisconnected = typeof(NatsEveryInstanceListener).GetMethod(
            "_OnConnectionDisconnectedAsync",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;
        var onOpened = typeof(NatsEveryInstanceListener).GetMethod(
            "_OnConnectionOpenedAsync",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;

        await (ValueTask)onDisconnected.Invoke(listener, [connection, new NatsEventArgs("disconnected")])!;
        await (ValueTask)onOpened.Invoke(listener, [connection, new NatsEventArgs("opened")])!;

        await reestablished.Task.Bounded(TimeSpan.FromSeconds(5));
        logs.Should().Contain(log => log.LogType == MqLogType.ExceptionReceived);
    }

    [Fact]
    public async Task should_not_invoke_on_reestablished_when_every_instance_client_disposes_during_reconnect_ping()
    {
        var reestablishedCalls = 0;
        var pingStarted = _Tcs();
        var releasePing = _Tcs<TimeSpan>();
        await using var client = _CreateClient();
        client.AttachReestablishedCallback(_ =>
        {
            Interlocked.Increment(ref reestablishedCalls);
            return Task.CompletedTask;
        });
        client.Ready.TrySetResult();

        var connection = Substitute.For<INatsConnection>();
        connection
            .PingAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                pingStarted.TrySetResult();
                return new ValueTask<TimeSpan>(releasePing.Task);
            });

        var listener = new NatsEveryInstanceListener(client, "test-group", TimeProvider.System, connection);

        var onDisconnected = typeof(NatsEveryInstanceListener).GetMethod(
            "_OnConnectionDisconnectedAsync",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;
        var onOpened = typeof(NatsEveryInstanceListener).GetMethod(
            "_OnConnectionOpenedAsync",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;

        await (ValueTask)onDisconnected.Invoke(listener, [connection, new NatsEventArgs("disconnected")])!;
        var openedTask = ((ValueTask)onOpened.Invoke(listener, [connection, new NatsEventArgs("opened")])!).AsTask();
        await pingStarted.Task.Bounded(TimeSpan.FromSeconds(5));

        await client.DisposeAsync();
        releasePing.SetResult(TimeSpan.FromMilliseconds(1));
        await openedTask.Bounded(TimeSpan.FromSeconds(5));

        Volatile.Read(ref reestablishedCalls).Should().Be(0);
    }

    [Fact]
    public async Task should_not_report_connect_error_when_jetstream_returns_a_4xx_api_refusal()
    {
        // Inject 6 consecutive 4xx refusals (past default MaxConsecutiveConsumeFailures = 5) before recovering to prove
        // persistent client refusals neither emit ConnectError nor escalate into BrokerConnectionException.
        var time = new TimerSignalingFakeTimeProvider();
        var logs = new ConcurrentQueue<LogMessageEventArgs>();
        var attempts = 0;
        var recovered = _Tcs();

        await using var client = _CreateClient(
            timeProvider: time,
            consumerFactory: (_, _, token) =>
            {
                if (Interlocked.Increment(ref attempts) <= 6)
                {
                    return Task.FromException<INatsJSConsumer>(
                        new NatsJSApiException(new ApiError { Code = 403, Description = "permissions violation" })
                    );
                }

                recovered.TrySetResult();
                return Task.FromResult(_Consumer((_, ct) => _Deliver(ct)));
            },
            onLog: logs.Enqueue
        );

        await using var listening = await _StartListeningAsync(client, ["orders.created"]);
        for (var i = 0; i < 6; i++)
        {
            await time.WaitForTimerAsync(AbortToken);
            time.Advance(TimeSpan.FromMinutes(2));
        }

        await recovered.Task.Bounded(TimeSpan.FromSeconds(5));

        logs.Should().NotContain(args => args.LogType == MqLogType.ConnectError);
        logs.Count(args => args.LogType == MqLogType.AsyncErrorEvent).Should().Be(6);
    }

    [Fact]
    public async Task should_heartbeat_from_the_live_durables_ack_wait_instead_of_the_local_default()
    {
        // Local options keep the 30 s default AckWait, while the bound live durable on the broker uses 10 s.
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var msg = _Message();
        var progressCount = 0;
        msg.AckProgressAsync(default, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                Interlocked.Increment(ref progressCount);
                return ValueTask.CompletedTask;
            });

        var consumer = _Consumer(msg);
        consumer.Info.Returns(
            new ConsumerInfo
            {
                StreamName = "headless-bus-orders",
                Name = "bus_test-group",
                Config = new ConsumerConfig("bus_test-group") { AckWait = TimeSpan.FromSeconds(10) },
            }
        );

        var (blockHandler, handlerStarted, releaseHandler) = _BlockingHandler();
        await using var client = _CreateClient(
            groupConcurrent: 0,
            consumer: consumer,
            timeProvider: timeProvider,
            onMessage: blockHandler,
            onLog: _ => { }
        );

        await using var listening = await _StartListeningAsync(
            client,
            ["orders.created"],
            releaseOnDispose: releaseHandler
        );
        await handlerStarted.Task.Bounded(TimeSpan.FromSeconds(5));

        // Advancing by half the live 10 s AckWait (5 s) must fire the heartbeat; the local 30 s default would wait 15 s.
        await timeProvider.WaitForTimerAsync(AbortToken);
        timeProvider.Advance(TimeSpan.FromSeconds(5));

        Volatile.Read(ref progressCount).Should().Be(1);
    }

    [Fact]
    public async Task should_heartbeat_all_buffered_messages_while_concurrent_handler_slots_are_saturated()
    {
        // Two handler slots are saturated by slow deliveries while two more deliveries are already pulled by NATS.Net.
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var m1 = _Message();
        var m2 = _Message();
        var m3 = _Message();
        var m4 = _Message();

        var progress = new int[4];
        INatsJSMsg<ReadOnlyMemory<byte>>[] all = [m1, m2, m3, m4];
        for (var i = 0; i < all.Length; i++)
        {
            var index = i;
            all[index]
                .AckProgressAsync(default, AbortToken)
                .ReturnsForAnyArgs(_ =>
                {
                    Interlocked.Increment(ref progress[index]);
                    return ValueTask.CompletedTask;
                });
        }

        var pullCanceled = _Tcs();
        var allYielded = _Tcs();
        var secondPullOpened = _Tcs();
        var pullCalls = 0;
        var consumer = _Consumer(
            (call, token) =>
            {
                Interlocked.Increment(ref pullCalls);
                return call == 0
                    ? _DeliverAndSignal([m1, m2, m3, m4], allYielded, pullCanceled, token)
                    : _Deliver(token, idled: secondPullOpened);
            }
        );

        var activeHandlers = 0;
        var twoHandlersStarted = _Tcs();
        var releaseFirstWave = _Tcs();
        var settledCount = 0;
        var allSettled = _Tcs();

        await using var client = _CreateClient(groupConcurrent: 2, consumer: consumer, timeProvider: timeProvider);
        client.AttachCallbacks(
            async (_, sender) =>
            {
                if (Interlocked.Increment(ref activeHandlers) <= 2)
                {
                    if (Volatile.Read(ref activeHandlers) == 2)
                    {
                        twoHandlersStarted.TrySetResult();
                    }

                    await releaseFirstWave.Task.Bounded(TimeSpan.FromSeconds(5));
                }

                await client.CommitAsync(sender, CancellationToken.None);
                if (Interlocked.Increment(ref settledCount) == 4)
                {
                    allSettled.TrySetResult();
                }
            },
            _ => { }
        );

        await using var listening = await _StartListeningAsync(
            client,
            ["orders.created"],
            releaseOnDispose: releaseFirstWave
        );

        await twoHandlersStarted.Task.Bounded(TimeSpan.FromSeconds(5));
        await allYielded.Task.Bounded(TimeSpan.FromSeconds(5));
        await pullCanceled.Task.Bounded(TimeSpan.FromSeconds(5));

        // While m1 and m2 occupy every slot past AckWait, both buffered deliveries (m3 and m4) must also heartbeat.
        await timeProvider.AdvanceUntilAsync(
            () => progress.All(static count => Volatile.Read(ref count) > 0),
            TimeSpan.FromSeconds(30),
            AbortToken
        );

        Volatile.Read(ref pullCalls).Should().Be(1, "no new pull should open while buffered deliveries wait");
        progress.Should().OnlyContain(count => count > 0);

        releaseFirstWave.TrySetResult();
        await allSettled.Task.Bounded(TimeSpan.FromSeconds(5));
        await secondPullOpened.Task.Bounded(TimeSpan.FromSeconds(5));

        foreach (var msg in all)
        {
            await msg.ReceivedWithAnyArgs(1).AckAsync(default, AbortToken);
        }
    }

    [Fact]
    public async Task should_fall_back_to_local_ack_wait_when_live_durable_ack_wait_is_zero()
    {
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var options = _Options(o => o.ConsumerOptions = config => config.AckWait = TimeSpan.FromSeconds(12));
        var msg = _Message();
        var progressCount = 0;
        msg.AckProgressAsync(default, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                Interlocked.Increment(ref progressCount);
                return ValueTask.CompletedTask;
            });

        var consumer = _Consumer(msg);
        consumer.Info.Returns(
            new ConsumerInfo
            {
                StreamName = "headless-bus-orders",
                Name = "bus_test-group",
                Config = new ConsumerConfig("bus_test-group") { AckWait = TimeSpan.Zero },
            }
        );

        var (blockHandler, handlerStarted, releaseHandler) = _BlockingHandler();
        await using var client = _CreateClient(
            groupConcurrent: 0,
            options: options,
            consumer: consumer,
            timeProvider: timeProvider,
            onMessage: blockHandler,
            onLog: _ => { }
        );

        await using var listening = await _StartListeningAsync(
            client,
            ["orders.created"],
            releaseOnDispose: releaseHandler
        );
        await handlerStarted.Task.Bounded(TimeSpan.FromSeconds(5));

        await timeProvider.WaitForTimerAsync(AbortToken);
        timeProvider.Advance(TimeSpan.FromSeconds(6));

        Volatile.Read(ref progressCount).Should().Be(1);
    }

    [Fact]
    public async Task should_nak_a_sequential_delivery_waiting_for_its_slot_when_paused()
    {
        var running = _Message();
        var waiting = _Message();
        var released = _SignalOnNak(waiting);
        var (blockHandler, handlerStarted, releaseHandler) = _BlockingHandler();
        var dispatched = 0;

        await using var client = _CreateClient(
            groupConcurrent: 1,
            consumer: _Consumer(running, waiting),
            onMessage: (message, sender) =>
            {
                Interlocked.Increment(ref dispatched);
                return blockHandler(message, sender);
            },
            onLog: _ => { }
        );

        await using var listening = await _StartListeningAsync(
            client,
            ["orders.created"],
            releaseOnDispose: releaseHandler
        );
        await handlerStarted.Task.Bounded(TimeSpan.FromSeconds(5));

        await client.PauseAsync(AbortToken);
        await released.Bounded(TimeSpan.FromSeconds(5));
        releaseHandler.TrySetResult();

        Volatile.Read(ref dispatched).Should().Be(1);
        await waiting.Received(1).NakAsync(null, CancellationToken.None);
    }

    [Fact]
    public async Task should_refuse_buffered_deliveries_without_hanging_when_concurrent_pull_fails()
    {
        var m1 = _Message();
        var m2 = _Message();
        var m3 = _Message();
        var m3Released = _SignalOnNak(m3);
        var failure = new NatsConnectionFailedException("socket dropped");
        var consumer = _Consumer((_, _) => _Fail(failure, m1, m2, m3));

        var twoStarted = _Tcs();
        var started = 0;
        var releaseHandlers = _Tcs();
        await using var client = _CreateClient(
            groupConcurrent: 2,
            consumer: consumer,
            onMessage: async (_, _) =>
            {
                if (Interlocked.Increment(ref started) == 2)
                {
                    twoStarted.TrySetResult();
                }

                await releaseHandlers.Task.Bounded(TimeSpan.FromSeconds(5));
            },
            onLog: _ => { }
        );

        await using var listening = await _StartListeningAsync(
            client,
            ["orders.created"],
            ignoreOutcome: true,
            releaseOnDispose: releaseHandlers
        );

        await twoStarted.Task.Bounded(TimeSpan.FromSeconds(5));
        await m3Released.Bounded(TimeSpan.FromSeconds(5));

        var act = async () => await listening.Task.Bounded(TimeSpan.FromSeconds(5));
        await act.Should().ThrowAsync<NatsConnectionFailedException>();
        await m3.Received(1).NakAsync(null, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_nak_all_buffered_undispatched_messages_on_pause_or_shutdown(bool pauseInsteadOfShutdown)
    {
        var m1 = _Message();
        var m2 = _Message();
        var m3 = _Message();
        var m4 = _Message();
        var m3Released = _SignalOnNak(m3);
        var m4Released = _SignalOnNak(m4);
        var allYielded = _Tcs();
        var consumer = _Consumer(
            (call, token) => call == 0 ? _DeliverAndSignal([m1, m2, m3, m4], allYielded, null, token) : _Deliver(token)
        );

        var dispatched = 0;
        var twoStarted = _Tcs();
        var releaseHandlers = _Tcs();

        await using var client = _CreateClient(
            groupConcurrent: 2,
            consumer: consumer,
            onMessage: async (_, _) =>
            {
                if (Interlocked.Increment(ref dispatched) == 2)
                {
                    twoStarted.TrySetResult();
                }

                await releaseHandlers.Task.Bounded(TimeSpan.FromSeconds(5));
            },
            onLog: _ => { }
        );

        await using var listening = await _StartListeningAsync(
            client,
            ["orders.created"],
            ignoreOutcome: true,
            releaseOnDispose: releaseHandlers
        );

        await twoStarted.Task.Bounded(TimeSpan.FromSeconds(5));
        await allYielded.Task.Bounded(TimeSpan.FromSeconds(5));

        if (pauseInsteadOfShutdown)
        {
            await client.PauseAsync(AbortToken);
            await Task.WhenAll(m3Released, m4Released).Bounded(TimeSpan.FromSeconds(5));
            releaseHandlers.TrySetResult();
        }
        else
        {
            var shutdown = client.ShutdownAsync(TimeSpan.FromSeconds(30), AbortToken).AsTask();
            await Task.WhenAll(m3Released, m4Released).Bounded(TimeSpan.FromSeconds(5));
            releaseHandlers.TrySetResult();
            await shutdown.Bounded(TimeSpan.FromSeconds(5));
        }

        Volatile.Read(ref dispatched).Should().Be(2);
        await m3.Received(1).NakAsync(null, CancellationToken.None);
        await m4.Received(1).NakAsync(null, CancellationToken.None);
    }

    [Fact]
    public async Task should_exit_durable_loop_cleanly_without_error_when_paused_client_shuts_down()
    {
        var timeProvider = new FakeTimeProvider();
        var logs = new ConcurrentQueue<LogMessageEventArgs>();

        var consumer = Substitute.For<INatsJSConsumer>();
        consumer.Info.Returns(
            new ConsumerInfo
            {
                StreamName = "test-stream",
                Name = "test-durable",
                Config = new ConsumerConfig { AckWait = TimeSpan.FromSeconds(30) },
            }
        );

        await using var client = _CreateClient(
            consumer: consumer,
            timeProvider: timeProvider,
            onMessage: (_, _) => Task.CompletedTask,
            onLog: args => logs.Enqueue(args)
        );
        await client.SubscribeAsync(["orders.created"], AbortToken);
        await client.PauseAsync(AbortToken);

        using var listenCts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var listening = client.ListeningAsync(TimeSpan.FromMilliseconds(50), listenCts.Token).AsTask();
        await client.WaitUntilReadyAsync(AbortToken).AsTask().Bounded(TimeSpan.FromSeconds(5));

        // Shut down while parked at PauseGate without cancelling the listener token: the loop must exit cleanly
        // with no errors and without entering retry backoff on the fake clock.
        await client.ShutdownAsync(TimeSpan.FromSeconds(5), AbortToken);
        await listening.Bounded(TimeSpan.FromSeconds(5));

        logs.Should().BeEmpty();
    }

    [Fact]
    public async Task should_preserve_delivery_order_for_sequential_concurrency_one_consumer()
    {
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var m1 = _Message(new NatsHeaders { { Headers.MessageId, "m1" }, { Headers.MessageName, "TestEvent" } });
        var m2 = _Message(new NatsHeaders { { Headers.MessageId, "m2" }, { Headers.MessageName, "TestEvent" } });
        var m3 = _Message(new NatsHeaders { { Headers.MessageId, "m3" }, { Headers.MessageName, "TestEvent" } });
        var m2Progress = 0;
        m2.AckProgressAsync(default, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                Interlocked.Increment(ref m2Progress);
                return ValueTask.CompletedTask;
            });

        var m1Started = _Tcs();
        var releaseM1 = _Tcs();
        var allDone = _Tcs();
        var order = new List<string>();
        var concurrent = 0;
        var maxConcurrent = 0;

        await using var client = _CreateClient(
            groupConcurrent: 1,
            consumer: _Consumer(m1, m2, m3),
            timeProvider: timeProvider,
            onMessage: async (message, _) =>
            {
                var running = Interlocked.Increment(ref concurrent);
                maxConcurrent = Math.Max(maxConcurrent, running);
                try
                {
                    var id = message.Headers[Headers.MessageId]!;
                    lock (order)
                    {
                        order.Add(id);
                    }

                    if (string.Equals(id, "m1", StringComparison.Ordinal))
                    {
                        m1Started.TrySetResult();
                        await releaseM1.Task.Bounded(TimeSpan.FromSeconds(5));
                    }

                    if (string.Equals(id, "m3", StringComparison.Ordinal))
                    {
                        allDone.TrySetResult();
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref concurrent);
                }
            },
            onLog: _ => { }
        );

        await using var listening = await _StartListeningAsync(client, ["orders.created"], releaseOnDispose: releaseM1);

        await m1Started.Task.Bounded(TimeSpan.FromSeconds(5));
        await timeProvider.AdvanceUntilAsync(
            () => Volatile.Read(ref m2Progress) > 0,
            TimeSpan.FromSeconds(30),
            AbortToken
        );

        releaseM1.TrySetResult();
        await allDone.Task.Bounded(TimeSpan.FromSeconds(5));

        maxConcurrent.Should().Be(1);
        order.Should().Equal("m1", "m2", "m3");
        Volatile.Read(ref m2Progress).Should().BePositive();
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("2.9.25", false)]
    [InlineData("2.10.3", false)]
    [InlineData("2.10.4", true)]
    [InlineData("2.11.0-beta.2", true)]
    [InlineData("not-a-version", false)]
    public void should_send_a_terminate_reason_only_to_a_server_that_parses_it(string? serverVersion, bool sent)
    {
        const string expected = "malformed headless envelope: InvalidDataException";
        NatsConsumerClient.TerminateReason(serverVersion, expected).Should().Be(sent ? expected : null);
    }

    [Fact]
    public async Task should_cancel_each_receive_lease_with_its_own_token_when_leases_overlap()
    {
        // Two listeners hold leases at once, each linked to its own stopping token.
        await using var client = _CreateClient();
        using var firstStop = new CancellationTokenSource();
        using var secondStop = new CancellationTokenSource();
        using var first = client.AcquireReceiveLease(firstStop.Token);
        using var second = client.AcquireReceiveLease(secondStop.Token);

        await firstStop.CancelAsync();

        // The earlier lease still cancels, though a later one linked another token.
        first.Token.IsCancellationRequested.Should().BeTrue();
        second.Token.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task should_cancel_every_held_receive_lease_when_pause_async()
    {
        await using var client = _CreateClient();
        using var stop = new CancellationTokenSource();
        using var lease = client.AcquireReceiveLease(stop.Token);

        await client.PauseAsync(AbortToken);

        lease.Token.IsCancellationRequested.Should().BeTrue();
    }

    // Reports a missed heartbeat on every pull, as NATS.Net does when the server goes silent, and ends with whatever the
    // notification handler throws.
    private static async IAsyncEnumerable<INatsJSMsg<ReadOnlyMemory<byte>>> _MissHeartbeats(
        NatsJSConsumeOpts opts,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        // The cap under test is 2, so the handler throws long before the pulls run out.
        for (var pull = 0; pull < 10; pull++)
        {
            await opts.NotificationHandler!(NatsJSTimeoutNotification.Default, cancellationToken);
        }

        yield break;
    }

    // Idles until the consume is cancelled, then yields one message it had buffered, as a draining consume does.
    private static async IAsyncEnumerable<INatsJSMsg<ReadOnlyMemory<byte>>> _DeliverAfterCancel(
        INatsJSMsg<ReadOnlyMemory<byte>> buffered,
        TaskCompletionSource started,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        started.TrySetResult();
        await _WaitUntilCanceledAsync(cancellationToken);
        yield return buffered;
    }

    // Stands in for INatsJSConsumer.ConsumeAsync: each call is one consume, given its zero-based index and its token.
    private static INatsJSConsumer _Consumer(
        Func<int, CancellationToken, IAsyncEnumerable<INatsJSMsg<ReadOnlyMemory<byte>>>> consume
    )
    {
        var consumer = Substitute.For<INatsJSConsumer>();
        var calls = 0;
        consumer
            .ConsumeAsync(NatsRawSerializer<ReadOnlyMemory<byte>>.Default, default, AbortToken)
            .ReturnsForAnyArgs(call => consume(Interlocked.Increment(ref calls) - 1, call.Arg<CancellationToken>()));
        return consumer;
    }

    private static INatsJSConsumer _Consumer(params INatsJSMsg<ReadOnlyMemory<byte>>[] messages) =>
        _Consumer((_, token) => _Deliver(token, messages: messages));

    // Yields every message in one pull, signals once the last has been yielded, then waits for cancellation.
    private static async IAsyncEnumerable<INatsJSMsg<ReadOnlyMemory<byte>>> _DeliverAndSignal(
        IReadOnlyList<INatsJSMsg<ReadOnlyMemory<byte>>> messages,
        TaskCompletionSource allYielded,
        TaskCompletionSource? canceled,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        foreach (var message in messages)
        {
            yield return message;
        }

        allYielded.TrySetResult();
        await _WaitUntilCanceledAsync(cancellationToken, canceled);
    }

    // Yields the messages, then idles like an empty pull until the token cancels, and ends quietly as a consume with
    // DrainOnCancel does.
    private static async IAsyncEnumerable<INatsJSMsg<ReadOnlyMemory<byte>>> _Deliver(
        [EnumeratorCancellation] CancellationToken cancellationToken,
        TaskCompletionSource? idled = null,
        TaskCompletionSource? drained = null,
        params INatsJSMsg<ReadOnlyMemory<byte>>[] messages
    )
    {
        foreach (var message in messages)
        {
            yield return message;
        }

        idled?.TrySetResult();
        await _WaitUntilCanceledAsync(cancellationToken, drained);
    }

    // Idles like an empty pull until the token cancels, then holds the drain open until the given task completes.
    private static async IAsyncEnumerable<INatsJSMsg<ReadOnlyMemory<byte>>> _DrainUntil(
        Task drainEnds,
        TaskCompletionSource idled,
        TaskCompletionSource draining,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        idled.TrySetResult();
        await _WaitUntilCanceledAsync(cancellationToken, draining);
        await drainEnds.WaitAsync(AbortToken).Bounded();
        yield break;
    }

    private static async Task _WaitUntilCanceledAsync(
        CancellationToken cancellationToken,
        TaskCompletionSource? onCancel = null
    )
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            onCancel?.TrySetResult();
        }
    }

    // Yields the messages, then fails the consume.
    private static async IAsyncEnumerable<INatsJSMsg<ReadOnlyMemory<byte>>> _Fail(
        Exception failure,
        params INatsJSMsg<ReadOnlyMemory<byte>>[] messages
    )
    {
        foreach (var message in messages)
        {
            yield return message;
        }

        await Task.FromException(failure);
    }

    private static INatsJSMsg<ReadOnlyMemory<byte>> _Message(NatsHeaders? headers = null, string? subject = null)
    {
        var msg = Substitute.For<INatsJSMsg<ReadOnlyMemory<byte>>>();
        msg.Data.Returns(new ReadOnlyMemory<byte>("test"u8.ToArray()));
        msg.Headers.Returns(headers ?? _CreateHeaders());
        if (subject is not null)
        {
            msg.Subject.Returns(subject);
        }

        return msg;
    }

    private static NatsHeaders _CreateHeaders() =>
        new() { { Headers.MessageId, "msg-1" }, { Headers.MessageName, "TestEvent" } };

    private static MsOptions.IOptions<NatsMessagingOptions> _Options(Action<NatsMessagingOptions> configure)
    {
        var options = new NatsMessagingOptions { Servers = "nats://localhost:4222" };
        configure(options);
        return MsOptions.Options.Create(options);
    }

    private static bool _MatchesLog(LogMessageEventArgs args, MqLogType logType, string text) =>
        args.LogType == logType && args.Reason?.Contains(text, StringComparison.Ordinal) == true;

    private static TaskCompletionSource _Tcs() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource<T> _Tcs<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static Task _SignalOnNak(INatsJSMsg<ReadOnlyMemory<byte>> msg)
    {
        var tcs = _Tcs();
        msg.NakAsync(default, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                tcs.TrySetResult();
                return ValueTask.CompletedTask;
            });
        return tcs.Task;
    }

    private static (
        Func<TransportMessage, object?, Task> Handler,
        TaskCompletionSource Started,
        TaskCompletionSource Release
    ) _BlockingHandler()
    {
        var started = _Tcs();
        var release = _Tcs();
        return (
            async (_, _) =>
            {
                started.TrySetResult();
                await release.Task.Bounded();
            },
            started,
            release
        );
    }

    private async Task<ConsumerConfig> _CaptureBoundConfigAsync(
        IServiceProvider services,
        IEnumerable<string> topics,
        string groupName = "test-group",
        MsOptions.IOptions<NatsMessagingOptions>? options = null
    )
    {
        var consumer = _Consumer();
        var bound = _Tcs<ConsumerConfig>();
        await using var client = _CreateClient(
            groupName,
            options: options,
            serviceProvider: services,
            consumerFactory: (_, config, _) =>
            {
                bound.TrySetResult(config);
                return Task.FromResult(consumer);
            }
        );
        await using var listening = await _StartListeningAsync(client, topics);
        return await bound.Task.Bounded(TimeSpan.FromSeconds(5));
    }

    private NatsConsumerClient _CreateClient(
        string groupName = "test-group",
        byte groupConcurrent = 1,
        MsOptions.IOptions<NatsMessagingOptions>? options = null,
        IServiceProvider? serviceProvider = null,
        INatsJSConsumer? consumer = null,
        Func<string, ConsumerConfig, CancellationToken, Task<INatsJSConsumer>>? consumerFactory = null,
        MessageLane lane = MessageLane.Bus,
        TimeProvider? timeProvider = null,
        Func<NatsConnection, Task>? connect = null,
        Func<NatsConnection, ValueTask>? disposeConnection = null,
        Func<TransportMessage, object?, Task>? onMessage = null,
        Action<LogMessageEventArgs>? onLog = null
    )
    {
        var client = new NatsConsumerClient(
            groupName,
            groupConcurrent,
            options ?? _options,
            serviceProvider ?? _serviceProvider,
            consumerFactory ?? (consumer is null ? null : (_, _, _) => Task.FromResult(consumer)),
            lane,
            timeProvider,
            connect,
            disposeConnection
        );
        if (onMessage is not null || onLog is not null)
        {
            client.AttachCallbacks(onMessage, onLog);
        }

        return client;
    }

    private static async Task<ListeningScope> _StartListeningAsync(
        NatsConsumerClient client,
        IEnumerable<string>? topics = null,
        bool ignoreOutcome = false,
        TaskCompletionSource? releaseOnDispose = null,
        CancellationToken? cancellationToken = null
    )
    {
        if (topics is not null)
        {
            await client.SubscribeAsync(topics, cancellationToken ?? AbortToken);
        }

        return new ListeningScope(client, ignoreOutcome, releaseOnDispose);
    }

    private sealed class ListeningScope : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly bool _ignoreOutcome;
        private readonly TaskCompletionSource? _releaseOnDispose;

        public ListeningScope(NatsConsumerClient client, bool ignoreOutcome, TaskCompletionSource? releaseOnDispose)
        {
            _ignoreOutcome = ignoreOutcome;
            _releaseOnDispose = releaseOnDispose;
            Task = client.ListeningAsync(TimeSpan.FromMilliseconds(50), _cts.Token).AsTask();
        }

        public Task Task { get; }

        public CancellationToken Token => _cts.Token;

        public Task CancelAsync() => _cts.CancelAsync();

        public async ValueTask DisposeAsync()
        {
            _releaseOnDispose?.TrySetResult();
            await _cts.CancelAsync();

            if (_ignoreOutcome)
            {
                await Task.ContinueWith(
                    static _ => { },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                );
            }
            else
            {
                try
                {
                    await Task.Bounded(TimeSpan.FromSeconds(5));
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                {
                    // Normal shutdown.
                }
            }

            _cts.Dispose();
        }
    }

    private sealed record ShardedOrder(string TenantId);

    // Captures settlement-failure measurements on the creating test's async flow only, avoiding parallel test bleed.
    private sealed class SettlementFailureRecorder : IDisposable
    {
        private static readonly AsyncLocal<SettlementFailureRecorder?> _Current = new();
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<Dictionary<string, object?>> _measurements = new();

        public SettlementFailureRecorder()
        {
            _Current.Value = this;
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (
                    string.Equals(instrument.Meter.Name, "Headless.Messaging", StringComparison.Ordinal)
                    && string.Equals(
                        instrument.Name,
                        "headless.messaging.settlement.failures",
                        StringComparison.Ordinal
                    )
                )
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>(
                (_, value, tags, _) =>
                {
                    if (!ReferenceEquals(_Current.Value, this))
                    {
                        return;
                    }

                    var tagMap = tags.ToArray().ToDictionary(t => t.Key, t => t.Value, StringComparer.Ordinal);
                    for (var i = 0; i < value; i++)
                    {
                        _measurements.Enqueue(tagMap);
                    }
                }
            );
            _listener.Start();
        }

        public IReadOnlyCollection<Dictionary<string, object?>> Measurements => [.. _measurements];

        public void Dispose()
        {
            _listener.Dispose();
            _Current.Value = null;
        }
    }
}
