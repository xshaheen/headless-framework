using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Reflection;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Transport;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class ConsumerRegisterTests : TestBase
{
    [Fact]
    public async Task restart_keeps_consumer_shutdown_linked_to_the_host_token()
    {
        await using var provider = _CreateProvider();
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        using var hostCts = new CancellationTokenSource();

        await register.StartAsync(hostCts.Token);
        await register.ReStartAsync(force: true, AbortToken);

        await hostCts.CancelAsync();

        var field = typeof(ConsumerRegister).GetField(
            "_stoppingCts",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
        );
        var linkedCts = (CancellationTokenSource)field!.GetValue(register)!;

        linkedCts.IsCancellationRequested.Should().BeTrue();

        await register.DisposeAsync();
    }

    [Fact]
    public async Task resume_group_async_propagates_resume_failures_after_logging_them()
    {
        await using var provider = _CreateProvider();
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        var client = Substitute.For<IConsumerClient>();
        var expected = new InvalidOperationException("resume failed");

        client.ResumeAsync(Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromException(expected));

        var handleType = typeof(ConsumerRegister).GetNestedType("SubscriptionHandle", BindingFlags.NonPublic)!;
        var handle = Activator.CreateInstance(handleType, nonPublic: true)!;
        using var cts = new CancellationTokenSource();
        handleType.GetProperty("Logger")!.SetValue(handle, NullLogger<ConsumerRegister>.Instance);
        handleType.GetProperty("Cts")!.SetValue(handle, cts);
        handleType.GetProperty("SubscriptionName")!.SetValue(handle, "payments");
        handleType.GetProperty("ConsumerTasks")!.SetValue(handle, new ConcurrentBag<Task>());

        var addClient = handleType.GetMethod("AddClientAsync")!;
        await (ValueTask)addClient.Invoke(handle, [client])!;

        var resumeGroup = typeof(ConsumerRegister).GetMethod(
            "_ApplySubscriptionIntentAsync",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;

        var act = async () => await (ValueTask)resumeGroup.Invoke(register, [handle, false, 1L])!;

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("resume failed");
    }

    [Fact]
    public async Task should_not_resume_group_when_register_is_quiesced()
    {
        await using var provider = _CreateProvider();
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        var client = Substitute.For<IConsumerClient>();
        client.ResumeAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);

        var handleType = typeof(ConsumerRegister).GetNestedType("SubscriptionHandle", BindingFlags.NonPublic)!;
        var handle = Activator.CreateInstance(handleType, nonPublic: true)!;
        using var cts = new CancellationTokenSource();
        handleType.GetProperty("Logger")!.SetValue(handle, NullLogger<ConsumerRegister>.Instance);
        handleType.GetProperty("Cts")!.SetValue(handle, cts);
        handleType.GetProperty("SubscriptionName")!.SetValue(handle, "payments");
        handleType.GetProperty("ConsumerTasks")!.SetValue(handle, new ConcurrentBag<Task>());

        var addClient = handleType.GetMethod("AddClientAsync")!;
        await (ValueTask)addClient.Invoke(handle, [client])!;

        handleType.GetProperty("IsPaused")!.SetValue(handle, true);

        // Real shutdown sequence: Quiesce() sets _state to Disposing synchronously before returning.
        ((IProcessingServerShutdown)register).Quiesce();

        var resumeGroup = typeof(ConsumerRegister).GetMethod(
            "_ApplySubscriptionIntentAsync",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;

        await (ValueTask)resumeGroup.Invoke(register, [handle, false, 1L])!;

        ((bool)handleType.GetProperty("IsPaused")!.GetValue(handle)!)
            .Should()
            .BeTrue("a quiesced register must not reopen transport for a group it is already draining");
        await client.DidNotReceive().ResumeAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task add_client_async_disposes_and_forgets_new_client_when_initial_pause_fails()
    {
        var expected = new InvalidOperationException("pause failed");
        var client = Substitute.For<IConsumerClient>();

        client.PauseAsync(Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromException(expected));
        client.DisposeAsync().Returns(ValueTask.CompletedTask);

        var handleType = typeof(ConsumerRegister).GetNestedType("SubscriptionHandle", BindingFlags.NonPublic)!;
        var handle = Activator.CreateInstance(handleType, nonPublic: true)!;
        using var cts = new CancellationTokenSource();
        handleType.GetProperty("Logger")!.SetValue(handle, NullLogger<ConsumerRegister>.Instance);
        handleType.GetProperty("Cts")!.SetValue(handle, cts);
        handleType.GetProperty("SubscriptionName")!.SetValue(handle, "payments");
        handleType.GetProperty("ConsumerTasks")!.SetValue(handle, new ConcurrentBag<Task>());
        handleType.GetProperty("IsPaused")!.SetValue(handle, true);

        var addClient = handleType.GetMethod("AddClientAsync")!;

        var act = async () => await (ValueTask)addClient.Invoke(handle, [client])!;

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("pause failed");
        await client.Received(1).DisposeAsync();

        var snapshot = (IConsumerClient[])handleType.GetMethod("SnapshotClients")!.Invoke(handle, null)!;
        snapshot.Should().BeEmpty("a client that was never successfully paused must not remain registered");
    }

    [Fact]
    public async Task should_dispose_clients_concurrently_when_group_handle_shutdown()
    {
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Substitute.For<IConsumerClient>();
        var second = Substitute.For<IConsumerClient>();
        first
            .ShutdownAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                firstStarted.TrySetResult();
                return new ValueTask(release.Task);
            });
        second
            .ShutdownAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                secondStarted.TrySetResult();
                return new ValueTask(release.Task);
            });

        var handleType = typeof(ConsumerRegister).GetNestedType("SubscriptionHandle", BindingFlags.NonPublic)!;
        var handle = Activator.CreateInstance(handleType, nonPublic: true)!;
        using var cts = new CancellationTokenSource();
        handleType.GetProperty("Logger")!.SetValue(handle, NullLogger<ConsumerRegister>.Instance);
        handleType.GetProperty("Cts")!.SetValue(handle, cts);
        handleType.GetProperty("SubscriptionName")!.SetValue(handle, "payments");
        handleType.GetProperty("ConsumerTasks")!.SetValue(handle, new ConcurrentBag<Task>());
        var addClient = handleType.GetMethod("AddClientAsync")!;
        await (ValueTask)addClient.Invoke(handle, [first])!;
        await (ValueTask)addClient.Invoke(handle, [second])!;

        var shutdown = (
            (ValueTask)handleType.GetMethod("DisposeAsync")!.Invoke(handle, [TimeSpan.FromSeconds(5)])!
        ).AsTask();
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

        // Start normally so internal fields are initialized.
        await register.StartAsync(hostCts.Token);

        // Swap _selector with a MethodMatcherCache whose selector returns one candidate so
        // subscription startup enters the intent-aware foreach loop and calls the factory.
        var selectorSub = Substitute.For<IConsumerServiceSelector>();
        var fakeDescriptor = new ConsumerExecutorDescriptor
        {
            Lane = MessageLane.Bus,
            ConsumerType = typeof(object),
            MessageName = "fake-messageName",
            SubscriptionName = "fake-group",
        };
        selectorSub.SelectCandidates().Returns([fakeDescriptor]);
        var fakeCache = new MethodMatcherCache(selectorSub);

        typeof(ConsumerRegister)
            .GetField("_selector", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)!
            .SetValue(register, fakeCache);

        // Swap _consumerClientFactory with one that throws a non-BrokerConnectionException
        // so the exception propagates out of subscription startup.
        var factorySub = Substitute.For<IConsumerClientFactory>();
        factorySub
            .CreateAsync(Arg.Any<ConsumerClientRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<IConsumerClient>>(_ => throw new InvalidOperationException("boom"));

        typeof(ConsumerRegister)
            .GetField(
                "_consumerClientFactory",
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
            )!
            .SetValue(register, factorySub);

        // when — ReStartAsync should propagate the exception from subscription startup.
        var act = async () => await register.ReStartAsync(force: true, AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");

        // then — the CTS created inside ReStartAsync must have been disposed.
        var ctsField = typeof(ConsumerRegister).GetField(
            "_stoppingCts",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;
        var cts = (CancellationTokenSource)ctsField.GetValue(register)!;
        var tokenAccess = () => cts.Token;
        tokenAccess.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public async Task restart_normalizes_halfopen_circuit_and_pauses_new_transport()
    {
        // given — a mock circuit breaker that reports Open for a group
        var mockCb = Substitute.For<ICircuitBreakerStateManager>();
        const string groupName = "fake-group";
        const string handleName = "0:fake-group";

        mockCb
            .TryGetOpenEpoch(handleName, out Arg.Any<long>())
            .Returns(callInfo =>
            {
                callInfo[1] = 7L;
                return true;
            });
        mockCb.AbortHalfOpenProbeAsync(handleName).Returns(ValueTask.CompletedTask);
        mockCb.RemoveConsumerAsync(Arg.Any<string>()).Returns(ValueTask.CompletedTask);
        mockCb.RegisterKnownConsumers(Arg.Any<IEnumerable<string>>());

        await using var provider = _CreateProvider(mockCb);
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        using var hostCts = new CancellationTokenSource();

        // Start normally — in-memory queue has no subscribers so subscription startup is a no-op
        await register.StartAsync(hostCts.Token);

        // Inject mock CB into the field (StartAsync resolves ICircuitBreakerStateManager via GetService)
        var cbField = typeof(ConsumerRegister).GetField(
            "_circuitBreakerStateManager",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;
        cbField.SetValue(register, mockCb);

        // Swap selector with a fake that has one group so subscription startup enters the per-group loop
        var selectorSub = Substitute.For<IConsumerServiceSelector>();
        var fakeDescriptor = new ConsumerExecutorDescriptor
        {
            Lane = MessageLane.Bus,
            ConsumerType = typeof(object),
            MessageName = "fake-messageName",
            SubscriptionName = groupName,
        };
        selectorSub.SelectCandidates().Returns([fakeDescriptor]);
        var fakeCache = new MethodMatcherCache(selectorSub);
        typeof(ConsumerRegister)
            .GetField("_selector", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)!
            .SetValue(register, fakeCache);

        // Swap factory: first call returns a metadata client; per-thread calls return a
        // ready listener so subscription startup can finish and expose the paused handle state.
        await using var readyClient = new ReadyListeningConsumerClient();
        var callCount = 0;
        var factorySub = Substitute.For<IConsumerClientFactory>();
        factorySub
            .CreateAsync(Arg.Any<ConsumerClientRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref callCount) == 1)
                {
                    var client = Substitute.For<IConsumerClient>();
                    client
                        .FetchMessageNamesAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
                        .Returns(ValueTask.FromResult<ICollection<string>>(["fake-messageName"]));
                    return Task.FromResult(client);
                }

                return Task.FromResult<IConsumerClient>(readyClient);
            });
        typeof(ConsumerRegister)
            .GetField(
                "_consumerClientFactory",
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
            )!
            .SetValue(register, factorySub);

        // when — start the subscriptions directly (the internal path ReStartAsync uses after PulseAsync)
        var startSubscriptionsAsync = typeof(ConsumerRegister).GetMethod(
            "_StartSubscriptionsAsync",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
            binder: null,
            Type.EmptyTypes,
            modifiers: null
        )!;
        await (ValueTask<IReadOnlyCollection<Task>>)startSubscriptionsAsync.Invoke(register, null)!;

        // then — AbortHalfOpenProbeAsync was called for the group
        await mockCb.Received(1).AbortHalfOpenProbeAsync(handleName);

        // then — the handle for the group has IsPaused = true because TryGetOpenEpoch returned true
        var groupHandlesField = typeof(ConsumerRegister).GetField(
            "_subscriptionHandles",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;
        var handles = groupHandlesField.GetValue(register)!;
        // Use dynamic to avoid compile-time knowledge of GroupHandle's private nested type
        var handleType = handles.GetType().GetGenericArguments()[1]; // ConcurrentDictionary<string, GroupHandle>
#pragma warning disable REFL009 // The referenced member is not known to exist
        var tryGetMethod = handles.GetType().GetMethod("TryGetValue")!;
#pragma warning restore REFL009
        var handleArgs = new object?[] { handleName, null };
        var found = (bool)tryGetMethod.Invoke(handles, handleArgs)!;
        found.Should().BeTrue("handle should have been created for the group");
        var handleObj = handleArgs[1]!;
        var isPausedProp = handleType.GetProperty("IsPaused", BindingFlags.Public | BindingFlags.Instance)!;
        var isPaused = (bool)isPausedProp.GetValue(handleObj)!;
        isPaused.Should().BeTrue("handle should be pre-paused when the circuit reports an open epoch");

        // A recovery callback launched before the restart bump arrives after the replacement
        // handle applied epoch 7 and must not reopen transport.
        var resumeGroup = typeof(ConsumerRegister).GetMethod(
            "_ApplySubscriptionIntentAsync",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;
        await (ValueTask)resumeGroup.Invoke(register, [handleObj, false, 6L])!;
        readyClient.ResumeCount.Should().Be(0);

        await register.DisposeAsync();
    }

    [Fact]
    public async Task topology_rebuild_pauses_a_surviving_group_that_shares_a_reopened_circuit()
    {
        // given - a running group delivers to the same circuit as the group a topology change starts, and starting
        // that group reopened the circuit at epoch 7
        var circuitKey = CircuitBreakerKeys.For(MessageLane.Queue, "payments.ledger");
        var mockCb = Substitute.For<ICircuitBreakerStateManager>();
        mockCb
            .TryGetOpenEpoch(circuitKey, out Arg.Any<long>())
            .Returns(callInfo =>
            {
                callInfo[1] = 7L;
                return true;
            });
        await using var provider = _CreateProvider(mockCb);
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        typeof(ConsumerRegister)
            .GetField(
                "_circuitBreakerStateManager",
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
            )!
            .SetValue(register, mockCb);

        var handleType = typeof(ConsumerRegister).GetNestedType("SubscriptionHandle", BindingFlags.NonPublic)!;
        var survivor = _CreateHandle(handleType);
        handleType.GetProperty("SubscriptionName")!.SetValue(survivor, "1:payments.captured");
        handleType.GetProperty("Shape")!.SetValue(survivor, "survivor");
        handleType
            .GetProperty("CircuitKeys")!
            .SetValue(survivor, new[] { circuitKey }.ToFrozenSet(StringComparer.Ordinal));
        var handles = (IDictionary)
            typeof(ConsumerRegister)
                .GetField(
                    "_subscriptionHandles",
                    BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
                )!
                .GetValue(register)!;
        handles.Add("1:payments.captured", survivor);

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

        // when
        var pauseSurvivors = typeof(ConsumerRegister).GetMethod(
            "_PauseSurvivorsOfOpenCircuitsAsync",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
            binder: null,
            [typeof(KeyValuePair<ConsumerSubscriptionKey, IReadOnlyList<ConsumerExecutorDescriptor>>[])],
            modifiers: null
        )!;
        await (ValueTask)pauseSurvivors.Invoke(register, [new[] { started }])!;

        // then
        _GetIsPaused(handleType, survivor)
            .Should()
            .BeTrue("a group that kept running must not deliver into an Open circuit");
    }

    [Fact]
    public async Task should_queue_topology_refresh_when_change_occurs_during_startup()
    {
        await using var provider = _CreateProvider();
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();

        // Set state to Starting (1) to simulate mid-startup.
        typeof(ConsumerRegister)
            .GetField("_state", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)!
            .SetValue(register, 1);

        await register.OnTopologyChangedAsync(AbortToken);

        var pendingRefresh = typeof(ConsumerRegister)
            .GetField(
                "_pendingTopologyRefresh",
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
            )!
            .GetValue(register);

        pendingRefresh.Should().Be(1);
    }

    [Fact]
    public async Task should_not_complete_startup_until_consumer_listener_is_ready()
    {
        var startupClient = new StartupControlledConsumerClient();
        var factory = new SequencedConsumerClientFactory(new MetadataConsumerClient(), startupClient);

        await using var provider = _CreateProvider(
            configureMessaging: setup =>
            {
                setup.AddConsumer<BootstrapReadyConsumer>();
            },
            configureServices: services =>
            {
                services.ConfigureMessaging(messaging => messaging.Message<BootstrapReadyMessage>("ready-messageName"));
                services.AddSingleton<IConsumerClientFactory>(factory);
                services.AddSingleton<BootstrapReadyConsumer>();
            }
        );

        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        using var hostCts = new CancellationTokenSource();

        var startTask = register.StartAsync(hostCts.Token).AsTask();
        await startupClient.WaitUntilListeningEnteredAsync(AbortToken);

        startTask.IsCompleted.Should().BeFalse("bootstrap readiness should wait for the consumer listener");

        startupClient.SignalReady();
        await startTask.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        await register.DisposeAsync();
    }

    [Fact]
    public async Task should_finish_consumer_client_teardown_before_synchronous_dispose_returns()
    {
        // given a running register whose consumer client is slow to dispose
        var startupClient = new StartupControlledConsumerClient();
        var factory = new SequencedConsumerClientFactory(new MetadataConsumerClient(), startupClient);
        await using var provider = _CreateProvider(
            configureMessaging: setup => setup.AddConsumer<BootstrapReadyConsumer>(),
            configureServices: services =>
            {
                services.ConfigureMessaging(messaging => messaging.Message<BootstrapReadyMessage>("ready-messageName"));
                services.AddSingleton<IConsumerClientFactory>(factory);
                services.AddSingleton<BootstrapReadyConsumer>();
            }
        );
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        using var hostCts = new CancellationTokenSource();
        var startTask = register.StartAsync(hostCts.Token).AsTask();
        await startupClient.WaitUntilListeningEnteredAsync(AbortToken);
        startupClient.SignalReady();
        await startTask.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        startupClient.HoldDisposal();

        // when
        var disposeCall = Task.Run(register.Dispose, AbortToken);
        await startupClient.WaitUntilDisposalEnteredAsync(AbortToken);
        var returnedBeforeTeardown = disposeCall.IsCompleted;
        startupClient.ReleaseDisposal();
        await disposeCall.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        returnedBeforeTeardown.Should().BeFalse("synchronous dispose must wait for the client teardown");
        startupClient.IsDisposed.Should().BeTrue();
    }

    [Fact]
    public async Task should_listen_with_the_configured_consumer_poll_timeout()
    {
        // given
        var startupClient = new StartupControlledConsumerClient();
        var factory = new SequencedConsumerClientFactory(new MetadataConsumerClient(), startupClient);
        await using var provider = _CreateProvider(
            configureMessaging: setup =>
            {
                setup.Options.ConsumerPollTimeout = TimeSpan.FromMilliseconds(250);
                setup.AddConsumer<BootstrapReadyConsumer>();
            },
            configureServices: services =>
            {
                services.ConfigureMessaging(messaging => messaging.Message<BootstrapReadyMessage>("ready-messageName"));
                services.AddSingleton<IConsumerClientFactory>(factory);
                services.AddSingleton<BootstrapReadyConsumer>();
            }
        );
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        using var hostCts = new CancellationTokenSource();

        // when
        var startTask = register.StartAsync(hostCts.Token).AsTask();
        await startupClient.WaitUntilListeningEnteredAsync(AbortToken);
        startupClient.SignalReady();
        await startTask.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        // then
        startupClient.ListeningTimeout.Should().Be(TimeSpan.FromMilliseconds(250));

        await register.DisposeAsync();
    }

    [Fact]
    public async Task inbox_admission_should_settle_before_single_winner_dispatch_and_suppress_duplicate()
    {
        await using var client = new InboxConsumerClient();
        var dispatcher = Substitute.For<IDispatcher>();
        dispatcher
            .EnqueueToExecute(
                Arg.Any<MediumMessage>(),
                Arg.Any<ConsumerExecutorDescriptor>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
            {
                client.CommitCount.Should().BePositive("admission must settle before dispatch acceleration");
                return ValueTask.CompletedTask;
            });

        await using var provider = _CreateProvider(
            configureMessaging: setup =>
            {
                setup.AddConsumer<BootstrapReadyConsumer>();
            },
            configureServices: services =>
            {
                services.ConfigureMessaging(messaging => messaging.Message<BootstrapReadyMessage>("ready-messageName"));
                services.AddSingleton(dispatcher);
                services.AddSingleton<BootstrapReadyConsumer>();
            }
        );
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        var serializer = provider.GetRequiredService<Headless.Messaging.IMessageSerializer>();
        _AttachInboxProcessor(provider, register, client, dispatcher, serializer);

        var origin = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = "inbox-delivery",
                [Headers.MessageName] = "ready-messageName",
            },
            new BootstrapReadyMessage()
        );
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
            .EnqueueToExecute(
                Arg.Any<MediumMessage>(),
                Arg.Any<ConsumerExecutorDescriptor>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromException(new InvalidOperationException("dispatch acceleration failed")));
        transport.Headers[Headers.MessageId] = "inbox-delivery-after-settlement";

        await client.OnMessageCallback!(transport, null);

        client.CommitCount.Should().Be(3);
        client.RejectCount.Should().Be(0, "a persisted delivery must not be rejected after broker settlement");
    }

    [Fact]
    public async Task inbox_admission_should_store_the_received_body_instead_of_reserializing_the_payload()
    {
        // given a durable consumer whose storage records what admission hands it
        await using var client = new InboxConsumerClient();
        var dispatcher = Substitute.For<IDispatcher>();
        var storage = Substitute.For<Headless.Messaging.Persistence.IDataStorage>();
        MediumMessage? admitted = null;
        storage
            .AdmitReceivedMessageAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<long>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                admitted = call.ArgAt<MediumMessage>(3);
                return ValueTask.FromResult(
                    new Headless.Messaging.Persistence.InboxAdmissionResult(
                        Headless.Messaging.Persistence.InboxAdmissionDisposition.Winner,
                        admitted
                    )
                );
            });

        await using var provider = _CreateProvider(
            configureMessaging: setup =>
            {
                setup.AddConsumer<BootstrapReadyConsumer>();
            },
            configureServices: services =>
            {
                services.ConfigureMessaging(messaging => messaging.Message<BootstrapReadyMessage>("ready-messageName"));
                services.AddSingleton(dispatcher);
                services.AddSingleton<BootstrapReadyConsumer>();
            }
        );
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        var serializer = provider.GetRequiredService<Headless.Messaging.IMessageSerializer>();
        _AttachInboxProcessor(provider, register, client, dispatcher, serializer, storage);

        // and a producer body carrying a member the consumer type does not bind, which a re-serialization would drop
        var origin = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = "inbox-raw-body",
                [Headers.MessageName] = "ready-messageName",
            },
            new BootstrapReadyMessage()
        );
        var serialized = await serializer.SerializeToTransportMessageAsync(origin, AbortToken);
        var body = """{ "ProducerOnly": 1 }"""u8.ToArray();
        var transport = new TransportMessage(serialized.Headers, body);

        // when
        await client.OnMessageCallback!(transport, null);

        // then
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
        var serializer = Substitute.For<Headless.Messaging.IMessageSerializer>();
        serializer.Serialize(Arg.Any<Message>()).Returns("{}");

        await using var provider = _CreateProvider(
            configureMessaging: setup =>
            {
                setup.AddConsumer<BootstrapReadyConsumer>();
            },
            configureServices: services =>
            {
                services.ConfigureMessaging(messaging =>
                    messaging.Message<BootstrapReadyMessage>("ready-messageName", "2")
                );
                services.AddSingleton(dispatcher);
                services.AddSingleton<BootstrapReadyConsumer>();
            }
        );
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        _AttachInboxProcessor(provider, register, client, dispatcher, serializer);

        var transport = new TransportMessage(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = "contract-mismatch",
                [Headers.MessageName] = "ready-messageName",
                [Headers.ContractVersion] = "1",
            },
            "{}"u8.ToArray()
        );

        await client.OnMessageCallback!(transport, null);

        client.CommitCount.Should().Be(1);
        client.RejectCount.Should().Be(0);
        serializer
            .ReceivedCalls()
            .Select(call => call.GetMethodInfo().Name)
            .Should()
            .NotContain(nameof(Headless.Messaging.IMessageSerializer.DeserializeAsync));
        await dispatcher
            .DidNotReceive()
            .EnqueueToExecute(
                Arg.Any<MediumMessage>(),
                Arg.Any<ConsumerExecutorDescriptor>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public Task startup_cancels_when_consumer_factory_creation_is_blocked()
    {
        return _AssertStartupCancellationAsync(StartupBoundary.FactoryCreation);
    }

    [Fact]
    public Task startup_cancels_when_fetching_message_names_is_blocked()
    {
        return _AssertStartupCancellationAsync(StartupBoundary.FetchMessageNames);
    }

    [Fact]
    public Task startup_cancels_when_subscription_is_blocked()
    {
        return _AssertStartupCancellationAsync(StartupBoundary.Subscribe);
    }

    [Fact]
    public async Task should_mark_register_unhealthy_when_consumer_loop_fails_after_startup()
    {
        var failingClient = new PostStartupFailingConsumerClient();
        var factory = new SequencedConsumerClientFactory(new MetadataConsumerClient(), failingClient);

        await using var provider = _CreateProvider(
            configureMessaging: setup =>
            {
                setup.AddConsumer<BootstrapReadyConsumer>();
            },
            configureServices: services =>
            {
                services.ConfigureMessaging(messaging => messaging.Message<BootstrapReadyMessage>("ready-messageName"));
                services.AddSingleton<IConsumerClientFactory>(factory);
                services.AddSingleton<BootstrapReadyConsumer>();
            }
        );

        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        using var hostCts = new CancellationTokenSource();

        await register.StartAsync(hostCts.Token);
        register.IsHealthy().Should().BeTrue();

        failingClient.Fail(new InvalidOperationException("listener failed"));

        await _WaitUntilAsync(() => !register.IsHealthy(), AbortToken);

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
            services.AddSingleton<TimeProvider>(fakeTime)
        );
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();

        var stillRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handleType = typeof(ConsumerRegister).GetNestedType("SubscriptionHandle", BindingFlags.NonPublic)!;
        var handle = Activator.CreateInstance(handleType, nonPublic: true)!;
        using var handleCts = new CancellationTokenSource();
        handleType.GetProperty("Logger")!.SetValue(handle, NullLogger<ConsumerRegister>.Instance);
        handleType.GetProperty("Cts")!.SetValue(handle, handleCts);
        handleType.GetProperty("SubscriptionName")!.SetValue(handle, "payments");
        handleType.GetProperty("ConsumerTasks")!.SetValue(handle, new ConcurrentBag<Task> { stillRunning.Task });
        var client = Substitute.For<IConsumerClient>();
        TimeSpan? receivedShutdownTimeout = null;
        client
            .ShutdownAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                receivedShutdownTimeout = call.Arg<TimeSpan>();
                return ValueTask.CompletedTask;
            });
        client.DisposeAsync().Returns(ValueTask.CompletedTask);
        await (ValueTask)handleType.GetMethod("AddClientAsync")!.Invoke(handle, [client])!;

        var groupHandlesField = typeof(ConsumerRegister).GetField(
            "_subscriptionHandles",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;
        var groupHandles = (IDictionary)groupHandlesField.GetValue(register)!;
        groupHandles.Add("payments", handle);

        var pulse = register.PulseAsync(removeCircuitState: true, waitTimeout: TimeSpan.FromSeconds(30));

        try
        {
            // Past the legacy hardcoded 2s bound: under the configured 30s budget the wait must
            // still be pending. The old fixed 2s WaitAsync would already have expired here.
            await fakeTime.WaitForTimerAsync(TestContext.Current.CancellationToken);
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
            // A failed assertion must not leave the consumer task pending: disposing the register waits on it, and
            // nothing advances the fake clock by then, so the failure would hang the run instead of failing the test.
            stillRunning.TrySetResult();
        }
    }

    [Fact]
    public async Task stale_resume_is_skipped_after_newer_pause_has_been_applied()
    {
        var register = _CreateRegister();
        var client = Substitute.For<IConsumerClient>();
        var handleType = typeof(ConsumerRegister).GetNestedType("SubscriptionHandle", BindingFlags.NonPublic)!;
        var handle = _CreateHandle(handleType);

        await (ValueTask)handleType.GetMethod("AddClientAsync")!.Invoke(handle, [client])!;
        await _InvokePauseAsync(register, handle, 7);
        await _InvokeResumeAsync(register, handle, 6);

        _GetIsPaused(handleType, handle).Should().BeTrue();
        await client.DidNotReceive().ResumeAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task newer_pause_waits_for_in_flight_resume_before_pausing_clients()
    {
        var register = _CreateRegister();
        var client = Substitute.For<IConsumerClient>();
        var resumeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client
            .ResumeAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                resumeEntered.TrySetResult();
                return new ValueTask(releaseResume.Task);
            });

        var handleType = typeof(ConsumerRegister).GetNestedType("SubscriptionHandle", BindingFlags.NonPublic)!;
        var handle = _CreateHandle(handleType);
        await (ValueTask)handleType.GetMethod("AddClientAsync")!.Invoke(handle, [client])!;

        var resume = _InvokeResumeAsync(register, handle, 2).AsTask();
        await resumeEntered.Task.Bounded();
        var pause = _InvokePauseAsync(register, handle, 3).AsTask();
        pause.IsCompleted.Should().BeFalse();

        releaseResume.TrySetResult();
        await resume.WaitAsync(AbortToken).Bounded();
        await pause.WaitAsync(AbortToken).Bounded();

        await client.Received(1).ResumeAsync(Arg.Any<CancellationToken>());
        await client.Received(1).PauseAsync(Arg.Any<CancellationToken>());
        _GetIsPaused(handleType, handle).Should().BeTrue();
    }

    [Fact]
    public async Task shared_client_resumes_only_when_no_other_consumer_circuit_is_open()
    {
        // given — one client delivers to two identities, and the second identity's circuit is still Open
        var circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        circuitBreaker.GetState("0:billing.b").Returns(CircuitBreakerState.Open);
        var register = _CreateRegister();
        typeof(ConsumerRegister)
            .GetField(
                "_circuitBreakerStateManager",
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
            )!
            .SetValue(register, circuitBreaker);
        var client = Substitute.For<IConsumerClient>();
        var handleType = typeof(ConsumerRegister).GetNestedType("SubscriptionHandle", BindingFlags.NonPublic)!;
        var handle = _CreateHandle(handleType);
        handleType
            .GetProperty("CircuitKeys")!
            .SetValue(handle, new[] { "0:billing.a", "0:billing.b" }.ToFrozenSet(StringComparer.Ordinal));
        await (ValueTask)handleType.GetMethod("AddClientAsync")!.Invoke(handle, [client])!;
        var handles = (IDictionary)
            typeof(ConsumerRegister)
                .GetField(
                    "_subscriptionHandles",
                    BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
                )!
                .GetValue(register)!;
        handles["0:shared"] = handle;
        var applyCircuitIntent = typeof(ConsumerRegister).GetMethod(
            "_ApplyCircuitIntentAsync",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
            binder: null,
            types: [typeof(string), typeof(bool), typeof(long)],
            modifiers: null
        )!;
        await (ValueTask)applyCircuitIntent.Invoke(register, ["0:billing.a", true, 1L])!;

        // when — the first identity recovers
        await (ValueTask)applyCircuitIntent.Invoke(register, ["0:billing.a", false, 2L])!;

        // then — the client stays paused for the identity that is still tripped
        await client.Received(1).PauseAsync(Arg.Any<CancellationToken>());
        await client.DidNotReceive().ResumeAsync(Arg.Any<CancellationToken>());
        _GetIsPaused(handleType, handle).Should().BeTrue();
    }

    [Fact]
    public async Task equal_epoch_pause_is_reapplied()
    {
        var register = _CreateRegister();
        var client = Substitute.For<IConsumerClient>();
        var handleType = typeof(ConsumerRegister).GetNestedType("SubscriptionHandle", BindingFlags.NonPublic)!;
        var handle = _CreateHandle(handleType);
        await (ValueTask)handleType.GetMethod("AddClientAsync")!.Invoke(handle, [client])!;

        await _InvokePauseAsync(register, handle, 4);
        await _InvokePauseAsync(register, handle, 4);

        await client.Received(2).PauseAsync(Arg.Any<CancellationToken>());
        _GetIsPaused(handleType, handle).Should().BeTrue();
    }

    [Fact]
    public async Task resume_failure_rethrows_after_the_gate_is_released()
    {
        var register = _CreateRegister();
        var failingClient = Substitute.For<IConsumerClient>();
        var healthyClient = Substitute.For<IConsumerClient>();
        var expected = new InvalidOperationException("resume failed");
        failingClient.ResumeAsync(Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromException(expected));

        var handleType = typeof(ConsumerRegister).GetNestedType("SubscriptionHandle", BindingFlags.NonPublic)!;
        var handle = _CreateHandle(handleType);
        await (ValueTask)handleType.GetMethod("AddClientAsync")!.Invoke(handle, [failingClient])!;
        await (ValueTask)handleType.GetMethod("AddClientAsync")!.Invoke(handle, [healthyClient])!;

        var act = async () => await _InvokeResumeAsync(register, handle, 2);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("resume failed");

        failingClient.ClearReceivedCalls();
        healthyClient.ClearReceivedCalls();
        await _InvokePauseAsync(register, handle, 3);
        await failingClient.DidNotReceive().ResumeAsync(Arg.Any<CancellationToken>());
        await healthyClient.Received(1).PauseAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task queued_resume_is_a_noop_when_handle_disposes_while_pause_holds_gate()
    {
        var register = _CreateRegister();
        var client = Substitute.For<IConsumerClient>();
        var pauseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client
            .PauseAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                pauseEntered.TrySetResult();
                return new ValueTask(releasePause.Task);
            });

        var handleType = typeof(ConsumerRegister).GetNestedType("SubscriptionHandle", BindingFlags.NonPublic)!;
        var handle = _CreateHandle(handleType);
        await (ValueTask)handleType.GetMethod("AddClientAsync")!.Invoke(handle, [client])!;

        var pause = _InvokePauseAsync(register, handle, 3).AsTask();
        await pauseEntered.Task.Bounded();

        var resumeTask = _InvokeResumeAsync(register, handle, 3).AsTask();
        await (ValueTask)handleType.GetMethod("DisposeAsync")!.Invoke(handle, [TimeSpan.FromSeconds(1)])!;
        releasePause.TrySetResult();

        await pause.WaitAsync(AbortToken).Bounded();
        await resumeTask.WaitAsync(AbortToken).Bounded();

        _GetIsPaused(handleType, handle).Should().BeTrue();
        await client.DidNotReceive().ResumeAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task open_admission_during_pause_latency_logs_debug_without_warning()
    {
        var logs = new List<(LogLevel Level, EventId EventId, string Message)>();
        var mockCircuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        mockCircuitBreaker.TryAcquireHalfOpenProbe($"0:{BootstrapReadyConsumer.Identity}").Returns(4L);
        mockCircuitBreaker
            .TryGetOpenEpoch($"0:{BootstrapReadyConsumer.Identity}", out Arg.Any<long>())
            .Returns(callInfo =>
            {
                callInfo[1] = 7L;
                return true;
            });

        await using var provider = _CreateProvider(
            mockCircuitBreaker,
            configureMessaging: setup => setup.AddConsumer<BootstrapReadyConsumer>(),
            configureServices: services =>
                services
                    .ConfigureMessaging(messaging => messaging.Message<BootstrapReadyMessage>("ready-messageName"))
                    .AddSingleton<ILoggerProvider>(new CapturingLoggerProvider(logs))
        );
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        typeof(ConsumerRegister)
            .GetField(
                "_circuitBreakerStateManager",
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
            )!
            .SetValue(register, mockCircuitBreaker);
        await using var client = new InboxConsumerClient();
        var serializer = provider.GetRequiredService<Headless.Messaging.IMessageSerializer>();
        var dispatcher = provider.GetRequiredService<IDispatcher>();
        _AttachInboxProcessor(provider, register, client, dispatcher, serializer);

        var origin = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = "open-admission-latency",
                [Headers.MessageName] = "ready-messageName",
            },
            new BootstrapReadyMessage()
        );
        var transport = await serializer.SerializeToTransportMessageAsync(origin, AbortToken);

        await client.OnMessageCallback!(transport, null);

        logs.Where(entry => entry.EventId.Id is 4114 or 4115)
            .Should()
            .ContainSingle()
            .Which.Level.Should()
            .Be(LogLevel.Debug);
        logs.Single(entry => entry.EventId.Id is 4114 or 4115).EventId.Id.Should().Be(4114);
    }

    [Fact]
    public async Task open_admission_after_pause_completed_logs_one_warning()
    {
        var logs = new List<(LogLevel Level, EventId EventId, string Message)>();
        var mockCircuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        mockCircuitBreaker.TryAcquireHalfOpenProbe($"0:{BootstrapReadyConsumer.Identity}").Returns(4L);
        mockCircuitBreaker
            .TryGetOpenEpoch($"0:{BootstrapReadyConsumer.Identity}", out Arg.Any<long>())
            .Returns(callInfo =>
            {
                callInfo[1] = 7L;
                return true;
            });

        await using var provider = _CreateProvider(
            mockCircuitBreaker,
            configureMessaging: setup => setup.AddConsumer<BootstrapReadyConsumer>(),
            configureServices: services =>
                services
                    .ConfigureMessaging(messaging => messaging.Message<BootstrapReadyMessage>("ready-messageName"))
                    .AddSingleton<ILoggerProvider>(new CapturingLoggerProvider(logs))
        );
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        var handleType = typeof(ConsumerRegister).GetNestedType("SubscriptionHandle", BindingFlags.NonPublic)!;
        typeof(ConsumerRegister)
            .GetField(
                "_circuitBreakerStateManager",
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
            )!
            .SetValue(register, mockCircuitBreaker);
        var handle = _CreateHandle(handleType);
        handleType.GetProperty("SubscriptionName")!.SetValue(handle, BootstrapReadyConsumer.Identity);
        await (ValueTask)handleType.GetMethod("AddClientAsync")!.Invoke(handle, [Substitute.For<IConsumerClient>()])!;
        await _InvokePauseAsync(register, handle, 7);

        var groupHandles = (IDictionary)
            typeof(ConsumerRegister)
                .GetField(
                    "_subscriptionHandles",
                    BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
                )!
                .GetValue(register)!;
        groupHandles[$"0:{BootstrapReadyConsumer.Identity}"] = handle;
        await using var client = new InboxConsumerClient();
        var serializer = provider.GetRequiredService<Headless.Messaging.IMessageSerializer>();
        var dispatcher = provider.GetRequiredService<IDispatcher>();
        _AttachInboxProcessor(provider, register, client, dispatcher, serializer, clientHandle: handle);

        var origin = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = "open-admission-after-pause",
                [Headers.MessageName] = "ready-messageName",
            },
            new BootstrapReadyMessage()
        );
        var transport = await serializer.SerializeToTransportMessageAsync(origin, AbortToken);

        await client.OnMessageCallback!(transport, null);

        logs.Where(entry => entry.EventId.Id is 4114 or 4115)
            .Should()
            .ContainSingle()
            .Which.Level.Should()
            .Be(LogLevel.Warning);
        logs.Single(entry => entry.EventId.Id is 4114 or 4115).EventId.Id.Should().Be(4115);
    }

    [Fact]
    public async Task should_log_a_transport_settlement_failure_as_a_warning()
    {
        // given
        var logs = new List<(LogLevel Level, EventId EventId, string Message)>();
        await using var provider = _CreateProvider(
            configureMessaging: setup => setup.AddConsumer<BootstrapReadyConsumer>(),
            configureServices: services =>
                services
                    .ConfigureMessaging(messaging => messaging.Message<BootstrapReadyMessage>("ready-messageName"))
                    .AddSingleton<ILoggerProvider>(new CapturingLoggerProvider(logs))
        );
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        await using var client = new InboxConsumerClient();
        var serializer = provider.GetRequiredService<Headless.Messaging.IMessageSerializer>();
        var dispatcher = provider.GetRequiredService<IDispatcher>();
        _AttachInboxProcessor(provider, register, client, dispatcher, serializer);

        // when
        client.OnLogCallback!(
            new LogMessageEventArgs { LogType = MqLogType.SettlementFailed, Reason = "ack lost: channel closed" }
        );

        // then: a lost ack is redelivered and deduplicated, so it is a warning for an operator, not an error
        logs.Should()
            .ContainSingle(entry => entry.Message.Contains("ack lost: channel closed", StringComparison.Ordinal))
            .Which.Level.Should()
            .Be(LogLevel.Warning);
    }

    // --- Receive middleware ring (outcome table) ---------------------------------------------------------

    private sealed record ReceiveRingTestRun(
        InboxConsumerClient Client,
        IDispatcher Dispatcher,
        RecordingDataStorage Storage,
        Headless.Messaging.IMessageSerializer Serializer,
        ServiceProvider Provider,
        TimerSignalingFakeTimeProvider BackoffClock
    ) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Provider.DisposeAsync();
        }
    }

    /// <summary>
    /// Wraps the real in-memory storage so receive-ring tests can assert on Store* calls without
    /// reaching into the storage package's internal row types.
    /// </summary>
    /// <summary>
    /// A DispatchProxy over the real in-memory storage that records the receive-path store calls
    /// (poison rows, runtime subscriptions, inbox admissions) without implementing every
    /// <c>IDataStorage</c> member by hand.
    /// </summary>
    // DispatchProxy requires the proxy type to be non-sealed (it subclasses it at runtime).
