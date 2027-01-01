// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Transport;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Tests.Guarantees;
using Tests.Simulation;

namespace Tests;

/// <summary>
/// The consumer register's transport check, on the real pipeline against the simulated broker: a client whose channel
/// shut down is restarted at the next check, whatever the other clients of its subscription report meanwhile, and only
/// the subscriptions holding such a client are rebuilt.
/// </summary>
public sealed class ClientRestartTests : TestBase
{
    // The transport check runs every 30 seconds; a little more than one interval covers the next check.
    private static readonly TimeSpan _PastTransportCheck = TimeSpan.FromSeconds(31);
    private static readonly TimeSpan _OpenDuration = TimeSpan.FromMinutes(2);

    private const string _AuditMessage = "tests.restart.audit";

    [Fact]
    [Guarantee("MSG-CONN-03")]
    public async Task should_restart_a_client_whose_channel_shut_down_when_another_client_of_its_subscription_registers()
    {
        MessagingGuarantees.RequireSupport("MSG-CONN-03");

        // given: two clients on one subscription
        var probe = new PipelineProbe();
        await using var host = await PipelineHosts.StartAsync(probe, AbortToken, static setup =>
            setup.Options.ConsumerThreadCount = 2
        );
        var subscription = host
            .Broker.SubscriptionsFor(MessageLane.Queue, PipelineOrder.Name)
            .Should()
            .ContainSingle()
            .Subject;
        var clients = host.Broker.ClientsOf(subscription);
        clients.Should().HaveCount(2);

        // when: one client's channel shuts down, then the other reports its consumer registered
        clients[0].CloseChannel();
        clients[1].ReportRegistered();
        await host.RunForAsync(_PastTransportCheck, AbortToken);

        // then: the subscription is back to two open clients, so the dead one was restarted
        await host.WaitUntilAsync(() => !host.Broker.ClientsOf(subscription).Intersect(clients).Any(), AbortToken);
        await _WhenRestartFinishedAsync(host);
        host.Broker.ClientsOf(subscription).Should().HaveCount(2);
        await host.EnqueueAsync("order-1", AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync("order-1", 1), AbortToken);
    }

    [Fact]
    public async Task should_rebuild_only_the_subscription_whose_client_was_cancelled_at_the_next_transport_check()
    {
        // given
        var probe = new PipelineProbe();
        await using var host = await LedgerHosts.StartAsync(probe, AbortToken);
        var cancelled = _OnlyClient(host, host.OrderSubscription());
        var healthy = _OnlyClient(host, host.RefundSubscription());

        // when
        cancelled.Report(MqLogType.ConsumerCancelled);
        await host.RunForAsync(_PastTransportCheck, AbortToken);

        // then: the cancelled subscription has a new client that delivers, and the other kept its client
        await host.WaitUntilAsync(
            () => !host.Broker.ClientsOf(host.OrderSubscription()).Contains(cancelled),
            AbortToken
        );
        await _WhenRestartFinishedAsync(host);
        _OnlyClient(host, host.OrderSubscription()).Should().NotBeSameAs(cancelled);
        _OnlyClient(host, host.RefundSubscription()).Should().BeSameAs(healthy);
        host.Register().IsHealthy().Should().BeTrue();

        await host.EnqueueAsync("order-1", AbortToken);
        await host.EnqueueRefundAsync("refund-1", AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync("order-1", 1), AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync("refund-1", 1), AbortToken);
    }

