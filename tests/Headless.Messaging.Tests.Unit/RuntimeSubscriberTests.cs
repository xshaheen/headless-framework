using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tests.Helpers;

#pragma warning disable IDE0060 // Remove unused parameter
namespace Tests;

public sealed class RuntimeSubscriberTests : TestBase
{
    [Fact]
    public void runtime_registry_uses_the_bus_lane_for_names_descriptors_and_invoker_identity()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging =>
            messaging.Message(SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.message"), MessageLanes.Bus)
        );
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });

        using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<IRuntimeConsumerRegistry>();
        var handler = new NamedRuntimeHandler();

        var result = registry.Register(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.message"),
            handler.HandleAsync
        );

        result.Lane.Should().Be(MessageLane.Bus);
        result.MessageName.Should().Be("runtime.message");
        registry.GetDescriptors().Should().ContainSingle().Which.Lane.Should().Be(MessageLane.Bus);
        registry
            .TryGetInvoker(result.MessageName, result.Identity, result.HandlerId, MessageLane.Bus, out _)
            .Should()
            .BeTrue();
        registry
            .TryGetInvoker(result.MessageName, result.Identity, result.HandlerId, MessageLane.Queue, out _)
            .Should()
            .BeFalse();
    }

    [Fact]
    public async Task should_resolve_default_runtime_subscription_metadata_for_named_handler()
    {
        await using var provider = _CreateProvider();
        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();

        var handler = provider.GetRequiredService<NamedRuntimeHandler>();

        var handle = await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.message"),
            handler.HandleAsync,
            cancellationToken: AbortToken
        );

        handle.IsAttached.Should().BeTrue();
        handle.MessageName.Should().Be("runtime.message");
        handle
            .HandlerId.Should()
            .Be(
                MessagingConventions.GetDefaultRuntimeHandlerId(
                    typeof(NamedRuntimeHandler),
                    nameof(NamedRuntimeHandler.HandleAsync),
                    typeof(RuntimeMessage)
                )
            );
        handle.Identity.Should().Be(MessagingConventions.NormalizeSegment(handle.HandlerId));
        handle.SubscriptionId.Should().NotBeNullOrEmpty();

        await handle.DisposeAsync();

        handle.IsAttached.Should().BeFalse();
    }

    [Fact]
    public async Task should_fail_fast_for_anonymous_runtime_handlers_without_explicit_handler_id()
    {
        await using var provider = _CreateProvider();
        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();

        var act = () =>
            runtimeSubscriber
                .SubscribeAsync<RuntimeMessage>(
                    SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.message"),
                    (_, _, _) => ValueTask.FromResult(Result.Success),
                    cancellationToken: AbortToken
                )
                .AsTask();

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*Runtime subscriptions require a deterministic handler identity*");
    }

    [Fact]
    public async Task should_ignore_or_replace_duplicate_runtime_subscriptions_explicitly()
    {
        await using var provider = _CreateProvider();
        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var cache = provider.GetRequiredService<MethodMatcherCache>();
        var firstHandler = provider.GetRequiredService<NamedRuntimeHandler>();
        var secondHandler = provider.GetRequiredService<AlternateNamedRuntimeHandler>();

        var first = await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.duplicate"),
            firstHandler.HandleAsync,
            new RuntimeSubscriptionOptions { Identity = "runtime.group" },
            AbortToken
        );

        var ignored = await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.duplicate"),
            secondHandler.HandleAsync,
            new RuntimeSubscriptionOptions
            {
                Identity = "runtime.group",
                DuplicateBehavior = RuntimeSubscriptionDuplicateBehavior.Ignore,
            },
            AbortToken
        );

        ignored.IsAttached.Should().BeFalse();

        var replaced = await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.duplicate"),
            secondHandler.HandleAsync,
            new RuntimeSubscriptionOptions
            {
                Identity = "runtime.group",
                DuplicateBehavior = RuntimeSubscriptionDuplicateBehavior.Replace,
            },
            AbortToken
        );

        cache.GetCandidatesBySubscriptionName();
        cache.TryGetMessageNameExecutor("runtime.duplicate", "runtime.group", out var descriptor).Should().BeTrue();
        descriptor.Should().NotBeNull();
        descriptor!.HandlerId.Should().Be(replaced.HandlerId);
        // A runtime subscription is consumed through the binding captured from its type argument.
        descriptor.MessageBinding.Should().BeSameAs(ConsumeMessageBinding.For<RuntimeMessage>());

        await first.DisposeAsync();
        await replaced.DisposeAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_keep_descriptor_and_invoker_visible_throughout_replace(bool sameHandlerId)
    {
        // given — observe the lock-free registry snapshot during the replace log event, which sits right between
        // remove and add whenever replacement publishes two snapshots instead of one.
        const string messageName = "runtime.atomic-replace";
        const string identity = "runtime.atomic-group";
        const string sharedHandlerId = "runtime.shared-handler";

        IRuntimeConsumerRegistry? registry = null;
        string? firstHandlerId = null;
        string? secondHandlerId = null;
        var replaceLogsObserved = 0;
        var descriptorVisibleDuringReplace = false;
        var invokerVisibleDuringReplace = false;

        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.AddProvider(LoggerProvider);
            builder.AddProvider(
                new CallbackLoggerProvider(eventId =>
                {
                    if (eventId.Id != 3103 || registry is null)
                    {
                        return;
                    }

                    replaceLogsObserved++;
                    descriptorVisibleDuringReplace = registry
                        .GetDescriptors()
                        .Any(d =>
                            string.Equals(d.MessageName, messageName, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(d.SubscriptionName, identity, StringComparison.Ordinal)
                        );
                    invokerVisibleDuringReplace =
                        (
                            firstHandlerId is not null
                            && registry.TryGetInvoker(messageName, identity, firstHandlerId, MessageLane.Bus, out _)
                        )
                        || (
                            secondHandlerId is not null
                            && registry.TryGetInvoker(messageName, identity, secondHandlerId, MessageLane.Bus, out _)
                        );
                })
            );
            builder.SetMinimumLevel(LogLevel.Debug);
        });
        services.AddSingleton<NamedRuntimeHandler>();
        services.AddSingleton<AlternateNamedRuntimeHandler>();
        services.AddHeadlessMessaging(options =>
        {
            options.UseInMemory();
            options.UseProcessLocalInMemoryStorage();
        });

        await using var provider = services.BuildServiceProvider();
        registry = provider.GetRequiredService<IRuntimeConsumerRegistry>();
        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var firstHandler = provider.GetRequiredService<NamedRuntimeHandler>();
        var secondHandler = provider.GetRequiredService<AlternateNamedRuntimeHandler>();

        var first = await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>(messageName),
            firstHandler.HandleAsync,
            new RuntimeSubscriptionOptions { Identity = identity, HandlerId = sameHandlerId ? sharedHandlerId : null },
            AbortToken
        );
        firstHandlerId = first.HandlerId;
        secondHandlerId = sameHandlerId
            ? sharedHandlerId
            : MessagingConventions.GetDefaultRuntimeHandlerId(
                typeof(AlternateNamedRuntimeHandler),
                nameof(AlternateNamedRuntimeHandler.HandleAsync),
                typeof(RuntimeMessage)
            );

        // when
        var replaced = await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>(messageName),
            secondHandler.HandleAsync,
            new RuntimeSubscriptionOptions
            {
                Identity = identity,
                HandlerId = sameHandlerId ? sharedHandlerId : null,
                DuplicateBehavior = RuntimeSubscriptionDuplicateBehavior.Replace,
            },
            AbortToken
        );

        // then — the replace log fired and readers never observed a snapshot missing the descriptor or invoker
        replaceLogsObserved.Should().Be(1);
        descriptorVisibleDuringReplace.Should().BeTrue();
        invokerVisibleDuringReplace.Should().BeTrue();
        replaced.IsAttached.Should().BeTrue();
        replaced.SubscriptionId.Should().NotBe(first.SubscriptionId);
        replaced.HandlerId.Should().Be(secondHandlerId);
        registry.GetDescriptors().Should().ContainSingle().Which.HandlerId.Should().Be(secondHandlerId);
        registry.TryGetInvoker(messageName, identity, secondHandlerId, MessageLane.Bus, out _).Should().BeTrue();

        await first.DisposeAsync();
        await replaced.DisposeAsync();
    }

    [Theory]
    [InlineData("runtime.*")]
    [InlineData("runtime.#")]
    [InlineData("runtime created")]
    public async Task should_reject_invalid_runtime_subscription_message_names_before_registering(string messageName)
    {
        await using var provider = _CreateProvider();
        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var runtimeRegistry = provider.GetRequiredService<IRuntimeConsumerRegistry>();
        var handler = provider.GetRequiredService<NamedRuntimeHandler>();

        var act = () =>
            runtimeSubscriber
                .SubscribeAsync<RuntimeMessage>(
                    SignalTopic.FromRuntimeName<RuntimeMessage>(messageName),
                    handler.HandleAsync,
                    new RuntimeSubscriptionOptions { Identity = "runtime.invalid" },
                    AbortToken
                )
                .AsTask();

        await act.Should().ThrowAsync<ArgumentException>();
        runtimeRegistry.GetDescriptors().Should().BeEmpty();
    }

    public static TheoryData<string> InvalidRuntimeSubscriptionIdentities =>
        [
            new string('a', ConsumerMetadata.ConsumerIdentityMaxLength + 1),
            " leading.space",
            "trailing.space ",
            "bad\0identity",
            "bad\nidentity",
            "bad\uD800identity",
            "bad\uDC00identity",
        ];

    [Theory]
    [MemberData(nameof(InvalidRuntimeSubscriptionIdentities))]
    public async Task should_reject_invalid_runtime_subscription_identity_before_registering(string identity)
    {
        await using var provider = _CreateProvider();
        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var runtimeRegistry = provider.GetRequiredService<IRuntimeConsumerRegistry>();
        var handler = provider.GetRequiredService<NamedRuntimeHandler>();

        var act = () =>
            runtimeSubscriber
                .SubscribeAsync<RuntimeMessage>(
                    SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.invalid-identity"),
                    handler.HandleAsync,
                    new RuntimeSubscriptionOptions { Identity = identity },
                    AbortToken
                )
                .AsTask();

        await act.Should().ThrowAsync<ArgumentException>();
        runtimeRegistry.GetDescriptors().Should().BeEmpty();
    }

    [Fact]
    public async Task should_reject_derived_runtime_subscription_identity_exceeding_max_length_before_registering()
    {
        await using var provider = _CreateProvider();
        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var runtimeRegistry = provider.GetRequiredService<IRuntimeConsumerRegistry>();
        var handler = provider.GetRequiredService<NamedRuntimeHandler>();
        var longHandlerId = new string('h', ConsumerMetadata.ConsumerIdentityMaxLength + 1);

        var act = () =>
            runtimeSubscriber
                .SubscribeAsync<RuntimeMessage>(
                    SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.long-derived-identity"),
                    handler.HandleAsync,
                    new RuntimeSubscriptionOptions { HandlerId = longHandlerId },
                    AbortToken
                )
                .AsTask();

        await act.Should().ThrowAsync<ArgumentException>();
        runtimeRegistry.GetDescriptors().Should().BeEmpty();
    }

    [Fact]
    public async Task should_accept_runtime_subscription_identity_at_max_length_boundary()
    {
        await using var provider = _CreateProvider();
        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var handler = provider.GetRequiredService<NamedRuntimeHandler>();
        var boundaryIdentity = new string('a', ConsumerMetadata.ConsumerIdentityMaxLength);

        await using var handle = await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.boundary-identity"),
            handler.HandleAsync,
            new RuntimeSubscriptionOptions { Identity = boundaryIdentity },
            AbortToken
        );

        handle.IsAttached.Should().BeTrue();
        handle.Identity.Should().Be(boundaryIdentity);
    }

    [Fact]
    public async Task should_keep_runtime_registry_consistent_under_concurrent_subscribe_and_unsubscribe()
    {
        await using var provider = _CreateProvider();
        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var cache = provider.GetRequiredService<MethodMatcherCache>();
        var handlers = provider.GetServices<ConcurrentRuntimeHandler>().ToArray();

        var subscribeTasks = handlers.Select(
            (handler, index) =>
                runtimeSubscriber
                    .SubscribeAsync<RuntimeMessage>(
                        SignalTopic.FromRuntimeName<RuntimeMessage>($"runtime.concurrent.{index}"),
                        handler.HandleAsync,
                        new RuntimeSubscriptionOptions { Identity = "runtime.concurrent" },
                        AbortToken
                    )
                    .AsTask()
        );

        var handles = await Task.WhenAll(subscribeTasks);
        cache.GetAllMessageNames().Should().HaveCount(handlers.Length);

        await Task.WhenAll(handles.Select(handle => handle.DisposeAsync().AsTask()));

        cache.GetAllMessageNames().Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_attach_when_cancelled_in_the_moment_the_waiting_subscribe_gets_its_turn()
    {
        // Whether the cancellation or the freed lock reaches the waiting call first is up to the scheduler, so one
        // attempt could pass by luck. A cancelled call must not attach in either order.
        for (var attempt = 0; attempt < 20; attempt++)
        {
            // given
            IRuntimeSubscriber? runtimeSubscriber = null;
            Task<RuntimeSubscriptionHandle>? waiting = null;
            using var waitingCancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
            await using var provider = _CreateProvider(eventId =>
            {
                // The first call logs its attachment right before it frees the lock.
                if (eventId.Id != 3100 || waiting is not null)
                {
                    return;
                }

                waiting = runtimeSubscriber!
                    .SubscribeAsync<RuntimeMessage>(
                        SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.waiting"),
                        (_, _, _) => ValueTask.FromResult(Result.Success),
                        new RuntimeSubscriptionOptions { HandlerId = "runtime.waiting" },
                        waitingCancellation.Token
                    )
                    .AsTask();
                waitingCancellation.Cancel();
            });
            runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();

            // when
            await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
                SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.first"),
                (_, _, _) => ValueTask.FromResult(Result.Success),
                new RuntimeSubscriptionOptions { HandlerId = "runtime.first" },
                AbortToken
            );

            // then
            waiting.Should().NotBeNull();
            await FluentActions.Awaiting(() => waiting!).Should().ThrowAsync<OperationCanceledException>();
            provider
                .GetRequiredService<IRuntimeConsumerRegistry>()
                .GetDescriptors()
                .Should()
                .ContainSingle()
                .Which.MessageName.Should()
                .Be("runtime.first");
        }
    }

    [Theory]
    [InlineData(true, "workers.run", false)]
    [InlineData(true, "unrelated.alias", false)]
    [InlineData(false, "workers.run", false)]
    [InlineData(false, "WORKERS.RUN", false)]
    [InlineData(true, "workers.run", true)]
    [InlineData(false, "workers.run", true)]
    public async Task should_reject_runtime_subscription_on_excluded_bus_lane_before_registry_or_broker_mutation(
        bool useRestrictedType,
        string explicitName,
        bool useInlineSingleLane
    )
    {
        // given — QueueOnlyRuntimeMessage is Queue-only under prefix "acme"
        var consumerRegister = Substitute.For<IConsumerRegister>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging =>
        {
            if (useInlineSingleLane)
            {
                messaging.Message(
                    SignalTopic.FromRuntimeName<QueueOnlyRuntimeMessage>("workers.run"),
                    MessageLanes.Queue
                );
            }
            else
            {
                messaging.Message(
                    SignalTopic.FromRuntimeName<QueueOnlyRuntimeMessage>("workers.run"),
                    MessageLanes.Both
                );
                messaging.RestrictTo<QueueOnlyRuntimeMessage>(MessageLane.Queue);
            }
        });
        services.AddHeadlessMessaging(setup =>
        {
            setup.Options.MessageNamePrefix = "acme";
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });
        services.Replace(ServiceDescriptor.Singleton(consumerRegister));

        await using var provider = services.BuildServiceProvider();
        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var runtimeRegistry = provider.GetRequiredService<IRuntimeConsumerRegistry>();
        var options = new RuntimeSubscriptionOptions { HandlerId = "runtime.guard" };

        // when
        Func<Task<RuntimeSubscriptionHandle>> act = useRestrictedType
            ? () =>
                runtimeSubscriber
                    .SubscribeAsync<QueueOnlyRuntimeMessage>(
                        SignalTopic.FromRuntimeName<QueueOnlyRuntimeMessage>(explicitName),
                        (_, _, _) => ValueTask.FromResult(Result.Success),
                        options,
                        AbortToken
                    )
                    .AsTask()
            : () =>
                runtimeSubscriber
                    .SubscribeAsync<RuntimeMessage>(
                        SignalTopic.FromRuntimeName<RuntimeMessage>(explicitName),
                        (_, _, _) => ValueTask.FromResult(Result.Success),
                        options,
                        AbortToken
                    )
                    .AsTask();

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Bus*Queue*");
        runtimeRegistry.GetDescriptors().Should().BeEmpty("rejected subscriptions must not mutate the registry");
        await consumerRegister.DidNotReceive().OnTopologyChangedAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_refuse_runtime_subscription_on_queue_only_transport_and_leave_registry_empty()
    {
        // given — a transport that declares only the Queue lane (like Kafka)
        var consumerRegister = Substitute.For<IConsumerRegister>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });
        TransportCapabilityOverrides.Replace(
            services,
            transportName: null,
            MessagingProviderCapabilities.Transport(
                "queue-only-test",
                [MessageLane.Queue],
                supportsIndependentLaneTopology: false
            )
        );
        services.Replace(ServiceDescriptor.Singleton(consumerRegister));

        await using var provider = services.BuildServiceProvider();
        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var runtimeRegistry = provider.GetRequiredService<IRuntimeConsumerRegistry>();

        // when
        var act = () =>
            runtimeSubscriber
                .SubscribeAsync<RuntimeMessage>(
                    SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.queue-only-check"),
                    (_, _, _) => ValueTask.FromResult(Result.Success),
                    new RuntimeSubscriptionOptions { HandlerId = "runtime.queue-only-check" },
                    AbortToken
                )
                .AsTask();

        // then
        await act.Should().ThrowAsync<MessagingConfigurationException>().WithMessage("*queue-only-test*Bus*");
        runtimeRegistry.GetDescriptors().Should().BeEmpty("rejected subscriptions must not mutate the registry");
        await consumerRegister.DidNotReceive().OnTopologyChangedAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(RuntimeSubscriptionDuplicateBehavior.Reject)]
    [InlineData(RuntimeSubscriptionDuplicateBehavior.Replace)]
    [InlineData(RuntimeSubscriptionDuplicateBehavior.Ignore)]
    public async Task should_reject_runtime_subscription_colliding_with_active_compiled_bus_consumer(
        RuntimeSubscriptionDuplicateBehavior duplicateBehavior
    )
    {
        // given — a compiled Bus consumer owns ("runtime.compiled", "compiled.group") on the default transport
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<NamedRuntimeHandler>();
        services.ConfigureMessaging(messaging =>
            messaging.Message(SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.compiled"), MessageLanes.Bus)
        );
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            setup.AddConsumer<CompiledBusConsumer>();
        });

        await using var provider = services.BuildServiceProvider();
        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var runtimeRegistry = provider.GetRequiredService<IRuntimeConsumerRegistry>();
        var handler = provider.GetRequiredService<NamedRuntimeHandler>();

        // when
        var act = () =>
            runtimeSubscriber
                .SubscribeAsync<RuntimeMessage>(
                    SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.compiled"),
                    handler.HandleAsync,
                    new RuntimeSubscriptionOptions
                    {
                        Identity = "compiled.group",
                        DuplicateBehavior = duplicateBehavior,
                    },
                    AbortToken
                )
                .AsTask();

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*compiled*");
        runtimeRegistry.GetDescriptors().Should().BeEmpty();
    }

    [Fact]
    public async Task should_allow_runtime_subscription_when_compiled_consumer_has_different_every_instance_or_is_filtered_by_consume_only()
    {
        // given — compiled competing consumer filtered out by ConsumeOnly on this host, plus a competing consumer
        // whose identity is reused for an every-instance runtime subscription
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<NamedRuntimeHandler>();
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.compiled"), MessageLanes.Bus);
            messaging.Message(SignalTopic.FromRuntimeName<OtherRuntimeMessage>("runtime.other"), MessageLanes.Bus);
        });
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            setup.AddConsumer<CompiledBusConsumer>();
            setup.AddConsumer<AlternateCompiledBusConsumer>();
            setup.ConsumeOnly("other.group");
        });

        await using var provider = services.BuildServiceProvider();
        var runtimeSubscriber = provider.GetRequiredService<IRuntimeSubscriber>();
        var handler = provider.GetRequiredService<NamedRuntimeHandler>();

        // when — filtered-out compiled consumer does not run here; every-instance on active compiled competing consumer
        // is a distinct subscription kind
        await using var filteredHandle = await runtimeSubscriber.SubscribeAsync<RuntimeMessage>(
            SignalTopic.FromRuntimeName<RuntimeMessage>("runtime.compiled"),
            handler.HandleAsync,
            new RuntimeSubscriptionOptions { Identity = "compiled.group" },
            AbortToken
        );
        await using var everyInstanceHandle = await runtimeSubscriber.SubscribeAsync<OtherRuntimeMessage>(
            SignalTopic.FromRuntimeName<OtherRuntimeMessage>("runtime.other"),
            (_, _, _) => ValueTask.FromResult(Result.Success),
            new RuntimeSubscriptionOptions
            {
                Identity = "other.group",
                HandlerId = "runtime.other.every-instance",
                EveryInstance = true,
            },
            AbortToken
        );

        // then
        filteredHandle.IsAttached.Should().BeTrue();
        everyInstanceHandle.IsAttached.Should().BeTrue();
    }

    private sealed record OtherRuntimeMessage(string Id);

    [BusConsumer("compiled.group")]
    private sealed class CompiledBusConsumer : IConsume<RuntimeMessage>
    {
        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<RuntimeMessage> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    [BusConsumer("other.group")]
    private sealed class AlternateCompiledBusConsumer : IConsume<OtherRuntimeMessage>
    {
        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<OtherRuntimeMessage> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    private sealed record QueueOnlyRuntimeMessage(string Id);

    private ServiceProvider _CreateProvider(Action<EventId>? onLog = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.AddProvider(LoggerProvider);
            if (onLog is not null)
            {
                builder.AddProvider(new CallbackLoggerProvider(onLog));
            }

            builder.SetMinimumLevel(LogLevel.Debug);
        });

        services.AddSingleton<NamedRuntimeHandler>();
        services.AddSingleton<AlternateNamedRuntimeHandler>();

        for (var i = 0; i < 10; i++)
        {
            services.AddSingleton<ConcurrentRuntimeHandler>();
        }

        services.AddHeadlessMessaging(options =>
        {
            options.UseInMemory();
            options.UseProcessLocalInMemoryStorage();
        });

        return services.BuildServiceProvider();
    }

    private sealed record RuntimeMessage(string Id);

    private sealed class NamedRuntimeHandler
    {
        public ValueTask<Result> HandleAsync(
            ConsumeContext<RuntimeMessage> context,
            IServiceProvider services,
            CancellationToken cancellationToken
        )
        {
            return ValueTask.FromResult(Result.Success);
        }
    }

    private sealed class AlternateNamedRuntimeHandler
    {
        public ValueTask<Result> HandleAsync(
            ConsumeContext<RuntimeMessage> context,
            IServiceProvider services,
            CancellationToken cancellationToken
        )
        {
            return ValueTask.FromResult(Result.Success);
        }
    }

    private sealed class ConcurrentRuntimeHandler
    {
        public ValueTask<Result> HandleAsync(
            ConsumeContext<RuntimeMessage> context,
            IServiceProvider services,
            CancellationToken cancellationToken
        )
        {
            return ValueTask.FromResult(Result.Success);
        }
    }

    private sealed class CallbackLoggerProvider(Action<EventId> onLog) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CallbackLogger(onLog);

        public void Dispose() { }

        private sealed class CallbackLogger(Action<EventId> onLog) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter
            ) => onLog(eventId);
        }
    }
}