#pragma warning disable CA1852 // Cannot seal: DispatchProxy subclasses this type when the proxy is created.
    private class RecordingDataStorage : DispatchProxy
    {
        public Headless.Messaging.Persistence.IDataStorage Inner { get; set; } = null!;

        public List<MediumMessage> ReceivedExceptionRows { get; } = [];

        public List<MediumMessage> ReceivedRows { get; } = [];

        public List<(
            string Name,
            string ConsumerIdentity,
            string ContractVersion,
            MediumMessage Message
        )> Admissions { get; } = [];

        public List<Message> DispatchedOrigins { get; } = [];

        private int _admissionFailuresLeft;

        /// <summary>Fails the next <paramref name="count"/> inbox admission writes, as a store outage would.</summary>
        public void FailNextAdmissions(int count) => Volatile.Write(ref _admissionFailuresLeft, count);

        /// <summary>When set, the admitted-inbox lookup fails with it instead of reaching the storage.</summary>
        public Exception? AdmissionLookupFailure { get; set; }

        public int AdmissionLookups { get; private set; }

        public static Headless.Messaging.Persistence.IDataStorage For(
            Headless.Messaging.Persistence.IDataStorage inner,
            out RecordingDataStorage recorder
        )
        {
            var proxy = Create<Headless.Messaging.Persistence.IDataStorage, RecordingDataStorage>();
            var typed = (RecordingDataStorage)(object)proxy;
            typed.Inner = inner;
            recorder = typed;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod?.Name ?? "";

            if (
                string.Equals(
                    name,
                    nameof(Headless.Messaging.Persistence.IDataStorage.StoreReceivedExceptionMessageAsync),
                    StringComparison.Ordinal
                )
                && args?.Length == 5
                && args[2] is MediumMessage poisonRow
            )
            {
                ReceivedExceptionRows.Add(poisonRow);
            }
            else if (
                string.Equals(
                    name,
                    nameof(Headless.Messaging.Persistence.IDataStorage.StoreReceivedMessageAsync),
                    StringComparison.Ordinal
                )
                && args?.Length == 4
                && args[2] is MediumMessage runtimeRow
            )
            {
                ReceivedRows.Add(runtimeRow);
            }
            else if (
                string.Equals(
                    name,
                    nameof(Headless.Messaging.Persistence.IDataStorage.AdmitReceivedMessageAsync),
                    StringComparison.Ordinal
                ) && args is { Length: >= 4 }
            )
            {
                Admissions.Add(((string)args[0]!, (string)args[1]!, (string)args[2]!, (MediumMessage)args[3]!));

                if (Interlocked.Decrement(ref _admissionFailuresLeft) >= 0)
                {
                    return new ValueTask<Headless.Messaging.Persistence.InboxAdmissionResult>(
                        Task.FromException<Headless.Messaging.Persistence.InboxAdmissionResult>(
                            new TimeoutException("store unavailable")
                        )
                    );
                }

                Interlocked.Exchange(ref _admissionFailuresLeft, 0);
            }

            if (
                string.Equals(
                    name,
                    nameof(Headless.Messaging.Persistence.IDataStorage.IsInboxMessageAdmittedAsync),
                    StringComparison.Ordinal
                )
            )
            {
                AdmissionLookups++;
            }

            if (
                AdmissionLookupFailure is { } lookupFailure
                && string.Equals(
                    name,
                    nameof(Headless.Messaging.Persistence.IDataStorage.IsInboxMessageAdmittedAsync),
                    StringComparison.Ordinal
                )
            )
            {
                return ValueTask.FromException<bool>(lookupFailure);
            }

            var result = targetMethod!.Invoke(Inner, args);

            return result is Task task ? _Rewrap(task, targetMethod.ReturnType) : result;
        }

        private static object _Rewrap(Task task, Type returnType)
        {
            // Reflection invokes async members as Task/Task<T>; the proxy must hand back the
            // declaring member's actual shape — ValueTask<T> for every async IDataStorage member.
            if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(ValueTask<>))
            {
                // Await the reflected Task<T> through a typed adapter instead of reflecting over
                // Task.Result, then produce the member's ValueTask<T> return shape.
                var valueType = returnType.GetGenericArguments()[0];
                var adapterType = typeof(TaskAwaiterAdapter<>).MakeGenericType(valueType);
                var adapter = Activator.CreateInstance(adapterType, task)!;
                var awaitMethod = adapterType.GetMethod(
                    "AwaitResult",
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
                )!;
                return awaitMethod.Invoke(adapter, null)!;
            }

            return task;
        }