    [Fact]
    public async Task should_stop_the_replacement_when_final_shutdown_starts_while_a_subscription_restart_creates_it()
    {
        // given: the restart of a degraded subscription is creating its replacement client
        await using var host = await LedgerHosts.StartAsync(new PipelineProbe(), AbortToken);
        var order = host.OrderSubscription();
        var refund = host.RefundSubscription();
        _OnlyClient(host, order).CloseChannel();
        var hold = host.ClientFactory().Hold(order, skip: 0);
        var restart = host.Register().ReStartAsync(cancellationToken: AbortToken).AsTask();
        await host.WithinBoundAsync(hold.Entered, AbortToken);

        // when
        var stop = host.StopAsync(AbortToken);
        await host.WithinBoundAsync(restart, AbortToken);
        await host.WithinBoundAsync(stop, AbortToken);

        // then: shutdown canceled the replacement, and no client of either subscription is left open
        hold.WasCanceled.Should().BeTrue();
        host.Broker.ClientsOf(order).Should().BeEmpty();
        host.Broker.ClientsOf(refund).Should().BeEmpty();
    }

    [Fact]
    public async Task should_stay_unhealthy_until_the_replacement_of_a_degraded_subscription_has_started()
    {
        // given: the restart of a degraded subscription retired its client and is creating the replacement
        await using var host = await LedgerHosts.StartAsync(new PipelineProbe(), AbortToken);
        var order = host.OrderSubscription();
        _OnlyClient(host, order).CloseChannel();
        var hold = host.ClientFactory().Hold(order, skip: 0);
        var restart = host.Register().ReStartAsync(cancellationToken: AbortToken).AsTask();
        await host.WithinBoundAsync(hold.Entered, AbortToken);

        // then: with no handle left to carry the failure, the register still reads unhealthy
        host.Register().IsHealthy().Should().BeFalse();

        // and when: the replacement starts, the register is healthy again
        hold.Release();
        await host.WithinBoundAsync(restart, AbortToken);
        host.Register().IsHealthy().Should().BeTrue();
    }

    [Fact]
    public async Task should_turn_healthy_again_after_a_restart_canceled_while_waiting_behind_another()
    {
        // given: one restart holds the gate while it creates a degraded subscription's replacement
        await using var host = await LedgerHosts.StartAsync(new PipelineProbe(), AbortToken);
        var order = host.OrderSubscription();
        _OnlyClient(host, order).CloseChannel();
        var hold = host.ClientFactory().Hold(order, skip: 0);
        var restart = host.Register().ReStartAsync(cancellationToken: AbortToken).AsTask();
        await host.WithinBoundAsync(hold.Entered, AbortToken);

        // when: a second restart gives up while it waits for the gate
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        var waiting = async () => await host.Register().ReStartAsync(cancellationToken: canceled.Token);
        await waiting.Should().ThrowAsync<OperationCanceledException>();

        // then: the canceled restart leaves no mark, so the register is healthy once the first one finishes
        hold.Release();
        await host.WithinBoundAsync(restart, AbortToken);
        host.Register().IsHealthy().Should().BeTrue();
    }

    [Fact]
    public async Task should_apply_a_topology_change_requested_during_a_subscription_restart_once_it_finishes()
    {
        // given: the restart of a degraded subscription is creating its replacement client
        var probe = new PipelineProbe();
        await using var host = await LedgerHosts.StartAsync(probe, AbortToken);
        var order = host.OrderSubscription();
        _OnlyClient(host, order).CloseChannel();
        var hold = host.ClientFactory().Hold(order, skip: 0);
        var restart = host.Register().ReStartAsync(cancellationToken: AbortToken).AsTask();
        await host.WithinBoundAsync(hold.Entered, AbortToken);

        // when: a runtime subscription attaches meanwhile, then the restart finishes
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscribe = _SubscribeAuditAsync(host, received);
        hold.Release();
        await host.WithinBoundAsync(restart, AbortToken);
        await using var attached = await subscribe.WaitAsync(PipelineHosts.Bound, AbortToken);

        // then: both the rebuilt subscription and the attached one consume
        await _PublishAuditAsync(host, "audit-1");
        (await received.Task.WaitAsync(PipelineHosts.Bound, AbortToken)).Should().Be("audit-1");
        await host.EnqueueAsync("order-1", AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync("order-1", 1), AbortToken);
    }

