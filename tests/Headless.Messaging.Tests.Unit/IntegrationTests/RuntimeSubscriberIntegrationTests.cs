using System.Collections.Concurrent;
using System.Text;
using Headless.Checks;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Transport;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Tests.IntegrationTests;

public sealed class RuntimeSubscriberIntegrationTests : TestBase
{
    [Fact]
    public async Task should_execute_runtime_handler_with_scoped_di_and_middleware()
    {
        await using var provider = await _CreateStartedProviderAsync();
        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var publisher = provider.GetRequiredService<IBus>();
        var middlewareProbe = provider.GetRequiredService<RecordingConsumeMiddlewareProbe>();
        var probe = provider.GetRequiredService<RecordingRuntimeProbe>();

        await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.integration"),
            probe.HandleAsync,
            new RuntimeSubscriptionOptions { Identity = "runtime.integration" },
            AbortToken
        );

        await publisher.PublishAsync(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.integration"),
            new RuntimeMessage("first"),
            new PublishOptions { DeliveryMode = DeliveryMode.Durable },
            AbortToken
        );

        var consumed = await probe.WaitForMessageAsync(AbortToken);
        await middlewareProbe.WaitUntilExecutedAsync(AbortToken);

        consumed.Message.Id.Should().Be("first");
        consumed.MessageName.Should().Be("runtime.integration");
        probe.ScopedDependencyIds.Should().ContainSingle();
        middlewareProbe.ExecutingCount.Should().Be(1);
        middlewareProbe.ExecutedCount.Should().Be(1);
        middlewareProbe.ExceptionCount.Should().Be(0);
    }

    [Fact]
    public async Task should_detach_future_deliveries_but_allow_inflight_runtime_handler_to_finish()
    {
        var timeProvider = new TimerSignalingFakeTimeProvider(DateTimeOffset.UnixEpoch);
        await using var provider = await _CreateStartedProviderAsync(timeProvider, useAsBackoffClock: true);
        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var publisher = provider.GetRequiredService<IBus>();
        var probe = provider.GetRequiredService<BlockingRuntimeProbe>();

        var secondObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var observerHandle = await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.blocking"),
            (context, _, _) =>
            {
                if (string.Equals(context.Message.Id, "second", StringComparison.Ordinal))
                {
                    secondObserved.TrySetResult();
                }

                return ValueTask.FromResult(Result.Success);
            },
            new RuntimeSubscriptionOptions
            {
                Identity = "runtime.blocking.observer",
                HandlerId = "runtime.blocking.observer",
            },
            AbortToken
        );

        var handle = await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.blocking"),
            probe.HandleAsync,
            new RuntimeSubscriptionOptions { Identity = "runtime.blocking" },
            AbortToken
        );

        await publisher.PublishAsync(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.blocking"),
            new RuntimeMessage("first"),
            new PublishOptions { DeliveryMode = DeliveryMode.Durable },
            AbortToken
        );

        await probe.WaitUntilStartedAsync(AbortToken);
        while (timeProvider.TryTakeTimer(out _)) { }

        var disposeTask = handle.DisposeAsync().AsTask();
        await _AdvanceUntilCompletedAsync(disposeTask, timeProvider);

        await publisher.PublishAsync(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.blocking"),
            new RuntimeMessage("second"),
            new PublishOptions { DeliveryMode = DeliveryMode.Durable },
            AbortToken
        );
        // The sibling observer on the same Bus topic proves "second" cleared the outbox and broker fan-out.
        await secondObserved.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        probe.Release();
        await probe.WaitUntilCompletedAsync(AbortToken);

        probe.ProcessedMessageIds.Should().ContainSingle().Which.Should().Be("first");
    }

    [Fact]
    public async Task should_restart_consumers_for_runtime_subscription_added_after_consumer_register_is_ready()
    {
        await using var blocker = new BlockingProcessingServer();
        await using var provider = _CreateProvider(blocker);
        var bootstrapper = provider.GetRequiredService<IBootstrapper>();
        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var publisher = provider.GetRequiredService<IBus>();
        var probe = provider.GetRequiredService<RecordingRuntimeProbe>();

        var bootstrapTask = bootstrapper.BootstrapAsync(AbortToken);
        await blocker.WaitUntilStartedAsync(AbortToken);
        bootstrapper.IsStarted.Should().BeFalse();

        await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.mid-bootstrap"),
            probe.HandleAsync,
            new RuntimeSubscriptionOptions { Identity = "runtime.mid-bootstrap" },
            AbortToken
        );

        blocker.Release();
        await bootstrapTask;

        await publisher.PublishAsync(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.mid-bootstrap"),
            new RuntimeMessage("mid-bootstrap"),
            new PublishOptions { DeliveryMode = DeliveryMode.Durable },
            AbortToken
        );

        var consumed = await probe.WaitForMessageAsync(AbortToken);
        consumed.Message.Id.Should().Be("mid-bootstrap");
    }

    [Fact]
    public async Task final_stop_racing_runtime_subscription_does_not_start_replacement_consumer_loop()
    {
        var factory = new RestartRaceConsumerClientFactory(blockInitialListenerShutdown: true);
        await using var provider = _CreateProvider(consumerClientFactory: factory);
        var bootstrapper = provider.GetRequiredService<IBootstrapper>();
        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var consumerRegister = provider.GetRequiredService<IConsumerRegister>();
        var probe = provider.GetRequiredService<RecordingRuntimeProbe>();

        await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.race.initial"),
            probe.HandleAsync,
            new RuntimeSubscriptionOptions { Identity = "runtime.race" },
            AbortToken
        );
        await bootstrapper.BootstrapAsync(AbortToken);
        await factory.WaitUntilInitialListenerStartedAsync(AbortToken);

        var restartTask = runtimeSubscriber
            .SubscribeAsync<RuntimeMessage>(
                SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.race.replacement"),
                probe.HandleAsync,
                new RuntimeSubscriptionOptions { Identity = "runtime.race" },
                AbortToken
            )
            .AsTask();
        await factory.WaitUntilInitialListenerShutdownAsync(AbortToken);

        var finalStopTask = consumerRegister.DisposeAsync().AsTask();
        factory.ReleaseInitialListenerShutdown();

        await Task.WhenAll(restartTask, finalStopTask).WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        factory.ListenerCreateCount.Should().Be(1, "final stop won before restart could create a replacement loop");
        factory.MaximumConcurrentListenerCount.Should().Be(1, "restart and final stop must never double-start loops");
    }

    [Fact]
    public async Task final_stop_after_restart_drain_does_not_start_replacement_consumer_loop()
    {
        var factory = new RestartRaceConsumerClientFactory(blockReplacementMetadataCreation: true);
        await using var provider = _CreateProvider(consumerClientFactory: factory);
        var bootstrapper = provider.GetRequiredService<IBootstrapper>();
        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var consumerRegister = provider.GetRequiredService<IConsumerRegister>();
        var probe = provider.GetRequiredService<RecordingRuntimeProbe>();

        await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.race.initial"),
            probe.HandleAsync,
            new RuntimeSubscriptionOptions { Identity = "runtime.race" },
            AbortToken
        );
        await bootstrapper.BootstrapAsync(AbortToken);
        await factory.WaitUntilInitialListenerStartedAsync(AbortToken);

        var restartTask = runtimeSubscriber
            .SubscribeAsync<RuntimeMessage>(
                SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.race.replacement"),
                probe.HandleAsync,
                new RuntimeSubscriptionOptions { Identity = "runtime.race" },
                AbortToken
            )
            .AsTask();
        await factory.WaitUntilReplacementMetadataCreationAsync(AbortToken);

        var finalStopTask = consumerRegister.DisposeAsync().AsTask();
        factory.ReleaseReplacementMetadataCreation();

        await Task.WhenAll(restartTask, finalStopTask).WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        factory.ListenerCreateCount.Should().Be(1, "final stop won before replacement consumer creation");
        factory.MaximumConcurrentListenerCount.Should().Be(1, "restart and final stop must never double-start loops");
    }

    [Fact]
    public async Task restart_timeout_does_not_overlap_the_previous_consumer_generation()
    {
        var timeProvider = new TimerSignalingFakeTimeProvider(DateTimeOffset.UnixEpoch);
        var factory = new RestartRaceConsumerClientFactory(blockInitialListenerShutdown: true);
        await using var provider = _CreateProvider(consumerClientFactory: factory, timeProvider: timeProvider);
        var bootstrapper = provider.GetRequiredService<IBootstrapper>();
        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var probe = provider.GetRequiredService<RecordingRuntimeProbe>();

        await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.timeout.initial"),
            probe.HandleAsync,
            new RuntimeSubscriptionOptions { Identity = "runtime.timeout" },
            AbortToken
        );
        await bootstrapper.BootstrapAsync(AbortToken);
        await factory.WaitUntilInitialListenerStartedAsync(AbortToken);

        var restartTask = runtimeSubscriber
            .SubscribeAsync<RuntimeMessage>(
                SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.timeout.replacement"),
                probe.HandleAsync,
                new RuntimeSubscriptionOptions { Identity = "runtime.timeout" },
                AbortToken
            )
            .AsTask();
        await factory.WaitUntilInitialListenerShutdownAsync(AbortToken);

        // The restart reads its remaining budget and then arms a timer for it, so one advance can land between the two
        // and leave the timer due past the advanced clock. Advance each time a timer is armed, well short of the
        // 30-second health check, until the restart observes its deadline.
        await _AdvanceUntilCompletedAsync(restartTask, timeProvider);

        factory.ListenerCreateCount.Should().Be(1, "a timed-out old generation must fence replacement startup");
        factory.MaximumConcurrentListenerCount.Should().Be(1);
        provider
            .GetRequiredService<IConsumerRegister>()
            .IsHealthy()
            .Should()
            .BeFalse("the health check's full rebuild must apply the change the timeout left undone");

        factory.ReleaseInitialListenerShutdown();
    }

    [Fact]
    public async Task full_restart_timeout_does_not_overlap_the_previous_consumer_generation()
    {
        var timeProvider = new TimerSignalingFakeTimeProvider(DateTimeOffset.UnixEpoch);
        var factory = new RestartRaceConsumerClientFactory(blockInitialListenerShutdown: true);
        await using var provider = _CreateProvider(consumerClientFactory: factory, timeProvider: timeProvider);
        var consumerRegister = provider.GetRequiredService<IConsumerRegister>();
        var probe = provider.GetRequiredService<RecordingRuntimeProbe>();

        await provider
            .GetRequiredService<IRuntimeSubscriber>()
            .SubscribeAsync<RuntimeMessage>(
                SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.timeout.initial"),
                probe.HandleAsync,
                new RuntimeSubscriptionOptions { Identity = "runtime.timeout" },
                AbortToken
            );
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        await factory.WaitUntilInitialListenerStartedAsync(AbortToken);

        // A rebuild after a broker failure retires every group at once, unlike a topology change.
        var restartTask = consumerRegister.ReStartAsync(force: true, AbortToken).AsTask();
        await factory.WaitUntilInitialListenerShutdownAsync(AbortToken);

        // As above: advance each time a timer is armed until the restart observes its deadline.
        await _AdvanceUntilCompletedAsync(restartTask, timeProvider);

        factory.ListenerCreateCount.Should().Be(1, "a timed-out old generation must fence replacement startup");
        factory.MaximumConcurrentListenerCount.Should().Be(1);
        consumerRegister.IsHealthy().Should().BeFalse();

        factory.ReleaseInitialListenerShutdown();
    }

    [Fact]
    public async Task should_roll_back_failed_runtime_subscription_so_retry_succeeds()
    {
        // given — the client factory rejects the first creation for this subscription, then succeeds
        var factory = new ControllableConsumerClientFactory();
        factory.FailNextCreate("runtime.retry-after-fail", new InvalidOperationException("broker refused topology"));

        await using var provider = _CreateProvider(consumerClientFactory: factory);
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var runtimeRegistry = provider.GetRequiredService<IRuntimeConsumerRegistry>();
        var consumerRegister = provider.GetRequiredService<IConsumerRegister>();
        var probe = provider.GetRequiredService<RecordingRuntimeProbe>();
        var topic = SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.retry-after-fail");
        var options = new RuntimeSubscriptionOptions
        {
            Identity = "runtime.retry-after-fail",
            HandlerId = "runtime.retry-after-fail.handler",
        };

        // when — first subscribe fails when applying topology
        var act = () =>
            runtimeSubscriber.SubscribeAsync<RuntimeMessage>(topic, probe.HandleAsync, options, AbortToken).AsTask();

        // then — nothing remains registered and the host stays healthy
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("broker refused topology");
        runtimeRegistry.GetDescriptors().Should().BeEmpty();
        consumerRegister.IsHealthy().Should().BeTrue();

        // when — repeating the same subscription succeeds and consumes
        await using var handle = await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            topic,
            probe.HandleAsync,
            options,
            AbortToken
        );
        handle.IsAttached.Should().BeTrue();

        var client = factory.LatestClient("runtime.retry-after-fail");
        await client.DeliverAsync(_CreateTransportMessage("runtime.retry-after-fail", new RuntimeMessage("retried")));
        var consumed = await probe.WaitForMessageAsync(AbortToken);

        consumed.Message.Id.Should().Be("retried");
    }

    [Fact]
    public async Task should_restore_replaced_runtime_subscription_when_replacement_topology_fails()
    {
        // given — first handler is attached and listening
        var factory = new ControllableConsumerClientFactory();
        await using var provider = _CreateProvider(consumerClientFactory: factory);
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var runtimeRegistry = provider.GetRequiredService<IRuntimeConsumerRegistry>();
        var consumerRegister = provider.GetRequiredService<IConsumerRegister>();
        var firstProbe = provider.GetRequiredService<RecordingRuntimeProbe>();
        var secondCalled = false;

        await using var firstHandle = await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.replace-rollback"),
            firstProbe.HandleAsync,
            new RuntimeSubscriptionOptions
            {
                Identity = "runtime.replace-rollback",
                HandlerId = "runtime.replace.first",
            },
            AbortToken
        );

        factory.FailNextCreate("runtime.replace-rollback", new InvalidOperationException("replacement refused"));

        // when — Replace fails during topology rebuild
        var act = () =>
            runtimeSubscriber
                .SubscribeAsync<RuntimeMessage>(
                    SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.replace-rollback"),
                    (_, _, _) =>
                    {
                        secondCalled = true;
                        return ValueTask.FromResult(Result.Success);
                    },
                    new RuntimeSubscriptionOptions
                    {
                        Identity = "runtime.replace-rollback",
                        HandlerId = "runtime.replace.second",
                        DuplicateBehavior = RuntimeSubscriptionDuplicateBehavior.Replace,
                    },
                    AbortToken
                )
                .AsTask();

        // then — first handler is restored in the registry and actively consuming on a rebuilt client
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("replacement refused");
        secondCalled.Should().BeFalse();
        runtimeRegistry.GetDescriptors().Should().ContainSingle().Which.HandlerId.Should().Be("runtime.replace.first");
        consumerRegister.IsHealthy().Should().BeTrue();

        var client = factory.LatestClient("runtime.replace-rollback");
        await client.DeliverAsync(
            _CreateTransportMessage("runtime.replace-rollback", new RuntimeMessage("still-first"))
        );
        var consumed = await firstProbe.WaitForMessageAsync(AbortToken);

        consumed.Message.Id.Should().Be("still-first");
    }

    [Fact]
    public async Task should_roll_back_runtime_subscription_when_cancelled_while_waiting_for_restart_gate()
    {
        // given — a degraded subscription holds the restart gate during a partial rebuild while _state stays Running
        var factory = new ControllableConsumerClientFactory();

        await using var provider = _CreateProvider(consumerClientFactory: factory);
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var runtimeRegistry = provider.GetRequiredService<IRuntimeConsumerRegistry>();
        var consumerRegister = provider.GetRequiredService<IConsumerRegister>();

        await using var holder = await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.gate-holder"),
            (_, _, _) => ValueTask.FromResult(Result.Success),
            new RuntimeSubscriptionOptions
            {
                Identity = "runtime.gate-holder",
                HandlerId = "runtime.gate-holder.handler",
            },
            AbortToken
        );
        var holderClient = factory.LatestClient("runtime.gate-holder");
        await holderClient.WaitUntilListeningAsync(AbortToken);

        holderClient.EmitLog(MqLogType.ConsumerCancelled, "hold gate");
        factory.BlockNextShutdown("runtime.gate-holder");

        var restartTask = consumerRegister.ReStartAsync(force: false, AbortToken).AsTask();
        await factory.WaitUntilShutdownEnteredAsync("runtime.gate-holder", AbortToken);

        using var callerCts = new CancellationTokenSource();

        // when — SubscribeAsync registers synchronously then parks on the restart gate, where the caller cancels
        var subscribeTask = runtimeSubscriber
            .SubscribeAsync<RuntimeMessage>(
                SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.cancelled-sub"),
                (_, _, _) => ValueTask.FromResult(Result.Success),
                new RuntimeSubscriptionOptions
                {
                    Identity = "runtime.cancelled-sub",
                    HandlerId = "runtime.cancelled-sub.handler",
                },
                callerCts.Token
            )
            .AsTask();

        subscribeTask.IsCompleted.Should().BeFalse();
        await callerCts.CancelAsync();

        factory.ReleaseShutdown("runtime.gate-holder");
        await restartTask.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then — the cancelled subscription threw and left nothing registered or running
        var act = () => subscribeTask.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        await act.Should().ThrowAsync<OperationCanceledException>();
        runtimeRegistry
            .GetDescriptors()
            .Should()
            .ContainSingle()
            .Which.SubscriptionName.Should()
            .Be("runtime.gate-holder");
        factory.ClientsFor("runtime.cancelled-sub").Should().BeEmpty();
    }

    [Fact]
    public async Task should_reject_competing_message_arriving_while_runtime_subscription_is_detaching()
    {
        // given — a competing runtime subscription whose client stays open while detach waits to retire it
        var factory = new ControllableConsumerClientFactory();
        await using var provider = _CreateProvider(consumerClientFactory: factory);
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var consumerRegister = provider.GetRequiredService<IConsumerRegister>();
        var storage = provider.GetRequiredService<IDataStorage>();

        await using var gateHolder = await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.detach-gate-holder"),
            (_, _, _) => ValueTask.FromResult(Result.Success),
            new RuntimeSubscriptionOptions
            {
                Identity = "runtime.detach-gate-holder",
                HandlerId = "runtime.detach-gate-holder.handler",
            },
            AbortToken
        );
        var handle = await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.detach-race"),
            (_, _, _) => ValueTask.FromResult(Result.Success),
            new RuntimeSubscriptionOptions
            {
                Identity = "runtime.detach-race",
                HandlerId = "runtime.detach-race.handler",
            },
            AbortToken
        );

        var holderClient = factory.LatestClient("runtime.detach-gate-holder");
        var client = factory.LatestClient("runtime.detach-race");
        await holderClient.WaitUntilListeningAsync(AbortToken);
        await client.WaitUntilListeningAsync(AbortToken);

        holderClient.EmitLog(MqLogType.ConsumerCancelled, "hold gate");
        factory.BlockNextShutdown("runtime.detach-gate-holder");
        var restartTask = consumerRegister.ReStartAsync(force: false, AbortToken).AsTask();
        await factory.WaitUntilShutdownEnteredAsync("runtime.detach-gate-holder", AbortToken);

        // when — detach removes the registration while the client is still open, and a message arrives on that client
        var unsubscribeTask = runtimeSubscriber.UnsubscribeAsync(handle.SubscriptionId!, AbortToken).AsTask();
        unsubscribeTask.IsCompleted.Should().BeFalse();

        await client.DeliverAsync(_CreateTransportMessage("runtime.detach-race", new RuntimeMessage("late")));

        factory.ReleaseShutdown("runtime.detach-gate-holder");
        await restartTask.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        (await unsubscribeTask.WaitAsync(TimeSpan.FromSeconds(10), AbortToken)).Should().BeTrue();

        // then — the message went back to the broker with no failed row, no commit, and no dead letter
        client.RejectDelays.Should().ContainSingle().Which.Should().BeGreaterThan(TimeSpan.Zero);
        client.CommitCount.Should().Be(0);
        client.DeadLetterCount.Should().Be(0);

        var received = await storage
            .GetMonitoringApi()
            .GetMessagesAsync(new MessageQuery { MessageType = MessageType.Subscribe, PageSize = 20 }, AbortToken);
        received.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task should_fail_and_dead_letter_message_name_never_attached_to_subscription()
    {
        // given — a competing runtime subscription started only for "runtime.known"
        var factory = new ControllableConsumerClientFactory();
        await using var provider = _CreateProvider(consumerClientFactory: factory);
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var storage = provider.GetRequiredService<IDataStorage>();

        await using var handle = await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.known"),
            (_, _, _) => ValueTask.FromResult(Result.Success),
            new RuntimeSubscriptionOptions { Identity = "runtime.known", HandlerId = "runtime.known.handler" },
            AbortToken
        );

        var client = factory.LatestClient("runtime.known");
        await client.WaitUntilListeningAsync(AbortToken);

        // when — a message whose name this subscription was never started for arrives on the client
        await client.DeliverAsync(_CreateTransportMessage("runtime.never-attached", new RuntimeMessage("stranger")));

        // then — it is dead-lettered and stored as a Failed row, not rejected for redelivery
        client.DeadLetterCount.Should().Be(1);
        client.RejectDelays.Should().BeEmpty();

        var received = await storage
            .GetMonitoringApi()
            .GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Subscribe,
                    StatusName = StatusName.Failed,
                    PageSize = 20,
                },
                AbortToken
            );
        received.Items.Should().ContainSingle().Which.Name.Should().Be("runtime.never-attached");
    }

    [Fact]
    public async Task should_finish_stopping_client_when_unsubscribe_token_cancels_while_waiting_for_restart_gate()
    {
        // given — subscription B is degraded and holds the restart gate while its shutdown blocks; subscription A stays untouched
        var factory = new ControllableConsumerClientFactory();
        await using var provider = _CreateProvider(consumerClientFactory: factory);
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var consumerRegister = provider.GetRequiredService<IConsumerRegister>();

        await using var handleB = await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.degraded-holder"),
            (_, _, _) => ValueTask.FromResult(Result.Success),
            new RuntimeSubscriptionOptions
            {
                Identity = "runtime.degraded-holder",
                HandlerId = "runtime.degraded-holder.handler",
            },
            AbortToken
        );
        var handleA = await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.cancel-detach"),
            (_, _, _) => ValueTask.FromResult(Result.Success),
            new RuntimeSubscriptionOptions
            {
                Identity = "runtime.cancel-detach",
                HandlerId = "runtime.cancel-detach.handler",
            },
            AbortToken
        );

        var clientA = factory.LatestClient("runtime.cancel-detach");
        var clientB = factory.LatestClient("runtime.degraded-holder");
        await clientA.WaitUntilListeningAsync(AbortToken);
        await clientB.WaitUntilListeningAsync(AbortToken);

        // Degrade B so a partial health restart takes the restart gate and retires only B.
        clientB.EmitLog(MqLogType.ConsumerCancelled, "broker cancelled B");
        factory.BlockNextShutdown("runtime.degraded-holder");

        var restartTask = consumerRegister.ReStartAsync(force: false, AbortToken).AsTask();
        await factory.WaitUntilShutdownEnteredAsync("runtime.degraded-holder", AbortToken);

        // when — UnsubscribeAsync unregisters A synchronously then waits on the restart gate; the caller cancels
        using var callerCts = new CancellationTokenSource();
        var unsubscribeTask = runtimeSubscriber.UnsubscribeAsync(handleA.SubscriptionId!, callerCts.Token).AsTask();
        unsubscribeTask.IsCompleted.Should().BeFalse();

        await callerCts.CancelAsync();
        factory.ReleaseShutdown("runtime.degraded-holder");
        await restartTask.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then — the detach finishes stopping A's client instead of leaving it running with no handler
        var detached = await unsubscribeTask.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        detached.Should().BeTrue();
        clientA.ShutdownCalled.Should().BeTrue();
    }

    [Fact]
    public async Task should_complete_every_instance_delivery_matched_before_runtime_subscription_detaches()
    {
        // given — an every-instance runtime subscription paired with a receive middleware that pauses mid-delivery
        var factory = new ControllableConsumerClientFactory();
        var receiveGate = new PausingReceiveMiddlewareGate();
        await using var provider = _CreateProvider(
            consumerClientFactory: factory,
            configureBuilder: builder => builder.AddReceiveMiddleware<PausingReceiveMiddleware>(),
            configureServices: services => services.AddSingleton(receiveGate)
        );
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var consumerRegister = provider.GetRequiredService<IConsumerRegister>();
        var probe = provider.GetRequiredService<RecordingRuntimeProbe>();

        // A second competing subscription holds the restart gate during detach so the every-instance group token stays
        // uncancelled while the registration is already removed from the registry.
        await using var gateHolder = await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.ei-gate-holder"),
            (_, _, _) => ValueTask.FromResult(Result.Success),
            new RuntimeSubscriptionOptions
            {
                Identity = "runtime.ei-gate-holder",
                HandlerId = "runtime.ei-gate-holder.handler",
            },
            AbortToken
        );
        var handle = await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.ei-detach-race"),
            probe.HandleAsync,
            new RuntimeSubscriptionOptions
            {
                Identity = "runtime.ei-detach-race",
                HandlerId = "runtime.ei-detach-race.handler",
                EveryInstance = true,
            },
            AbortToken
        );

        var holderClient = factory.LatestClient("runtime.ei-gate-holder");
        var eiClient = factory.LatestClient("runtime.ei-detach-race");
        await holderClient.WaitUntilListeningAsync(AbortToken);
        await eiClient.WaitUntilListeningAsync(AbortToken);

        // Hold the restart gate on a degraded rebuild of the holder subscription.
        holderClient.EmitLog(MqLogType.ConsumerCancelled, "hold gate");
        factory.BlockNextShutdown("runtime.ei-gate-holder");
        var restartTask = consumerRegister.ReStartAsync(force: false, AbortToken).AsTask();
        await factory.WaitUntilShutdownEnteredAsync("runtime.ei-gate-holder", AbortToken);

        // when — delivery matches the handler, pauses in receive middleware, then UnsubscribeAsync removes the handler
        var deliverTask = eiClient.DeliverAsync(
            _CreateTransportMessage("runtime.ei-detach-race", new RuntimeMessage("matched-before-detach"))
        );
        await receiveGate.WaitUntilEnteredAsync(AbortToken);

        var unsubscribeTask = runtimeSubscriber.UnsubscribeAsync(handle.SubscriptionId!, AbortToken).AsTask();
        unsubscribeTask.IsCompleted.Should().BeFalse();

        // Release the paused delivery while the registration is already gone from RuntimeConsumerRegistry.
        receiveGate.Release();
        await deliverTask.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        factory.ReleaseShutdown("runtime.ei-gate-holder");
        await restartTask.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        await unsubscribeTask.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then — the delivery ran the handler it was matched with instead of failing with "No handler is attached"
        var consumed = await probe.WaitForMessageAsync(AbortToken);
        consumed.Message.Id.Should().Be("matched-before-detach");
        eiClient.CommitCount.Should().Be(1);
    }

    private static async Task _AdvanceUntilCompletedAsync(Task task, TimerSignalingFakeTimeProvider timeProvider)
    {
        for (var advanced = 0; advanced < 10 && !task.IsCompleted; advanced++)
        {
            _ = await Task.WhenAny(task, timeProvider.WaitForTimerAsync(AbortToken));
            if (task.IsCompleted)
            {
                break;
            }

            timeProvider.Advance(TimeSpan.FromSeconds(2));
        }

        await task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
    }

    private async Task<ServiceProvider> _CreateStartedProviderAsync(
        TimeProvider? timeProvider = null,
        bool useAsBackoffClock = false
    )
    {
        var provider = _CreateProvider(timeProvider: timeProvider, useAsBackoffClock: useAsBackoffClock);
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        return provider;
    }

    private ServiceProvider _CreateProvider(
        IProcessingServer? additionalProcessor = null,
        IConsumerClientFactory? consumerClientFactory = null,
        TimeProvider? timeProvider = null,
        bool useAsBackoffClock = false,
        Action<MessagingBuilder>? configureBuilder = null,
        Action<IServiceCollection>? configureServices = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.AddProvider(LoggerProvider);
            builder.SetMinimumLevel(LogLevel.Debug);
        });

        services.AddSingleton<RecordingConsumeMiddlewareProbe>();
        services.AddScoped<ScopedRuntimeDependency>();
        services.AddSingleton<RecordingRuntimeProbe>();
        services.AddSingleton<BlockingRuntimeProbe>();

        var messagingBuilder = services.AddHeadlessMessaging(options =>
        {
            options.UseInMemory();
            options.UseProcessLocalInMemoryStorage();
        });
        messagingBuilder.AddBusConsumeMiddleware<RecordingConsumeMiddleware>();

        configureBuilder?.Invoke(messagingBuilder);
        configureServices?.Invoke(services);

        if (additionalProcessor is not null)
        {
            services.AddSingleton(additionalProcessor);
        }

        if (consumerClientFactory is not null)
        {
            services.AddSingleton(consumerClientFactory);
        }

        if (timeProvider is not null)
        {
            services.AddSingleton(timeProvider);
            if (useAsBackoffClock)
            {
                services.AddKeyedSingleton(MessagingOptions.BackoffClockServiceKey, timeProvider);
            }
        }

        return services.BuildServiceProvider();
    }

    private static TransportMessage _CreateTransportMessage(string messageName, RuntimeMessage payload)
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString("N"),
            [Headers.MessageName] = messageName,
        };
        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        return new TransportMessage(headers, body);
    }

    private sealed record RuntimeMessage(string Id);

    private sealed class ScopedRuntimeDependency
    {
        public Guid Id { get; } = Guid.NewGuid();
    }

    private sealed class RecordingConsumeMiddleware(RecordingConsumeMiddlewareProbe probe)
        : IConsumeMiddleware<ConsumeContext>
    {
        public async ValueTask<Result> InvokeAsync(
            ConsumeContext context,
            ConsumeNext next,
            CancellationToken cancellationToken
        )
        {
            probe.RecordExecuting();

            try
            {
                var outcome = await next(cancellationToken).ConfigureAwait(false);
                probe.RecordExecuted();

                return outcome;
            }
            catch
            {
                probe.RecordException();
                throw;
            }
        }
    }

    private sealed class RecordingConsumeMiddlewareProbe
    {
        private readonly TaskCompletionSource _executed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _executingCount;
        private int _executedCount;
        private int _exceptionCount;

        public int ExecutingCount => Volatile.Read(ref _executingCount);
        public int ExecutedCount => Volatile.Read(ref _executedCount);
        public int ExceptionCount => Volatile.Read(ref _exceptionCount);

        public void RecordExecuting()
        {
            Interlocked.Increment(ref _executingCount);
        }

        public void RecordExecuted()
        {
            Interlocked.Increment(ref _executedCount);
            _executed.TrySetResult();
        }

        public void RecordException()
        {
            Interlocked.Increment(ref _exceptionCount);
        }

        public Task WaitUntilExecutedAsync(CancellationToken cancellationToken)
        {
            return _executed.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
    }

    private sealed class RecordingRuntimeProbe
    {
        private readonly TaskCompletionSource<ConsumeContext<RuntimeMessage>> _messageReceived = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public ConcurrentQueue<Guid> ScopedDependencyIds { get; } = [];

        public ValueTask<Result> HandleAsync(
            ConsumeContext<RuntimeMessage> context,
            IServiceProvider services,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dependency = services.GetRequiredService<ScopedRuntimeDependency>();
            ScopedDependencyIds.Enqueue(dependency.Id);
            _messageReceived.TrySetResult(context);
            return ValueTask.FromResult(Result.Success);
        }

        public async Task<ConsumeContext<RuntimeMessage>> WaitForMessageAsync(CancellationToken cancellationToken)
        {
            return await _messageReceived.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
    }

    private sealed class BlockingRuntimeProbe
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<string> ProcessedMessageIds { get; } = [];

        public async ValueTask<Result> HandleAsync(
            ConsumeContext<RuntimeMessage> context,
            IServiceProvider services,
            CancellationToken cancellationToken
        )
        {
            Argument.IsNotNull(services);
            _started.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            ProcessedMessageIds.Enqueue(context.Message.Id);
            _completed.TrySetResult();

            return Result.Success;
        }

        public async Task WaitUntilStartedAsync(CancellationToken cancellationToken)
        {
            await _started.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }

        public async Task WaitUntilCompletedAsync(CancellationToken cancellationToken)
        {
            await _completed.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }

        public void Release()
        {
            _release.TrySetResult();
        }
    }

    private sealed class BlockingProcessingServer : IProcessingServer
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask StartAsync(CancellationToken stoppingToken)
        {
            _started.TrySetResult();
            return new ValueTask(_release.Task.WaitAsync(stoppingToken));
        }

        public async Task WaitUntilStartedAsync(CancellationToken cancellationToken)
        {
            await _started.Task.WaitAsync(cancellationToken);
        }

        public void Release()
        {
            _release.TrySetResult();
        }

        public ValueTask DisposeAsync()
        {
            _release.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RestartRaceConsumerClientFactory(
        bool blockInitialListenerShutdown = false,
        bool blockReplacementMetadataCreation = false
    ) : IConsumerClientFactory
    {
        private readonly TaskCompletionSource _initialListenerStarted = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        private readonly TaskCompletionSource _initialListenerShutdown = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        private readonly TaskCompletionSource _releaseInitialListenerShutdown = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        private readonly TaskCompletionSource _replacementMetadataCreation = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        private readonly TaskCompletionSource _releaseReplacementMetadataCreation = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        private int _activeListenerCount;
        private int _createCount;
        private int _listenerCreateCount;
        private int _maximumConcurrentListenerCount;

        public int ListenerCreateCount => Volatile.Read(ref _listenerCreateCount);

        public int MaximumConcurrentListenerCount => Volatile.Read(ref _maximumConcurrentListenerCount);

        public async Task<IConsumerClient> CreateAsync(
            ConsumerClientRequest request,
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            var createCount = Interlocked.Increment(ref _createCount);

            if (createCount == 2 && blockReplacementMetadataCreation)
            {
                _replacementMetadataCreation.TrySetResult();
                await _releaseReplacementMetadataCreation.Task.WaitAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
            }

            var listenerOrdinal = Interlocked.Increment(ref _listenerCreateCount);
            return new ListenerConsumerClient(this, listenerOrdinal == 1 && blockInitialListenerShutdown);
        }

        public Task WaitUntilInitialListenerStartedAsync(CancellationToken cancellationToken)
        {
            return _initialListenerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }

        public Task WaitUntilInitialListenerShutdownAsync(CancellationToken cancellationToken)
        {
            return _initialListenerShutdown.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }

        public void ReleaseInitialListenerShutdown()
        {
            _releaseInitialListenerShutdown.TrySetResult();
        }

        public Task WaitUntilReplacementMetadataCreationAsync(CancellationToken cancellationToken)
        {
            return _replacementMetadataCreation.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }

        public void ReleaseReplacementMetadataCreation()
        {
            _releaseReplacementMetadataCreation.TrySetResult();
        }

        private void _ListenerStarted()
        {
            var active = Interlocked.Increment(ref _activeListenerCount);
            _UpdateMaximum(active);
            _initialListenerStarted.TrySetResult();
        }

        private void _ListenerStopped()
        {
            Interlocked.Decrement(ref _activeListenerCount);
        }

        private ValueTask _ShutdownAsync(bool block)
        {
            if (!block)
            {
                return ValueTask.CompletedTask;
            }

            _initialListenerShutdown.TrySetResult();
            return new ValueTask(_releaseInitialListenerShutdown.Task);
        }

        private void _UpdateMaximum(int active)
        {
            var observed = Volatile.Read(ref _maximumConcurrentListenerCount);
            while (active > observed)
            {
                observed = Interlocked.CompareExchange(ref _maximumConcurrentListenerCount, active, observed);
            }
        }

        private sealed class ListenerConsumerClient(RestartRaceConsumerClientFactory owner, bool blockShutdown)
            : ConsumerClientBase
        {
            public override async ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken)
            {
                owner._ListenerStarted();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                finally
                {
                    owner._ListenerStopped();
                }
            }

            public override ValueTask ShutdownAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
            {
                return owner._ShutdownAsync(blockShutdown);
            }
        }

        private abstract class ConsumerClientBase : IConsumerClient
        {
            public BrokerAddress BrokerAddress => new("test", "restart-race");

            public Func<TransportMessage, object?, Task>? OnMessageCallback { get; private set; }

            public Action<LogMessageEventArgs>? OnLogCallback { get; private set; }

            public void AttachCallbacks(
                Func<TransportMessage, object?, Task>? onMessage,
                Action<LogMessageEventArgs>? onLog
            )
            {
                OnMessageCallback = onMessage;
                OnLogCallback = onLog;
            }

            public ValueTask<ICollection<string>> FetchMessageNamesAsync(
                IEnumerable<string> messageNames,
                CancellationToken cancellationToken = default
            )
            {
                cancellationToken.ThrowIfCancellationRequested();
                return ValueTask.FromResult<ICollection<string>>(messageNames.ToArray());
            }

            public ValueTask SubscribeAsync(
                IEnumerable<string> messageNames,
                CancellationToken cancellationToken = default
            )
            {
                cancellationToken.ThrowIfCancellationRequested();
                return ValueTask.CompletedTask;
            }

            public abstract ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken);

            public virtual ValueTask ShutdownAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
            {
                return ValueTask.CompletedTask;
            }

            public ValueTask CommitAsync(object? sender, CancellationToken cancellationToken = default)
            {
                return ValueTask.CompletedTask;
            }

            public ValueTask RejectAsync(object? sender, CancellationToken cancellationToken = default)
            {
                return ValueTask.CompletedTask;
            }

            public ValueTask PauseAsync(CancellationToken cancellationToken = default)
            {
                return ValueTask.CompletedTask;
            }

            public ValueTask ResumeAsync(CancellationToken cancellationToken = default)
            {
                return ValueTask.CompletedTask;
            }

            public ValueTask DisposeAsync()
            {
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class PausingReceiveMiddlewareGate
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask PauseAsync(CancellationToken cancellationToken)
        {
            _entered.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        public Task WaitUntilEnteredAsync(CancellationToken cancellationToken)
        {
            return _entered.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }

        public void Release()
        {
            _release.TrySetResult();
        }
    }

    private sealed class PausingReceiveMiddleware(PausingReceiveMiddlewareGate gate) : IReceiveMiddleware
    {
        public async ValueTask InvokeAsync(
            ReceiveContext context,
            ReceiveNext next,
            CancellationToken cancellationToken
        )
        {
            await gate.PauseAsync(context.CancellationToken).ConfigureAwait(false);
            await next(cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class ControllableConsumerClientFactory : IConsumerClientFactory
    {
        private readonly ConcurrentDictionary<string, ConcurrentQueue<Exception>> _nextFailures = new(
            StringComparer.Ordinal
        );

        private readonly ConcurrentDictionary<string, ConcurrentQueue<ControllableConsumerClient>> _clients = new(
            StringComparer.Ordinal
        );

        private readonly ConcurrentDictionary<string, ShutdownGate> _shutdownGates = new(StringComparer.Ordinal);

        public void FailNextCreate(string subscriptionName, Exception exception)
        {
            _nextFailures.GetOrAdd(subscriptionName, static _ => new()).Enqueue(exception);
        }

        public void BlockNextShutdown(string subscriptionName)
        {
            _shutdownGates[subscriptionName] = new ShutdownGate();
        }

        public Task WaitUntilShutdownEnteredAsync(string subscriptionName, CancellationToken cancellationToken)
        {
            return _shutdownGates[subscriptionName].Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }

        public void ReleaseShutdown(string subscriptionName)
        {
            if (_shutdownGates.TryRemove(subscriptionName, out var gate))
            {
                gate.Release.TrySetResult();
            }
        }

        public ControllableConsumerClient LatestClient(string subscriptionName)
        {
            return _clients[subscriptionName].Last();
        }

        public ControllableConsumerClient[] ClientsFor(string subscriptionName)
        {
            return _clients.TryGetValue(subscriptionName, out var queue) ? [.. queue] : [];
        }

        public Task<IConsumerClient> CreateAsync(
            ConsumerClientRequest request,
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (
                _nextFailures.TryGetValue(request.SubscriptionName, out var failures)
                && failures.TryDequeue(out var failure)
            )
            {
                return Task.FromException<IConsumerClient>(failure);
            }

            var client = new ControllableConsumerClient(this, request.SubscriptionName);
            _clients.GetOrAdd(request.SubscriptionName, static _ => new()).Enqueue(client);
            return Task.FromResult<IConsumerClient>(client);
        }

        internal ValueTask OnShutdownAsync(string subscriptionName)
        {
            if (_shutdownGates.TryGetValue(subscriptionName, out var gate))
            {
                gate.Entered.TrySetResult();
                return new ValueTask(gate.Release.Task);
            }

            return ValueTask.CompletedTask;
        }

        private sealed class ShutdownGate
        {
            public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private sealed class ControllableConsumerClient(ControllableConsumerClientFactory owner, string subscriptionName)
        : IConsumerClient
    {
        private readonly TaskCompletionSource _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _commitCount;
        private int _deadLetterCount;
        private int _shutdownCalled;

        public BrokerAddress BrokerAddress => new("test", "controllable");

        public Func<TransportMessage, object?, Task>? OnMessageCallback { get; private set; }

        public Action<LogMessageEventArgs>? OnLogCallback { get; private set; }

        public ConcurrentQueue<TimeSpan> RejectDelays { get; } = [];

        public int CommitCount => Volatile.Read(ref _commitCount);

        public int DeadLetterCount => Volatile.Read(ref _deadLetterCount);

        public bool ShutdownCalled => Volatile.Read(ref _shutdownCalled) == 1;

        public void AttachCallbacks(
            Func<TransportMessage, object?, Task>? onMessage,
            Action<LogMessageEventArgs>? onLog
        )
        {
            OnMessageCallback = onMessage;
            OnLogCallback = onLog;
        }

        public Task WaitUntilListeningAsync(CancellationToken cancellationToken)
        {
            return _listening.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }

        public Task DeliverAsync(TransportMessage message, object? sender = null)
        {
            return OnMessageCallback!(message, sender);
        }

        public void EmitLog(MqLogType logType, string reason)
        {
            OnLogCallback?.Invoke(new LogMessageEventArgs { LogType = logType, Reason = reason });
        }

        public ValueTask<ICollection<string>> FetchMessageNamesAsync(
            IEnumerable<string> messageNames,
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<ICollection<string>>(messageNames.ToArray());
        }

        public ValueTask SubscribeAsync(IEnumerable<string> messageNames, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public async ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            _listening.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        public ValueTask ShutdownAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Interlocked.Exchange(ref _shutdownCalled, 1);
            return owner.OnShutdownAsync(subscriptionName);
        }

        public ValueTask CommitAsync(object? sender, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _commitCount);
            return ValueTask.CompletedTask;
        }

        public ValueTask RejectAsync(object? sender, CancellationToken cancellationToken = default)
        {
            RejectDelays.Enqueue(TimeSpan.Zero);
            return ValueTask.CompletedTask;
        }

        public ValueTask RejectAsync(object? sender, TimeSpan redeliveryDelay, CancellationToken cancellationToken)
        {
            RejectDelays.Enqueue(redeliveryDelay);
            return ValueTask.CompletedTask;
        }

        public ValueTask DeadLetterAsync(
            object? sender,
            string reason,
            string? description,
            CancellationToken cancellationToken = default
        )
        {
            Interlocked.Increment(ref _deadLetterCount);
            return ValueTask.CompletedTask;
        }

        public ValueTask PauseAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask ResumeAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }
}
