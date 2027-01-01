// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Transport;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Tests.RequestReply;

namespace Tests;

public sealed class ConsumerRegisterTests : TestBase
{
    private const string _ReadyMessageName = "ready-messageName";
    private static readonly DateTimeOffset _FixedNow = new(2026, 10, 2, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task restart_keeps_consumer_shutdown_linked_to_the_host_token()
    {
        await using var provider = _CreateProvider();
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        using var hostCts = new CancellationTokenSource();

        await register.StartAsync(hostCts.Token);
        await register.ReStartAsync(force: true, AbortToken);
        await hostCts.CancelAsync();

        ConsumerRegisterReflection.GetStoppingCts(register).IsCancellationRequested.Should().BeTrue();
        await register.DisposeAsync();
    }

    [Fact]
    public async Task resume_group_async_propagates_resume_failures_after_logging_them()
    {
        await using var provider = _CreateProvider();
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        var client = Substitute.For<IConsumerClient>();
        client
            .ResumeAsync(AbortToken)
            .ReturnsForAnyArgs(_ => ValueTask.FromException(new InvalidOperationException("resume failed")));

        using var cts = new CancellationTokenSource();
        var handle = SubscriptionHandleProxy.Create(cts: cts);
        await handle.AddClientAsync(client);

        var act = async () => await ConsumerRegisterReflection.ResumeAsync(register, handle, 1L);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("resume failed");
    }

    [Fact]
    public async Task should_not_resume_group_when_register_is_quiesced()
    {
        await using var provider = _CreateProvider();
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        var client = Substitute.For<IConsumerClient>();
        client.ResumeAsync(AbortToken).ReturnsForAnyArgs(ValueTask.CompletedTask);

        using var cts = new CancellationTokenSource();
        var handle = SubscriptionHandleProxy.Create(cts: cts);
        await handle.AddClientAsync(client);
        handle.IsPaused = true;

        // Real shutdown sequence: Quiesce() sets _state to Disposing synchronously before returning.
        ((IProcessingServerShutdown)register).Quiesce();

        await ConsumerRegisterReflection.ResumeAsync(register, handle, 1L);

        handle
            .IsPaused.Should()
            .BeTrue("a quiesced register must not reopen transport for a group it is already draining");
        await client.DidNotReceiveWithAnyArgs().ResumeAsync(AbortToken);
    }

    [Fact]
    public async Task add_client_async_disposes_and_forgets_new_client_when_initial_pause_fails()
    {
        var client = Substitute.For<IConsumerClient>();
        client
            .PauseAsync(AbortToken)
            .ReturnsForAnyArgs(_ => ValueTask.FromException(new InvalidOperationException("pause failed")));
        client.DisposeAsync().Returns(ValueTask.CompletedTask);

        using var cts = new CancellationTokenSource();
        var handle = SubscriptionHandleProxy.Create(cts: cts, isPaused: true);

        var act = async () => await handle.AddClientAsync(client);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("pause failed");
        await client.Received(1).DisposeAsync();
        handle
            .SnapshotClients()
            .Should()
            .BeEmpty("a client that was never successfully paused must not remain registered");
    }

    [Fact]
    public async Task should_dispose_clients_concurrently_when_group_handle_shutdown()
    {
        var firstStarted = _Signal();
        var secondStarted = _Signal();
        var release = _Signal();
        var first = Substitute.For<IConsumerClient>();
        var second = Substitute.For<IConsumerClient>();
        first
            .ShutdownAsync(default, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                firstStarted.TrySetResult();
                return new ValueTask(release.Task);
            });
        second
            .ShutdownAsync(default, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                secondStarted.TrySetResult();
                return new ValueTask(release.Task);
            });

        using var cts = new CancellationTokenSource();
        var handle = SubscriptionHandleProxy.Create(cts: cts);
        await handle.AddClientAsync(first);
        await handle.AddClientAsync(second);

        var shutdown = handle.DisposeHandleAsync(TimeSpan.FromSeconds(5)).AsTask();
        await Task.WhenAll(firstStarted.Task, secondStarted.Task).WaitAsync(AbortToken).Bounded();