    [Fact]
    public async Task should_start_the_replacement_paused_and_keep_a_subscription_sharing_its_open_circuit_paused()
    {
        // given: the ledger's circuit is open, holding the clients of both of its subscriptions
        var probe = new PipelineProbe { Behavior = _FailFirstOrder };
        await using var host = await LedgerHosts.StartAsync(probe, AbortToken, _OpenOnFirstFailure);
        var order = host.OrderSubscription();
        var refund = host.RefundSubscription();
        await host.EnqueueAsync("order-1", AbortToken);
        await host.WaitUntilAsync(
            () =>
                host.Broker.ClientsOf(order).All(static c => c.IsPaused)
                && host.Broker.ClientsOf(refund).All(static c => c.IsPaused),
            AbortToken
        );
        host.LedgerCircuit().State.Should().Be(CircuitBreakerState.Open);
        var shutDown = _OnlyClient(host, order);
        var survivor = _OnlyClient(host, refund);

        // when
        shutDown.CloseChannel();
        await host.Register().ReStartAsync(cancellationToken: AbortToken);

        // then: the replacement is held by the open circuit, and the subscription that kept its client stays held
        var replacement = _OnlyClient(host, order);
        replacement.Should().NotBeSameAs(shutDown);
        replacement.IsPaused.Should().BeTrue();
        _OnlyClient(host, refund).Should().BeSameAs(survivor);
        survivor.IsPaused.Should().BeTrue();

        // and: once the circuit half-opens both take deliveries again
        await host.RunForAsync(_OpenDuration + PipelineHosts.PollInterval, AbortToken);
        await host.EnqueueRefundAsync("refund-1", AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync("refund-1", 1), AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync("order-1", 1), AbortToken);
    }

    [Fact]
    public async Task should_pause_a_subscription_sharing_the_circuit_when_the_replacement_fails_to_start()
    {
        // given: the ledger's circuit opened and half-opened, so both of its subscriptions take deliveries again
        var probe = new PipelineProbe { Behavior = _FailFirstOrder };
        await using var host = await LedgerHosts.StartAsync(probe, AbortToken, static setup =>
        {
            _OpenOnFirstFailure(setup);

            // An immediate retry would still be on its way when the pauses below are seen. Moving the clock past that
            // attempt's lease hands the order to retry pickup, which runs it as the half-open circuit's trial, and its
            // success closes the circuit before this test sees it half-open. So the order's only retry comes later.
            setup.DefaultFailurePolicy(static policy => policy.Delayed(1, _OpenDuration * 5, _OpenDuration * 5));
        });
        var order = host.OrderSubscription();
        var refund = host.RefundSubscription();
        await host.EnqueueAsync("order-1", AbortToken);

        // The trip turns the circuit Open before it arms the open timer, and pauses both subscriptions only after, so
        // waiting for the pauses keeps the clock still until the timer exists; a clock moved in between would leave the
        // timer due after this test stops moving it, and the circuit would never half-open.
        await host.WaitUntilAsync(
            () =>
                host.Broker.ClientsOf(order).All(static c => c.IsPaused)
                && host.Broker.ClientsOf(refund).All(static c => c.IsPaused),
            AbortToken
        );
        host.LedgerCircuit().State.Should().Be(CircuitBreakerState.Open);
        await host.RunForAsync(_OpenDuration + PipelineHosts.PollInterval, AbortToken);
        var survivor = _OnlyClient(host, refund);
        await host.WaitUntilAsync(
            () => host.LedgerCircuit().State == CircuitBreakerState.HalfOpen && !survivor.IsPaused,
            AbortToken
        );

        // and: the order subscription lost its channel, and its replacement client will fail when subscribing,
        // which is after starting it aborted the circuit's half-open probe
        _OnlyClient(host, order).CloseChannel();
        var failNextSubscribe = 1;
        host.ClientFactory()
            .WrapClients(inner => new FailOnSubscribeClient(inner, () =>
                Interlocked.Exchange(ref failNextSubscribe, 0) == 1
                    ? new InvalidOperationException("The client subscribe failed.")
                    : null
            ));

        // when
        var failed = async () => await host.Register().ReStartAsync(cancellationToken: AbortToken);
        await failed.Should().ThrowAsync<InvalidOperationException>();

        // then: the circuit is open again, and the subscription that kept its client is held by it
        host.LedgerCircuit().State.Should().Be(CircuitBreakerState.Open);
        _OnlyClient(host, refund).Should().BeSameAs(survivor);
        survivor.IsPaused.Should().BeTrue();
    }