#pragma warning restore CA1852
    }

    /// <summary>
    /// Awaits a reflected <c>Task&lt;T&gt;</c> known only at runtime and produces a
    /// <c>ValueTask&lt;T&gt;</c>, avoiding reflection over <c>Task.Result</c>.
    /// </summary>
    private sealed class TaskAwaiterAdapter<T>(Task task)
    {
        public async ValueTask<T> AwaitResult()
        {
            return await ((Task<T>)task).ConfigureAwait(false);
        }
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

        public ValueTask InvokeAsync(ReceiveContext context, Func<ValueTask> next)
        {
            _recorder.Invoked(_name);
            return next();
        }
    }

    private sealed class OrderedReceiveMiddlewareA(ReceiveMiddlewareRecorder recorder)
        : OrderedReceiveMiddleware(recorder, "A");

    private sealed class OrderedReceiveMiddlewareB(ReceiveMiddlewareRecorder recorder)
        : OrderedReceiveMiddleware(recorder, "B");

    private sealed class OrderedReceiveMiddlewareC(ReceiveMiddlewareRecorder recorder)
        : OrderedReceiveMiddleware(recorder, "C");

    private sealed class OrderedReceiveMiddlewareD(ReceiveMiddlewareRecorder recorder)
        : OrderedReceiveMiddleware(recorder, "D");

    private sealed class OrderedReceiveMiddlewareE(ReceiveMiddlewareRecorder recorder)
        : OrderedReceiveMiddleware(recorder, "E");

    private sealed class SkippingReceiveMiddleware(ReceiveMiddlewareRecorder recorder) : IReceiveMiddleware
    {
        public ValueTask InvokeAsync(ReceiveContext context, Func<ValueTask> next)
        {
            recorder.Invoked("skip");
            context.Skip("filtered");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingReceiveMiddleware : IReceiveMiddleware
    {
        public Func<ReceiveContext, Func<ValueTask>, ValueTask> Behavior { get; set; } = static (_, next) => next();

        public int Invocations { get; private set; }

        public ValueTask InvokeAsync(ReceiveContext context, Func<ValueTask> next)
        {
            Invocations++;
            return Behavior(context, next);
        }
    }

    private async Task<ReceiveRingTestRun> _RunReceiveDeliveryAsync(
        RecordingReceiveMiddleware? middleware,
        string messageId,
        byte[] body,
        Action<MessagingOptions>? configureOptions = null,
        Func<TerminalMessageInfo, CancellationToken, Task>? onTerminal = null,
        ICircuitBreakerStateManager? circuitBreaker = null,
        IReadOnlyDictionary<string, string?>? publisherHeaders = null,
        Action<IServiceCollection>? configureServices = null,
        MessageLane lane = MessageLane.Bus,
        bool queueResponder = false,
        bool nativeDeadLetter = false,
        bool deadLetterThrows = false,
        int admissionFailures = 0
    )
    {
        await using var client = new InboxConsumerClient
        {
            NativeDeadLetter = nativeDeadLetter,
            DeadLetterThrows = deadLetterThrows,
        };
        var dispatcher = Substitute.For<IDispatcher>();
        List<Message> dispatchedOrigins = [];
        dispatcher
            .EnqueueToExecute(
                Arg.Any<MediumMessage>(),
                Arg.Any<ConsumerExecutorDescriptor>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(callInfo =>
            {
                dispatchedOrigins.Add(callInfo.Arg<MediumMessage>().Origin);
                return ValueTask.CompletedTask;
            });

        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.AddProvider(LoggerProvider);
            builder.SetMinimumLevel(LogLevel.Debug);
        });

        services.ConfigureMessaging(messaging => messaging.Message<BootstrapReadyMessage>("ready-messageName"));
        var messagingBuilder = services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            setup.AddConsumer<BootstrapReadyConsumer>();
            // A request passes the pre-admission settlement only when its Queue consumer can answer it. A responder is
            // declared the way a generated module does it, so its response type reaches the registry.
            if (lane is MessageLane.Queue && queueResponder)
            {
                setup.AddModule<QueueResponderModule>();
            }
            else if (lane is MessageLane.Queue)
            {
                setup.AddConsumer<PlainQueueConsumer>();
            }

            configureOptions?.Invoke(setup.Options);
            if (onTerminal is not null)
            {
                setup.Options.RetryPolicy.OnTerminal = onTerminal;
            }
        });

        if (middleware is not null)
        {
            messagingBuilder.AddReceiveMiddleware<RecordingReceiveMiddleware>();

            // The builder's TryAddEnumerable registers a fresh RecordingReceiveMiddleware instance;
            // replace every IReceiveMiddleware registration with the test's instance so the ring
            // resolves the one carrying the configured Behavior.
            for (var i = services.Count - 1; i >= 0; i--)
            {
                if (services[i].ServiceType == typeof(IReceiveMiddleware))
                {
                    services.RemoveAt(i);
                }
            }

            services.AddScoped<IReceiveMiddleware>(_ => middleware);
        }

        services.AddSingleton(dispatcher);
        services.AddSingleton<BootstrapReadyConsumer>();
        services.AddSingleton<PlainQueueConsumer>();
        services.AddSingleton<QueueResponder>();
        if (circuitBreaker is not null)
        {
            services.AddSingleton(circuitBreaker);
        }

        configureServices?.Invoke(services);

        // The admission retries wait on the back-off clock, which the delivery steps through instead of sleeping.
        var backoffClock = new TimerSignalingFakeTimeProvider(DateTimeOffset.UnixEpoch);
        services.AddKeyedSingleton<TimeProvider>(MessagingOptions.BackoffClockServiceKey, backoffClock);

        var provider = services.BuildServiceProvider();
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();

        if (circuitBreaker is not null)
        {
            // StartAsync is never called in this harness, so wire the probe state the same way the
            // circuit tests do: straight into the field the callback reads.
            typeof(ConsumerRegister)
                .GetField(
                    "_circuitBreakerStateManager",
                    BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
                )!
                .SetValue(register, circuitBreaker);
        }

        var serializer = provider.GetRequiredService<Headless.Messaging.IMessageSerializer>();
        var storage = RecordingDataStorage.For(
            provider.GetRequiredService<Headless.Messaging.Persistence.IDataStorage>(),
            out var recorder
        );
        _AttachInboxProcessor(
            provider,
            register,
            client,
            dispatcher,
            serializer,
            storage,
            // A Queue subscription is keyed by its message name, a Bus subscription by its consumer identity.
            groupKey: lane is MessageLane.Queue
                ? new ConsumerSubscriptionKey("ready-messageName", MessageLane.Queue)
                : null
        );

        recorder.FailNextAdmissions(admissionFailures);

        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = messageId,
            [Headers.MessageName] = "ready-messageName",
        };
        foreach (var (key, value) in publisherHeaders ?? new Dictionary<string, string?>(StringComparer.Ordinal))
        {
            headers[key] = value;
        }

        var transport = new TransportMessage(headers, body);

        await _DeliverAsync(client, transport, backoffClock);

        recorder.DispatchedOrigins.AddRange(dispatchedOrigins);

        return new ReceiveRingTestRun(client, dispatcher, recorder, serializer, provider, backoffClock);
    }

    [Fact]
    public async Task should_resolve_and_run_one_instance_of_each_receive_middleware_when_several_share_the_service_type()
    {
        // given: three receive middleware share IReceiveMiddleware, registered out of priority order
        var recorder = new ReceiveMiddlewareRecorder();

        // when
        await using var run = await _RunReceiveDeliveryAsync(
            middleware: null,
            "receive-several",
            "{}"u8.ToArray(),
            configureServices: services =>
            {
                services.AddSingleton(recorder);
                var builder = new MessagingBuilder(services);
                builder.AddReceiveMiddleware<OrderedReceiveMiddlewareA>().WithPriority(30);
                builder.AddReceiveMiddleware<OrderedReceiveMiddlewareB>().WithPriority(10);
                builder.AddReceiveMiddleware<OrderedReceiveMiddlewareC>().WithPriority(20);
            }
        );

        // then
        recorder.Constructions.Should().BeEquivalentTo(["A", "B", "C"]);
        recorder.Invocations.Should().Equal("B", "C", "A");
        run.Client.CommitCount.Should().Be(1);
    }

    [Fact]
    public async Task should_run_global_receive_middleware_by_ascending_priority_before_per_message_middleware()
    {
        // given: global middleware out of priority order with a tie (B then E at 10), and a per-message
        // middleware whose priority is lower than every global one
        var recorder = new ReceiveMiddlewareRecorder();

        // when
        await using var run = await _RunReceiveDeliveryAsync(
            middleware: null,
            "receive-order",
            "{}"u8.ToArray(),
            configureServices: services =>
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
            }
        );

        // then: lower priority runs first and wraps the rest; ties keep registration order; global
        // middleware wraps per-message middleware whatever their priorities
        recorder.Invocations.Should().Equal("B", "E", "C", "A", "D");
        run.Client.CommitCount.Should().Be(1);
    }

    [Fact]
    public async Task should_log_the_receive_middleware_that_skipped_when_an_outer_middleware_called_next()
    {
        // given: an outer middleware that calls next and an inner one that skips
        var recorder = new ReceiveMiddlewareRecorder();
        var logs = new List<(LogLevel Level, EventId EventId, string Message)>();

        // when
        await using var run = await _RunReceiveDeliveryAsync(
            middleware: null,
            "receive-skip-named",
            "{}"u8.ToArray(),
            configureServices: services =>
            {
                services.AddSingleton(recorder);
                services.AddSingleton<ILoggerProvider>(new CapturingLoggerProvider(logs));
                var builder = new MessagingBuilder(services);
                builder.AddReceiveMiddleware<SkippingReceiveMiddleware>().WithPriority(20);
                builder.AddReceiveMiddleware<OrderedReceiveMiddlewareA>().WithPriority(10);
            }
        );

        // then
        recorder.Invocations.Should().Equal("A", "skip");
        run.Client.CommitCount.Should().Be(1);
        var skipped = logs.Should().ContainSingle(entry => entry.EventId.Id == 99).Subject;
        skipped.Message.Should().Contain(typeof(SkippingReceiveMiddleware).FullName!);
        skipped.Message.Should().NotContain(typeof(OrderedReceiveMiddlewareA).FullName!);
    }

    [Fact]
    public async Task receive_accept_with_middleware_proceeds_like_zero_middleware_path()
    {
        var middleware = new RecordingReceiveMiddleware();

        await using var run = await _RunReceiveDeliveryAsync(middleware, "receive-accept", "{}"u8.ToArray());

        middleware.Invocations.Should().Be(1);
        run.Client.CommitCount.Should().Be(1);
        run.Client.RejectCount.Should().Be(0);
        await run
            .Dispatcher.Received(1)
            .EnqueueToExecute(
                Arg.Any<MediumMessage>(),
                Arg.Any<ConsumerExecutorDescriptor>(),
                Arg.Any<CancellationToken>()
            );
        run.Storage.Admissions.Should().ContainSingle();
    }

    [Fact]
    public async Task startup_keys_circuits_by_consumer_identity_and_pauses_its_clients_on_open()
    {
        // given
        await using var provider = _CreateProvider(
            configureMessaging: setup => setup.AddConsumer<BootstrapReadyConsumer>(),
            configureServices: services =>
                services
                    .ConfigureMessaging(messaging => messaging.Message<BootstrapReadyMessage>("ready-messageName"))
                    .AddSingleton<BootstrapReadyConsumer>()
        );
        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        var monitor = provider.GetRequiredService<ICircuitBreakerMonitor>();
        using var hostCts = new CancellationTokenSource();

        await register.StartAsync(hostCts.Token);

        try
        {
            // then — the circuit is registered under the identity
            monitor.GetState(MessageLane.Bus, BootstrapReadyConsumer.Identity).Should().Be(CircuitBreakerState.Closed);
            monitor.KnownConsumers.Should().Equal($"{MessageLane.Bus:D}:{BootstrapReadyConsumer.Identity}");

            // when — the identity's circuit opens
            (await monitor.ForceOpenAsync(MessageLane.Bus, BootstrapReadyConsumer.Identity, AbortToken))
                .Should()
                .BeTrue();

            // then — the clients delivering to that identity are paused
            var handleType = typeof(ConsumerRegister).GetNestedType("SubscriptionHandle", BindingFlags.NonPublic)!;
            var handles = (IDictionary)
                typeof(ConsumerRegister)
                    .GetField(
                        "_subscriptionHandles",
                        BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
                    )!
                    .GetValue(register)!;
            handles
                .Values.Cast<object>()
                .Should()
                .ContainSingle()
                .Which.Should()
                .Match(handle => _GetIsPaused(handleType, handle));
            monitor.GetState(MessageLane.Bus, BootstrapReadyConsumer.Identity).Should().Be(CircuitBreakerState.Open);
        }
        finally
        {
            await register.DisposeAsync();
        }
    }

    [Fact]
    public async Task receive_admits_under_the_consumer_identity_and_stamps_it_over_a_publisher_value()
    {
        // given — the publisher tries to claim another consumer's identity
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            "receive-identity",
            "{}"u8.ToArray(),
            publisherHeaders: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.ConsumerIdentity] = "someone.else",
            }
        );

        // then — storage keys the row by the routed consumer's identity, not the client's subscription name
        var admission = run.Storage.Admissions.Should().ContainSingle().Subject;
        admission.ConsumerIdentity.Should().Be(BootstrapReadyConsumer.Identity);
        admission.Message.Origin.GetConsumerIdentity().Should().Be(BootstrapReadyConsumer.Identity);
    }

    [Fact]
    public async Task receive_admits_the_envelope_already_naming_this_host_as_the_execution_instance()
    {
        // given — the publisher tries to name another host
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            "receive-instance",
            "{}"u8.ToArray(),
            publisherHeaders: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.ExecutionInstanceId] = "someone-else",
            }
        );

        // then — the stored envelope carries this host, so the success write has nothing to rewrite
        var admission = run.Storage.Admissions.Should().ContainSingle().Subject;
        admission
            .Message.Origin.GetExecutionInstanceId()
            .Should()
            .Be(Headless.Messaging.Internal.HostIdentity.GetInstanceHostname());
    }

    [Fact]
    public async Task receive_keys_the_circuit_by_consumer_identity_not_subscription()
    {
        // given
        var circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        circuitBreaker.TryAcquireHalfOpenProbe(Arg.Any<string>()).Returns(1L);

        // when
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            "receive-circuit-key",
            "{}"u8.ToArray(),
            circuitBreaker: circuitBreaker
        );

        // then
        circuitBreaker.Received(1).TryAcquireHalfOpenProbe($"{MessageLane.Bus:D}:{BootstrapReadyConsumer.Identity}");
    }

    [Fact]
    public async Task receive_zero_middleware_path_is_unchanged()
    {
        await using var run = await _RunReceiveDeliveryAsync(null, "receive-zero", "{}"u8.ToArray());

        run.Client.CommitCount.Should().Be(1);
        run.Storage.Admissions.Should().ContainSingle();
    }

    [Fact]
    public async Task receive_skip_commits_without_storage_or_exhausted_callback()
    {
        var exhaustedFired = false;
        using var outcomes = new ScopedCounterTagRecorder(
            MessagingMetrics.ReceiveOutcomesName,
            MessagingMetrics.TagReceiveOutcome
        );
        var middleware = new RecordingReceiveMiddleware
        {
            Behavior = (context, _) =>
            {
                context.Skip("not-for-this-tenant");
                return ValueTask.CompletedTask;
            },
        };
        var circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        circuitBreaker.TryAcquireHalfOpenProbe(Arg.Any<string>()).Returns(1L);

        await using var run = await _RunReceiveDeliveryAsync(
            middleware,
            "receive-skip",
            "{}"u8.ToArray(),
            onTerminal: (_, _) =>
            {
                exhaustedFired = true;
                return Task.CompletedTask;
            },
            circuitBreaker: circuitBreaker
        );

        run.Client.CommitCount.Should().Be(1);
        run.Client.RejectCount.Should().Be(0);
        run.Storage.ReceivedExceptionRows.Should().BeEmpty("a skip must not persist any row");
        exhaustedFired.Should().BeFalse("a skip must not fire OnTerminal");
        outcomes.Values.Should().Contain("skipped").And.NotContain("no_responder");
        await circuitBreaker
            .DidNotReceive()
            .ReportFailureAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<Exception>(), Arg.Any<CancellationToken>());
        circuitBreaker.Received(1).ReleaseHalfOpenProbe(Arg.Any<string>(), Arg.Any<long>());
        await run
            .Dispatcher.DidNotReceive()
            .EnqueueToExecute(
                Arg.Any<MediumMessage>(),
                Arg.Any<ConsumerExecutorDescriptor>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task receive_expired_request_commits_and_skips_before_admission()
    {
        // given — a request whose caller stopped waiting a second ago on the responder's clock
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 2, 12, 0, 0, TimeSpan.Zero));
        var replies = new Tests.RequestReply.RecordingReplyTransport();
        using var outcomes = new ScopedCounterTagRecorder(
            MessagingMetrics.ReceiveOutcomesName,
            MessagingMetrics.TagReceiveOutcome
        );
        var exhaustedFired = false;

        // when
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            "receive-expired-request",
            "{}"u8.ToArray(),
            onTerminal: (_, _) =>
            {
                exhaustedFired = true;
                return Task.CompletedTask;
            },
            publisherHeaders: _RequestHeaders(clock.GetUtcNow().AddSeconds(-1)),
            configureServices: services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<IReplyTransport>(replies);
            },
            lane: MessageLane.Queue
        );

        // then — settled and dropped: no inbox row, no poison row, no handler, no callback, no reply
        run.Client.CommitCount.Should().Be(1);
        run.Client.RejectCount.Should().Be(0);
        run.Storage.Admissions.Should().BeEmpty();
        run.Storage.ReceivedExceptionRows.Should().BeEmpty();
        await run
            .Dispatcher.DidNotReceive()
            .EnqueueToExecute(
                Arg.Any<MediumMessage>(),
                Arg.Any<ConsumerExecutorDescriptor>(),
                Arg.Any<CancellationToken>()
            );
        exhaustedFired.Should().BeFalse();
        replies.Sent.Should().BeEmpty();
        outcomes.Values.Should().Contain("expired");
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_commit_and_drop_before_admission_when_delivery_deadline_passed(MessageLane lane)
    {
        // given — a plain message whose delivery deadline passed a second ago on the receiver's clock
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 2, 12, 0, 0, TimeSpan.Zero));
        using var outcomes = new ScopedCounterTagRecorder(
            MessagingMetrics.ReceiveOutcomesName,
            MessagingMetrics.TagReceiveOutcome
        );
        var exhaustedFired = false;

        // when
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            $"receive-deliver-by-expired-{lane}",
            "{}"u8.ToArray(),
            onTerminal: (_, _) =>
            {
                exhaustedFired = true;
                return Task.CompletedTask;
            },
            publisherHeaders: _DeliverByHeaders(clock.GetUtcNow().AddSeconds(-1)),
            configureServices: services => services.AddSingleton<TimeProvider>(clock),
            lane: lane
        );

        // then — settled and dropped: no inbox row, no poison row, no handler, no callback
        run.Client.CommitCount.Should().Be(1);
        run.Client.RejectCount.Should().Be(0);
        run.Storage.Admissions.Should().BeEmpty();
        run.Storage.ReceivedExceptionRows.Should().BeEmpty();
        await run
            .Dispatcher.DidNotReceive()
            .EnqueueToExecute(
                Arg.Any<MediumMessage>(),
                Arg.Any<ConsumerExecutorDescriptor>(),
                Arg.Any<CancellationToken>()
            );
        exhaustedFired.Should().BeFalse();
        outcomes.Values.Should().Contain("expired");
    }

    [Fact]
    public async Task should_admit_and_dispatch_when_delivery_deadline_is_still_ahead()
    {
        // given
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 2, 12, 0, 0, TimeSpan.Zero));

        // when
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            "receive-deliver-by-live",
            "{}"u8.ToArray(),
            publisherHeaders: _DeliverByHeaders(clock.GetUtcNow().AddSeconds(30)),
            configureServices: services => services.AddSingleton<TimeProvider>(clock)
        );

        // then
        run.Client.CommitCount.Should().Be(1);
        run.Storage.Admissions.Should().ContainSingle();
        await run
            .Dispatcher.Received(1)
            .EnqueueToExecute(
                Arg.Any<MediumMessage>(),
                Arg.Any<ConsumerExecutorDescriptor>(),
                Arg.Any<CancellationToken>()
            );
    }

    private static Dictionary<string, string?> _DeliverByHeaders(DateTimeOffset deadline)
    {
        return new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.DeliverBy] = deadline.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    [Fact]
    public async Task receive_request_for_a_plain_consumer_commits_skips_and_faults_with_no_responder()
    {
        // given — a live request reaches a consumer that implements IConsume<T>, not IRespond<T, TResponse>
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 2, 12, 0, 0, TimeSpan.Zero));
        var replies = new Tests.RequestReply.RecordingReplyTransport();
        using var outcomes = new ScopedCounterTagRecorder(
            MessagingMetrics.ReceiveOutcomesName,
            MessagingMetrics.TagReceiveOutcome
        );
        var headers = _RequestHeaders(clock.GetUtcNow().AddSeconds(30));
        headers[Headers.TenantId] = "tenant-a";

        // when
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            "receive-request-plain-consumer",
            "{}"u8.ToArray(),
            publisherHeaders: headers,
            configureServices: services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<IReplyTransport>(replies);
            },
            lane: MessageLane.Queue
        );

        // then — no work ran, and the caller learns so at once instead of timing out
        run.Client.CommitCount.Should().Be(1);
        run.Storage.Admissions.Should().BeEmpty();
        run.Storage.ReceivedExceptionRows.Should().BeEmpty();
        await run
            .Dispatcher.DidNotReceive()
            .EnqueueToExecute(
                Arg.Any<MediumMessage>(),
                Arg.Any<ConsumerExecutorDescriptor>(),
                Arg.Any<CancellationToken>()
            );
        var (address, reply) = replies.Sent.Should().ContainSingle().Subject;
        address.Should().Be(headers[Headers.ReplyTo]);
        reply.Headers[Headers.InReplyTo].Should().Be(headers[Headers.RequestId]);
        reply.Headers[Headers.ReplyStatus].Should().Be("fault");
        reply.Headers[Headers.TenantId].Should().Be("tenant-a");
        reply.Headers[Headers.MessageId].Should().NotBeNullOrWhiteSpace();
        System.Text.Encoding.UTF8.GetString(reply.Body.Span).Should().Be("""{"code":"no_responder"}""");

        // and the counter names the deployment gap rather than a middleware policy
        outcomes.Values.Should().Contain("no_responder").And.NotContain("skipped").And.NotContain("expired");
    }

    [Fact]
    public async Task receive_bus_message_carrying_request_headers_runs_its_bus_consumer()
    {
        // given — a foreign Bus message that happens to carry the request headers, with a deadline already past
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 2, 12, 0, 0, TimeSpan.Zero));
        var replies = new Tests.RequestReply.RecordingReplyTransport();
        using var outcomes = new ScopedCounterTagRecorder(
            MessagingMetrics.ReceiveOutcomesName,
            MessagingMetrics.TagReceiveOutcome
        );

        // when
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            "receive-bus-with-request-headers",
            "{}"u8.ToArray(),
            publisherHeaders: _RequestHeaders(clock.GetUtcNow().AddSeconds(-1)),
            configureServices: services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<IReplyTransport>(replies);
            }
        );

        // then — requests live on the Queue lane only, so the Bus message is admitted and dispatched as usual
        run.Client.CommitCount.Should().Be(1);
        run.Storage.Admissions.Should().ContainSingle();
        await run
            .Dispatcher.Received(1)
            .EnqueueToExecute(
                Arg.Any<MediumMessage>(),
                Arg.Any<ConsumerExecutorDescriptor>(),
                Arg.Any<CancellationToken>()
            );
        replies.Sent.Should().BeEmpty();
        outcomes.Values.Should().NotContain("expired").And.NotContain("skipped").And.NotContain("no_responder");
    }

    [Fact]
    public async Task receive_request_rejected_by_middleware_stores_poison_row_and_faults_with_request_rejected()
    {
        // given — a live request for a responder, refused by receive middleware before any consume attempt
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 2, 12, 0, 0, TimeSpan.Zero));
        var replies = new Tests.RequestReply.RecordingReplyTransport();
        var headers = _RequestHeaders(clock.GetUtcNow().AddSeconds(30));
        headers[Headers.TenantId] = "tenant-a";
        var middleware = new RecordingReceiveMiddleware
        {
            Behavior = (context, _) =>
            {
                context.Reject("envelope-defect", new InvalidOperationException("bad envelope"));
                return ValueTask.CompletedTask;
            },
        };

        // when
        await using var run = await _RunReceiveDeliveryAsync(
            middleware,
            "receive-rejected-request",
            "{}"u8.ToArray(),
            publisherHeaders: headers,
            configureServices: services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<IReplyTransport>(replies);
            },
            lane: MessageLane.Queue,
            queueResponder: true
        );

        // then — the poison row is kept for the operator, and the caller learns at once that no work ran
        run.Client.CommitCount.Should().Be(1);
        run.Storage.ReceivedExceptionRows.Should().ContainSingle();
        var (address, reply) = replies.Sent.Should().ContainSingle().Subject;
        address.Should().Be(headers[Headers.ReplyTo]);
        reply.Headers[Headers.InReplyTo].Should().Be(headers[Headers.RequestId]);
        reply.Headers[Headers.ReplyStatus].Should().Be("fault");
        reply.Headers[Headers.TenantId].Should().Be("tenant-a");
        System.Text.Encoding.UTF8.GetString(reply.Body.Span).Should().Be("""{"code":"request_rejected"}""");
    }

    [Fact]
    public async Task receive_request_for_an_unregistered_consumer_stores_poison_row_and_faults_with_no_responder()
    {
        // given — a request whose message name no consumer on this subscription claims
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 2, 12, 0, 0, TimeSpan.Zero));
        var replies = new Tests.RequestReply.RecordingReplyTransport();
        var headers = _RequestHeaders(clock.GetUtcNow().AddSeconds(30));
        headers[Headers.MessageName] = "unknown-messageName";

        // when
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            "receive-request-unknown-consumer",
            "{}"u8.ToArray(),
            publisherHeaders: headers,
            configureServices: services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<IReplyTransport>(replies);
            },
            lane: MessageLane.Queue
        );

        // then
        run.Client.CommitCount.Should().Be(1);
        run.Storage.Admissions.Should().BeEmpty();
        run.Storage.ReceivedExceptionRows.Should().ContainSingle();
        var (address, reply) = replies.Sent.Should().ContainSingle().Subject;
        address.Should().Be(headers[Headers.ReplyTo]);
        reply.Headers[Headers.InReplyTo].Should().Be(headers[Headers.RequestId]);
        System.Text.Encoding.UTF8.GetString(reply.Body.Span).Should().Be("""{"code":"no_responder"}""");
    }

    [Fact]
    public async Task receive_redelivered_poisoned_request_sends_no_second_fault()
    {
        // given — a rejected request already holds its poison row
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 2, 12, 0, 0, TimeSpan.Zero));
        var replies = new Tests.RequestReply.RecordingReplyTransport();
        var headers = _RequestHeaders(clock.GetUtcNow().AddSeconds(30));
        var middleware = new RecordingReceiveMiddleware
        {
            Behavior = (context, _) =>
            {
                context.Reject("envelope-defect", new InvalidOperationException("bad envelope"));
                return ValueTask.CompletedTask;
            },
        };
        await using var run = await _RunReceiveDeliveryAsync(
            middleware,
            "receive-redelivered-poisoned-request",
            "{}"u8.ToArray(),
            publisherHeaders: headers,
            configureServices: services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<IReplyTransport>(replies);
            },
            lane: MessageLane.Queue,
            queueResponder: true
        );
        replies.Sent.Should().ContainSingle();

        // when — the broker delivers the same message again
        var redelivered = new Dictionary<string, string?>(headers, StringComparer.Ordinal)
        {
            [Headers.MessageId] = "receive-redelivered-poisoned-request",
            [Headers.MessageName] = "ready-messageName",
        };
        await run.Client.OnMessageCallback!(new TransportMessage(redelivered, "{}"u8.ToArray()), null);

        // then — settled again, but only the delivery that stored the row answered the caller
        run.Client.CommitCount.Should().Be(2);
        replies.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task receive_rejected_request_without_a_reply_transport_stores_poison_row_and_sends_nothing()
    {
        // given — a host whose transport cannot send replies at all
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 2, 12, 0, 0, TimeSpan.Zero));
        var headers = _RequestHeaders(clock.GetUtcNow().AddSeconds(30));
        var middleware = new RecordingReceiveMiddleware
        {
            Behavior = (context, _) =>
            {
                context.Reject("envelope-defect", new InvalidOperationException("bad envelope"));
                return ValueTask.CompletedTask;
            },
        };

        // when
        await using var run = await _RunReceiveDeliveryAsync(
            middleware,
            "receive-rejected-request-no-reply-transport",
            "{}"u8.ToArray(),
            publisherHeaders: headers,
            configureServices: services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                for (var i = services.Count - 1; i >= 0; i--)
                {
                    if (services[i].ServiceType == typeof(IReplyTransport))
                    {
                        services.RemoveAt(i);
                    }
                }
            },
            lane: MessageLane.Queue,
            queueResponder: true
        );

        // then — the row is stored and the delivery settles; the fault that cannot be sent is dropped, not thrown
        run.Client.CommitCount.Should().Be(1);
        run.Storage.ReceivedExceptionRows.Should().ContainSingle();
        run.Provider.GetService<IReplyTransport>().Should().BeNull();
    }

    private static Dictionary<string, string?> _RequestHeaders(DateTimeOffset deadline)
    {
        return new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.RequestId] = Guid.NewGuid().ToString("D"),
            [Headers.ReplyTo] = "headless.reply.test-caller",
            [Headers.RequestDeadline] = deadline.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    [Fact]
    public async Task receive_explicit_reject_stores_poison_row_and_releases_probe()
    {
        TerminalMessageInfo? exhausted = null;
        var cause = new InvalidOperationException("bad envelope");
        var middleware = new RecordingReceiveMiddleware
        {
            Behavior = (context, _) =>
            {
                context.Reject("envelope-defect", cause);
                return ValueTask.CompletedTask;
            },
        };
        var circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        circuitBreaker.TryAcquireHalfOpenProbe(Arg.Any<string>()).Returns(1L);

        await using var run = await _RunReceiveDeliveryAsync(
            middleware,
            "receive-reject",
            "{}"u8.ToArray(),
            onTerminal: (info, _) =>
            {
                exhausted = info;
                return Task.CompletedTask;
            },
            circuitBreaker: circuitBreaker
        );

        run.Client.CommitCount.Should().Be(1);
        run.Storage.ReceivedExceptionRows.Should()
            .ContainSingle("reject stores the received-exception row")
            .Which.FailureFingerprint.Should()
            .Be("v1:poison", "a message rejected on arrival groups under the poison cause");
        exhausted.Should().NotBeNull();
        exhausted!.Exception.Should().BeSameAs(cause, "OnTerminal receives the reject cause");
        exhausted.Reason.Should().Be(MessageTerminalReason.PermanentFailure);
        exhausted.StorageId.Should().Be(Guid.Empty);
        exhausted.RetryCount.Should().Be(0);
        await circuitBreaker
            .DidNotReceive()
            .ReportFailureAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<Exception>(), Arg.Any<CancellationToken>());
        circuitBreaker.Received(1).ReleaseHalfOpenProbe(Arg.Any<string>(), Arg.Any<long>());
    }

    [Fact]
    public async Task receive_thrown_middleware_exception_reports_breaker_failure()
    {
        TerminalMessageInfo? exhausted = null;
        var middleware = new RecordingReceiveMiddleware
        {
            Behavior = (_, _) => throw new InvalidOperationException("middleware fault"),
        };
        var circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        circuitBreaker.TryAcquireHalfOpenProbe(Arg.Any<string>()).Returns(61L);

        await using var run = await _RunReceiveDeliveryAsync(
            middleware,
            "receive-fault",
            "{}"u8.ToArray(),
            onTerminal: (info, _) =>
            {
                exhausted = info;
                return Task.CompletedTask;
            },
            circuitBreaker: circuitBreaker
        );

        run.Client.CommitCount.Should().Be(1);
        run.Storage.ReceivedExceptionRows.Should().ContainSingle();
        exhausted.Should().NotBeNull();
        await circuitBreaker
            .Received(1)
            .ReportFailureAsync(Arg.Any<string>(), 61L, Arg.Any<Exception>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task receive_undeclared_outcome_rejects_naming_the_middleware_type()
    {
        TerminalMessageInfo? exhausted = null;
        var middleware = new RecordingReceiveMiddleware { Behavior = (_, _) => ValueTask.CompletedTask };

        await using var run = await _RunReceiveDeliveryAsync(
            middleware,
            "receive-undeclared",
            "{}"u8.ToArray(),
            onTerminal: (info, _) =>
            {
                exhausted = info;
                return Task.CompletedTask;
            }
        );

        run.Client.CommitCount.Should().Be(1);
        run.Storage.ReceivedExceptionRows.Should().ContainSingle();
        exhausted.Should().NotBeNull();
        exhausted!
            .Exception!.Message.Should()
            .Contain(nameof(RecordingReceiveMiddleware), "the fault must name the middleware type");
    }

    [Fact]
    public async Task receive_bound_cancellation_rejects_transport_without_storage()
    {
        using var cancelCts = new CancellationTokenSource();
        var middleware = new RecordingReceiveMiddleware
        {
            Behavior = async (context, _) =>
            {
                // Adopt the token first so the thrown OCE is bound to the context's active token.
                context.SetCancellationToken(cancelCts.Token);
                await cancelCts.CancelAsync();
                cancelCts.Token.ThrowIfCancellationRequested();
            },
        };

        await using var run = await _RunReceiveDeliveryAsync(middleware, "receive-cancel", "{}"u8.ToArray());

        run.Client.RejectCount.Should().Be(1, "bound cancellation must requeue, not commit");
        run.Client.CommitCount.Should().Be(0);
        run.Storage.ReceivedExceptionRows.Should().BeEmpty();
    }

    [Fact]
    public async Task receive_foreign_oce_rejects_with_poison_row()
    {
        // Bound to an unrelated token: a tokenless OCE would collide with the default context
        // token and be indistinguishable from a cooperative cancellation.
        using var foreignCts = new CancellationTokenSource();
        var middleware = new RecordingReceiveMiddleware
        {
            Behavior = (_, _) => throw new OperationCanceledException("foreign", foreignCts.Token),
        };

        await using var run = await _RunReceiveDeliveryAsync(middleware, "receive-foreign-oce", "{}"u8.ToArray());

        run.Client.CommitCount.Should().Be(1);
        run.Storage.ReceivedExceptionRows.Should().ContainSingle("a foreign OCE is a middleware fault");
    }

    [Fact]
    public async Task receive_post_success_throw_still_accepts_the_delivery()
    {
        var middleware = new RecordingReceiveMiddleware
        {
            Behavior = async (_, next) =>
            {
                await next();
                throw new InvalidOperationException("post-success fault");
            },
        };

        await using var run = await _RunReceiveDeliveryAsync(middleware, "receive-post-success", "{}"u8.ToArray());

        run.Client.CommitCount.Should().Be(1);
        run.Storage.Admissions.Should().ContainSingle("the accepted delivery is kept");
        await run
            .Dispatcher.Received(1)
            .EnqueueToExecute(
                Arg.Any<MediumMessage>(),
                Arg.Any<ConsumerExecutorDescriptor>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task receive_transformed_accept_persists_the_added_header()
    {
        var middleware = new RecordingReceiveMiddleware
        {
            Behavior = (context, next) =>
            {
                context.SetHeader("x-signature-valid", "true");
                return next();
            },
        };

        await using var run = await _RunReceiveDeliveryAsync(middleware, "receive-transform", "{}"u8.ToArray());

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
        Func<ValueTask>? capturedNext = null;
        var middleware = new RecordingReceiveMiddleware
        {
            Behavior = (_, next) =>
            {
                capturedNext = next;
                return next();
            },
        };

        await using var run = await _RunReceiveDeliveryAsync(middleware, "receive-double-next", "{}"u8.ToArray());

        run.Client.CommitCount.Should().Be(1, "the first delivery completes normally");
        capturedNext.Should().NotBeNull();
        Func<Task> act = async () => await capturedNext!();
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task receive_invalid_json_body_for_typed_consumer_is_deserialization_poison()
    {
        await using var run = await _RunReceiveDeliveryAsync(null, "receive-invalid-json", "{invalid"u8.ToArray());

        run.Client.CommitCount.Should().Be(1);
        var row = run.Storage.ReceivedExceptionRows.Should().ContainSingle().Subject;
        row.Origin.Headers[Headers.Exception].Should().Be(nameof(MessageDeserializationException));
        row.FailureFingerprint.Should().Be("v1:deserialization");
    }

    [Fact]
    public async Task receive_poison_is_dead_lettered_with_deserialization_reason_when_the_transport_can()
    {
        // given / when
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            "receive-dead-letter-json",
            "{invalid"u8.ToArray(),
            nativeDeadLetter: true
        );

        // then — dead-lettering replaces the commit, and the poison row is still kept for the dashboard
        run.Client.CommitCount.Should().Be(0);
        run.Storage.ReceivedExceptionRows.Should().ContainSingle();
        var (reason, description) = run.Client.DeadLetters.Should().ContainSingle().Subject;
        reason.Should().Be("DeserializationFailed");
        description.Should().StartWith("Failed to deserialize the message body");
    }

    [Fact]
    public async Task receive_poison_is_dead_lettered_with_subscriber_not_found_reason()
    {
        // given
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageName] = "unknown-messageName",
        };

        // when
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            "receive-dead-letter-unknown",
            "{}"u8.ToArray(),
            publisherHeaders: headers,
            nativeDeadLetter: true
        );

        // then
        run.Client.DeadLetters.Should().ContainSingle().Which.Reason.Should().Be("SubscriberNotFound");
    }

    [Fact]
    public async Task receive_policy_reject_is_dead_lettered_with_receive_rejected_reason()
    {
        // given
        var middleware = new RecordingReceiveMiddleware
        {
            Behavior = (context, _) =>
            {
                context.Reject("envelope-defect", new MessageDeserializationException("bad envelope"));
                return ValueTask.CompletedTask;
            },
        };

        // when
        await using var run = await _RunReceiveDeliveryAsync(
            middleware,
            "receive-dead-letter-reject",
            "{}"u8.ToArray(),
            nativeDeadLetter: true
        );

        // then — an explicit reject keeps its reason whatever cause the middleware attached
        var (reason, description) = run.Client.DeadLetters.Should().ContainSingle().Subject;
        reason.Should().Be("ReceiveRejected");
        description.Should().Be("bad envelope");
    }

    [Fact]
    public async Task receive_dead_letter_description_is_capped_because_brokers_keep_it_as_a_property()
    {
        // given
        var middleware = new RecordingReceiveMiddleware
        {
            Behavior = (context, _) =>
            {
                context.Reject("envelope-defect", new InvalidOperationException(new string('x', 5000)));
                return ValueTask.CompletedTask;
            },
        };

        // when
        await using var run = await _RunReceiveDeliveryAsync(
            middleware,
            "receive-dead-letter-cap",
            "{}"u8.ToArray(),
            nativeDeadLetter: true
        );

        // then
        run.Client.DeadLetters.Should().ContainSingle().Which.Description.Should().HaveLength(1024);
    }

    [Fact]
    public async Task receive_poison_is_rejected_for_redelivery_when_dead_lettering_fails()
    {
        // given / when
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            "receive-dead-letter-throws",
            "{invalid"u8.ToArray(),
            nativeDeadLetter: true,
            deadLetterThrows: true
        );

        // then — the poison row is stored, so the redelivery commits instead of dead-lettering twice
        run.Storage.ReceivedExceptionRows.Should().ContainSingle();
        run.Client.RejectCount.Should().Be(1);
        run.Client.CommitCount.Should().Be(0);
    }

    [Fact]
    public async Task receive_middleware_fault_is_dead_lettered_with_receive_failed_reason()
    {
        // given
        var middleware = new RecordingReceiveMiddleware
        {
            Behavior = (_, _) => throw new InvalidOperationException("signature=secret-value"),
        };

        // when
        await using var run = await _RunReceiveDeliveryAsync(
            middleware,
            "receive-dead-letter-fault",
            "{}"u8.ToArray(),
            nativeDeadLetter: true
        );

        // then — only the exception type leaves the process, since a middleware message can echo header values
        var (reason, description) = run.Client.DeadLetters.Should().ContainSingle().Subject;
        reason.Should().Be("ReceiveFailed");
        description.Should().Be(nameof(InvalidOperationException));
    }

    [Fact]
    public async Task receive_poison_redelivery_already_recorded_terminal_is_committed_not_dead_lettered_again()
    {
        // given — the first delivery stored the poison row and dead-lettered
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            "receive-dead-letter-redelivery",
            "{invalid"u8.ToArray(),
            nativeDeadLetter: true
        );
        run.Client.DeadLetters.Should().ContainSingle();

        // when — the broker redelivers the same message
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = "receive-dead-letter-redelivery",
            [Headers.MessageName] = "ready-messageName",
        };
        await run.Client.OnMessageCallback!(new TransportMessage(headers, "{invalid"u8.ToArray()), null);

        // then — one copy in the dead-letter destination per poisoned message
        run.Client.DeadLetters.Should().ContainSingle();
        run.Client.CommitCount.Should().Be(1);
    }

    [Fact]
    public async Task receive_poison_is_counted_once_as_a_failed_on_arrival_inbox_terminal()
    {
        // given
        using var terminal = new InboxTerminalRecorder();
        using var consumeTerminal = new ConsumeTerminalRecorder();
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = "receive-terminal-poison",
            [Headers.MessageName] = "ready-messageName",
            [Headers.TenantId] = terminal.RunTenant,
        };

        // when — the delivery stores the poison row
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            "receive-terminal-poison",
            "{invalid"u8.ToArray(),
            publisherHeaders: headers,
            configureServices: InboxTerminalRecorder.UseRunTag
        );

        // then — the consumer is this class's own, so no test running beside it shares its measurements
        var row = run.Storage.ReceivedExceptionRows.Should().ContainSingle().Subject;
        var consumer = row.Origin.Headers[Headers.ConsumerIdentity]!;
        terminal.Outcomes.Should().Equal(nameof(InboxMetricOutcome.FailedOnArrival));
        consumeTerminal
            .Of(consumer)
            .Should()
            .Equal(
                (LaneTagEnricher.ToTagValues(MessageLane.Bus).Lane, typeof(MessageDeserializationException).FullName)
            );

        // and when — the broker redelivers it, and the stored row refuses the second write
        await run.Client.OnMessageCallback!(new TransportMessage(headers, "{invalid"u8.ToArray()), null);

        // then — still one give-up for the message
        terminal.Outcomes.Should().Equal(nameof(InboxMetricOutcome.FailedOnArrival));
        consumeTerminal.Of(consumer).Should().ContainSingle();
    }

    [Fact]
    public async Task receive_redelivery_of_an_admitted_message_failing_the_contract_check_is_committed_as_a_duplicate()
    {
        // given - the first delivery was admitted to the inbox; its acknowledgement was lost
        TerminalMessageInfo? exhausted = null;
        var circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        circuitBreaker.TryAcquireHalfOpenProbe(Arg.Any<string>()).Returns(1L);
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            "admitted-redelivery",
            "{}"u8.ToArray(),
            onTerminal: (info, _) =>
            {
                exhausted = info;
                return Task.CompletedTask;
            },
            circuitBreaker: circuitBreaker,
            nativeDeadLetter: true
        );
        run.Storage.Admissions.Should().ContainSingle();

        // when - a node still on the previous contract version receives the redelivery
        await run.Client.OnMessageCallback!(
            new TransportMessage(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [Headers.MessageId] = "admitted-redelivery",
                    [Headers.MessageName] = "ready-messageName",
                    [Headers.ContractVersion] = "2",
                },
                "{}"u8.ToArray()
            ),
            null
        );

        // then - work that already ran is not poison
        run.Client.CommitCount.Should().Be(2);
        run.Client.RejectCount.Should().Be(0);
        run.Client.DeadLetters.Should().BeEmpty();
        run.Storage.ReceivedExceptionRows.Should().BeEmpty();
        exhausted.Should().BeNull();
        await circuitBreaker
            .DidNotReceive()
            .ReportFailureAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<Exception>(), Arg.Any<CancellationToken>());
        circuitBreaker.Received(1).ReleaseHalfOpenProbe(Arg.Any<string>(), 1L);
    }

    [Fact]
    public async Task receive_redelivery_of_an_admitted_request_failing_the_contract_check_sends_no_fault()
    {
        // given - an admitted request whose acknowledgement was lost
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 2, 12, 0, 0, TimeSpan.Zero));
        var replies = new Tests.RequestReply.RecordingReplyTransport();
        var headers = _RequestHeaders(clock.GetUtcNow().AddSeconds(30));
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            "admitted-request-redelivery",
            "{}"u8.ToArray(),
            publisherHeaders: headers,
            configureServices: services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<IReplyTransport>(replies);
            },
            lane: MessageLane.Queue,
            queueResponder: true
        );
        run.Storage.Admissions.Should().ContainSingle();

        // when
        var redelivered = new Dictionary<string, string?>(headers, StringComparer.Ordinal)
        {
            [Headers.MessageId] = "admitted-request-redelivery",
            [Headers.MessageName] = "ready-messageName",
            [Headers.ContractVersion] = "2",
        };
        await run.Client.OnMessageCallback!(new TransportMessage(redelivered, "{}"u8.ToArray()), null);

        // then - the caller is answered by the admitted attempt, never by a fault for its redelivery
        run.Client.CommitCount.Should().Be(2);
        run.Storage.ReceivedExceptionRows.Should().BeEmpty();
        replies.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task receive_contract_mismatch_without_an_admitted_inbox_row_is_still_poison()
    {
        // when - the first delivery of the message already fails the contract check
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            "never-admitted",
            "{}"u8.ToArray(),
            publisherHeaders: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.ContractVersion] = "2",
            },
            nativeDeadLetter: true
        );

        // then
        run.Storage.Admissions.Should().BeEmpty();
        run.Storage.ReceivedExceptionRows.Should().ContainSingle();
        run.Client.DeadLetters.Should().ContainSingle();
    }

    [Fact]
    public async Task receive_redelivery_takes_the_poison_path_when_the_admitted_inbox_lookup_fails()
    {
        // given - an admitted message, then a storage that cannot answer whether it was admitted
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            "admitted-lookup-fails",
            "{}"u8.ToArray(),
            nativeDeadLetter: true
        );
        run.Storage.AdmissionLookupFailure = new InvalidOperationException("storage unavailable");

        // when
        await run.Client.OnMessageCallback!(
            new TransportMessage(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [Headers.MessageId] = "admitted-lookup-fails",
                    [Headers.MessageName] = "ready-messageName",
                    [Headers.ContractVersion] = "2",
                },
                "{}"u8.ToArray()
            ),
            null
        );

        // then - an unanswered lookup keeps the delivery's evidence rather than dropping it
        run.Storage.ReceivedExceptionRows.Should().ContainSingle();
        run.Client.DeadLetters.Should().ContainSingle();
        run.Client.RejectCount.Should().Be(0);
    }

    [Fact]
    public async Task receive_policy_reject_of_an_admitted_message_keeps_its_poison_evidence()
    {
        // given - the message was admitted; then a receive middleware rejects a copy with the same id
        var middleware = new RecordingReceiveMiddleware();
        await using var run = await _RunReceiveDeliveryAsync(
            middleware,
            "admitted-then-rejected",
            "{}"u8.ToArray(),
            nativeDeadLetter: true
        );
        run.Storage.Admissions.Should().ContainSingle();
        middleware.Behavior = (context, _) =>
        {
            context.Reject("signature-invalid", new InvalidOperationException("signature mismatch"));
            return ValueTask.CompletedTask;
        };

        // when
        await run.Client.OnMessageCallback!(
            new TransportMessage(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [Headers.MessageId] = "admitted-then-rejected",
                    [Headers.MessageName] = "ready-messageName",
                },
                "{}"u8.ToArray()
            ),
            null
        );

        // then - the middleware's verdict leaves evidence even though the id matches admitted work
        run.Storage.AdmissionLookups.Should().Be(0);
        run.Storage.ReceivedExceptionRows.Should().ContainSingle();
        run.Client.DeadLetters.Should().ContainSingle().Which.Reason.Should().Be("ReceiveRejected");
    }

    [Theory]
    [InlineData("message-id")]
    [InlineData("tenant")]
    public async Task receive_redelivery_with_an_inadmissible_identity_header_skips_the_admitted_lookup(string header)
    {
        // given - a delivery whose message id or tenant header could never have been admitted
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal) { [Headers.ContractVersion] = "2" };
        var messageId = "inadmissible-header";
        if (string.Equals(header, "message-id", StringComparison.Ordinal))
        {
            messageId = new string('m', MessageOptions.MessageIdMaxLength + 1);
        }
        else
        {
            headers[Headers.TenantId] = new string('t', MessageOptions.TenantIdMaxLength + 1);
        }

        // when
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            messageId,
            "{}"u8.ToArray(),
            publisherHeaders: headers,
            nativeDeadLetter: true
        );

        // then - no lookup runs, and the delivery keeps the poison path
        run.Storage.AdmissionLookups.Should().Be(0);
        run.Storage.ReceivedExceptionRows.Should().ContainSingle();
        run.Client.DeadLetters.Should().ContainSingle();
    }

    [Fact]
    public async Task receive_empty_body_typed_consumer_is_deserialization_poison_untyped_passes()
    {
        await using var typed = await _RunReceiveDeliveryAsync(null, "receive-empty-typed", []);

        typed.Client.CommitCount.Should().Be(1);
        typed
            .Storage.ReceivedExceptionRows.Should()
            .ContainSingle()
            .Which.Origin.Headers[Headers.Exception]
            .Should()
            .Be(nameof(MessageDeserializationException));
    }

    [Fact]
    public async Task receive_poison_data_uri_respects_the_cap()
    {
        // Cap 16 bytes: 8-byte body stores whole; 40-byte body (past cap, <= 4x) truncates with a marker;
        // 200-byte body (> 4x cap) omits the body entirely.
        await using var whole = await _RunReceiveDeliveryAsync(
            null,
            "poison-whole",
            "aaaaaaaa"u8.ToArray(),
            configureOptions: options => options.MaxPoisonEnvelopeBytes = 16
        );

        var wholeRow = whole.Storage.ReceivedExceptionRows.Should().ContainSingle().Subject;
        var wholeDataUri = (string?)wholeRow.Origin.Value;
        wholeDataUri.Should().StartWith("data:UnknownType;base64,").And.NotContain("truncated");

        await using var truncated = await _RunReceiveDeliveryAsync(
            null,
            "poison-truncated",
            new byte[40],
            configureOptions: options => options.MaxPoisonEnvelopeBytes = 16
        );

        var truncatedRow = truncated.Storage.ReceivedExceptionRows.Should().ContainSingle().Subject;
        ((string?)truncatedRow.Origin.Value).Should().StartWith("data:UnknownType;truncated;base64,");

        await using var omitted = await _RunReceiveDeliveryAsync(
            null,
            "poison-omitted",
            new byte[200],
            configureOptions: options => options.MaxPoisonEnvelopeBytes = 16
        );

        var omittedRow = omitted.Storage.ReceivedExceptionRows.Should().ContainSingle().Subject;
        omittedRow.Origin.Value.Should().BeNull("far past the cap the body is omitted entirely");
    }

    // --- Inbox admission back-off ------------------------------------------------------------------------

    [Fact]
    public async Task inbox_admission_retries_a_failing_store_write_before_the_delivery_is_settled()
    {
        // when: the store fails twice, inside the in-process retry budget
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            "admission-blip",
            "{}"u8.ToArray(),
            admissionFailures: 2
        );

        // then: the third write wins, so the broker never sees the blip
        run.Storage.Admissions.Should().HaveCount(3);
        run.Client.CommitCount.Should().Be(1);
        run.Client.RejectCount.Should().Be(0);
        run.Storage.DispatchedOrigins.Should().ContainSingle();
    }

    [Fact]
    public async Task inbox_admission_hands_the_delivery_back_with_a_delay_when_the_store_stays_down()
    {
        // when: every write of the first try and its retries fails
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            "admission-outage",
            "{}"u8.ToArray(),
            admissionFailures: 1 + RedeliveryBackoff.AdmissionRetries
        );

        // then: the delivery goes back to the broker, but not for an immediate redelivery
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
        // given: a first delivery the store could not take in
        const int failingWrites = 1 + RedeliveryBackoff.AdmissionRetries;
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            "admission-escalation-1",
            "{}"u8.ToArray(),
            admissionFailures: failingWrites
        );

        // when: a second delivery fails too, then a third is taken in, then a fourth fails
        run.Storage.FailNextAdmissions(failingWrites);
        await _DeliverAsync(run.Client, _ReadyTransport("admission-escalation-2"), run.BackoffClock);
        await _DeliverAsync(run.Client, _ReadyTransport("admission-escalation-3"), run.BackoffClock);
        run.Storage.FailNextAdmissions(failingWrites);
        await _DeliverAsync(run.Client, _ReadyTransport("admission-escalation-4"), run.BackoffClock);

        // then: about 1 s, then about 2 s, then about 1 s again
        run.Client.RedeliveryDelays.Should().HaveCount(3);
        var delays = run.Client.RedeliveryDelays.ToArray();
        delays[0].Should().BeCloseTo(TimeSpan.FromSeconds(0.875), TimeSpan.FromSeconds(0.125));
        delays[1].Should().BeCloseTo(TimeSpan.FromSeconds(1.75), TimeSpan.FromSeconds(0.25));
        delays[2].Should().BeCloseTo(TimeSpan.FromSeconds(0.875), TimeSpan.FromSeconds(0.125));
        run.Client.CommitCount.Should().Be(1);
    }

    [Fact]
    public async Task failed_inbox_admission_reports_to_the_consumer_circuit()
    {
        // given
        var circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        circuitBreaker.TryAcquireHalfOpenProbe(Arg.Any<string>()).Returns(1L);

        // when
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            "admission-circuit",
            "{}"u8.ToArray(),
            circuitBreaker: circuitBreaker,
            admissionFailures: 1 + RedeliveryBackoff.AdmissionRetries
        );

        // then: the failure counts once, and the report owns the probe, so it is not released as well
        await circuitBreaker
            .Received(1)
            .ReportPreHandlerFailureAsync(
                $"{MessageLane.Bus:D}:{BootstrapReadyConsumer.Identity}",
                Arg.Any<TimeoutException>(),
                1L,
                Arg.Any<CancellationToken>()
            );
        circuitBreaker.DidNotReceive().ReleaseHalfOpenProbe(Arg.Any<string>(), Arg.Any<long>());
        run.Client.RedeliveryDelays.Should().ContainSingle();
    }

    [Fact]
    public async Task delivery_refused_by_a_busy_half_open_probe_is_handed_back_with_a_delay()
    {
        // given: the circuit's one half-open probe is already out
        var circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        circuitBreaker.TryAcquireHalfOpenProbe(Arg.Any<string>()).Returns((long?)null);

        // when
        await using var run = await _RunReceiveDeliveryAsync(
            null,
            "probe-busy",
            "{}"u8.ToArray(),
            circuitBreaker: circuitBreaker
        );

        // then
        run.Storage.Admissions.Should().BeEmpty();
        run.Client.RedeliveryDelays.Should()
            .ContainSingle()
            .Which.Should()
            .BeCloseTo(TimeSpan.FromSeconds(0.875), TimeSpan.FromSeconds(0.125));
    }

    private static TransportMessage _ReadyTransport(string messageId)
    {
        return new TransportMessage(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = messageId,
                [Headers.MessageName] = "ready-messageName",
            },
            "{}"u8.ToArray()
        );
    }

    /// <summary>Runs one delivery through the client's callback, advancing the back-off clock until it settles.</summary>
    private static async Task _DeliverAsync(
        IConsumerClient client,
        TransportMessage transport,
        TimerSignalingFakeTimeProvider clock
    )
    {
        var delivery = client.OnMessageCallback!(transport, null);
        while (!delivery.IsCompleted)
        {
            // Each back-off wait arms its timer after the delivery decides to wait, so an advance only counts once
            // that timer exists; one step past the longest back-off (about 2.5 s) fires it.
            _ = await Task.WhenAny(delivery, clock.WaitForTimerAsync(TestContext.Current.CancellationToken));
            if (delivery.IsCompleted)
            {
                break;
            }

            clock.Advance(TimeSpan.FromSeconds(5));
        }

        await delivery;
    }

    private ConsumerRegister _CreateRegister()
    {
        // The register is used after the helper returns; its short-lived provider owns no
        // transport resources in these gate-only scenarios.
        var provider = _CreateProvider();
        return (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
    }

    private static object _CreateHandle(Type handleType)
    {
        var handle = Activator.CreateInstance(handleType, nonPublic: true)!;
        handleType.GetProperty("Logger")!.SetValue(handle, NullLogger<ConsumerRegister>.Instance);
#pragma warning disable CA2000 // The GroupHandle owns the source once it is assigned.
        handleType.GetProperty("Cts")!.SetValue(handle, new CancellationTokenSource());
#pragma warning restore CA2000
        handleType.GetProperty("SubscriptionName")!.SetValue(handle, "payments");
        handleType.GetProperty("ConsumerTasks")!.SetValue(handle, new ConcurrentBag<Task>());
        return handle;
    }

    private static bool _GetIsPaused(Type handleType, object handle)
    {
        return (bool)handleType.GetProperty("IsPaused")!.GetValue(handle)!;
    }

    private static async ValueTask _InvokePauseAsync(ConsumerRegister register, object handle, long epoch)
    {
        var method = typeof(ConsumerRegister).GetMethod(
            "_PauseSubscriptionAsync",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;
        await (ValueTask)method.Invoke(register, [handle, epoch])!;
    }

    private static async ValueTask _InvokeResumeAsync(ConsumerRegister register, object handle, long epoch)
    {
        var method = typeof(ConsumerRegister).GetMethod(
            "_ApplySubscriptionIntentAsync",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;
        await (ValueTask)method.Invoke(register, [handle, false, epoch])!;
    }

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

        // Run service overrides AFTER AddHeadlessMessaging so test-supplied registrations (e.g. a fake
        // IConsumerClientFactory) win last-writer-wins over the InMemory transport's defaults. Consumer
        // registration belongs in configureMessaging via setup.AddConsumer, which runs inside the callback.
        configureServices?.Invoke(services);

        if (circuitBreakerStateManager is not null)
        {
            services.AddSingleton(circuitBreakerStateManager);
        }

        return services.BuildServiceProvider();
    }

    private static void _AttachInboxProcessor(
        IServiceProvider provider,
        ConsumerRegister register,
        IConsumerClient client,
        IDispatcher dispatcher,
        Headless.Messaging.IMessageSerializer serializer,
        Headless.Messaging.Persistence.IDataStorage? storage = null,
        object? clientHandle = null,
        ConsumerSubscriptionKey? groupKey = null
    )
    {
        var handleType = typeof(ConsumerRegister).GetNestedType("SubscriptionHandle", BindingFlags.NonPublic)!;
        typeof(ConsumerRegister)
            .GetMethod(
                "_RegisterMessageProcessor",
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                binder: null,
                types:
                [
                    typeof(IConsumerClient),
                    typeof(ConsumerSubscriptionKey),
                    handleType,
                    typeof(CancellationToken),
                ],
                modifiers: null
            )!
            .Invoke(
                register,
                [
                    client,
                    groupKey ?? new ConsumerSubscriptionKey(BootstrapReadyConsumer.Identity, MessageLane.Bus),
                    clientHandle ?? _CreateHandle(handleType),
                    CancellationToken.None,
                ]
            );

        foreach (
            var (fieldName, value) in new (string FieldName, object Value)[]
            {
                ("_selector", provider.GetRequiredService<MethodMatcherCache>()),
                ("_dispatcher", dispatcher),
                ("_serializer", serializer),
                ("_storage", storage ?? provider.GetRequiredService<Headless.Messaging.Persistence.IDataStorage>()),
                ("_subscribeInvoker", provider.GetRequiredService<ISubscribeInvoker>()),
            }
        )
        {
            typeof(ConsumerRegister)
                .GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)!
                .SetValue(register, value);
        }
    }

    [BusConsumer(Identity)]
    private sealed class BootstrapReadyConsumer : IConsume<BootstrapReadyMessage>
    {
        public const string Identity = "tests.consumer-register.ready";

        public ValueTask ConsumeAsync(
            ConsumeContext<BootstrapReadyMessage> context,
            CancellationToken cancellationToken
        )
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed record BootstrapReadyMessage;

    [QueueConsumer(Identity)]
    private sealed class PlainQueueConsumer : IConsume<BootstrapReadyMessage>
    {
        public const string Identity = "tests.consumer-register.queue";

        public ValueTask ConsumeAsync(
            ConsumeContext<BootstrapReadyMessage> context,
            CancellationToken cancellationToken
        )
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed record BootstrapReadyReply;

    private sealed class QueueResponder : IRespond<BootstrapReadyMessage, BootstrapReadyReply>
    {
        public const string Identity = "tests.consumer-register.queue-responder";

        public ValueTask<BootstrapReadyReply> RespondAsync(
            ConsumeContext<BootstrapReadyMessage> context,
            CancellationToken cancellationToken
        )
        {
            return ValueTask.FromResult(new BootstrapReadyReply());
        }
    }

    private sealed class QueueResponderModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog)
        {
            catalog.AddQueueResponder<QueueResponder, BootstrapReadyMessage, BootstrapReadyReply>(
                QueueResponder.Identity,
                static (_, _, _) => ValueTask.CompletedTask
            );
        }
    }

    private sealed class QueueOnlyConsumer : IConsume<QueueOnlyMessage>
    {
        public ValueTask ConsumeAsync(ConsumeContext<QueueOnlyMessage> context, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed record QueueOnlyMessage;

    private enum StartupBoundary
    {
        FactoryCreation,
        FetchMessageNames,
        Subscribe,
    }

    private async Task _AssertStartupCancellationAsync(StartupBoundary boundary)
    {
        var factory = new BlockingStartupConsumerClientFactory(boundary);

        await using var provider = _CreateProvider(
            configureMessaging: setup =>
            {
                setup.AddConsumer<BootstrapReadyConsumer>();
            },
            configureServices: services =>
            {
                services.ConfigureMessaging(messaging => messaging.Message<BootstrapReadyMessage>("ready-messageName"));
                services.AddSingleton<IConsumerClientFactory>(factory);
                services.AddSingleton<BootstrapReadyConsumer>();
            }
        );

        var register = (ConsumerRegister)provider.GetRequiredService<IConsumerRegister>();
        using var hostCts = new CancellationTokenSource();
        var startTask = register.StartAsync(hostCts.Token).AsTask();

        await factory.WaitUntilBlockedAsync(AbortToken);
        await hostCts.CancelAsync();

        var act = async () => await startTask.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await _WaitUntilAsync(
            () =>
                (int)
                    typeof(ConsumerRegister)
                        .GetField("_state", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)!
                        .GetValue(register)! == 4,
            AbortToken
        );
    }

    private sealed class BlockingStartupConsumerClientFactory(StartupBoundary boundary) : IConsumerClientFactory
    {
        private readonly TaskCompletionSource _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _createCount;

        public async Task<IConsumerClient> CreateAsync(
            ConsumerClientRequest request,
            CancellationToken cancellationToken = default
        )
        {
            var createCount = Interlocked.Increment(ref _createCount);

            if (boundary == StartupBoundary.FactoryCreation)
            {
                _blocked.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            if (createCount == 1)
            {
                return new BoundaryConsumerClient(
                    boundary == StartupBoundary.FetchMessageNames ? _BlockAsync : null,
                    null
                );
            }

            return new BoundaryConsumerClient(null, boundary == StartupBoundary.Subscribe ? _BlockAsync : null);
        }

        public Task WaitUntilBlockedAsync(CancellationToken cancellationToken)
        {
            return _blocked.Task.WaitAsync(cancellationToken);
        }

        private async ValueTask _BlockAsync(CancellationToken cancellationToken)
        {
            _blocked.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class BoundaryConsumerClient(
        Func<CancellationToken, ValueTask>? fetch,
        Func<CancellationToken, ValueTask>? subscribe
    ) : IConsumerClient
    {
        public BrokerAddress BrokerAddress => new("test", "boundary");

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

        public async ValueTask<ICollection<string>> FetchMessageNamesAsync(
            IEnumerable<string> messageNames,
            CancellationToken cancellationToken = default
        )
        {
            if (fetch is not null)
            {
                await fetch(cancellationToken);
            }

            return messageNames.ToArray();
        }

        public async ValueTask SubscribeAsync(
            IEnumerable<string> messageNames,
            CancellationToken cancellationToken = default
        )
        {
            if (subscribe is not null)
            {
                await subscribe(cancellationToken);
            }
        }

        public ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            return new(Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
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

    private sealed class SequencedConsumerClientFactory(params IConsumerClient[] clients) : IConsumerClientFactory
    {
        private readonly Queue<IConsumerClient> _clients = new(clients);

        public Task<IConsumerClient> CreateAsync(
            ConsumerClientRequest request,
            CancellationToken cancellationToken = default
        )
        {
            if (_clients.Count == 0)
            {
                throw new InvalidOperationException("No consumer clients left in the factory sequence.");
            }

            return Task.FromResult(_clients.Dequeue());
        }
    }

    private sealed class MetadataConsumerClient : IConsumerClient
    {
        public BrokerAddress BrokerAddress => new("test", "metadata");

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

        public ValueTask<ICollection<string>> FetchMessageNamesAsync(
            IEnumerable<string> messageNames,
            CancellationToken cancellationToken = default
        )
        {
            return ValueTask.FromResult<ICollection<string>>(messageNames.ToArray());
        }

        public ValueTask SubscribeAsync(IEnumerable<string> messageNames, CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken)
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

    private sealed class InboxConsumerClient : IConsumerClient
    {
        private int _commitCount;
        private int _rejectCount;

        public int CommitCount => Volatile.Read(ref _commitCount);

        public int RejectCount => Volatile.Read(ref _rejectCount);

        // Off, the client behaves like a transport without a dead-letter destination: dead-lettering commits.
        public bool NativeDeadLetter { get; init; }

        public bool DeadLetterThrows { get; init; }

        public List<(string Reason, string? Description)> DeadLetters { get; } = [];

        public BrokerAddress BrokerAddress => new("test", "inbox");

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

        public ValueTask<ICollection<string>> FetchMessageNamesAsync(
            IEnumerable<string> messageNames,
            CancellationToken cancellationToken = default
        ) => ValueTask.FromResult<ICollection<string>>(messageNames.ToArray());

        public ValueTask SubscribeAsync(
            IEnumerable<string> messageNames,
            CancellationToken cancellationToken = default
        ) => ValueTask.CompletedTask;

        public ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask CommitAsync(object? sender, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _commitCount);
            return ValueTask.CompletedTask;
        }

        public ValueTask RejectAsync(object? sender, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _rejectCount);
            return ValueTask.CompletedTask;
        }

        public ConcurrentQueue<TimeSpan> RedeliveryDelays { get; } = new();

        // Records the delay the core asked for and rejects at once, like a transport whose broker delays redelivery.
        public ValueTask RejectAsync(object? sender, TimeSpan redeliveryDelay, CancellationToken cancellationToken)
        {
            RedeliveryDelays.Enqueue(redeliveryDelay);
            return RejectAsync(sender, CancellationToken.None);
        }

        public ValueTask DeadLetterAsync(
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

            if (DeadLetterThrows)
            {
                throw new InvalidOperationException("broker unavailable");
            }

            lock (DeadLetters)
            {
                DeadLetters.Add((reason, description));
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask PauseAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask ResumeAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StartupControlledConsumerClient : IConsumerClient
    {
        private readonly TaskCompletionSource _listeningEntered = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public BrokerAddress BrokerAddress => new("test", "startup");

        public TimeSpan? ListeningTimeout { get; private set; }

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

        public ValueTask<ICollection<string>> FetchMessageNamesAsync(
            IEnumerable<string> messageNames,
            CancellationToken cancellationToken = default
        )
        {
            return ValueTask.FromResult<ICollection<string>>(messageNames.ToArray());
        }

        public ValueTask SubscribeAsync(IEnumerable<string> messageNames, CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public async ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            ListeningTimeout = timeout;
            _listeningEntered.TrySetResult();
            await _ready.Task.WaitAsync(cancellationToken);
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        public async Task WaitUntilListeningEnteredAsync(CancellationToken cancellationToken)
        {
            await _listeningEntered.Task.WaitAsync(cancellationToken);
        }

        public ValueTask WaitUntilReadyAsync(CancellationToken cancellationToken = default)
        {
            return new ValueTask(_ready.Task.WaitAsync(cancellationToken));
        }

        public void SignalReady()
        {
            _ready.TrySetResult();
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

        private readonly TaskCompletionSource _disposalEntered = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        private TaskCompletionSource? _disposalGate;
        private int _disposed;

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        /// <summary>Makes the next disposal wait until <see cref="ReleaseDisposal"/>.</summary>
        public void HoldDisposal()
        {
            _disposalGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void ReleaseDisposal()
        {
            _disposalGate?.TrySetResult();
        }

        public async Task WaitUntilDisposalEnteredAsync(CancellationToken cancellationToken)
        {
            await _disposalEntered.Task.WaitAsync(cancellationToken);
        }

        public async ValueTask DisposeAsync()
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

    private sealed class ReadyListeningConsumerClient : IConsumerClient
    {
        public int ResumeCount => Volatile.Read(ref _resumeCount);

        private int _resumeCount;

        public BrokerAddress BrokerAddress => new("test", "ready");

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

        public ValueTask<ICollection<string>> FetchMessageNamesAsync(
            IEnumerable<string> messageNames,
            CancellationToken cancellationToken = default
        )
        {
            return ValueTask.FromResult<ICollection<string>>(messageNames.ToArray());
        }

        public ValueTask SubscribeAsync(IEnumerable<string> messageNames, CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask WaitUntilReadyAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public async ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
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
            Interlocked.Increment(ref _resumeCount);
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class PostStartupFailingConsumerClient : IConsumerClient
    {
        private readonly TaskCompletionSource _failure = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public BrokerAddress BrokerAddress => new("test", "failing");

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

        public ValueTask<ICollection<string>> FetchMessageNamesAsync(
            IEnumerable<string> messageNames,
            CancellationToken cancellationToken = default
        )
        {
            return ValueTask.FromResult<ICollection<string>>(messageNames.ToArray());
        }

        public ValueTask SubscribeAsync(IEnumerable<string> messageNames, CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask WaitUntilReadyAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public async ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            await _failure.Task.WaitAsync(cancellationToken);
        }

        public void Fail(Exception exception)
        {
            _failure.TrySetException(exception);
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
            _failure.TrySetCanceled();

            return ValueTask.CompletedTask;
        }
    }

    private static async Task _WaitUntilAsync(Func<bool> predicate, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));

        while (!predicate())
        {
            await Task.Delay(10, timeoutCts.Token).ConfigureAwait(false);
        }
    }
}