        release.TrySetResult();
        await shutdown;
    }

    [Fact]
    public async Task restart_disposes_cts_when_execute_async_throws()
    {
        await using var provider = _CreateProvider();
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        using var hostCts = new CancellationTokenSource();
        await register.StartAsync(hostCts.Token);

        // Swap selector and factory so startup enters the per-group loop and throws a non-BrokerConnectionException.
        ConsumerRegisterReflection.SetSelector(register, _CreateSingleGroupCache("fake-group"));
        var factorySub = Substitute.For<IConsumerClientFactory>();
        factorySub
            .CreateAsync(default!, AbortToken)
            .ReturnsForAnyArgs<Task<IConsumerClient>>(_ => throw new InvalidOperationException("boom"));
        ConsumerRegisterReflection.SetConsumerClientFactory(register, factorySub);

        var act = async () => await register.ReStartAsync(force: true, AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");

        // The CTS created inside ReStartAsync must have been disposed.
        var cts = ConsumerRegisterReflection.GetStoppingCts(register);
        var tokenAccess = () => cts.Token;
        tokenAccess.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public async Task restart_normalizes_halfopen_circuit_and_pauses_new_transport()
    {
        const string groupName = "fake-group";
        const string handleName = "0:fake-group";
        var mockCb = _CircuitBreakerWithOpenEpoch(handleName, 7L);
        mockCb.AbortHalfOpenProbeAsync(handleName).Returns(ValueTask.CompletedTask);
        mockCb.RemoveConsumerAsync(default!).ReturnsForAnyArgs(ValueTask.CompletedTask);

        await using var provider = _CreateProvider(mockCb);
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        using var hostCts = new CancellationTokenSource();
        await register.StartAsync(hostCts.Token);

        ConsumerRegisterReflection.SetCircuitBreaker(register, mockCb);
        ConsumerRegisterReflection.SetSelector(register, _CreateSingleGroupCache(groupName));

        await using var readyClient = new ReadyListeningConsumerClient();
        var factorySub = Substitute.For<IConsumerClientFactory>();
        factorySub
            .CreateAsync(default!, AbortToken)
            .ReturnsForAnyArgs(_ => Task.FromResult<IConsumerClient>(readyClient));
        ConsumerRegisterReflection.SetConsumerClientFactory(register, factorySub);

        await ConsumerRegisterReflection.StartSubscriptionsAsync(register);

        await mockCb.Received(1).AbortHalfOpenProbeAsync(handleName);
        var handle = ConsumerRegisterReflection.TryGetHandle(register, handleName);
        handle.Should().NotBeNull("handle should have been created for the group");
        handle!.IsPaused.Should().BeTrue("handle should be pre-paused when the circuit reports an open epoch");

        // A recovery callback launched before the restart bump arrives after epoch 7 and must not reopen transport.
        await ConsumerRegisterReflection.ResumeAsync(register, handle, 6L);
        readyClient.ResumeCount.Should().Be(0);

        await register.DisposeAsync();
    }

    [Fact]
    public async Task topology_rebuild_pauses_a_surviving_group_that_shares_a_reopened_circuit()
    {
        var circuitKey = CircuitBreakerKeys.For(MessageLane.Queue, "payments.ledger");
        var mockCb = _CircuitBreakerWithOpenEpoch(circuitKey, 7L);
        await using var provider = _CreateProvider(mockCb);
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        ConsumerRegisterReflection.SetCircuitBreaker(register, mockCb);

        var survivor = SubscriptionHandleProxy.Create(
            subscriptionName: "1:payments.captured",
            shape: "survivor",
            circuitKeys: [circuitKey]
        );
        ConsumerRegisterReflection.GetSubscriptionHandles(register).Add("1:payments.captured", survivor.Raw);

        var started = new KeyValuePair<ConsumerSubscriptionKey, IReadOnlyList<ConsumerExecutorDescriptor>>(
            new ConsumerSubscriptionKey("payments.refunded", MessageLane.Queue),
            [
                new ConsumerExecutorDescriptor
                {
                    Lane = MessageLane.Queue,
                    ConsumerType = typeof(object),
                    MessageName = "payments.refunded",
                    SubscriptionName = "payments.refunded",
                    ConsumerIdentity = "payments.ledger",
                },
            ]
        );

        await ConsumerRegisterReflection.PauseSurvivorsOfOpenCircuitsAsync(register, [started]);

        survivor.IsPaused.Should().BeTrue("a group that kept running must not deliver into an Open circuit");
    }

    [Fact]
    public async Task should_queue_topology_refresh_when_change_occurs_during_startup()
    {
        await using var provider = _CreateProvider();
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();

        // Set state to Starting (1) to simulate mid-startup.
        ConsumerRegisterReflection.SetState(register, 1);

        await register.OnTopologyChangedAsync(AbortToken);

        ConsumerRegisterReflection.GetPendingTopologyRefresh(register).Should().Be(1);
    }

    [Fact]
    public async Task should_not_complete_startup_until_consumer_listener_is_ready()
    {
        var startupClient = new StartupControlledConsumerClient();
        var factory = new SequencedConsumerClientFactory(startupClient);
        await using var provider = _CreateReadyConsumerProvider(factory: factory);
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        using var hostCts = new CancellationTokenSource();

        var startTask = register.StartAsync(hostCts.Token).AsTask();
        await startupClient.WaitUntilListeningEnteredAsync(AbortToken).Bounded();
        startTask.IsCompleted.Should().BeFalse("bootstrap readiness should wait for the consumer listener");

        startupClient.SignalReady();
        await startTask.Bounded();
        await register.DisposeAsync();
    }

    [Fact]
    public async Task should_finish_consumer_client_teardown_before_synchronous_dispose_returns()
    {
        var startupClient = new StartupControlledConsumerClient();
        var factory = new SequencedConsumerClientFactory(startupClient);
        await using var provider = _CreateReadyConsumerProvider(factory: factory);
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        using var hostCts = new CancellationTokenSource();
        await _StartReadyAsync(register, startupClient, hostCts.Token);
        startupClient.HoldDisposal();

        var disposeCall = Task.Run(register.Dispose, AbortToken);
        await startupClient.WaitUntilDisposalEnteredAsync(AbortToken);
        var returnedBeforeTeardown = disposeCall.IsCompleted;
        startupClient.ReleaseDisposal();
        await disposeCall.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        returnedBeforeTeardown.Should().BeFalse("synchronous dispose must wait for the client teardown");
        startupClient.IsDisposed.Should().BeTrue();
    }

    [Fact]
    public async Task should_listen_with_the_configured_consumer_poll_timeout()
    {
        var startupClient = new StartupControlledConsumerClient();
        var factory = new SequencedConsumerClientFactory(startupClient);
        await using var provider = _CreateReadyConsumerProvider(factory: factory, configureMessaging: setup =>
            setup.Options.ConsumerPollTimeout = TimeSpan.FromMilliseconds(250)
        );
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        using var hostCts = new CancellationTokenSource();

        await _StartReadyAsync(register, startupClient, hostCts.Token);

        startupClient.ListeningTimeout.Should().Be(TimeSpan.FromMilliseconds(250));
        await register.DisposeAsync();
    }

    [Fact]
    public async Task inbox_admission_should_settle_before_single_winner_dispatch_and_suppress_duplicate()
    {
        await using var client = new InboxConsumerClient();
        var dispatcher = Substitute.For<IDispatcher>();
        dispatcher
            .EnqueueToExecute(default!, default, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                client.CommitCount.Should().BePositive("admission must settle before dispatch acceleration");
                return ValueTask.CompletedTask;
            });

        await using var provider = _CreateReadyConsumerProvider(dispatcher: dispatcher);
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        var serializer = provider.GetRequiredService<IMessageSerializer>();
        _AttachInboxProcessor(provider, register, client, dispatcher, serializer);

        var origin = new Message(_ReadyHeaders("inbox-delivery"), new BootstrapReadyMessage());
        var transport = await serializer.SerializeToTransportMessageAsync(origin, AbortToken);

        await client.OnMessageCallback!(transport, null);
        await client.OnMessageCallback!(transport, null);

        client.CommitCount.Should().Be(2);
        await dispatcher
            .Received(1)
            .EnqueueToExecute(
                Arg.Is<MediumMessage>(message => message.InboxKey != null),
                Arg.Any<ConsumerExecutorDescriptor>(),
                CancellationToken.None
            );

        dispatcher
            .EnqueueToExecute(default!, default, AbortToken)
            .ReturnsForAnyArgs(ValueTask.FromException(new InvalidOperationException("dispatch acceleration failed")));
        transport.Headers[Headers.MessageId] = "inbox-delivery-after-settlement";

        await client.OnMessageCallback!(transport, null);

        client.CommitCount.Should().Be(3);
        client.RejectCount.Should().Be(0, "a persisted delivery must not be rejected after broker settlement");
    }

    [Fact]
    public async Task inbox_admission_should_store_the_received_body_instead_of_reserializing_the_payload()
    {
        await using var client = new InboxConsumerClient();
        var dispatcher = Substitute.For<IDispatcher>();
        var storage = Substitute.For<IDataStorage>();
        MediumMessage? admitted = null;
        storage
            .AdmitReceivedMessageAsync(default!, default!, default!, default!, default, default, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                admitted = call.ArgAt<MediumMessage>(3);
                return ValueTask.FromResult(new InboxAdmissionResult(InboxAdmissionDisposition.Winner, admitted));
            });

        await using var provider = _CreateReadyConsumerProvider(dispatcher: dispatcher);
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        var serializer = provider.GetRequiredService<IMessageSerializer>();
        _AttachInboxProcessor(provider, register, client, dispatcher, serializer, storage);

        // A producer body carrying a member the consumer type does not bind, which re-serialization would drop.
        var origin = new Message(_ReadyHeaders("inbox-raw-body"), new BootstrapReadyMessage());
        var serialized = await serializer.SerializeToTransportMessageAsync(origin, AbortToken);
        var body = """{ "ProducerOnly": 1 }"""u8.ToArray();

        await client.OnMessageCallback!(new TransportMessage(serialized.Headers, body), null);

        admitted.Should().NotBeNull();
        var stored = serializer.Deserialize(admitted!.Content)!;
        stored.Value.Should().BeOfType<JsonElement>().Which.GetRawText().Should().Be(Encoding.UTF8.GetString(body));
        stored.Headers[Headers.MessageId].Should().Be("inbox-raw-body");
        stored.Headers.Should().ContainKey(Headers.ExecutionInstanceId);
        serializer.Deserialize(stored.Value!, typeof(BootstrapReadyMessage)).Should().Be(new BootstrapReadyMessage());
        client.CommitCount.Should().Be(1);
    }

    [Fact]
    public async Task contract_version_mismatch_should_be_poisoned_before_deserialization()
    {
        await using var client = new InboxConsumerClient();
        var dispatcher = Substitute.For<IDispatcher>();
        var serializer = Substitute.For<IMessageSerializer>();
        serializer.Serialize(default!).ReturnsForAnyArgs("{}");

        await using var provider = _CreateReadyConsumerProvider(dispatcher: dispatcher, contractVersion: "2");
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        _AttachInboxProcessor(provider, register, client, dispatcher, serializer);

        await client.OnMessageCallback!(_ReadyTransport("contract-mismatch", (Headers.ContractVersion, "1")), null);

        client.CommitCount.Should().Be(1);
        client.RejectCount.Should().Be(0);
        serializer
            .ReceivedCalls()
            .Select(call => call.GetMethodInfo().Name)
            .Should()
            .NotContain(nameof(IMessageSerializer.DeserializeAsync));
        await dispatcher.DidNotReceiveWithAnyArgs().EnqueueToExecute(default!, default, AbortToken);
    }

    [Fact]
    public Task startup_cancels_when_consumer_factory_creation_is_blocked() =>
        _AssertStartupCancellationAsync(StartupBoundary.FactoryCreation);

    [Fact]
    public Task startup_cancels_when_fetching_message_names_is_blocked() =>
        _AssertStartupCancellationAsync(StartupBoundary.FetchMessageNames);

    [Fact]
    public Task startup_cancels_when_subscription_is_blocked() =>
        _AssertStartupCancellationAsync(StartupBoundary.Subscribe);

    [Fact]
    public async Task canceled_startup_shuts_down_when_its_cleanup_outruns_the_cancellation_callback()
    {
        // given a startup blocked in a call that ends on the thread that cancels it
        var factory = new InlineCancellationConsumerClientFactory(blockedCreation: 1);
        await using var provider = _CreateReadyConsumerProvider(factory: factory);
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        using var hostCts = new CancellationTokenSource();
        var startTask = register.StartAsync(hostCts.Token).AsTask();
        await factory.Blocked.Bounded();

        // when
        await hostCts.CancelAsync().Bounded();

        // then
        var act = async () => await startTask.Bounded();
        await act.Should().ThrowAsync<OperationCanceledException>();
        await Eventually.UntilAsync(
            () => ConsumerRegisterReflection.GetState(register) == 4,
            cancellationToken: AbortToken
        );
    }

    [Fact]
    public async Task canceled_restart_shuts_down_when_its_cleanup_outruns_the_cancellation_callback()
    {
        // given a restart blocked in a call that ends on the thread that cancels it
        var factory = new InlineCancellationConsumerClientFactory(blockedCreation: 2);
        await using var provider = _CreateReadyConsumerProvider(factory: factory);
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        using var hostCts = new CancellationTokenSource();
        await register.StartAsync(hostCts.Token).AsTask().Bounded();
        var restartTask = register.ReStartAsync(force: true, AbortToken).AsTask();
        await factory.Blocked.Bounded();

        // when
        await hostCts.CancelAsync().Bounded();

        // then the restart ends, quietly or with the cancellation, and the register still shuts down
        await Task.WhenAny(restartTask).Bounded();
        await Eventually.UntilAsync(
            () => ConsumerRegisterReflection.GetState(register) == 4,
            cancellationToken: AbortToken
        );
    }

    [Fact]
    public async Task should_bound_the_wait_for_a_running_restart_by_the_backoff_clock_when_shutting_down()
    {
        // given: a restart that holds the gate and never ends
        var backoffClock = new TimerSignalingFakeTimeProvider();
        await using var provider = _CreateReadyConsumerProvider(configureServices: services =>
            services.AddKeyedSingleton<TimeProvider>(MessagingOptions.BackoffClockServiceKey, backoffClock)
        );
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        var restartGate = ConsumerRegisterReflection.GetRestartGate(register);
        await restartGate.WaitAsync(AbortToken);
        var timeout = TimeSpan.FromMinutes(4);

        // when
        var budgetArmed = backoffClock.WatchForTimer(timeout);
        var stopping = ((IProcessingServerShutdown)register).StopAsync(timeout).AsTask();

        // then
        try
        {
            await budgetArmed.Bounded();
            stopping.IsCompleted.Should().BeFalse();
            backoffClock.Advance(timeout);
            await stopping.Bounded();
        }
        finally
        {
            restartGate.Release();
        }

        await Eventually.UntilAsync(
            () => ConsumerRegisterReflection.GetState(register) == 4,
            cancellationToken: AbortToken
        );
    }

    [Fact]
    public async Task should_dispose_a_client_that_connects_after_the_shutdown_listed_the_subscriptions_to_retire()
    {
        // given: one subscription consuming, and one whose transport is still connecting and ignores the start token
        var running = new StartupControlledConsumerClient();
        var late = new StartupControlledConsumerClient();
        var factory = new LateConnectingConsumerClientFactory(running);
        await using var provider = _CreateReadyConsumerProvider(factory: factory, configureMessaging: setup =>
            setup.AddConsumer<PlainQueueConsumer>()
        );
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        var start = register.StartAsync(AbortToken).AsTask();
        await running.WaitUntilListeningEnteredAsync(AbortToken).Bounded();
        await factory.Connecting.WaitAsync(AbortToken).Bounded();

        // when: the connect returns while the shutdown retires the running client, so its list is already taken
        running.HoldDisposal();
        var shutdown = register.DisposeAsync().AsTask();
        await running.WaitUntilDisposalEnteredAsync(AbortToken).Bounded();
        factory.Connect(late);

        // then
        var act = async () => await start.Bounded();
        await act.Should().ThrowAsync<OperationCanceledException>();
        running.ReleaseDisposal();
        await shutdown.Bounded();
        late.IsDisposed.Should().BeTrue("the shutdown retires only the subscriptions it listed");
    }

    [Fact]
    public async Task repeated_disposal_keeps_the_register_disposed()
    {
        // given
        await using var provider = _CreateReadyConsumerProvider();
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        using var hostCts = new CancellationTokenSource();
        await register.StartAsync(hostCts.Token).AsTask().Bounded();
        await register.DisposeAsync().AsTask().Bounded();

        // when
        await register.DisposeAsync().AsTask().Bounded();

        // then
        ConsumerRegisterReflection.GetState(register).Should().Be(4);
    }

    [Fact]
    public async Task should_mark_register_unhealthy_when_consumer_loop_fails_after_startup()
    {
        var failingClient = new PostStartupFailingConsumerClient();
        var factory = new SequencedConsumerClientFactory(failingClient);
        await using var provider = _CreateReadyConsumerProvider(factory: factory);
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        using var hostCts = new CancellationTokenSource();

        await register.StartAsync(hostCts.Token);
        register.IsHealthy().Should().BeTrue();

        failingClient.Fail(new InvalidOperationException("listener failed"));

        await Eventually.UntilAsync(
            () => !register.IsHealthy(),
            TimeSpan.FromSeconds(2),
            cancellationToken: AbortToken
        );
        await register.DisposeAsync();
    }

    [Fact]
    public void consumer_factory_contract_requires_explicit_lane()
    {
        var parameters = typeof(IConsumerClientFactory)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Single(method =>
                string.Equals(method.Name, nameof(IConsumerClientFactory.CreateAsync), StringComparison.Ordinal)
            )
            .GetParameters();

        parameters
            .Select(parameter => parameter.ParameterType)
            .Should()
            .Equal(typeof(ConsumerClientRequest), typeof(CancellationToken));
    }

    [Fact]
    public async Task should_wait_consumer_tasks_using_configured_timeout_not_legacy_two_seconds_when_pulse()
    {
        var fakeTime = new TimerSignalingFakeTimeProvider(DateTimeOffset.UnixEpoch);
        await using var provider = _CreateProvider(configureServices: services =>
            services.AddKeyedSingleton<TimeProvider>(MessagingOptions.BackoffClockServiceKey, fakeTime)
        );
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();

        var stillRunning = _Signal();
        using var handleCts = new CancellationTokenSource();
        var handle = SubscriptionHandleProxy.Create(cts: handleCts, consumerTasks: [stillRunning.Task]);
        var client = Substitute.For<IConsumerClient>();
        TimeSpan? receivedShutdownTimeout = null;
        client
            .ShutdownAsync(default, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                receivedShutdownTimeout = call.Arg<TimeSpan>();
                return ValueTask.CompletedTask;
            });
        client.DisposeAsync().Returns(ValueTask.CompletedTask);
        await handle.AddClientAsync(client);
        ConsumerRegisterReflection.GetSubscriptionHandles(register).Add("payments", handle.Raw);

        var pulse = register.PulseAsync(removeCircuitState: true, waitTimeout: TimeSpan.FromSeconds(30));

        try
        {
            // Past the legacy hardcoded 2s bound: under the configured 30s budget the wait must still be pending.
            await fakeTime.WaitForTimerAsync(AbortToken);
            fakeTime.Advance(TimeSpan.FromSeconds(3));
            pulse.IsCompleted.Should().BeFalse("PulseAsync must honor the configured waitTimeout, not the legacy 2s");

            fakeTime.Advance(TimeSpan.FromSeconds(17));
            stillRunning.TrySetResult();
            await pulse.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

            receivedShutdownTimeout.Should().Be(TimeSpan.FromSeconds(10));
            await client.Received(1).ShutdownAsync(Arg.Is(TimeSpan.FromSeconds(10)), Arg.Any<CancellationToken>());
        }
        finally
        {
            // A failed assertion must not leave the consumer task pending while disposing the register waits on it.
            stillRunning.TrySetResult();
        }
    }

    [Fact]
    public async Task stale_resume_is_skipped_after_newer_pause_has_been_applied()
    {
        var client = Substitute.For<IConsumerClient>();
        var (register, handle) = await _CreateGateFixtureAsync(client);

        await ConsumerRegisterReflection.PauseAsync(register, handle, 7);
        await ConsumerRegisterReflection.ResumeAsync(register, handle, 6);

        handle.IsPaused.Should().BeTrue();
        await client.DidNotReceiveWithAnyArgs().ResumeAsync(AbortToken);
    }

    [Fact]
    public async Task resume_does_not_hand_the_callers_ambient_state_to_the_client()
    {
        // given: a client whose resume starts deliveries, as RabbitMQ and Azure Service Bus do, so whatever it sees
        // here every later delivery would run under
        var ambient = new AsyncLocal<string?>();
        var seenByClient = "not resumed";
        var client = Substitute.For<IConsumerClient>();
        client
            .ResumeAsync(AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                seenByClient = ambient.Value;
                return ValueTask.CompletedTask;
            });
        var (register, handle) = await _CreateGateFixtureAsync(client);

        // when
        ambient.Value = "tenant-a";
        await ConsumerRegisterReflection.ResumeAsync(register, handle, 1);

        // then
        seenByClient.Should().BeNull();
        ambient.Value.Should().Be("tenant-a");
    }

    [Fact]
    public async Task newer_pause_waits_for_in_flight_resume_before_pausing_clients()
    {
        var client = Substitute.For<IConsumerClient>();
        var resumeEntered = _Signal();
        var releaseResume = _Signal();
        client
            .ResumeAsync(AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                resumeEntered.TrySetResult();
                return new ValueTask(releaseResume.Task);
            });
        var (register, handle) = await _CreateGateFixtureAsync(client);

        var resume = ConsumerRegisterReflection.ResumeAsync(register, handle, 2).AsTask();
        await resumeEntered.Task.Bounded();
        var pause = ConsumerRegisterReflection.PauseAsync(register, handle, 3).AsTask();
        pause.IsCompleted.Should().BeFalse();

        releaseResume.TrySetResult();
        await resume.WaitAsync(AbortToken).Bounded();
        await pause.WaitAsync(AbortToken).Bounded();

        await client.ReceivedWithAnyArgs(1).ResumeAsync(AbortToken);
        await client.ReceivedWithAnyArgs(1).PauseAsync(AbortToken);
        handle.IsPaused.Should().BeTrue();
    }

    [Fact]
    public async Task shared_client_resumes_only_when_no_other_consumer_circuit_is_open()
    {
        var circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        circuitBreaker.GetState("0:billing.b").Returns(CircuitBreakerState.Open);
        var register = _CreateRegister();
        ConsumerRegisterReflection.SetCircuitBreaker(register, circuitBreaker);

        var client = Substitute.For<IConsumerClient>();
        var handle = SubscriptionHandleProxy.Create(circuitKeys: ["0:billing.a", "0:billing.b"]);
        await handle.AddClientAsync(client);
        ConsumerRegisterReflection.GetSubscriptionHandles(register)["0:shared"] = handle.Raw;

        await ConsumerRegisterReflection.ApplyCircuitIntentAsync(register, "0:billing.a", true, 1L);
        await ConsumerRegisterReflection.ApplyCircuitIntentAsync(register, "0:billing.a", false, 2L);

        await client.ReceivedWithAnyArgs(1).PauseAsync(AbortToken);
        await client.DidNotReceiveWithAnyArgs().ResumeAsync(AbortToken);
        handle.IsPaused.Should().BeTrue();
    }

    [Fact]
    public async Task equal_epoch_pause_is_reapplied()
    {
        var client = Substitute.For<IConsumerClient>();
        var (register, handle) = await _CreateGateFixtureAsync(client);

        await ConsumerRegisterReflection.PauseAsync(register, handle, 4);
        await ConsumerRegisterReflection.PauseAsync(register, handle, 4);

        await client.ReceivedWithAnyArgs(2).PauseAsync(AbortToken);
        handle.IsPaused.Should().BeTrue();
    }

    [Fact]
    public async Task resume_failure_rethrows_after_the_gate_is_released()
    {
        var failingClient = Substitute.For<IConsumerClient>();
        var healthyClient = Substitute.For<IConsumerClient>();
        failingClient
            .ResumeAsync(AbortToken)
            .ReturnsForAnyArgs(_ => ValueTask.FromException(new InvalidOperationException("resume failed")));
        var (register, handle) = await _CreateGateFixtureAsync(failingClient, healthyClient);

        var act = async () => await ConsumerRegisterReflection.ResumeAsync(register, handle, 2);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("resume failed");

        failingClient.ClearReceivedCalls();
        healthyClient.ClearReceivedCalls();
        await ConsumerRegisterReflection.PauseAsync(register, handle, 3);
        await failingClient.DidNotReceiveWithAnyArgs().ResumeAsync(AbortToken);
        await healthyClient.ReceivedWithAnyArgs(1).PauseAsync(AbortToken);
    }

    [Fact]
    public async Task queued_resume_is_a_noop_when_handle_disposes_while_pause_holds_gate()
    {
        var client = Substitute.For<IConsumerClient>();
        var pauseEntered = _Signal();
        var releasePause = _Signal();
        client
            .PauseAsync(AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                pauseEntered.TrySetResult();
                return new ValueTask(releasePause.Task);
            });
        var (register, handle) = await _CreateGateFixtureAsync(client);

        var pause = ConsumerRegisterReflection.PauseAsync(register, handle, 3).AsTask();
        await pauseEntered.Task.Bounded();

        var resumeTask = ConsumerRegisterReflection.ResumeAsync(register, handle, 3).AsTask();
        await handle.DisposeHandleAsync(TimeSpan.FromSeconds(1));
        releasePause.TrySetResult();

        await pause.WaitAsync(AbortToken).Bounded();
        await resumeTask.WaitAsync(AbortToken).Bounded();

        handle.IsPaused.Should().BeTrue();
        await client.DidNotReceiveWithAnyArgs().ResumeAsync(AbortToken);
    }

    [Theory]
    [InlineData(false, LogLevel.Debug, 4114)]
    [InlineData(true, LogLevel.Warning, 4115)]
    public async Task open_admission_logs_expected_level_for_pause_state(
        bool pauseCompleted,
        LogLevel expectedLevel,
        int expectedEventId
    )
    {
        using var logs = new RecordingLoggerProvider();
        var circuitKey = $"0:{BootstrapReadyConsumer.Identity}";
        var mockCircuitBreaker = _CircuitBreakerWithOpenEpoch(circuitKey, 7L, halfOpenProbe: 4L);

        await using var provider = _CreateReadyConsumerProvider(
            circuitBreaker: mockCircuitBreaker,
            loggerProvider: logs
        );
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        ConsumerRegisterReflection.SetCircuitBreaker(register, mockCircuitBreaker);

        SubscriptionHandleProxy? handle = null;
        if (pauseCompleted)
        {
            handle = SubscriptionHandleProxy.Create(subscriptionName: BootstrapReadyConsumer.Identity);
            await handle.AddClientAsync(Substitute.For<IConsumerClient>());
            await ConsumerRegisterReflection.PauseAsync(register, handle, 7);
            ConsumerRegisterReflection.GetSubscriptionHandles(register)[circuitKey] = handle.Raw;
        }

        await using var client = new InboxConsumerClient();
        var serializer = provider.GetRequiredService<IMessageSerializer>();
        _AttachInboxProcessor(
            provider,
            register,
            client,
            provider.GetRequiredService<IDispatcher>(),
            serializer,
            clientHandle: handle
        );

        var messageId = pauseCompleted ? "open-admission-after-pause" : "open-admission-latency";
        var transport = await serializer.SerializeToTransportMessageAsync(
            new Message(_ReadyHeaders(messageId), new BootstrapReadyMessage()),
            AbortToken
        );

        await client.OnMessageCallback!(transport, null);

        var entry = logs.Entries.Where(e => e.EventId.Id is 4114 or 4115).Should().ContainSingle().Subject;
        entry.Level.Should().Be(expectedLevel);
        entry.EventId.Id.Should().Be(expectedEventId);
    }

    [Fact]
    public async Task should_log_a_transport_settlement_failure_as_a_warning()
    {
        using var logs = new RecordingLoggerProvider();
        await using var provider = _CreateReadyConsumerProvider(loggerProvider: logs);
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        await using var client = new InboxConsumerClient();
        _AttachInboxProcessor(
            provider,
            register,
            client,
            provider.GetRequiredService<IDispatcher>(),
            provider.GetRequiredService<IMessageSerializer>()
        );

        client.OnLogCallback!(
            new LogMessageEventArgs { LogType = MqLogType.SettlementFailed, Reason = "ack lost: channel closed" }
        );

        // A lost ack is redelivered and deduplicated, so it is a warning for an operator, not an error.
        logs.Entries.Should()
            .ContainSingle(entry => entry.Message.Contains("ack lost: channel closed", StringComparison.Ordinal))
            .Which.Level.Should()
            .Be(LogLevel.Warning);
    }

    // --- Receive middleware ring (outcome table) ---------------------------------------------------------

    [Fact]
    public async Task should_resolve_and_run_one_instance_of_each_receive_middleware_when_several_share_the_service_type()
    {
        var recorder = new ReceiveMiddlewareRecorder();

        await using var run = await _RunReceiveDeliveryAsync("receive-several", configureServices: services =>
        {
            services.AddSingleton(recorder);
            var builder = new MessagingBuilder(services);
            builder.AddReceiveMiddleware<OrderedReceiveMiddlewareA>().WithPriority(30);
            builder.AddReceiveMiddleware<OrderedReceiveMiddlewareB>().WithPriority(10);
            builder.AddReceiveMiddleware<OrderedReceiveMiddlewareC>().WithPriority(20);
        });

        recorder.Constructions.Should().BeEquivalentTo(["A", "B", "C"]);
        recorder.Invocations.Should().Equal("B", "C", "A");
        run.Client.CommitCount.Should().Be(1);
    }

    [Fact]
    public async Task should_run_global_receive_middleware_by_ascending_priority_before_per_message_middleware()
    {
        var recorder = new ReceiveMiddlewareRecorder();

        await using var run = await _RunReceiveDeliveryAsync("receive-order", configureServices: services =>
        {
            services.AddSingleton(recorder);
            var builder = new MessagingBuilder(services);
            builder.AddReceiveMiddleware<OrderedReceiveMiddlewareA>().WithPriority(30);
            builder.AddReceiveMiddleware<OrderedReceiveMiddlewareB>().WithPriority(10);
            builder
                .AddReceiveMiddlewareFor<OrderedReceiveMiddlewareD, BootstrapReadyMessage>(MessageLane.Bus)
                .WithPriority(-100);
            builder.AddReceiveMiddleware<OrderedReceiveMiddlewareC>().WithPriority(20);
            builder.AddReceiveMiddleware<OrderedReceiveMiddlewareE>().WithPriority(10);
        });

        // Lower priority runs first; ties keep registration order; global wraps per-message whatever their priorities.
        recorder.Invocations.Should().Equal("B", "E", "C", "A", "D");
        run.Client.CommitCount.Should().Be(1);
    }

    [Fact]
    public async Task should_log_the_receive_middleware_that_skipped_when_an_outer_middleware_called_next()
    {
        var recorder = new ReceiveMiddlewareRecorder();
        using var logs = new RecordingLoggerProvider();

        await using var run = await _RunReceiveDeliveryAsync(
            "receive-skip-named",
            configureServices: services =>
            {
                services.AddSingleton(recorder);
                var builder = new MessagingBuilder(services);
                builder.AddReceiveMiddleware<SkippingReceiveMiddleware>().WithPriority(20);
                builder.AddReceiveMiddleware<OrderedReceiveMiddlewareA>().WithPriority(10);
            },
            loggerProvider: logs
        );

        recorder.Invocations.Should().Equal("A", "skip");
        run.Client.CommitCount.Should().Be(1);
        var skipped = logs.Entries.Should().ContainSingle(entry => entry.EventId.Id == 99).Subject;
        skipped.Message.Should().Contain(typeof(SkippingReceiveMiddleware).FullName!);
        skipped.Message.Should().NotContain(typeof(OrderedReceiveMiddlewareA).FullName!);
    }

    [Fact]
    public async Task receive_accept_with_middleware_proceeds_like_zero_middleware_path()
    {
        var middleware = new RecordingReceiveMiddleware();

        await using var run = await _RunReceiveDeliveryAsync("receive-accept", middleware);

        middleware.Invocations.Should().Be(1);
        run.Client.CommitCount.Should().Be(1);
        run.Client.RejectCount.Should().Be(0);
        await run.Dispatcher.ReceivedWithAnyArgs(1).EnqueueToExecute(default!, default, AbortToken);
        run.Storage.Admissions.Should().ContainSingle();
    }

    [Fact]
    public async Task startup_keys_circuits_by_consumer_identity_and_pauses_its_clients_on_open()
    {
        await using var provider = _CreateReadyConsumerProvider();
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        var monitor = provider.GetRequiredService<ICircuitBreakerMonitor>();
        using var hostCts = new CancellationTokenSource();

        await register.StartAsync(hostCts.Token);

        try
        {
            monitor.GetState(MessageLane.Bus, BootstrapReadyConsumer.Identity).Should().Be(CircuitBreakerState.Closed);
            monitor.KnownConsumers.Should().Equal($"{MessageLane.Bus:D}:{BootstrapReadyConsumer.Identity}");

            (await monitor.ForceOpenAsync(MessageLane.Bus, BootstrapReadyConsumer.Identity, AbortToken))
                .Should()
                .BeTrue();

            ConsumerRegisterReflection.GetHandles(register).Should().ContainSingle().Which.IsPaused.Should().BeTrue();
            monitor.GetState(MessageLane.Bus, BootstrapReadyConsumer.Identity).Should().Be(CircuitBreakerState.Open);
        }
        finally
        {
            await register.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(Headers.ConsumerIdentity, "someone.else")]
    [InlineData(Headers.ExecutionInstanceId, "someone-else")]
    public async Task receive_admits_overwriting_spoofed_runtime_headers(string headerName, string spoofedValue)
    {
        await using var run = await _RunReceiveDeliveryAsync(
            $"receive-stamp-{headerName}",
            publisherHeaders: _Headers((headerName, spoofedValue))
        );

        var admission = run.Storage.Admissions.Should().ContainSingle().Subject;
        if (string.Equals(headerName, Headers.ConsumerIdentity, StringComparison.Ordinal))
        {
            admission.ConsumerIdentity.Should().Be(BootstrapReadyConsumer.Identity);
            admission.Message.Origin.GetConsumerIdentity().Should().Be(BootstrapReadyConsumer.Identity);
        }
        else
        {
            admission.Message.Origin.GetExecutionInstanceId().Should().Be(HostIdentity.GetInstanceHostname());
        }
    }

    [Fact]
    public async Task receive_keys_the_circuit_by_consumer_identity_not_subscription()
    {
        var circuitBreaker = _CircuitBreakerWithProbe();

        await using var run = await _RunReceiveDeliveryAsync("receive-circuit-key", circuitBreaker: circuitBreaker);

        circuitBreaker.Received(1).TryAcquireHalfOpenProbe($"{MessageLane.Bus:D}:{BootstrapReadyConsumer.Identity}");
    }

    [Fact]
    public async Task receive_zero_middleware_path_is_unchanged()
    {
        await using var run = await _RunReceiveDeliveryAsync("receive-zero");

        run.Client.CommitCount.Should().Be(1);
        run.Storage.Admissions.Should().ContainSingle();
    }

    [Fact]
    public async Task receive_skip_commits_without_storage_or_exhausted_callback()
    {
        using var outcomes = _RecordReceiveOutcomes();
        var middleware = RecordingReceiveMiddleware.Skipping("not-for-this-tenant");
        var circuitBreaker = _CircuitBreakerWithProbe();

        await using var run = await _RunReceiveDeliveryAsync(
            "receive-skip",
            middleware,
            circuitBreaker: circuitBreaker
        );

        run.Client.CommitCount.Should().Be(1);
        run.Client.RejectCount.Should().Be(0);
        run.Storage.ReceivedExceptionRows.Should().BeEmpty("a skip must not persist any row");
        run.TerminalEvents.Should().BeEmpty("a skip must not fire OnTerminal");
        outcomes.Values.Should().Contain("skipped").And.NotContain("no_responder");
        await circuitBreaker.DidNotReceiveWithAnyArgs().ReportFailureAsync(default!, default, default!, AbortToken);
        circuitBreaker.ReceivedWithAnyArgs(1).ReleaseHalfOpenProbe(default!, default);
        await run.Dispatcher.DidNotReceiveWithAnyArgs().EnqueueToExecute(default!, default, AbortToken);
    }

    [Fact]
    public async Task receive_expired_request_commits_and_skips_before_admission()
    {
        using var outcomes = _RecordReceiveOutcomes();

        await using var run = await _RunReceiveDeliveryAsync(
            "receive-expired-request",
            publisherHeaders: _RequestHeaders(_FixedNow.AddSeconds(-1)),
            lane: MessageLane.Queue
        );

        run.Client.CommitCount.Should().Be(1);
        run.Client.RejectCount.Should().Be(0);
        run.Storage.Admissions.Should().BeEmpty();
        run.Storage.ReceivedExceptionRows.Should().BeEmpty();
        await run.Dispatcher.DidNotReceiveWithAnyArgs().EnqueueToExecute(default!, default, AbortToken);
        run.TerminalEvents.Should().BeEmpty();
        run.Replies.Sent.Should().BeEmpty();
        outcomes.Values.Should().Contain("expired");
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_commit_and_drop_before_admission_when_delivery_deadline_passed(MessageLane lane)
    {
        using var outcomes = _RecordReceiveOutcomes();

        await using var run = await _RunReceiveDeliveryAsync(
            $"receive-deliver-by-expired-{lane}",
            publisherHeaders: _DeliverByHeaders(_FixedNow.AddSeconds(-1)),
            lane: lane
        );

        run.Client.CommitCount.Should().Be(1);
        run.Client.RejectCount.Should().Be(0);
        run.Storage.Admissions.Should().BeEmpty();
        run.Storage.ReceivedExceptionRows.Should().BeEmpty();
        await run.Dispatcher.DidNotReceiveWithAnyArgs().EnqueueToExecute(default!, default, AbortToken);
        run.TerminalEvents.Should().BeEmpty();
        outcomes.Values.Should().Contain("expired");
    }

    [Theory]
    [InlineData(KeyFailure.Park, "order-42", true)]
    [InlineData(KeyFailure.Park, null, false)]
    [InlineData(KeyFailure.Release, "order-42", false)]
    public async Task should_admit_an_expired_delivery_only_when_dropping_it_would_leave_a_gap_in_a_parking_key(
        KeyFailure onTerminalFailure,
        string? affinityKey,
        bool isAdmitted
    )
    {
        // given
        var headers = _DeliverByHeaders(_FixedNow.AddSeconds(-1));
        if (affinityKey is not null)
        {
            headers[Headers.RoutingAffinityKey] = affinityKey;
        }

        // when
        await using var run = await _RunReceiveDeliveryAsync(
            "receive-deliver-by-expired-parking",
            publisherHeaders: headers,
            configureServices: services =>
                services.ConfigureMessaging(messaging =>
                    messaging.Tune(BootstrapReadyConsumer.Identity, tuning =>
                        tuning.Sequential(onTerminalFailure: onTerminalFailure)
                    )
                )
        );

        // then: an admitted delivery waits its turn, and its attempt's own deadline check fails it
        run.Client.CommitCount.Should().Be(1);
        run.Storage.Admissions.Select(static admission => admission.Message.ParksKey)
            .Should()
            .Equal(isAdmitted ? [true] : []);
        await run.Dispatcher.ReceivedWithAnyArgs(isAdmitted ? 1 : 0).EnqueueToExecute(default!, default, AbortToken);
    }

    [Fact]
    public async Task should_admit_and_dispatch_when_delivery_deadline_is_still_ahead()
    {
        await using var run = await _RunReceiveDeliveryAsync(
            "receive-deliver-by-live",
            publisherHeaders: _DeliverByHeaders(_FixedNow.AddSeconds(30))
        );

        run.Client.CommitCount.Should().Be(1);
        run.Storage.Admissions.Should().ContainSingle();
        await run.Dispatcher.ReceivedWithAnyArgs(1).EnqueueToExecute(default!, default, AbortToken);
    }

    [Theory]
    [InlineData("plain-consumer", "no_responder", false, "tenant-a")]
    [InlineData("middleware-rejected", "request_rejected", true, "tenant-a")]
    [InlineData("unknown-consumer", "no_responder", true, null)]
    public async Task receive_unserviceable_request_commits_and_faults_with_expected_code(
        string scenario,
        string expectedCode,
        bool expectsPoisonRow,
        string? tenantId
    )
    {
        using var outcomes = _RecordReceiveOutcomes();
        var headers = _RequestHeaders(_FixedNow.AddSeconds(30));
        if (tenantId is not null)
        {
            headers[Headers.TenantId] = tenantId;
        }

        if (string.Equals(scenario, "unknown-consumer", StringComparison.Ordinal))
        {
            headers[Headers.MessageName] = "unknown-messageName";
        }

        var middleware = string.Equals(scenario, "middleware-rejected", StringComparison.Ordinal)
            ? RecordingReceiveMiddleware.Rejecting("envelope-defect", new InvalidOperationException("bad envelope"))
            : null;

        await using var run = await _RunReceiveDeliveryAsync(
            $"receive-request-{scenario}",
            middleware,
            publisherHeaders: headers,
            lane: MessageLane.Queue,
            queueResponder: string.Equals(scenario, "middleware-rejected", StringComparison.Ordinal)
        );

        run.Client.CommitCount.Should().Be(1);
        run.Storage.Admissions.Should().BeEmpty();
        await run.Dispatcher.DidNotReceiveWithAnyArgs().EnqueueToExecute(default!, default, AbortToken);
        if (expectsPoisonRow)
        {
            run.Storage.ReceivedExceptionRows.Should().ContainSingle();
        }
        else
        {
            run.Storage.ReceivedExceptionRows.Should().BeEmpty();
            outcomes.Values.Should().Contain("no_responder").And.NotContain("skipped").And.NotContain("expired");
        }

        _AssertFaultReply(run, headers, expectedCode, tenantId);
    }

    [Fact]
    public async Task receive_bus_message_carrying_request_headers_runs_its_bus_consumer()
    {
        using var outcomes = _RecordReceiveOutcomes();

        await using var run = await _RunReceiveDeliveryAsync(
            "receive-bus-with-request-headers",
            publisherHeaders: _RequestHeaders(_FixedNow.AddSeconds(-1))
        );

        // Requests live on the Queue lane only, so the Bus message is admitted and dispatched as usual.
        run.Client.CommitCount.Should().Be(1);
        run.Storage.Admissions.Should().ContainSingle();
        await run.Dispatcher.ReceivedWithAnyArgs(1).EnqueueToExecute(default!, default, AbortToken);
        run.Replies.Sent.Should().BeEmpty();
        outcomes.Values.Should().NotContain("expired").And.NotContain("skipped").And.NotContain("no_responder");
    }

    [Fact]
    public async Task receive_redelivered_poisoned_request_sends_no_second_fault()
    {
        var headers = _RequestHeaders(_FixedNow.AddSeconds(30));
        var middleware = RecordingReceiveMiddleware.Rejecting(
            "envelope-defect",
            new InvalidOperationException("bad envelope")
        );
        await using var run = await _RunReceiveDeliveryAsync(
            "receive-redelivered-poisoned-request",
            middleware,
            publisherHeaders: headers,
            lane: MessageLane.Queue,
            queueResponder: true
        );
        run.Replies.Sent.Should().ContainSingle();

        var redelivered = _WithHeaders(
            headers,
            (Headers.MessageId, "receive-redelivered-poisoned-request"),
            (Headers.MessageName, _ReadyMessageName)
        );
        await run.RedeliverAsync(new TransportMessage(redelivered, "{}"u8.ToArray()));

        run.Client.CommitCount.Should().Be(2);
        run.Replies.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task receive_rejected_request_without_a_reply_transport_stores_poison_row_and_sends_nothing()
    {
        var middleware = RecordingReceiveMiddleware.Rejecting(
            "envelope-defect",
            new InvalidOperationException("bad envelope")
        );

        await using var run = await _RunReceiveDeliveryAsync(
            "receive-rejected-request-no-reply-transport",
            middleware,
            publisherHeaders: _RequestHeaders(_FixedNow.AddSeconds(30)),
            removeReplyTransport: true,
            lane: MessageLane.Queue,
            queueResponder: true
        );

        run.Client.CommitCount.Should().Be(1);
        run.Storage.ReceivedExceptionRows.Should().ContainSingle();
        run.Provider.GetService<IReplyTransport>().Should().BeNull();
    }

    [Fact]
    public async Task receive_explicit_reject_stores_poison_row_and_releases_probe()
    {
        var cause = new InvalidOperationException("bad envelope");
        var middleware = RecordingReceiveMiddleware.Rejecting("envelope-defect", cause);
        var circuitBreaker = _CircuitBreakerWithProbe();

        await using var run = await _RunReceiveDeliveryAsync(
            "receive-reject",
            middleware,
            circuitBreaker: circuitBreaker
        );

        run.Client.CommitCount.Should().Be(1);
        run.Storage.ReceivedExceptionRows.Should()
            .ContainSingle("reject stores the received-exception row")
            .Which.FailureFingerprint.Should()
            .Be("v1:poison", "a message rejected on arrival groups under the poison cause");
        var exhausted = run.TerminalEvents.Should().ContainSingle().Subject;
        exhausted.Exception.Should().BeSameAs(cause, "OnTerminal receives the reject cause");
        exhausted.Reason.Should().Be(MessageTerminalReason.PermanentFailure);
        exhausted.StorageId.Should().Be(Guid.Empty);
        exhausted.RetryCount.Should().Be(0);
        await circuitBreaker.DidNotReceiveWithAnyArgs().ReportFailureAsync(default!, default, default!, AbortToken);
        circuitBreaker.ReceivedWithAnyArgs(1).ReleaseHalfOpenProbe(default!, default);
    }

    [Fact]
    public async Task receive_thrown_middleware_exception_reports_breaker_failure()
    {
        var middleware = RecordingReceiveMiddleware.Throwing(new InvalidOperationException("middleware fault"));
        var circuitBreaker = _CircuitBreakerWithProbe(61L);

        await using var run = await _RunReceiveDeliveryAsync(
            "receive-fault",
            middleware,
            circuitBreaker: circuitBreaker
        );

        run.Client.CommitCount.Should().Be(1);
        run.Storage.ReceivedExceptionRows.Should().ContainSingle();
        run.TerminalEvents.Should().ContainSingle();
        await circuitBreaker
            .Received(1)
            .ReportFailureAsync(Arg.Any<string>(), 61L, Arg.Any<Exception>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task receive_undeclared_outcome_rejects_naming_the_middleware_type()
    {
        var middleware = RecordingReceiveMiddleware.Of(static (_, _, _) => ValueTask.CompletedTask);

        await using var run = await _RunReceiveDeliveryAsync("receive-undeclared", middleware);

        run.Client.CommitCount.Should().Be(1);
        run.Storage.ReceivedExceptionRows.Should().ContainSingle();
        run.TerminalEvents.Should()
            .ContainSingle()
            .Which.Exception!.Message.Should()
            .Contain(nameof(RecordingReceiveMiddleware), "the fault must name the middleware type");
    }

    [Fact]
    public async Task receive_bound_cancellation_rejects_transport_without_storage()
    {
        using var cancelCts = new CancellationTokenSource();
        var middleware = RecordingReceiveMiddleware.Of(
            async (_, next, _) =>
            {
                await cancelCts.CancelAsync();
                await next(cancelCts.Token);
            }
        );

        await using var run = await _RunReceiveDeliveryAsync("receive-cancel", middleware);

        run.Client.RejectCount.Should().Be(1, "bound cancellation must requeue, not commit");
        run.Client.CommitCount.Should().Be(0);
        run.Storage.ReceivedExceptionRows.Should().BeEmpty();
    }

    [Fact]
    public async Task receive_foreign_oce_rejects_with_poison_row()
    {
        // Bound to an unrelated token so it is distinguishable from cooperative cancellation.
        using var foreignCts = new CancellationTokenSource();
        var middleware = RecordingReceiveMiddleware.Throwing(
            new OperationCanceledException("foreign", foreignCts.Token)
        );

        await using var run = await _RunReceiveDeliveryAsync("receive-foreign-oce", middleware);

        run.Client.CommitCount.Should().Be(1);
        run.Storage.ReceivedExceptionRows.Should().ContainSingle("a foreign OCE is a middleware fault");
    }

    [Fact]
    public async Task receive_post_success_throw_still_accepts_the_delivery()
    {
        var middleware = RecordingReceiveMiddleware.Of(
            async (_, next, cancellationToken) =>
            {
                await next(cancellationToken);
                throw new InvalidOperationException("post-success fault");
            }
        );

        await using var run = await _RunReceiveDeliveryAsync("receive-post-success", middleware);

        run.Client.CommitCount.Should().Be(1);
        run.Storage.Admissions.Should().ContainSingle("the accepted delivery is kept");
        await run.Dispatcher.ReceivedWithAnyArgs(1).EnqueueToExecute(default!, default, AbortToken);
    }

    [Fact]
    public async Task receive_transformed_accept_persists_the_added_header()
    {
        var middleware = RecordingReceiveMiddleware.Of(
            (context, next, cancellationToken) =>
            {
                context.SetHeader("x-signature-valid", "true");
                return next(cancellationToken);
            }
        );

        await using var run = await _RunReceiveDeliveryAsync("receive-transform", middleware);

        run.Storage.Admissions.Should().ContainSingle();
        run.Storage.DispatchedOrigins.Should()
            .ContainSingle()
            .Which.Headers.Should()
            .ContainKey("x-signature-valid")
            .WhoseValue.Should()
            .Be("true");
    }

    [Fact]
    public async Task receive_second_next_invocation_throws_invalid_operation()
    {
        ReceiveNext? capturedNext = null;
        var middleware = RecordingReceiveMiddleware.Of(
            (_, next, cancellationToken) =>
            {
                capturedNext = next;
                return next(cancellationToken);
            }
        );

        await using var run = await _RunReceiveDeliveryAsync("receive-double-next", middleware);

        run.Client.CommitCount.Should().Be(1, "the first delivery completes normally");
        capturedNext.Should().NotBeNull();
        Func<Task> act = async () => await capturedNext!(AbortToken);
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData("receive-invalid-json", "{invalid")]
    [InlineData("receive-empty-typed", "")]
    public async Task receive_unparseable_body_for_typed_consumer_is_deserialization_poison(
        string messageId,
        string payload
    )
    {
        await using var run = await _RunReceiveDeliveryAsync(messageId, body: Encoding.UTF8.GetBytes(payload));

        run.Client.CommitCount.Should().Be(1);
        var row = run.Storage.ReceivedExceptionRows.Should().ContainSingle().Subject;
        row.Origin.Headers[Headers.Exception].Should().Be(nameof(MessageDeserializationException));
        row.FailureFingerprint.Should().Be("v1:deserialization");
    }

    [Theory]
    [InlineData("invalid-json", "DeserializationFailed", "Failed to deserialize the message body", true)]
    [InlineData("unknown-subscriber", "SubscriberNotFound", null, false)]
    [InlineData("policy-reject", "ReceiveRejected", "bad envelope", false)]
    [InlineData("middleware-fault", "ReceiveFailed", nameof(InvalidOperationException), false)]
    public async Task receive_poison_is_dead_lettered_with_expected_reason_when_the_transport_can(
        string scenario,
        string expectedReason,
        string? expectedDescription,
        bool descriptionIsPrefix
    )
    {
        (RecordingReceiveMiddleware? middleware, byte[] body, Dictionary<string, string?>? headers) = scenario switch
        {
            "invalid-json" => (
                (RecordingReceiveMiddleware?)null,
                "{invalid"u8.ToArray(),
                (Dictionary<string, string?>?)null
            ),
            "unknown-subscriber" => (null, "{}"u8.ToArray(), _Headers((Headers.MessageName, "unknown-messageName"))),
            "policy-reject" => (
                RecordingReceiveMiddleware.Rejecting(
                    "envelope-defect",
                    new MessageDeserializationException("bad envelope")
                ),
                "{}"u8.ToArray(),
                null
            ),
            // Only the exception type leaves the process, since a middleware message can echo header values.
            "middleware-fault" => (
                RecordingReceiveMiddleware.Throwing(new InvalidOperationException("signature=secret-value")),
                "{}"u8.ToArray(),
                null
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null),
        };

        await using var run = await _RunReceiveDeliveryAsync(
            $"receive-dead-letter-{scenario}",
            middleware,
            body: body,
            publisherHeaders: headers,
            nativeDeadLetter: true
        );

        run.Client.CommitCount.Should().Be(0);
        run.Storage.ReceivedExceptionRows.Should().ContainSingle();
        var (reason, description) = run.Client.DeadLetters.Should().ContainSingle().Which;
        reason.Should().Be(expectedReason);
        if (expectedDescription is not null)
        {
            if (descriptionIsPrefix)
            {
                description.Should().StartWith(expectedDescription);
            }
            else
            {
                description.Should().Be(expectedDescription);
            }
        }
    }

    [Fact]
    public async Task receive_dead_letter_description_is_capped_because_brokers_keep_it_as_a_property()
    {
        var middleware = RecordingReceiveMiddleware.Rejecting(
            "envelope-defect",
            new InvalidOperationException(new string('x', 5000))
        );

        await using var run = await _RunReceiveDeliveryAsync(
            "receive-dead-letter-cap",
            middleware,
            nativeDeadLetter: true
        );

        run.Client.DeadLetters.Should().ContainSingle().Which.Description.Should().HaveLength(1024);
    }

    [Fact]
    public async Task receive_poison_is_rejected_for_redelivery_when_dead_lettering_fails()
    {
        await using var run = await _RunReceiveDeliveryAsync(
            "receive-dead-letter-throws",
            body: "{invalid"u8.ToArray(),
            nativeDeadLetter: true,
            deadLetterFailures: 1
        );

        run.Storage.ReceivedExceptionRows.Should().ContainSingle();
        run.Client.RejectCount.Should().Be(1);
        run.Client.CommitCount.Should().Be(0);
    }

    [Fact]
    public async Task receive_poison_redelivery_already_recorded_failed_is_dead_lettered_again_not_committed()
    {
        await using var run = await _RunReceiveDeliveryAsync(
            "receive-dead-letter-redelivery",
            body: "{invalid"u8.ToArray(),
            nativeDeadLetter: true
        );
        run.Client.DeadLetters.Should().ContainSingle();

        await run.RedeliverAsync(_ReadyTransport("receive-dead-letter-redelivery", "{invalid"u8.ToArray()));

        run.Client.DeadLetters.Should().HaveCount(2);
        run.Client.DeadLetters.Should().OnlyContain(copy => copy.Reason == "DeserializationFailed");
        run.Client.CommitCount.Should().Be(0);
        run.TerminalEvents.Should().ContainSingle("only the delivery that stored the failure reports it");
    }

    [Fact]
    public async Task receive_rejected_request_is_answered_once_when_its_first_dead_letter_call_fails()
    {
        const string messageId = "receive-request-dead-letter-throws";
        var headers = _RequestHeaders(_FixedNow.AddSeconds(30));
        await using var run = await _RunReceiveDeliveryAsync(
            messageId,
            RecordingReceiveMiddleware.Rejecting("envelope-defect", new InvalidOperationException("bad envelope")),
            publisherHeaders: headers,
            lane: MessageLane.Queue,
            queueResponder: true,
            nativeDeadLetter: true,
            deadLetterFailures: 1
        );

        // The delivery goes back to the broker, and its caller already has the fault: the redelivery sends none.
        run.Client.RejectCount.Should().Be(1);
        run.Client.DeadLetters.Should().BeEmpty();
        _AssertFaultReply(run, headers, "request_rejected", expectedTenant: null);
        run.TerminalEvents.Should().ContainSingle();

        var redelivered = _WithHeaders(
            headers,
            (Headers.MessageId, messageId),
            (Headers.MessageName, _ReadyMessageName)
        );
        await run.RedeliverAsync(new TransportMessage(redelivered, "{}"u8.ToArray()));

        run.Client.DeadLetters.Should().ContainSingle();
        run.Client.RejectCount.Should().Be(1);
        run.Client.CommitCount.Should().Be(0);
        run.Replies.Sent.Should().ContainSingle();
        run.TerminalEvents.Should().ContainSingle();
    }

    [Fact]
    public async Task receive_poison_reports_the_broker_failure_when_a_service_on_terminal_used_fails_to_dispose()
    {
        var circuitBreaker = _CircuitBreakerWithProbe();
        await using var run = await _RunReceiveDeliveryAsync(
            "receive-dead-letter-throws-and-dispose-throws",
            RecordingReceiveMiddleware.Rejecting("envelope-defect", new InvalidOperationException("bad envelope")),
            circuitBreaker: circuitBreaker,
            configureServices: static services =>
            {
                services.AddScoped<FailingDisposal>();
                services.PostConfigure<MessagingOptions>(static options =>
                    options.RetryPolicy.OnTerminal = static (info, _) =>
                    {
                        info.ServiceProvider.GetRequiredService<FailingDisposal>();
                        return Task.CompletedTask;
                    }
                );
            },
            nativeDeadLetter: true,
            deadLetterFailures: 1
        );

        run.Client.RejectCount.Should().Be(1);
        await circuitBreaker
            .Received(1)
            .ReportPreHandlerFailureAsync(
                Arg.Any<string>(),
                Arg.Is<Exception>(e => e.Message == "broker unavailable"),
                1L,
                Arg.Any<CancellationToken>()
            );
    }

    private sealed class FailingDisposal : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => throw new InvalidOperationException("dispose failed");
    }

    [Fact]
    public async Task receive_poison_is_counted_once_as_a_failed_on_arrival_inbox_terminal()
    {
        using var terminal = new InboxTerminalRecorder();
        using var consumeTerminal = new ConsumeTerminalRecorder();
        var headers = _ReadyHeaders("receive-terminal-poison", (Headers.TenantId, terminal.RunTenant));

        await using var run = await _RunReceiveDeliveryAsync(
            "receive-terminal-poison",
            body: "{invalid"u8.ToArray(),
            publisherHeaders: headers,
            configureServices: InboxTerminalRecorder.UseRunTag
        );

        var row = run.Storage.ReceivedExceptionRows.Should().ContainSingle().Subject;
        var consumer = row.Origin.Headers[Headers.ConsumerIdentity]!;
        terminal.Outcomes.Should().Equal(nameof(InboxMetricOutcome.FailedOnArrival));
        consumeTerminal
            .Of(consumer)
            .Should()
            .Equal(
                (LaneTagEnricher.ToTagValues(MessageLane.Bus).Lane, typeof(MessageDeserializationException).FullName)
            );

        // Redelivery finds the stored row and does not count a second terminal.
        await run.RedeliverAsync(new TransportMessage(headers, "{invalid"u8.ToArray()));

        terminal.Outcomes.Should().Equal(nameof(InboxMetricOutcome.FailedOnArrival));
        consumeTerminal.Of(consumer).Should().ContainSingle();
    }

    [Fact]
    public async Task receive_redelivery_of_an_admitted_message_failing_the_contract_check_is_committed_as_a_duplicate()
    {
        var circuitBreaker = _CircuitBreakerWithProbe();
        await using var run = await _RunReceiveDeliveryAsync(
            "admitted-redelivery",
            circuitBreaker: circuitBreaker,
            nativeDeadLetter: true
        );
        run.Storage.Admissions.Should().ContainSingle();

        await run.RedeliverAsync(_ReadyTransport("admitted-redelivery", (Headers.ContractVersion, "2")));

        run.Client.CommitCount.Should().Be(2);
        run.Client.RejectCount.Should().Be(0);
        run.Client.DeadLetters.Should().BeEmpty();
        run.Storage.ReceivedExceptionRows.Should().BeEmpty();
        run.TerminalEvents.Should().BeEmpty();
        await circuitBreaker.DidNotReceiveWithAnyArgs().ReportFailureAsync(default!, default, default!, AbortToken);
        circuitBreaker.Received(1).ReleaseHalfOpenProbe(Arg.Any<string>(), 1L);
    }

    [Fact]
    public async Task receive_redelivery_of_an_admitted_request_failing_the_contract_check_sends_no_fault()
    {
        var headers = _RequestHeaders(_FixedNow.AddSeconds(30));
        await using var run = await _RunReceiveDeliveryAsync(
            "admitted-request-redelivery",
            publisherHeaders: headers,
            lane: MessageLane.Queue,
            queueResponder: true
        );
        run.Storage.Admissions.Should().ContainSingle();

        var redelivered = _WithHeaders(
            headers,
            (Headers.MessageId, "admitted-request-redelivery"),
            (Headers.MessageName, _ReadyMessageName),
            (Headers.ContractVersion, "2")
        );
        await run.RedeliverAsync(new TransportMessage(redelivered, "{}"u8.ToArray()));

        run.Client.CommitCount.Should().Be(2);
        run.Storage.ReceivedExceptionRows.Should().BeEmpty();
        run.Replies.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task receive_contract_mismatch_without_an_admitted_inbox_row_is_still_poison()
    {
        await using var run = await _RunReceiveDeliveryAsync(
            "never-admitted",
            publisherHeaders: _Headers((Headers.ContractVersion, "2")),
            nativeDeadLetter: true
        );

        run.Storage.Admissions.Should().BeEmpty();
        run.Storage.ReceivedExceptionRows.Should().ContainSingle();
        run.Client.DeadLetters.Should().ContainSingle();
    }

    [Fact]
    public async Task receive_redelivery_takes_the_poison_path_when_the_admitted_inbox_lookup_fails()
    {
        await using var run = await _RunReceiveDeliveryAsync("admitted-lookup-fails", nativeDeadLetter: true);
        run.Storage.AdmissionLookupFailure = new InvalidOperationException("storage unavailable");

        await run.RedeliverAsync(_ReadyTransport("admitted-lookup-fails", (Headers.ContractVersion, "2")));

        run.Storage.ReceivedExceptionRows.Should().ContainSingle();
        run.Client.DeadLetters.Should().ContainSingle();
        run.Client.RejectCount.Should().Be(0);
    }

    [Fact]
    public async Task receive_policy_reject_of_an_admitted_message_keeps_its_poison_evidence()
    {
        var middleware = new RecordingReceiveMiddleware();
        await using var run = await _RunReceiveDeliveryAsync(
            "admitted-then-rejected",
            middleware,
            nativeDeadLetter: true
        );
        run.Storage.Admissions.Should().ContainSingle();
        middleware.Behavior = (context, _, _) =>
        {
            context.Reject("signature-invalid", new InvalidOperationException("signature mismatch"));
            return ValueTask.CompletedTask;
        };

        await run.RedeliverAsync(_ReadyTransport("admitted-then-rejected"));

        run.Storage.AdmissionLookups.Should().Be(0);
        run.Storage.ReceivedExceptionRows.Should().ContainSingle();
        run.Client.DeadLetters.Should().ContainSingle().Which.Reason.Should().Be("ReceiveRejected");
    }

    [Theory]
    [InlineData("message-id")]
    [InlineData("tenant")]
    public async Task receive_redelivery_with_an_inadmissible_identity_header_skips_the_admitted_lookup(string header)
    {
        var headers = _Headers((Headers.ContractVersion, "2"));
        var messageId = "inadmissible-header";
        if (string.Equals(header, "message-id", StringComparison.Ordinal))
        {
            messageId = new string('m', MessageOptions.MessageIdMaxLength + 1);
        }
        else
        {
            headers[Headers.TenantId] = new string('t', MessageOptions.TenantIdMaxLength + 1);
        }

        await using var run = await _RunReceiveDeliveryAsync(
            messageId,
            publisherHeaders: headers,
            nativeDeadLetter: true
        );

        run.Storage.AdmissionLookups.Should().Be(0);
        run.Storage.ReceivedExceptionRows.Should().ContainSingle();
        run.Client.DeadLetters.Should().ContainSingle();
    }

    [Fact]
    public async Task receive_poison_data_uri_respects_the_cap()
    {
        // Cap 16 bytes: 8-byte stores whole; 40-byte (past cap, <= 4x) truncates; 200-byte (> 4x cap) omits body.
        static void Cap16(MessagingOptions options) => options.MaxPoisonEnvelopeBytes = 16;

        await using var whole = await _RunReceiveDeliveryAsync(
            "poison-whole",
            body: "aaaaaaaa"u8.ToArray(),
            configureOptions: Cap16
        );
        ((string?)whole.Storage.ReceivedExceptionRows.Should().ContainSingle().Subject.Origin.Value)
            .Should()
            .StartWith("data:UnknownType;base64,")
            .And.NotContain("truncated");

        await using var truncated = await _RunReceiveDeliveryAsync(
            "poison-truncated",
            body: new byte[40],
            configureOptions: Cap16
        );
        ((string?)truncated.Storage.ReceivedExceptionRows.Should().ContainSingle().Subject.Origin.Value)
            .Should()
            .StartWith("data:UnknownType;truncated;base64,");

        await using var omitted = await _RunReceiveDeliveryAsync(
            "poison-omitted",
            body: new byte[200],
            configureOptions: Cap16
        );
        omitted
            .Storage.ReceivedExceptionRows.Should()
            .ContainSingle()
            .Subject.Origin.Value.Should()
            .BeNull("far past the cap the body is omitted entirely");
    }

    // --- Inbox admission back-off ------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task inbox_admission_retries_a_failing_store_write_before_the_delivery_is_settled(bool storeTimesOut)
    {
        await using var run = await _RunReceiveDeliveryAsync(
            "admission-blip",
            admissionFailures: 2,
            admissionFailure: () => StoreFailures.Create(storeTimesOut)
        );

        run.Storage.Admissions.Should().HaveCount(3);
        run.Client.CommitCount.Should().Be(1);
        run.Client.RejectCount.Should().Be(0);
        run.Storage.DispatchedOrigins.Should().ContainSingle();
    }

    [Fact]
    public async Task inbox_admission_leases_the_row_for_the_attempt_that_follows_it()
    {
        await using var run = await _RunReceiveDeliveryAsync("admission-lease");

        var policy = run.Provider.GetRequiredService<IOptions<MessagingOptions>>().Value.RetryPolicy;
        run.Storage.Admissions.Should()
            .ContainSingle()
            .Which.Message.FirstAttemptLease!.Value.Duration.Should()
            .Be(policy.InitialDispatchGrace);
    }

    public static TheoryData<string> ConsumersWhoseAttemptTakesItsOwnLease { get; } =
    ["sequential", "rate-limited", "no immediate retry"];

    [Theory]
    [MemberData(nameof(ConsumersWhoseAttemptTakesItsOwnLease))]
    public async Task inbox_admission_leaves_the_row_unleased_when_its_attempt_may_wait_or_has_no_spare(string consumer)
    {
        await using var run = await _RunReceiveDeliveryAsync("admission-no-lease", configureServices: services =>
            services.ConfigureMessaging(messaging =>
                messaging.Tune(BootstrapReadyConsumer.Identity, tuning =>
                    _ = consumer switch
                    {
                        "sequential" => tuning.Sequential(),
                        "rate-limited" => tuning.RateLimit(ConsumerRateLimit.FixedWindow(100, TimeSpan.FromSeconds(1))),
                        _ => tuning.FailurePolicy(policy => policy.Immediate(0)),
                    }
                )
            )
        );

        run.Storage.Admissions.Should().ContainSingle().Which.Message.FirstAttemptLease.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task inbox_admission_hands_the_delivery_back_with_a_delay_when_the_store_stays_down(bool storeTimesOut)
    {
        await using var run = await _RunReceiveDeliveryAsync(
            "admission-outage",
            admissionFailures: 1 + RedeliveryBackoff.AdmissionRetries,
            admissionFailure: () => StoreFailures.Create(storeTimesOut)
        );

        run.Storage.Admissions.Should().HaveCount(1 + RedeliveryBackoff.AdmissionRetries);
        run.Client.CommitCount.Should().Be(0);
        run.Client.RedeliveryDelays.Should()
            .ContainSingle()
            .Which.Should()
            .BeCloseTo(TimeSpan.FromSeconds(0.875), TimeSpan.FromSeconds(0.125));
        run.Storage.DispatchedOrigins.Should().BeEmpty();
    }

    [Fact]
    public async Task redelivery_delay_grows_while_admissions_keep_failing_and_starts_over_once_one_succeeds()
    {
        const int failingWrites = 1 + RedeliveryBackoff.AdmissionRetries;
        await using var run = await _RunReceiveDeliveryAsync(
            "admission-escalation-1",
            admissionFailures: failingWrites
        );

        run.Storage.FailNextAdmissions(failingWrites);
        await run.RedeliverWithBackoffAsync(_ReadyTransport("admission-escalation-2"), AbortToken);
        await run.RedeliverWithBackoffAsync(_ReadyTransport("admission-escalation-3"), AbortToken);
        run.Storage.FailNextAdmissions(failingWrites);
        await run.RedeliverWithBackoffAsync(_ReadyTransport("admission-escalation-4"), AbortToken);

        run.Client.RedeliveryDelays.Should().HaveCount(3);
        var delays = run.Client.RedeliveryDelays.ToArray();
        delays[0].Should().BeCloseTo(TimeSpan.FromSeconds(0.875), TimeSpan.FromSeconds(0.125));
        delays[1].Should().BeCloseTo(TimeSpan.FromSeconds(1.75), TimeSpan.FromSeconds(0.25));
        delays[2].Should().BeCloseTo(TimeSpan.FromSeconds(0.875), TimeSpan.FromSeconds(0.125));
        run.Client.CommitCount.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task failed_inbox_admission_reports_to_the_consumer_circuit(bool storeTimesOut)
    {
        var circuitBreaker = _CircuitBreakerWithProbe();
        var failure = StoreFailures.Create(storeTimesOut);

        await using var run = await _RunReceiveDeliveryAsync(
            "admission-circuit",
            circuitBreaker: circuitBreaker,
            admissionFailures: 1 + RedeliveryBackoff.AdmissionRetries,
            admissionFailure: () => failure
        );

        await circuitBreaker
            .Received(1)
            .ReportPreHandlerFailureAsync(
                $"{MessageLane.Bus:D}:{BootstrapReadyConsumer.Identity}",
                failure,
                1L,
                Arg.Any<CancellationToken>()
            );
        circuitBreaker.DidNotReceiveWithAnyArgs().ReleaseHalfOpenProbe(default!, default);
        run.Client.RedeliveryDelays.Should().ContainSingle();
    }

    [Fact]
    public async Task failed_inbox_admission_is_not_hidden_by_the_stop_of_the_host()
    {
        var circuitBreaker = _CircuitBreakerWithProbe();
        var failure = StoreFailures.Create(timesOut: false);
        using var hostShutdown = new CancellationTokenSource();

        await using var run = await _RunReceiveDeliveryAsync(
            "admission-host-stop",
            circuitBreaker: circuitBreaker,
            admissionFailures: 1,
            admissionFailure: () =>
            {
                hostShutdown.Cancel();
                return failure;
            },
            hostShutdown: hostShutdown
        );

        run.Storage.Admissions.Should().ContainSingle("a stopping host does not try the write again");
        await circuitBreaker
            .Received(1)
            .ReportPreHandlerFailureAsync(
                $"{MessageLane.Bus:D}:{BootstrapReadyConsumer.Identity}",
                failure,
                1L,
                Arg.Any<CancellationToken>()
            );
        run.Client.CommitCount.Should().Be(0);
        run.Client.RedeliveryDelays.Should().ContainSingle();
    }

    [Fact]
    public async Task inbox_admission_retry_ended_by_the_host_stop_goes_back_without_counting_as_a_failure()
    {
        var circuitBreaker = _CircuitBreakerWithProbe();
        using var hostShutdown = new CancellationTokenSource();
        await using var run = await _RunReceiveDeliveryAsync(
            "admission-before-stop",
            circuitBreaker: circuitBreaker,
            hostShutdown: hostShutdown
        );
        var retryDelay = run.BackoffClock.WhenTimersCreated(run.BackoffClock.TimersCreated + 1);

        run.Storage.FailNextAdmissions(1);
        var delivery = run.RedeliverAsync(_ReadyTransport("admission-during-stop"));
        await retryDelay.Bounded();
        await hostShutdown.CancelAsync();
        await delivery.Bounded();

        await circuitBreaker
            .DidNotReceiveWithAnyArgs()
            .ReportPreHandlerFailureAsync(default!, default!, default, AbortToken);
        circuitBreaker.Received(1).ReleaseHalfOpenProbe($"{MessageLane.Bus:D}:{BootstrapReadyConsumer.Identity}", 1L);
        run.Client.RejectCount.Should().Be(1);
        run.Client.RedeliveryDelays.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task failed_inbox_admission_marks_the_consume_span_as_failed(bool storeTimesOut)
    {
        var messageId = $"admission-span-{storeTimesOut}";
        using var telemetry = new TelemetryRecorder(MessagingDiagnostics.SourceName, metrics: false);

        await using var run = await _RunReceiveDeliveryAsync(
            messageId,
            admissionFailures: 1 + RedeliveryBackoff.AdmissionRetries,
            admissionFailure: () => StoreFailures.Create(storeTimesOut)
        );

        telemetry
            .Activities.Should()
            .ContainSingle(span =>
                string.Equals(span.OperationName, "message.consume", StringComparison.Ordinal)
                && string.Equals(span.GetTagItem("messaging.message.id") as string, messageId, StringComparison.Ordinal)
            )
            .Which.Status.Should()
            .Be(ActivityStatusCode.Error);
    }

    [Fact]
    public async Task delivery_refused_by_a_busy_half_open_probe_is_handed_back_with_a_delay()
    {
        var circuitBreaker = _CircuitBreakerWithProbe(null);

        await using var run = await _RunReceiveDeliveryAsync("probe-busy", circuitBreaker: circuitBreaker);

        run.Storage.Admissions.Should().BeEmpty();
        run.Client.RedeliveryDelays.Should()
            .ContainSingle()
            .Which.Should()
            .BeCloseTo(TimeSpan.FromSeconds(0.875), TimeSpan.FromSeconds(0.125));
    }

    // --- Harness & helpers -------------------------------------------------------------------------------

    private async Task<ReceiveRingTestRun> _RunReceiveDeliveryAsync(
        string messageId,
        RecordingReceiveMiddleware? middleware = null,
        byte[]? body = null,
        Action<MessagingOptions>? configureOptions = null,
        ICircuitBreakerStateManager? circuitBreaker = null,
        IReadOnlyDictionary<string, string?>? publisherHeaders = null,
        Action<IServiceCollection>? configureServices = null,
        bool removeReplyTransport = false,
        ILoggerProvider? loggerProvider = null,
        MessageLane lane = MessageLane.Bus,
        bool queueResponder = false,
        bool nativeDeadLetter = false,
        int deadLetterFailures = 0,
        int admissionFailures = 0,
        Func<Exception>? admissionFailure = null,
        CancellationTokenSource? hostShutdown = null
    )
    {
        await using var client = new InboxConsumerClient
        {
            NativeDeadLetter = nativeDeadLetter,
            DeadLetterFailures = deadLetterFailures,
        };
        var dispatcher = Substitute.For<IDispatcher>();
        List<Message> dispatchedOrigins = [];
        List<TerminalMessageInfo> terminalEvents = [];
        dispatcher
            .EnqueueToExecute(default!, default, AbortToken)
            .ReturnsForAnyArgs(callInfo =>
            {
                dispatchedOrigins.Add(callInfo.Arg<MediumMessage>().Origin);
                return ValueTask.CompletedTask;
            });

        var clock = new FakeTimeProvider(_FixedNow);
        var replies = new RecordingReplyTransport();
        var backoffClock = new TimerSignalingFakeTimeProvider(DateTimeOffset.UnixEpoch);

        var provider = _CreateReadyConsumerProvider(
            circuitBreaker: circuitBreaker,
            dispatcher: dispatcher,
            loggerProvider: loggerProvider,
            configureMessaging: setup =>
            {
                if (lane is MessageLane.Queue && queueResponder)
                {
                    setup.AddModule<QueueResponderModule>();
                }
                else if (lane is MessageLane.Queue)
                {
                    setup.AddConsumer<PlainQueueConsumer>();
                }

                configureOptions?.Invoke(setup.Options);
                setup.Options.RetryPolicy.OnTerminal = (info, _) =>
                {
                    terminalEvents.Add(info);
                    return Task.CompletedTask;
                };
            },
            configureServices: services =>
            {
                if (middleware is not null)
                {
                    new MessagingBuilder(services).AddReceiveMiddleware<RecordingReceiveMiddleware>();
                    _RemoveService(services, typeof(IReceiveMiddleware));
                    services.AddScoped<IReceiveMiddleware>(_ => middleware);
                }

                services.AddSingleton<PlainQueueConsumer>();
                services.AddSingleton<QueueResponder>();
                services.AddSingleton<TimeProvider>(clock);
                if (removeReplyTransport)
                {
                    _RemoveService(services, typeof(IReplyTransport));
                }
                else
                {
                    services.AddSingleton<IReplyTransport>(replies);
                }

                services.AddKeyedSingleton<TimeProvider>(MessagingOptions.BackoffClockServiceKey, backoffClock);
                configureServices?.Invoke(services);
            }
        );

        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        if (circuitBreaker is not null)
        {
            ConsumerRegisterReflection.SetCircuitBreaker(register, circuitBreaker);
        }

        var serializer = provider.GetRequiredService<IMessageSerializer>();
        var storage = RecordingDataStorage.For(provider.GetRequiredService<IDataStorage>(), out var recorder);
        _AttachInboxProcessor(
            provider,
            register,
            client,
            dispatcher,
            serializer,
            storage,
            groupKey: lane is MessageLane.Queue
                ? new ConsumerSubscriptionKey(_ReadyMessageName, MessageLane.Queue)
                : null,
            hostShutdown: hostShutdown
        );
        recorder.FailNextAdmissions(admissionFailures, admissionFailure);

        var headers = _ReadyHeaders(messageId);
        if (publisherHeaders is not null)
        {
            foreach (var (key, value) in publisherHeaders)
            {
                headers[key] = value;
            }
        }

        await _DeliverAsync(client, new TransportMessage(headers, body ?? "{}"u8.ToArray()), backoffClock, AbortToken);
        recorder.DispatchedOrigins.AddRange(dispatchedOrigins);

        return new ReceiveRingTestRun(client, dispatcher, recorder, provider, backoffClock, replies, terminalEvents);
    }

    private async Task<(ConsumerRegister Register, SubscriptionHandleProxy Handle)> _CreateGateFixtureAsync(
        params IConsumerClient[] clients
    )
    {
        var register = _CreateRegister();
        var handle = SubscriptionHandleProxy.Create();
        foreach (var client in clients)
        {
            await handle.AddClientAsync(client);
        }

        return (register, handle);
    }

    private async Task _StartReadyAsync(
        ConsumerRegister register,
        StartupControlledConsumerClient startupClient,
        CancellationToken hostToken
    )
    {
        var startTask = register.StartAsync(hostToken).AsTask();
        await startupClient.WaitUntilListeningEnteredAsync(AbortToken).Bounded();
        startupClient.SignalReady();
        await startTask.Bounded();
    }

    private async Task _AssertStartupCancellationAsync(StartupBoundary boundary)
    {
        var factory = new BlockingStartupConsumerClientFactory(boundary);
        await using var provider = _CreateReadyConsumerProvider(factory: factory);
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        var hostCts = new CancellationTokenSource();
        try
        {
            var startTask = register.StartAsync(hostCts.Token).AsTask();

            await factory.WaitUntilBlockedAsync(AbortToken);
            await hostCts.CancelAsync();

            Func<Task> act = () => startTask.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            hostCts.Dispose();
        }

        await Eventually.UntilAsync(
            () => ConsumerRegisterReflection.GetState(register) == 4,
            TimeSpan.FromSeconds(2),
            cancellationToken: AbortToken
        );
    }

    private ConsumerRegister _CreateRegister() =>
        (ConsumerRegister)_CreateProvider().GetRequiredService<IConsumerRegister>();

    private ServiceProvider _CreateReadyConsumerProvider(
        ICircuitBreakerStateManager? circuitBreaker = null,
        IConsumerClientFactory? factory = null,
        IDispatcher? dispatcher = null,
        ILoggerProvider? loggerProvider = null,
        string? contractVersion = null,
        Action<MessagingSetupBuilder>? configureMessaging = null,
        Action<IServiceCollection>? configureServices = null
    ) =>
        _CreateProvider(
            circuitBreakerStateManager: circuitBreaker,
            configureMessaging: setup =>
            {
                setup.AddConsumer<BootstrapReadyConsumer>();
                configureMessaging?.Invoke(setup);
            },
            configureServices: services =>
            {
                services.ConfigureMessaging(messaging =>
                {
                    if (contractVersion is not null)
                    {
                        messaging.Message(BootstrapReadyMessage.Topic, MessageLanes.Both, contractVersion);
                    }
                    else
                    {
                        messaging.Message(BootstrapReadyMessage.Topic, MessageLanes.Both);
                    }
                });
                services.AddSingleton<BootstrapReadyConsumer>();
                if (factory is not null)
                {
                    services.AddSingleton(factory);
                }

                if (dispatcher is not null)
                {
                    services.AddSingleton(dispatcher);
                }

                if (loggerProvider is not null)
                {
                    services.AddSingleton(loggerProvider);
                }

                configureServices?.Invoke(services);
            }
        );

    private ServiceProvider _CreateProvider(
        ICircuitBreakerStateManager? circuitBreakerStateManager = null,
        Action<MessagingSetupBuilder>? configureMessaging = null,
        Action<IServiceCollection>? configureServices = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.AddProvider(LoggerProvider);
            builder.SetMinimumLevel(LogLevel.Debug);
        });
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            configureMessaging?.Invoke(setup);
        });

        // Service overrides run after AddHeadlessMessaging so test doubles win last-writer-wins over InMemory defaults.
        configureServices?.Invoke(services);
        if (circuitBreakerStateManager is not null)
        {
            services.AddSingleton(circuitBreakerStateManager);
        }

        return services.BuildServiceProvider();
    }

    private static void _AssertFaultReply(
        ReceiveRingTestRun run,
        Dictionary<string, string?> requestHeaders,
        string expectedCode,
        string? expectedTenant
    )
    {
        var (address, reply) = run.Replies.Sent.Should().ContainSingle().Subject;
        address.Should().Be(requestHeaders[Headers.ReplyTo]);
        reply.Headers[Headers.InReplyTo].Should().Be(requestHeaders[Headers.RequestId]);
        reply.Headers[Headers.ReplyStatus].Should().Be("fault");
        reply.Headers[Headers.MessageId].Should().NotBeNullOrWhiteSpace();
        if (expectedTenant is not null)
        {
            reply.Headers[Headers.TenantId].Should().Be(expectedTenant);
        }

        Encoding.UTF8.GetString(reply.Body.Span).Should().Be($$"""{"code":"{{expectedCode}}"}""");
    }

    private static void _AttachInboxProcessor(
        IServiceProvider provider,
        ConsumerRegister register,
        IConsumerClient client,
        IDispatcher dispatcher,
        IMessageSerializer serializer,
        IDataStorage? storage = null,
        SubscriptionHandleProxy? clientHandle = null,
        ConsumerSubscriptionKey? groupKey = null,
        CancellationTokenSource? hostShutdown = null
    )
    {
        ConsumerRegisterReflection.RegisterMessageProcessor(
            register,
            client,
            groupKey ?? new ConsumerSubscriptionKey(BootstrapReadyConsumer.Identity, MessageLane.Bus),
            clientHandle ?? SubscriptionHandleProxy.Create(),
            hostShutdown?.Token ?? CancellationToken.None
        );
        ConsumerRegisterReflection.SetProcessorServices(register, provider, dispatcher, serializer, storage);
    }

    /// <summary>Runs one delivery through the client's callback, advancing the back-off clock until it settles.</summary>
    private static async Task _DeliverAsync(
        IConsumerClient client,
        TransportMessage transport,
        TimerSignalingFakeTimeProvider clock,
        CancellationToken cancellationToken
    )
    {
        var delivery = client.OnMessageCallback!(transport, null);
        while (!delivery.IsCompleted)
        {
            _ = await Task.WhenAny(delivery, clock.WaitForTimerAsync(cancellationToken));
            if (delivery.IsCompleted)
            {
                break;
            }

            clock.Advance(TimeSpan.FromSeconds(5));
        }

        await delivery;
    }

    private static MethodMatcherCache _CreateSingleGroupCache(string groupName)
    {
        var selectorSub = Substitute.For<IConsumerServiceSelector>();
        selectorSub
            .SelectCandidates()
            .Returns([
                new ConsumerExecutorDescriptor
                {
                    Lane = MessageLane.Bus,
                    ConsumerType = typeof(object),
                    MessageName = "fake-messageName",
                    SubscriptionName = groupName,
                },
            ]);
        return new MethodMatcherCache(selectorSub);
    }

    private static ICircuitBreakerStateManager _CircuitBreakerWithOpenEpoch(
        string key,
        long epoch,
        long? halfOpenProbe = null
    )
    {
        var circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        if (halfOpenProbe.HasValue)
        {
            circuitBreaker.TryAcquireHalfOpenProbe(key).Returns(halfOpenProbe.Value);
        }

        circuitBreaker
            .TryGetOpenEpoch(key, out Arg.Any<long>())
            .Returns(callInfo =>
            {
                callInfo[1] = epoch;
                return true;
            });
        return circuitBreaker;
    }

    private static ICircuitBreakerStateManager _CircuitBreakerWithProbe(long? probeEpoch = 1L)
    {
        var circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        circuitBreaker.TryAcquireHalfOpenProbe(default!).ReturnsForAnyArgs(probeEpoch);
        return circuitBreaker;
    }

    private static ScopedCounterTagRecorder _RecordReceiveOutcomes() =>
        new(MessagingMetrics.ReceiveOutcomesName, MessagingMetrics.TagReceiveOutcome);

    private static TaskCompletionSource _Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void _RemoveService(IServiceCollection services, Type serviceType)
    {
        for (var i = services.Count - 1; i >= 0; i--)
        {
            if (services[i].ServiceType == serviceType)
            {
                services.RemoveAt(i);
            }
        }
    }

    private static Dictionary<string, string?> _Headers(params (string Key, string? Value)[] entries) =>
        _WithHeaders(null, entries);

    private static Dictionary<string, string?> _ReadyHeaders(
        string messageId,
        params (string Key, string? Value)[] extra
    ) => _WithHeaders(_Headers((Headers.MessageId, messageId), (Headers.MessageName, _ReadyMessageName)), extra);

    private static Dictionary<string, string?> _WithHeaders(
        Dictionary<string, string?>? source,
        params (string Key, string? Value)[] extra
    )
    {
        var headers = source is null
            ? new Dictionary<string, string?>(extra.Length, StringComparer.Ordinal)
            : new Dictionary<string, string?>(source, StringComparer.Ordinal);
        foreach (var (key, value) in extra)
        {
            headers[key] = value;
        }

        return headers;
    }

    private static TransportMessage _ReadyTransport(string messageId, params (string Key, string? Value)[] extra) =>
        new(_ReadyHeaders(messageId, extra), "{}"u8.ToArray());

    private static TransportMessage _ReadyTransport(
        string messageId,
        byte[] body,
        params (string Key, string? Value)[] extra
    ) => new(_ReadyHeaders(messageId, extra), body);

    private static Dictionary<string, string?> _DeliverByHeaders(DateTimeOffset deadline) =>
        _Headers((Headers.DeliverBy, deadline.ToString("O", CultureInfo.InvariantCulture)));

    private static Dictionary<string, string?> _RequestHeaders(DateTimeOffset deadline) =>
        _Headers(
            (Headers.RequestId, Guid.NewGuid().ToString("D")),
            (Headers.ReplyTo, "headless.reply.test-caller"),
            (Headers.RequestDeadline, deadline.ToString("O", CultureInfo.InvariantCulture))
        );

    // --- Reflection proxies ------------------------------------------------------------------------------

    private static class ConsumerRegisterReflection
    {
        private const BindingFlags _Flags = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        private static readonly FieldInfo _StoppingCts = typeof(ConsumerRegister).GetField("_stoppingCts", _Flags)!;

        private static readonly FieldInfo _Selector = typeof(ConsumerRegister).GetField("_selector", _Flags)!;

        private static readonly FieldInfo _Factory = typeof(ConsumerRegister).GetField(
            "_consumerClientFactory",
            _Flags
        )!;

        private static readonly FieldInfo _CircuitBreaker = typeof(ConsumerRegister).GetField(
            "_circuitBreakerStateManager",
            _Flags
        )!;

        private static readonly FieldInfo _Handles = typeof(ConsumerRegister).GetField("_subscriptionHandles", _Flags)!;

        private static readonly FieldInfo _State = typeof(ConsumerRegister).GetField("_state", _Flags)!;

        private static readonly FieldInfo _RestartGate = typeof(ConsumerRegister).GetField("_restartGate", _Flags)!;

        internal static SemaphoreSlim GetRestartGate(ConsumerRegister register) =>
            (SemaphoreSlim)_RestartGate.GetValue(register)!;

        private static readonly FieldInfo _PendingRefresh = typeof(ConsumerRegister).GetField(
            "_pendingTopologyRefresh",
            _Flags
        )!;

        private static readonly FieldInfo _Dispatcher = typeof(ConsumerRegister).GetField("_dispatcher", _Flags)!;

        private static readonly FieldInfo _Serializer = typeof(ConsumerRegister).GetField("_serializer", _Flags)!;

        private static readonly FieldInfo _Storage = typeof(ConsumerRegister).GetField("_storage", _Flags)!;

        private static readonly FieldInfo _SubscribeInvoker = typeof(ConsumerRegister).GetField(
            "_subscribeInvoker",
            _Flags
        )!;

        private static readonly MethodInfo _ApplyIntent = typeof(ConsumerRegister).GetMethod(
            "_ApplySubscriptionIntentAsync",
            _Flags
        )!;

        private static readonly MethodInfo _Pause = typeof(ConsumerRegister).GetMethod(
            "_PauseSubscriptionAsync",
            _Flags
        )!;

        private static readonly MethodInfo _StartSubscriptions = typeof(ConsumerRegister).GetMethod(
            "_StartSubscriptionsAsync",
            _Flags,
            null,
            Type.EmptyTypes,
            null
        )!;

        private static readonly MethodInfo _PauseSurvivors = typeof(ConsumerRegister).GetMethod(
            "_PauseSurvivorsOfOpenCircuitsAsync",
            _Flags,
            null,
            [typeof(KeyValuePair<ConsumerSubscriptionKey, IReadOnlyList<ConsumerExecutorDescriptor>>[])],
            null
        )!;

        private static readonly MethodInfo _ApplyCircuitIntent = typeof(ConsumerRegister).GetMethod(
            "_ApplyCircuitIntentAsync",
            _Flags,
            null,
            [typeof(string), typeof(bool), typeof(long)],
            null
        )!;

        private static readonly MethodInfo _RegisterProcessor = typeof(ConsumerRegister).GetMethod(
            "_RegisterMessageProcessor",
            _Flags,
            null,
            [
                typeof(IConsumerClient),
                typeof(ConsumerSubscriptionKey),
                SubscriptionHandleProxy.HandleType,
                typeof(CancellationToken),
            ],
            null
        )!;

        public static CancellationTokenSource GetStoppingCts(ConsumerRegister register) =>
            (CancellationTokenSource)_StoppingCts.GetValue(register)!;

        public static void SetSelector(ConsumerRegister register, MethodMatcherCache selector) =>
            _Selector.SetValue(register, selector);

        public static void SetConsumerClientFactory(ConsumerRegister register, IConsumerClientFactory factory) =>
            _Factory.SetValue(register, factory);

        public static void SetCircuitBreaker(ConsumerRegister register, ICircuitBreakerStateManager cb) =>
            _CircuitBreaker.SetValue(register, cb);

        public static IDictionary GetSubscriptionHandles(ConsumerRegister register) =>
            (IDictionary)_Handles.GetValue(register)!;

        public static SubscriptionHandleProxy? TryGetHandle(ConsumerRegister register, string key)
        {
            var handles = GetSubscriptionHandles(register);
            return handles.Contains(key) ? new SubscriptionHandleProxy(handles[key]!) : null;
        }

        public static SubscriptionHandleProxy[] GetHandles(ConsumerRegister register) =>
            [.. GetSubscriptionHandles(register).Values.Cast<object>().Select(h => new SubscriptionHandleProxy(h))];

        public static int GetState(ConsumerRegister register) => (int)_State.GetValue(register)!;

        public static void SetState(ConsumerRegister register, int state) => _State.SetValue(register, state);

        public static int GetPendingTopologyRefresh(ConsumerRegister register) =>
            (int)_PendingRefresh.GetValue(register)!;

        public static void SetProcessorServices(
            ConsumerRegister register,
            IServiceProvider provider,
            IDispatcher dispatcher,
            IMessageSerializer serializer,
            IDataStorage? storage
        )
        {
            _Selector.SetValue(register, provider.GetRequiredService<MethodMatcherCache>());
            _Dispatcher.SetValue(register, dispatcher);
            _Serializer.SetValue(register, serializer);
            _Storage.SetValue(register, storage ?? provider.GetRequiredService<IDataStorage>());
            _SubscribeInvoker.SetValue(register, provider.GetRequiredService<ISubscribeInvoker>());
        }

        public static ValueTask PauseAsync(ConsumerRegister register, SubscriptionHandleProxy handle, long epoch) =>
            (ValueTask)_Pause.Invoke(register, [handle.Raw, epoch])!;

        public static ValueTask ResumeAsync(ConsumerRegister register, SubscriptionHandleProxy handle, long epoch) =>
            (ValueTask)_ApplyIntent.Invoke(register, [handle.Raw, false, epoch])!;

        public static ValueTask ApplyCircuitIntentAsync(
            ConsumerRegister register,
            string circuitKey,
            bool pause,
            long epoch
        ) => (ValueTask)_ApplyCircuitIntent.Invoke(register, [circuitKey, pause, epoch])!;

        public static ValueTask<IReadOnlyCollection<Task>> StartSubscriptionsAsync(ConsumerRegister register) =>
            (ValueTask<IReadOnlyCollection<Task>>)_StartSubscriptions.Invoke(register, null)!;

        public static ValueTask PauseSurvivorsOfOpenCircuitsAsync(
            ConsumerRegister register,
            KeyValuePair<ConsumerSubscriptionKey, IReadOnlyList<ConsumerExecutorDescriptor>>[] added
        ) => (ValueTask)_PauseSurvivors.Invoke(register, [added])!;

        public static void RegisterMessageProcessor(
            ConsumerRegister register,
            IConsumerClient client,
            ConsumerSubscriptionKey groupKey,
            SubscriptionHandleProxy handle,
            CancellationToken hostShutdownToken
        ) => _RegisterProcessor.Invoke(register, [client, groupKey, handle.Raw, hostShutdownToken]);
    }

    private sealed class SubscriptionHandleProxy(object raw)
    {
        private const BindingFlags _Flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        public static readonly Type HandleType = typeof(ConsumerRegister).GetNestedType(
            "SubscriptionHandle",
            BindingFlags.NonPublic
        )!;

        private static readonly PropertyInfo _Logger = HandleType.GetProperty("Logger", _Flags)!;
        private static readonly PropertyInfo _Cts = HandleType.GetProperty("Cts", _Flags)!;
        private static readonly PropertyInfo _SubscriptionName = HandleType.GetProperty("SubscriptionName", _Flags)!;
        private static readonly PropertyInfo _Shape = HandleType.GetProperty("Shape", _Flags)!;
        private static readonly PropertyInfo _CircuitKeys = HandleType.GetProperty("CircuitKeys", _Flags)!;
        private static readonly PropertyInfo _ConsumerTasks = HandleType.GetProperty("ConsumerTasks", _Flags)!;
        private static readonly PropertyInfo _IsPaused = HandleType.GetProperty("IsPaused", _Flags)!;
        private static readonly MethodInfo _AddClientAsync = HandleType.GetMethod("AddClientAsync", _Flags)!;
        private static readonly MethodInfo _SnapshotClients = HandleType.GetMethod("SnapshotClients", _Flags)!;
        private static readonly MethodInfo _DisposeAsync = HandleType.GetMethod("DisposeAsync", _Flags)!;

        public object Raw { get; } = raw;

        public bool IsPaused
        {
            get => (bool)_IsPaused.GetValue(Raw)!;
            set => _IsPaused.SetValue(Raw, value);
        }

        public static SubscriptionHandleProxy Create(
            string subscriptionName = "payments",
            CancellationTokenSource? cts = null,
            bool isPaused = false,
            string? shape = null,
            IEnumerable<string>? circuitKeys = null,
            IEnumerable<Task>? consumerTasks = null
        )
        {
            var raw = Activator.CreateInstance(HandleType, nonPublic: true)!;
            _Logger.SetValue(raw, NullLogger<ConsumerRegister>.Instance);
            _Cts.SetValue(raw, cts ?? new CancellationTokenSource());
            _SubscriptionName.SetValue(raw, subscriptionName);
            ConcurrentBag<Task> tasks = consumerTasks is null ? [] : [.. consumerTasks];
            _ConsumerTasks.SetValue(raw, tasks);
            if (shape is not null)
            {
                _Shape.SetValue(raw, shape);
            }

            if (circuitKeys is not null)
            {
                _CircuitKeys.SetValue(raw, circuitKeys.ToFrozenSet(StringComparer.Ordinal));
            }

            var proxy = new SubscriptionHandleProxy(raw);
            if (isPaused)
            {
                proxy.IsPaused = true;
            }

            return proxy;
        }

        public ValueTask<bool> AddClientAsync(IConsumerClient client) =>
            (ValueTask<bool>)_AddClientAsync.Invoke(Raw, [client])!;

        public IConsumerClient[] SnapshotClients() => (IConsumerClient[])_SnapshotClients.Invoke(Raw, null)!;

        public ValueTask DisposeHandleAsync(TimeSpan timeout) => (ValueTask)_DisposeAsync.Invoke(Raw, [timeout])!;
    }

    // --- Test doubles & middleware -----------------------------------------------------------------------

    private sealed record ReceiveRingTestRun(
        InboxConsumerClient Client,
        IDispatcher Dispatcher,
        RecordingDataStorage Storage,
        ServiceProvider Provider,
        TimerSignalingFakeTimeProvider BackoffClock,
        RecordingReplyTransport Replies,
        IReadOnlyList<TerminalMessageInfo> TerminalEvents
    ) : IAsyncDisposable
    {
        public Task RedeliverAsync(TransportMessage transport) => Client.OnMessageCallback!(transport, null);

        public Task RedeliverWithBackoffAsync(TransportMessage transport, CancellationToken cancellationToken) =>
            _DeliverAsync(Client, transport, BackoffClock, cancellationToken);

        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }

#pragma warning disable CA1852 // Cannot seal: DispatchProxy subclasses this type when the proxy is created.
    private class RecordingDataStorage : DispatchProxy
    {
        public IDataStorage Inner { get; set; } = null!;

        public List<MediumMessage> ReceivedExceptionRows { get; } = [];

        public List<(
            string Name,
            string ConsumerIdentity,
            string ContractVersion,
            MediumMessage Message
        )> Admissions { get; } = [];

        public List<Message> DispatchedOrigins { get; } = [];

        private int _admissionFailuresLeft;
        private Func<Exception> _admissionFailure = static () => StoreFailures.Create(timesOut: false);

        public void FailNextAdmissions(int count, Func<Exception>? failure = null)
        {
            if (failure is not null)
            {
                _admissionFailure = failure;
            }

            Volatile.Write(ref _admissionFailuresLeft, count);
        }

        public Exception? AdmissionLookupFailure { get; set; }

        public int AdmissionLookups { get; private set; }

        public static IDataStorage For(IDataStorage inner, out RecordingDataStorage recorder)
        {
            var proxy = Create<IDataStorage, RecordingDataStorage>();
            var typed = (RecordingDataStorage)(object)proxy;
            typed.Inner = inner;
            recorder = typed;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case nameof(IDataStorage.StoreReceivedExceptionMessageAsync)
                    when args?.Length == 5 && args[2] is MediumMessage poisonRow:
                    ReceivedExceptionRows.Add(poisonRow);
                    break;
                case nameof(IDataStorage.AdmitReceivedMessageAsync) when args is { Length: >= 4 }:
                    Admissions.Add(((string)args[0]!, (string)args[1]!, (string)args[2]!, (MediumMessage)args[3]!));
                    if (Interlocked.Decrement(ref _admissionFailuresLeft) >= 0)
                    {
                        return new ValueTask<InboxAdmissionResult>(
                            Task.FromException<InboxAdmissionResult>(_admissionFailure())
                        );
                    }

                    Interlocked.Exchange(ref _admissionFailuresLeft, 0);
                    break;
                case nameof(IDataStorage.IsInboxMessageAdmittedAsync):
                    AdmissionLookups++;
                    if (AdmissionLookupFailure is { } lookupFailure)
                    {
                        return ValueTask.FromException<bool>(lookupFailure);
                    }

                    break;
            }

            var result = targetMethod!.Invoke(Inner, args);
            return result is Task task ? _Rewrap(task, targetMethod.ReturnType) : result;
        }

        private static object _Rewrap(Task task, Type returnType)
        {
            if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(ValueTask<>))
            {
                var adapterType = typeof(TaskAwaiterAdapter<>).MakeGenericType(returnType.GetGenericArguments()[0]);
                var adapter = Activator.CreateInstance(adapterType, task)!;
                return adapterType
                    .GetMethod("AwaitResult", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)!
                    .Invoke(adapter, null)!;
            }

            return task;
        }
#pragma warning restore CA1852
    }

    private sealed class TaskAwaiterAdapter<T>(Task task)
    {
        public async ValueTask<T> AwaitResult() => await ((Task<T>)task).ConfigureAwait(false);
    }

    private sealed class ReceiveMiddlewareRecorder
    {
        private readonly ConcurrentQueue<string> _constructions = new();
        private readonly ConcurrentQueue<string> _invocations = new();

        public IReadOnlyList<string> Constructions => _constructions.ToArray();

        public IReadOnlyList<string> Invocations => _invocations.ToArray();

        public void Constructed(string name) => _constructions.Enqueue(name);

        public void Invoked(string name) => _invocations.Enqueue(name);
    }

    private abstract class OrderedReceiveMiddleware : IReceiveMiddleware
    {
        private readonly ReceiveMiddlewareRecorder _recorder;
        private readonly string _name;

        protected OrderedReceiveMiddleware(ReceiveMiddlewareRecorder recorder, string name)
        {
            _recorder = recorder;
            _name = name;
            recorder.Constructed(name);
        }

        public ValueTask InvokeAsync(ReceiveContext context, ReceiveNext next, CancellationToken cancellationToken)
        {
            _recorder.Invoked(_name);
            return next(cancellationToken);
        }
    }

    private sealed class OrderedReceiveMiddlewareA(ReceiveMiddlewareRecorder r) : OrderedReceiveMiddleware(r, "A");

    private sealed class OrderedReceiveMiddlewareB(ReceiveMiddlewareRecorder r) : OrderedReceiveMiddleware(r, "B");

    private sealed class OrderedReceiveMiddlewareC(ReceiveMiddlewareRecorder r) : OrderedReceiveMiddleware(r, "C");

    private sealed class OrderedReceiveMiddlewareD(ReceiveMiddlewareRecorder r) : OrderedReceiveMiddleware(r, "D");

    private sealed class OrderedReceiveMiddlewareE(ReceiveMiddlewareRecorder r) : OrderedReceiveMiddleware(r, "E");

    private sealed class SkippingReceiveMiddleware(ReceiveMiddlewareRecorder recorder) : IReceiveMiddleware
    {
        public ValueTask InvokeAsync(ReceiveContext context, ReceiveNext next, CancellationToken cancellationToken)
        {
            recorder.Invoked("skip");
            context.Skip("filtered");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingReceiveMiddleware : IReceiveMiddleware
    {
        public Func<ReceiveContext, ReceiveNext, CancellationToken, ValueTask> Behavior { get; set; } =
            static (_, next, cancellationToken) => next(cancellationToken);

        public int Invocations { get; private set; }

        public static RecordingReceiveMiddleware Of(
            Func<ReceiveContext, ReceiveNext, CancellationToken, ValueTask> behavior
        ) => new() { Behavior = behavior };

        public static RecordingReceiveMiddleware Skipping(string reason) =>
            Of(
                (context, _, _) =>
                {
                    context.Skip(reason);
                    return ValueTask.CompletedTask;
                }
            );

        public static RecordingReceiveMiddleware Rejecting(string reason, Exception cause) =>
            Of(
                (context, _, _) =>
                {
                    context.Reject(reason, cause);
                    return ValueTask.CompletedTask;
                }
            );

        public static RecordingReceiveMiddleware Throwing(Exception exception) => Of((_, _, _) => throw exception);

        public ValueTask InvokeAsync(ReceiveContext context, ReceiveNext next, CancellationToken cancellationToken)
        {
            Invocations++;
            return Behavior(context, next, cancellationToken);
        }
    }

    [BusConsumer(Identity)]
    private sealed class BootstrapReadyConsumer : IConsume<BootstrapReadyMessage>
    {
        public const string Identity = "tests.consumer-register.ready";

        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<BootstrapReadyMessage> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    private sealed record BootstrapReadyMessage
    {
        public static readonly SignalTopic<BootstrapReadyMessage> Topic = new("ready-messageName");
    }

    [QueueConsumer(Identity)]
    private sealed class PlainQueueConsumer : IConsume<BootstrapReadyMessage>
    {
        public const string Identity = "tests.consumer-register.queue";

        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<BootstrapReadyMessage> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    private sealed record BootstrapReadyReply;

    private sealed class QueueResponder : IRespond<BootstrapReadyMessage, BootstrapReadyReply>
    {
        public const string Identity = "tests.consumer-register.queue-responder";

        public ValueTask<Result<BootstrapReadyReply>> RespondAsync(
            ConsumeContext<BootstrapReadyMessage> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult<Result<BootstrapReadyReply>>(new BootstrapReadyReply());
    }

    private sealed class QueueResponderModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog)
        {
            catalog.AddTopic(BootstrapReadyMessage.Topic);

            catalog.AddQueueResponder<QueueResponder, BootstrapReadyMessage, BootstrapReadyReply>(
                QueueResponder.Identity,
                static (_, _, _) => ValueTask.FromResult(Result.Success)
            );
        }
    }

    private enum StartupBoundary
    {
        FactoryCreation,
        FetchMessageNames,
        Subscribe,
    }

    private sealed class BlockingStartupConsumerClientFactory(StartupBoundary boundary) : IConsumerClientFactory
    {
        private readonly TaskCompletionSource _blocked = _Signal();

        public async Task<IConsumerClient> CreateAsync(
            ConsumerClientRequest request,
            CancellationToken cancellationToken = default
        )
        {
            if (boundary == StartupBoundary.FactoryCreation)
            {
                _blocked.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return new BoundaryConsumerClient(
                boundary == StartupBoundary.FetchMessageNames ? _BlockAsync : null,
                boundary == StartupBoundary.Subscribe ? _BlockAsync : null
            );
        }

        public Task WaitUntilBlockedAsync(CancellationToken cancellationToken) =>
            _blocked.Task.WaitAsync(cancellationToken);

        private async ValueTask _BlockAsync(CancellationToken cancellationToken)
        {
            _blocked.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    /// <summary>
    /// Blocks one client creation until its token is canceled, then ends it on the canceling thread. Token callbacks run
    /// newest first, so the caller handles the cancellation before the callbacks registered ahead of this creation run.
    /// </summary>
    private sealed class InlineCancellationConsumerClientFactory(int blockedCreation) : IConsumerClientFactory
    {
        private readonly TaskCompletionSource _blocked = _Signal();
        private int _creations;

        public Task Blocked => _blocked.Task;

        public async Task<IConsumerClient> CreateAsync(
            ConsumerClientRequest request,
            CancellationToken cancellationToken = default
        )
        {
            if (Interlocked.Increment(ref _creations) == blockedCreation)
            {
                // Continues inline: neither the source nor the await sends the caller to another thread.
                var canceled = new TaskCompletionSource();
                await using var registration = cancellationToken.UnsafeRegister(
                    _ => canceled.TrySetCanceled(cancellationToken),
                    null
                );
                _blocked.TrySetResult();
                await canceled.Task.ConfigureAwait(false);
            }

            return new BoundaryConsumerClient(fetch: null, subscribe: null);
        }
    }

    private sealed class SequencedConsumerClientFactory(params IConsumerClient[] clients) : IConsumerClientFactory
    {
        private readonly Queue<IConsumerClient> _clients = new(clients);

        public Task<IConsumerClient> CreateAsync(
            ConsumerClientRequest request,
            CancellationToken cancellationToken = default
        ) =>
            _clients.Count == 0
                ? throw new InvalidOperationException("No consumer clients left in the factory sequence.")
                : Task.FromResult(_clients.Dequeue());
    }

    /// <summary>Connects the first client at once and every later one only when the test hands it over.</summary>
    private sealed class LateConnectingConsumerClientFactory(IConsumerClient first) : IConsumerClientFactory
    {
        private readonly TaskCompletionSource _connecting = _Signal();
        private readonly TaskCompletionSource<IConsumerClient> _late = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int _creations;

        public Task Connecting => _connecting.Task;

        public void Connect(IConsumerClient client) => _late.TrySetResult(client);

        public Task<IConsumerClient> CreateAsync(
            ConsumerClientRequest request,
            CancellationToken cancellationToken = default
        )
        {
            if (Interlocked.Increment(ref _creations) == 1)
            {
                return Task.FromResult(first);
            }

            _connecting.TrySetResult();
            return _late.Task;
        }
    }

    private abstract class StubConsumerClient(string addressName) : IConsumerClient
    {
        public BrokerAddress BrokerAddress => new("test", addressName);
        public Func<TransportMessage, object?, Task>? OnMessageCallback { get; set; }
        public Action<LogMessageEventArgs>? OnLogCallback { get; set; }

        public void AttachCallbacks(
            Func<TransportMessage, object?, Task>? onMessage,
            Action<LogMessageEventArgs>? onLog
        )
        {
            OnMessageCallback = onMessage;
            OnLogCallback = onLog;
        }

        public virtual ValueTask<ICollection<string>> FetchMessageNamesAsync(
            IEnumerable<string> messageNames,
            CancellationToken cancellationToken = default
        ) => ValueTask.FromResult<ICollection<string>>([.. messageNames]);

        public virtual ValueTask SubscribeAsync(
            IEnumerable<string> messageNames,
            CancellationToken cancellationToken = default
        ) => ValueTask.CompletedTask;

        public virtual ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public virtual ValueTask WaitUntilReadyAsync(CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public virtual ValueTask CommitAsync(object? sender, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public virtual ValueTask RejectAsync(object? sender, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public virtual ValueTask RejectAsync(
            object? sender,
            TimeSpan redeliveryDelay,
            CancellationToken cancellationToken
        ) => RejectAsync(sender, cancellationToken);

        public virtual ValueTask DeadLetterAsync(
            object? sender,
            string reason,
            string? description,
            CancellationToken cancellationToken = default
        ) => CommitAsync(sender, cancellationToken);

        public virtual ValueTask PauseAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public virtual ValueTask ResumeAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync()
        {
            GC.SuppressFinalize(this);
            return OnDisposeAsync();
        }

        protected virtual ValueTask OnDisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class BoundaryConsumerClient(
        Func<CancellationToken, ValueTask>? fetch,
        Func<CancellationToken, ValueTask>? subscribe
    ) : StubConsumerClient("boundary")
    {
        public override async ValueTask<ICollection<string>> FetchMessageNamesAsync(
            IEnumerable<string> messageNames,
            CancellationToken cancellationToken = default
        )
        {
            if (fetch is not null)
            {
                await fetch(cancellationToken);
            }

            return [.. messageNames];
        }

        public override async ValueTask SubscribeAsync(
            IEnumerable<string> messageNames,
            CancellationToken cancellationToken = default
        )
        {
            if (subscribe is not null)
            {
                await subscribe(cancellationToken);
            }
        }

        public override ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
            new(Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
    }

    private sealed class InboxConsumerClient() : StubConsumerClient("inbox")
    {
        private readonly Lock _deadLettersLock = new();
        private int _commitCount;
        private int _rejectCount;

        public int CommitCount => Volatile.Read(ref _commitCount);
        public int RejectCount => Volatile.Read(ref _rejectCount);
        public bool NativeDeadLetter { get; init; }

        /// <summary>Gets or sets how many of the next dead-letter calls throw.</summary>
        public int DeadLetterFailures { get; set; }

        public List<(string Reason, string? Description)> DeadLetters { get; } = [];
        public ConcurrentQueue<TimeSpan> RedeliveryDelays { get; } = new();

        public override ValueTask CommitAsync(object? sender, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _commitCount);
            return ValueTask.CompletedTask;
        }

        public override ValueTask RejectAsync(object? sender, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _rejectCount);
            return ValueTask.CompletedTask;
        }

        public override ValueTask RejectAsync(
            object? sender,
            TimeSpan redeliveryDelay,
            CancellationToken cancellationToken
        )
        {
            RedeliveryDelays.Enqueue(redeliveryDelay);
            return RejectAsync(sender, cancellationToken);
        }

        public override ValueTask DeadLetterAsync(
            object? sender,
            string reason,
            string? description,
            CancellationToken cancellationToken = default
        )
        {
            if (!NativeDeadLetter)
            {
                return CommitAsync(sender, cancellationToken);
            }

            if (DeadLetterFailures > 0)
            {
                DeadLetterFailures--;
                throw new InvalidOperationException("broker unavailable");
            }

            lock (_deadLettersLock)
            {
                DeadLetters.Add((reason, description));
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class StartupControlledConsumerClient() : StubConsumerClient("startup")
    {
        private readonly TaskCompletionSource _listeningEntered = _Signal();
        private readonly TaskCompletionSource _ready = _Signal();
        private readonly TaskCompletionSource _disposalEntered = _Signal();
        private TaskCompletionSource? _disposalGate;
        private int _disposed;

        public TimeSpan? ListeningTimeout { get; private set; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public override async ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            ListeningTimeout = timeout;
            _listeningEntered.TrySetResult();
            await _ready.Task.WaitAsync(cancellationToken);
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        public Task WaitUntilListeningEnteredAsync(CancellationToken ct) => _listeningEntered.Task.WaitAsync(ct);

        public override ValueTask WaitUntilReadyAsync(CancellationToken cancellationToken = default) =>
            new(_ready.Task.WaitAsync(cancellationToken));

        public void SignalReady() => _ready.TrySetResult();

        public void HoldDisposal() => _disposalGate = _Signal();

        public void ReleaseDisposal() => _disposalGate?.TrySetResult();

        public Task WaitUntilDisposalEnteredAsync(CancellationToken ct) => _disposalEntered.Task.WaitAsync(ct);

        protected override async ValueTask OnDisposeAsync()
        {
            _ready.TrySetCanceled();
            _disposalEntered.TrySetResult();
            if (_disposalGate is not null)
            {
                await _disposalGate.Task.Bounded();
            }

            Volatile.Write(ref _disposed, 1);
        }
    }

    private sealed class ReadyListeningConsumerClient() : StubConsumerClient("ready")
    {
        private int _resumeCount;

        public int ResumeCount => Volatile.Read(ref _resumeCount);

        public override ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
            new(Task.Delay(Timeout.Infinite, cancellationToken));

        public override ValueTask ResumeAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _resumeCount);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class PostStartupFailingConsumerClient() : StubConsumerClient("failing")
    {
        private readonly TaskCompletionSource _failure = _Signal();

        public override ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
            new(_failure.Task.WaitAsync(cancellationToken));

        public void Fail(Exception exception) => _failure.TrySetException(exception);

        protected override ValueTask OnDisposeAsync()
        {
            _failure.TrySetCanceled();
            return ValueTask.CompletedTask;
        }
    }
}