    [Fact]
    public async Task should_retire_and_not_recreate_a_degraded_subscription_whose_group_was_removed()
    {
        // given: a runtime subscription whose client lost its channel
        await using var host = await LedgerHosts.StartAsync(new PipelineProbe(), AbortToken);
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var attached = await _SubscribeAuditAsync(host, received);
        var audit = host.Broker.SubscriptionsFor(MessageLane.Bus, _AuditMessage).Should().ContainSingle().Subject;
        var auditClient = _OnlyClient(host, audit);
        var order = _OnlyClient(host, host.OrderSubscription());
        auditClient.Report(MqLogType.ConsumerShutdown);

        // and: it was removed from the runtime registry, the way the runtime subscriber does before it reports the
        // change, so the restart sees a desired set without it
        host.GetRequiredService<IRuntimeConsumerRegistry>().Unregister(attached.SubscriptionId!).Should().BeTrue();
        host.GetRequiredService<MethodMatcherCache>().Invalidate();
        var created = host.ClientFactory().CreatedFor(audit);

        // when
        await host.Register().ReStartAsync(cancellationToken: AbortToken);

        // then
        host.Broker.ClientsOf(audit).Should().BeEmpty();
        host.ClientFactory().CreatedFor(audit).Should().Be(created);
        _OnlyClient(host, host.OrderSubscription()).Should().BeSameAs(order);
        host.Register().IsHealthy().Should().BeTrue();
    }

    [Fact]
    public async Task should_rebuild_every_subscription_after_the_broker_refused_a_subscription_restart()
    {
        // given: the restart of a degraded subscription found the broker down, so it has no client
        await using var host = await LedgerHosts.StartAsync(new PipelineProbe(), AbortToken);
        var order = host.OrderSubscription();
        var refund = host.RefundSubscription();
        var survivor = _OnlyClient(host, refund);
        _OnlyClient(host, order).CloseChannel();
        host.Broker.Disconnect();
        await host.Register().ReStartAsync(cancellationToken: AbortToken);
        host.Broker.ClientsOf(order).Should().BeEmpty();
        _OnlyClient(host, refund).Should().BeSameAs(survivor);
        host.Register().IsHealthy().Should().BeFalse();

        // when
        host.Broker.Restore();
        await host.Register().ReStartAsync(cancellationToken: AbortToken);

        // then: the failure belonged to no subscription, so every subscription was rebuilt
        host.Broker.ClientsOf(order).Should().ContainSingle();
        _OnlyClient(host, refund).Should().NotBeSameAs(survivor);
        host.Register().IsHealthy().Should().BeTrue();
    }

    [Fact]
    public async Task should_rebuild_every_subscription_on_a_forced_restart_when_only_one_is_degraded()
    {
        // given
        await using var host = await LedgerHosts.StartAsync(new PipelineProbe(), AbortToken);
        var order = _OnlyClient(host, host.OrderSubscription());
        var refund = _OnlyClient(host, host.RefundSubscription());
        order.CloseChannel();

        // when
        await host.Register().ReStartAsync(force: true, AbortToken);

        // then
        _OnlyClient(host, host.OrderSubscription()).Should().NotBeSameAs(order);
        _OnlyClient(host, host.RefundSubscription()).Should().NotBeSameAs(refund);
        host.Register().IsHealthy().Should().BeTrue();
    }

    [Fact]
    public async Task should_retry_only_the_subscription_whose_replacement_failed_to_start()
    {
        // given: the replacement of a degraded subscription failed to start
        await using var host = await LedgerHosts.StartAsync(new PipelineProbe(), AbortToken);
        var order = host.OrderSubscription();
        var survivor = _OnlyClient(host, host.RefundSubscription());
        _OnlyClient(host, order).CloseChannel();
        host.ClientFactory().Fail(order, skip: 0, new InvalidOperationException("The client factory failed."));

        var failed = async () => await host.Register().ReStartAsync(cancellationToken: AbortToken);
        await failed.Should().ThrowAsync<InvalidOperationException>();
        host.Broker.ClientsOf(order).Should().BeEmpty();
        host.Register().IsHealthy().Should().BeFalse();

        // when
        await host.Register().ReStartAsync(cancellationToken: AbortToken);

        // then: the failed subscription has a client again, and the other kept its own
        host.Broker.ClientsOf(order).Should().ContainSingle();
        _OnlyClient(host, host.RefundSubscription()).Should().BeSameAs(survivor);
        host.Register().IsHealthy().Should().BeTrue();
    }

    [Fact]
    public async Task should_rebuild_every_subscription_after_a_full_restart_failed_to_subscribe_a_client()
    {
        // given: a forced rebuild whose replacement client failed to subscribe
        var probe = new PipelineProbe();
        await using var host = await LedgerHosts.StartAsync(probe, AbortToken);
        var order = host.OrderSubscription();
        var failNextSubscribe = 1;
        host.ClientFactory()
            .WrapClients(inner => new FailOnSubscribeClient(inner, () =>
                Interlocked.Exchange(ref failNextSubscribe, 0) == 1
                    ? new InvalidOperationException("Subscribe failed unexpectedly.")
                    : null
            ));

        var failed = async () => await host.Register().ReStartAsync(force: true, AbortToken);
        await failed.Should().ThrowAsync<InvalidOperationException>();
        host.Register().IsHealthy().Should().BeFalse();

        // when
        await host.Register().ReStartAsync(cancellationToken: AbortToken);

        // then
        host.Broker.ClientsOf(order).Should().ContainSingle();
        host.Broker.ClientsOf(host.RefundSubscription()).Should().ContainSingle();
        host.Register().IsHealthy().Should().BeTrue();
        await host.EnqueueAsync("order-1", AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync("order-1", 1), AbortToken);
    }

    [Fact]
    public async Task should_defer_restart_requested_while_start_is_in_progress_until_start_completes()
    {
        // given: a register mid-startup with its first client creation held
        var broker = new SimulatedBroker(new SimulationClock());
        var factory = new ControlledClientFactory(broker);
        var hold = factory.Hold(PipelineOrder.Name, skip: 0);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(broker.Clock);
        services.AddKeyedSingleton<TimeProvider>(MessagingOptions.BackoffClockServiceKey, broker.Clock);
        services.AddSingleton(new PipelineProbe());
        services.AddHeadlessMessaging(setup =>
        {
            setup.AddConsumer<LedgerConsumer>();
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });
        services.AddSingleton<IConsumerClientFactory>(factory);
        services.ConfigureMessaging(static m =>
        {
            m.Message(PipelineOrder.Topic, MessageLanes.Queue);
            m.Message(PipelineRefund.Topic, MessageLanes.Both);
        });

        await using var provider = services.BuildServiceProvider();
        var register = provider.GetRequiredService<IConsumerRegister>();
        using var hostCts = new CancellationTokenSource();

        var startTask = register.StartAsync(hostCts.Token).AsTask();
        await hold.Entered.WaitAsync(AbortToken);

        // when: a forced restart arrives while StartAsync is still in Starting
        await register.ReStartAsync(force: true, AbortToken);

        // then: the in-progress StartAsync was not cancelled or overlapped by a concurrent restart
        hold.WasCanceled.Should().BeFalse();
        factory.CreatedFor(PipelineOrder.Name).Should().Be(1);

        // when: initial startup is released
        hold.Release();
        await startTask.WaitAsync(AbortToken);

        // then: StartAsync completed cleanly and drained the deferred forced restart in sequence
        register.IsHealthy().Should().BeTrue();
        factory.CreatedFor(PipelineOrder.Name).Should().Be(2);
        broker.ClientsOf(PipelineOrder.Name).Should().ContainSingle();
    }

    [Fact]
    public async Task should_defer_restart_requested_from_subscription_established_hook_without_cancelling_start()
    {
        // given: an every-instance consumer whose establishment hook asks for a forced restart once
        var broker = new SimulatedBroker(new SimulationClock());
        var hookState = new RestartingHookState();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(broker.Clock);
        services.AddKeyedSingleton<TimeProvider>(MessagingOptions.BackoffClockServiceKey, broker.Clock);
        services.AddSingleton(hookState);
        services.AddHeadlessMessaging(setup =>
        {
            setup.AddConsumer<RestartingEstablishedConsumer>();
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });
        services.AddSingleton<IConsumerClientFactory>(new ControlledClientFactory(broker));
        services.ConfigureMessaging(static m => m.Message(PipelineRefund.Topic, MessageLanes.Both));

        await using var provider = services.BuildServiceProvider();
        var register = provider.GetRequiredService<IConsumerRegister>();
        using var hostCts = new CancellationTokenSource();

        // when
        await register.StartAsync(hostCts.Token).AsTask().WaitAsync(AbortToken);
        await hookState.SecondEstablishment.Task.WaitAsync(AbortToken);

        // then: the hook was not cancelled during startup, and the deferred restart ran after StartAsync
        hookState.FirstHookTokenWasCanceled.Should().BeFalse();
        hookState.EstablishmentCount.Should().Be(2);
        register.IsHealthy().Should().BeTrue();
    }

    private sealed class RestartingHookState
    {
        private int _restartOnce = 1;
        private int _count;

        public bool FirstHookTokenWasCanceled { get; set; }
        public int EstablishmentCount => Volatile.Read(ref _count);
        public TaskCompletionSource SecondEstablishment { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool TryClaimFirstRestart() => Interlocked.Exchange(ref _restartOnce, 0) == 1;

        public int RecordEstablishment()
        {
            var count = Interlocked.Increment(ref _count);
            if (count >= 2)
            {
                SecondEstablishment.TrySetResult();
            }

            return count;
        }
    }

    [BusConsumer(Identity, EveryInstance = true)]
    private sealed class RestartingEstablishedConsumer(IConsumerRegister register, RestartingHookState state)
        : IConsume<PipelineRefund>,
            IOnSubscriptionEstablished
    {
        public const string Identity = "tests.restart.hook";

        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<PipelineRefund> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);

        public async ValueTask OnSubscriptionEstablishedAsync(
            SubscriptionEstablishedContext context,
            CancellationToken cancellationToken
        )
        {
            state.RecordEstablishment();
            if (state.TryClaimFirstRestart())
            {
                await register.ReStartAsync(force: true, cancellationToken).ConfigureAwait(false);
                state.FirstHookTokenWasCanceled = cancellationToken.IsCancellationRequested;
            }
        }
    }

    // A restart holds the restart gate from retiring the old clients until its replacements receive, and a topology
    // refresh waits for that gate, so once the old clients have closed the refresh returns only after the restart
    // finished. A client joins its group without a broker event, so no broker wait can tell when it is listed.
    private Task _WhenRestartFinishedAsync(SimulationHost host) =>
        host.WithinBoundAsync(host.Register().OnTopologyChangedAsync(AbortToken).AsTask(), AbortToken);

    private static SimulatedConsumerClient _OnlyClient(SimulationHost host, string subscription) =>
        host.Broker.ClientsOf(subscription).Should().ContainSingle().Subject;

    private Task<RuntimeSubscriptionHandle> _SubscribeAuditAsync(
        SimulationHost host,
        TaskCompletionSource<string> received
    )
    {
        return host.GetRequiredService<IRuntimeSubscriber>()
            .SubscribeAsync<PipelineRefund>(
                SignalTopic.FromRuntimeName<PipelineRefund>(_AuditMessage),
                (context, _, _) =>
                {
                    received.TrySetResult(context.Message.Id);
                    return ValueTask.FromResult(Result.Success);
                },
                new RuntimeSubscriptionOptions { Identity = _AuditMessage, HandlerId = _AuditMessage },
                AbortToken
            )
            .AsTask();
    }

    private async Task _PublishAuditAsync(SimulationHost host, string id)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<IBus>()
            .PublishAsync(
                SignalTopic.FromRuntimeName<PipelineRefund>(_AuditMessage),
                new PipelineRefund(id),
                AbortToken
            );
    }

    private static void _OpenOnFirstFailure(MessagingSetupBuilder setup)
    {
        setup.Options.CircuitBreaker.FailureThreshold = 1;
        setup.Options.CircuitBreaker.OpenDuration = _OpenDuration;
        setup.Options.CircuitBreaker.MaxOpenDuration = _OpenDuration;
    }

    private static ValueTask _FailFirstOrder(string id, int attempt, CancellationToken cancellationToken) =>
        string.Equals(id, "order-1", StringComparison.Ordinal) && attempt == 1
            ? throw new TimeoutException("The dependency timed out.")
            : ValueTask.CompletedTask;

    private sealed class FailOnSubscribeClient(IConsumerClient inner, Func<Exception?> nextFailure) : IConsumerClient
    {
        public BrokerAddress BrokerAddress => inner.BrokerAddress;
        public Func<TransportMessage, object?, Task>? OnMessageCallback => inner.OnMessageCallback;
        public Action<LogMessageEventArgs>? OnLogCallback => inner.OnLogCallback;

        public void AttachCallbacks(
            Func<TransportMessage, object?, Task>? onMessage,
            Action<LogMessageEventArgs>? onLog
        ) => inner.AttachCallbacks(onMessage, onLog);

        public void AttachReestablishedCallback(Func<CancellationToken, Task>? onReestablished) =>
            inner.AttachReestablishedCallback(onReestablished);

        public ValueTask<ICollection<string>> FetchMessageNamesAsync(
            IEnumerable<string> messageNames,
            CancellationToken cancellationToken = default
        ) => inner.FetchMessageNamesAsync(messageNames, cancellationToken);

        public ValueTask SubscribeAsync(IEnumerable<string> messageNames, CancellationToken cancellationToken = default)
        {
            if (nextFailure() is { } failure)
            {
                throw failure;
            }

            return inner.SubscribeAsync(messageNames, cancellationToken);
        }

        public ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
            inner.ListeningAsync(timeout, cancellationToken);

        public ValueTask WaitUntilReadyAsync(CancellationToken cancellationToken = default) =>
            inner.WaitUntilReadyAsync(cancellationToken);

        public ValueTask CommitAsync(object? sender, CancellationToken cancellationToken = default) =>
            inner.CommitAsync(sender, cancellationToken);

        public ValueTask RejectAsync(object? sender, CancellationToken cancellationToken = default) =>
            inner.RejectAsync(sender, cancellationToken);

        public ValueTask PauseAsync(CancellationToken cancellationToken = default) =>
            inner.PauseAsync(cancellationToken);

        public ValueTask ResumeAsync(CancellationToken cancellationToken = default) =>
            inner.ResumeAsync(cancellationToken);

        public ValueTask ShutdownAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
            inner.ShutdownAsync(timeout, cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
