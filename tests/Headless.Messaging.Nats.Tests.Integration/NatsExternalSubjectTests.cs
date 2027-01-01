// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Nats;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Tests.Helpers;

namespace Tests;

/// <summary>
/// A contract lane bound to a subject a foreign service owns, outside <c>headless.{lane}.{name}</c>, consumed through the
/// normal consumer pipeline and published to by Headless.
/// </summary>
[Collection("Nats")]
public sealed class NatsExternalSubjectTests(NatsFixture fixture) : TestBase
{
    private static readonly TimeSpan _Wait = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task should_consume_a_headerless_message_on_an_owned_stream_with_the_tenant_from_the_subject()
    {
        // given
        var scope = TestScope.Create();
        await using var host = await _StartHostAsync(scope, streams =>
            streams.Own(scope.Stream, s => s.Subjects(scope.StreamSubjects))
        );
        var subject = scope.Subject("t1", "r9");

        // when
        await _PublishNativeAsync(subject, """{"value":"done"}""");

        // then
        await host.Consumer.WaitForCountAsync(1, _Wait, AbortToken);
        var received = host.Consumer.Received.Single();
        received.TenantId.Should().Be("t1");
        received.TransportAddress.Should().Be(subject);
        received.MessageName.Should().Be(scope.MessageName);
        received.MessageId.Should().MatchRegex($"^nats:{scope.Stream}:1:[0-9]+$");
        received.Value.Should().Be("done");
    }

    [Fact]
    public async Task should_hand_a_raw_json_consumer_the_foreign_bytes_unbound()
    {
        // given: a host whose JSON options would reject this snake_case body if they bound it
        var scope = TestScope.Create();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<RawRunConsumer>();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseNats(options =>
            {
                options.Servers = fixture.ConnectionString;
                options.Streams.Own(scope.Stream, s => s.Subjects(scope.StreamSubjects));
            });
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
            setup.Options.JsonSerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging
                .Message(SignalTopic.FromRuntimeName<RawJson>(scope.MessageName), MessageLanes.Queue)
                .OnQueue(queue =>
                    queue
                        .RawPayload()
                        .UseNats(nats => nats.ExternalSubject(scope.Filter, s => s.TenantFromSubjectToken(1)))
                );
            messaging.AddModule<RawRunModule>();
        });
        await using var provider = services.BuildServiceProvider();
        await provider.ProvisionResourcesAsync(AbortToken);
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        const string json = """{ "run_id" : "r4",  "note":"café \"q\"" }""";

        // when
        await _PublishNativeAsync(scope.Subject("t3", "r4"), json);

        // then
        var consumer = provider.GetRequiredService<RawRunConsumer>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        timeout.CancelAfter(_Wait);
        var (tenantId, body) = await consumer.Received.Reader.ReadAsync(timeout.Token);
        tenantId.Should().Be("t3");
        body.Should().Be(json);
    }

    [Fact]
    public async Task should_consume_on_a_bound_stream_and_leave_its_configuration_unchanged_under_reconcile()
    {
        // given: a stream someone else manages, created before the application starts
        var scope = TestScope.Create();
        var js = new NatsJSContext(await fixture.GetConnectionAsync());
        await js.CreateStreamAsync(
            new StreamConfig(scope.Stream, [scope.StreamSubjects])
            {
                Retention = StreamConfigRetention.Limits,
                Storage = StreamConfigStorage.Memory,
                MaxAge = TimeSpan.FromHours(3),
                DuplicateWindow = TimeSpan.FromMinutes(1),
            },
            AbortToken
        );
        var before = (await js.GetStreamAsync(scope.Stream, cancellationToken: AbortToken)).Info.Config;

        // when: the host starts, a foreign producer publishes, and Headless publishes to the bound stream
        await using var host = await _StartHostAsync(scope, streams =>
            streams.Bind(scope.Stream, scope.StreamSubjects)
        );
        await _PublishNativeAsync(scope.Subject("t1", "r1"), """{"value":"foreign"}""");
        await host
            .Services.GetRequiredService<IQueue>()
            .EnqueueAsync(
                SignalTopic.FromRuntimeName<ExternalRun>(scope.MessageName),
                new ExternalRun("headless", "t2", "r2"),
                AbortToken
            );

        // then
        await host.Consumer.WaitForCountAsync(2, _Wait, AbortToken);
        host.Consumer.Received.Select(r => (r.Value, r.TenantId, r.TransportAddress))
            .Should()
            .BeEquivalentTo([
                ("foreign", (string?)"t1", (string?)scope.Subject("t1", "r1")),
                ("headless", "t2", scope.Subject("t2", "r2")),
            ]);

        var after = (await js.GetStreamAsync(scope.Stream, cancellationToken: AbortToken)).Info.Config;
        after.Subjects.Should().BeEquivalentTo(before.Subjects);
        after.Retention.Should().Be(before.Retention);
        after.Storage.Should().Be(before.Storage);
        after.MaxAge.Should().Be(before.MaxAge);
        after.DuplicateWindow.Should().Be(before.DuplicateWindow);
        after.MaxBytes.Should().Be(before.MaxBytes);
        after.NumReplicas.Should().Be(before.NumReplicas);
    }

    [Fact]
    public async Task should_publish_to_the_subject_the_selector_computes()
    {
        // given
        var scope = TestScope.Create();
        var connection = await fixture.GetConnectionAsync();
        await using var subscription = await connection.SubscribeCoreAsync<byte[]>(
            $"{scope.Root}.>",
            cancellationToken: AbortToken
        );
        await connection.PingAsync(AbortToken);
        await using var host = await _StartHostAsync(
            scope,
            streams => streams.Own(scope.Stream, s => s.Subjects(scope.StreamSubjects)),
            consume: false
        );

        // when
        await host
            .Services.GetRequiredService<IQueue>()
            .EnqueueAsync(
                SignalTopic.FromRuntimeName<ExternalRun>(scope.MessageName),
                new ExternalRun("published", "t7", "r3"),
                AbortToken
            );

        // then
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        timeout.CancelAfter(_Wait);
        var msg = await subscription.Msgs.ReadAsync(timeout.Token);
        msg.Subject.Should().Be(scope.Subject("t7", "r3"));
        msg.Headers.Should().NotBeNull();
        msg.Headers!.ContainsKey(Headers.MessageId).Should().BeTrue();
        msg.Headers.Keys.Should().NotContain(key => key.StartsWith("headless-nats-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_refuse_a_durable_publish_without_a_payload_before_storing_it()
    {
        // given
        var scope = TestScope.Create();
        await using var host = await _StartHostAsync(
            scope,
            streams => streams.Own(scope.Stream, s => s.Subjects(scope.StreamSubjects)),
            consume: false
        );

        // when
        var act = () =>
            host
                .Services.GetRequiredService<IQueue>()
                .EnqueueAsync<ExternalRun>(
                    SignalTopic.FromRuntimeName<ExternalRun>(scope.MessageName),
                    null,
                    new QueueOptions { DeliveryMode = DeliveryMode.Durable },
                    AbortToken
                );

        // then
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage($"*'{scope.MessageName}'*Queue lane*'{scope.Filter}'*PublishTo*payload*");
    }

    [Fact]
    public async Task should_fail_startup_when_no_declared_stream_covers_the_filter()
    {
        // given: a declared stream that carries only one tenant's subjects
        var scope = TestScope.Create();

        // when
        var act = () =>
            _StartHostAsync(scope, streams =>
                streams.Own(scope.Stream, s => s.Subjects($"{scope.Root}.t1.runs.*.result"))
            );

        // then: startup names the contract and the filter, and nothing was created on the broker
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage($"*'{scope.Filter}'*'{scope.MessageName}'*Queue lane*no stream declared*");

        var js = new NatsJSContext(await fixture.GetConnectionAsync());
        var lookup = () => js.GetStreamAsync(scope.Stream, cancellationToken: AbortToken).AsTask();
        await lookup.Should().ThrowAsync<NatsJSApiException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_provision_verify_and_consume_queue_only_raw_worker_alongside_owned_bus_dispatch_stream_without_derived_bus_stream(
        bool useInlineSingleLane
    )
    {
        // given: a Queue-only raw worker whose first name segment matches an explicitly owned Bus dispatch stream
        var scope = TestScope.Create();
        var key = $"svc{Guid.NewGuid():N}";
        var messageName = $"{key}.worker";
        var dispatchStream = $"DISPATCH_{key}";
        var dispatchSubjects = $"headless.bus.{key}.*.runs.*.dispatch";
        var derivedBusStream = NatsPhysicalAddress.Stream("", MessageLane.Bus, key);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<RawRunConsumer>();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseNats(options =>
            {
                options.Servers = fixture.ConnectionString;
                options.Streams.Own(scope.Stream, s => s.Subjects(scope.StreamSubjects));
                options.Streams.Own(dispatchStream, s => s.Subjects(dispatchSubjects));
            });
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
            setup.Options.JsonSerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
        });
        services.ConfigureMessaging(messaging =>
        {
            if (useInlineSingleLane)
            {
                messaging
                    .Message(SignalTopic.FromRuntimeName<RawJson>(messageName), MessageLanes.Queue)
                    .OnQueue(queue =>
                        queue
                            .RawPayload()
                            .UseNats(nats => nats.ExternalSubject(scope.Filter, s => s.TenantFromSubjectToken(1)))
                    );
            }
            else
            {
                messaging
                    .Message(SignalTopic.FromRuntimeName<RawJson>(messageName), MessageLanes.Both)
                    .OnQueue(queue =>
                        queue
                            .RawPayload()
                            .UseNats(nats => nats.ExternalSubject(scope.Filter, s => s.TenantFromSubjectToken(1)))
                    );
                messaging.RestrictTo<RawJson>(MessageLane.Queue);
            }

            messaging.AddModule<RawRunModule>();
        });

        await using var provider = services.BuildServiceProvider();

        // when: provision, verify via resource provisioner, bootstrap, and receive a native raw payload
        await provider.ProvisionResourcesAsync(AbortToken);
        await _VerifyNatsTopologyAsync(provider);
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        var js = new NatsJSContext(await fixture.GetConnectionAsync());
        var durable = NatsPhysicalAddress.QueueDurable("", messageName);
        await _WaitUntilAsync(
            async () =>
            {
                try
                {
                    var consumer = await js.GetConsumerAsync(scope.Stream, durable, AbortToken);
                    consumer.Info.Config.FilterSubject.Should().Be(scope.Filter);
                    return true;
                }
                catch (NatsJSApiException e) when (e.Error.Code == 404)
                {
                    return false;
                }
            },
            $"durable '{durable}' exists"
        );

        const string json = """{ "run_id" : "r4",  "note":"café \"q\"" }""";
        await _PublishNativeAsync(scope.Subject("t3", "r4"), json);

        // then: raw bytes and subject tenant arrive, owned streams exist, and no derived Bus stream was created
        var consumer = provider.GetRequiredService<RawRunConsumer>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        timeout.CancelAfter(_Wait);
        var (tenantId, body) = await consumer.Received.Reader.ReadAsync(timeout.Token);
        tenantId.Should().Be("t3");
        body.Should().Be(json);

        (await js.GetStreamAsync(scope.Stream, cancellationToken: AbortToken))
            .Info.Config.Name.Should()
            .Be(scope.Stream);
        (await js.GetStreamAsync(dispatchStream, cancellationToken: AbortToken))
            .Info.Config.Name.Should()
            .Be(dispatchStream);

        var derivedLookup = () => js.GetStreamAsync(derivedBusStream, cancellationToken: AbortToken).AsTask();
        var missing = await derivedLookup.Should().ThrowAsync<NatsJSApiException>();
        missing.Which.Error.Code.Should().Be(404);
    }

    [Fact]
    public async Task should_fail_provisioning_with_jetstream_overlap_10065_for_unrestricted_host_and_uncovered_sibling_bus_route_until_owned()
    {
        // given: an isolated key with an owned Bus dispatch stream and a Queue-only worker provisioned cleanly
        var scope = TestScope.Create();
        var key = $"svc{Guid.NewGuid():N}";
        var messageName = $"{key}.worker";
        var dispatchStream = $"DISPATCH_{key}";
        var dispatchSubjects = $"headless.bus.{key}.*.runs.*.dispatch";
        var siblingStream = $"SIBLING_{key}";
        var siblingSubjects = $"headless.bus.{key}.events.audit";
        var derivedBusStream = NatsPhysicalAddress.Stream("", MessageLane.Bus, key);

        await using (
            var restrictedProvider = _BuildKeyedWorkerHost(
                scope,
                key,
                messageName,
                dispatchStream,
                dispatchSubjects,
                restrictWorkerToQueue: true
            )
        )
        {
            await restrictedProvider.ProvisionResourcesAsync(AbortToken);
            await _VerifyNatsTopologyAsync(restrictedProvider);
        }

        // when: a second unrestricted host declares the same worker contract on the same isolated account
        await using (
            var unrestrictedProvider = _BuildKeyedWorkerHost(
                scope,
                key,
                messageName,
                dispatchStream,
                dispatchSubjects,
                restrictWorkerToQueue: false
            )
        )
        {
            var unrestrictedProvision = () => unrestrictedProvider.ProvisionResourcesAsync(AbortToken);
            var ex = await unrestrictedProvision.Should().ThrowAsync<Exception>();
            var jsError = _FindJetStreamApiException(ex.Which);
            jsError.Should().NotBeNull($"expected JetStream overlap error 10065, got: {ex.Which}");
            jsError!.Error.ErrCode.Should().Be(10065);
        }

        // and when: a host keeps the worker Queue-only but adds a genuine uncovered sibling Bus route on the same key
        await using (
            var uncoveredSiblingProvider = _BuildKeyedWorkerHost(
                scope,
                key,
                messageName,
                dispatchStream,
                dispatchSubjects,
                restrictWorkerToQueue: true,
                addSiblingBusRoute: true,
                ownSiblingStream: null
            )
        )
        {
            var uncoveredProvision = () => uncoveredSiblingProvider.ProvisionResourcesAsync(AbortToken);
            var ex = await uncoveredProvision.Should().ThrowAsync<Exception>();
            var jsError = _FindJetStreamApiException(ex.Which);
            jsError.Should().NotBeNull($"expected JetStream overlap error 10065, got: {ex.Which}");
            jsError!.Error.ErrCode.Should().Be(10065);
        }

        // then: assigning explicit non-overlapping stream ownership for the sibling Bus route succeeds with no derived Bus stream
        await using (
            var ownedSiblingProvider = _BuildKeyedWorkerHost(
                scope,
                key,
                messageName,
                dispatchStream,
                dispatchSubjects,
                restrictWorkerToQueue: true,
                addSiblingBusRoute: true,
                ownSiblingStream: (siblingStream, siblingSubjects)
            )
        )
        {
            await ownedSiblingProvider.ProvisionResourcesAsync(AbortToken);
            await _VerifyNatsTopologyAsync(ownedSiblingProvider);
        }

        var js = new NatsJSContext(await fixture.GetConnectionAsync());
        (await js.GetStreamAsync(siblingStream, cancellationToken: AbortToken))
            .Info.Config.Name.Should()
            .Be(siblingStream);
        var derivedLookup = () => js.GetStreamAsync(derivedBusStream, cancellationToken: AbortToken).AsTask();
        var missing = await derivedLookup.Should().ThrowAsync<NatsJSApiException>();
        missing.Which.Error.Code.Should().Be(404);
    }

    private ServiceProvider _BuildKeyedWorkerHost(
        TestScope scope,
        string key,
        string messageName,
        string dispatchStream,
        string dispatchSubjects,
        bool restrictWorkerToQueue,
        bool addSiblingBusRoute = false,
        (string Name, string Subjects)? ownSiblingStream = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<RawRunConsumer>();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseNats(options =>
            {
                options.Servers = fixture.ConnectionString;
                options.Streams.Own(scope.Stream, s => s.Subjects(scope.StreamSubjects));
                options.Streams.Own(dispatchStream, s => s.Subjects(dispatchSubjects));
                if (ownSiblingStream is { } sibling)
                {
                    options.Streams.Own(sibling.Name, s => s.Subjects(sibling.Subjects));
                }
            });
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging
                .Message(
                    SignalTopic.FromRuntimeName<RawJson>(messageName),
                    restrictWorkerToQueue ? MessageLanes.Queue : MessageLanes.Both
                )
                .OnQueue(queue =>
                    queue
                        .RawPayload()
                        .UseNats(nats => nats.ExternalSubject(scope.Filter, s => s.TenantFromSubjectToken(1)))
                );

            if (addSiblingBusRoute)
            {
                messaging.Message(
                    SignalTopic.FromRuntimeName<SiblingBusEvent>($"{key}.events.audit"),
                    MessageLanes.Bus
                );
            }

            messaging.AddModule<RawRunModule>();
        });

        return services.BuildServiceProvider();
    }

    private async Task _VerifyNatsTopologyAsync(IServiceProvider provider)
    {
        var provisioners = new List<IResourceProvisioner>(provider.GetServices<IResourceProvisioner>());
        foreach (var source in provider.GetServices<IResourceProvisionerSource>())
        {
            provisioners.AddRange(await source.GetProvisionersAsync(AbortToken));
        }

        var topology = provisioners.Single(p =>
            string.Equals(p.Kind, SetupMessagingNats.TopologyResourceKind, StringComparison.Ordinal)
        );
        await topology.VerifyAsync(AbortToken);
    }

    private static NatsJSApiException? _FindJetStreamApiException(Exception exception)
    {
        if (exception is NatsJSApiException jsException)
        {
            return jsException;
        }

        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
            {
                if (_FindJetStreamApiException(inner) is { } found)
                {
                    return found;
                }
            }
        }

        return exception.InnerException is not null ? _FindJetStreamApiException(exception.InnerException) : null;
    }

    private async Task<ExternalHost> _StartHostAsync(
        TestScope scope,
        Action<NatsStreamCatalog> declareStreams,
        bool consume = true
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ExternalRunConsumer>();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseNats(options =>
            {
                options.Servers = fixture.ConnectionString;
                declareStreams(options.Streams);
            });
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging
                .Message(SignalTopic.FromRuntimeName<ExternalRun>(scope.MessageName), MessageLanes.Queue, "1")
                .OnQueue(queue =>
                    queue
                        .RawPayload()
                        .UseNats(nats =>
                            nats.ExternalSubject(scope.Filter, s =>
                                s.PublishTo(r => scope.Subject(r.Tenant, r.Run)).TenantFromSubjectToken(1)
                            )
                        )
                );

            if (consume)
            {
                messaging.AddModule<ExternalRunModule>();
            }
        });

        var provider = services.BuildServiceProvider();

        try
        {
            // No host starts here, so the deployment's provision step runs first.
            await provider.ProvisionResourcesAsync(AbortToken);
            await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
            var host = new ExternalHost(provider);

            if (consume)
            {
                var durable = NatsPhysicalAddress.QueueDurable("", scope.MessageName);
                var js = new NatsJSContext(await fixture.GetConnectionAsync());
                await _WaitUntilAsync(
                    async () =>
                    {
                        try
                        {
                            var consumer = await js.GetConsumerAsync(scope.Stream, durable, AbortToken);
                            consumer.Info.Config.FilterSubject.Should().Be(scope.Filter);
                            return true;
                        }
                        catch (NatsJSApiException e) when (e.Error.Code == 404)
                        {
                            return false;
                        }
                    },
                    $"durable '{durable}' exists"
                );
            }

            return host;
        }
        catch
        {
            await provider.DisposeAsync();
            throw;
        }
    }

    private async Task _PublishNativeAsync(string subject, string json)
    {
        var js = new NatsJSContext(await fixture.GetConnectionAsync());
        var ack = await js.PublishAsync(subject, Encoding.UTF8.GetBytes(json), cancellationToken: AbortToken);
        ack.EnsureSuccess();
    }

    private static Task _WaitUntilAsync(Func<Task<bool>> condition, string description) =>
        Eventually.UntilAsync(
            _ => condition(),
            _Wait,
            TimeSpan.FromMilliseconds(100),
            conditionExpression: description
        );

    // Every test owns a subject root of its own: JetStream refuses two streams with overlapping subjects on one server.
    private sealed record TestScope(string Root, string MessageName, string Stream)
    {
        public static TestScope Create()
        {
            var id = Guid.NewGuid().ToString("N");
            return new TestScope($"acme{id}", $"ext-{id}", $"ACME_{id}");
        }

        public string Filter => $"{Root}.*.runs.*.result";

        public string StreamSubjects => $"{Root}.*.runs.>";

        public string Subject(string tenant, string run) => $"{Root}.{tenant}.runs.{run}.result";
    }

    private sealed class ExternalHost(ServiceProvider services) : IAsyncDisposable
    {
        public IServiceProvider Services => services;

        public ExternalRunConsumer Consumer { get; } = services.GetRequiredService<ExternalRunConsumer>();

        public ValueTask DisposeAsync() => services.DisposeAsync();
    }

    public sealed record SiblingBusEvent(string Id);

    public sealed record ExternalRun(
        [property: JsonPropertyName("value")] string Value,
        [property: JsonPropertyName("tenant")] string Tenant = "",
        [property: JsonPropertyName("run")] string Run = ""
    );

    public sealed record ExternalRunReceipt(
        string MessageId,
        string MessageName,
        string? TenantId,
        string? TransportAddress,
        string Value
    );

    public sealed class ExternalRunModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog) =>
            catalog.AddQueueConsumer<ExternalRunConsumer, ExternalRun>(
                "tests.nats.external-run",
                TestConsumerDispatch.FromServices<ExternalRunConsumer, ExternalRun>()
            );
    }

    public sealed class ExternalRunConsumer : IConsume<ExternalRun>
    {
        public ConcurrentQueue<ExternalRunReceipt> Received { get; } = new();

        private readonly ChangeSignal _arrived = new();

        public ValueTask<Result> ConsumeAsync(ConsumeContext<ExternalRun> context, CancellationToken cancellationToken)
        {
            Received.Enqueue(
                new ExternalRunReceipt(
                    context.MessageId,
                    context.MessageName,
                    context.TenantId,
                    context.TransportAddress,
                    context.Message.Value
                )
            );
            _arrived.Notify();
            return ValueTask.FromResult(Result.Success);
        }

        public async Task WaitForCountAsync(int count, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var reached = await _arrived.WaitUntilAsync(() => Received.Count >= count, timeout, cancellationToken);
            reached.Should().BeTrue($"{count} message(s) should arrive within {timeout}; got {Received.Count}");
        }
    }

    public sealed class RawRunModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog) =>
            catalog.AddQueueConsumer<RawRunConsumer, RawJson>(
                "tests.nats.raw-run",
                TestConsumerDispatch.FromServices<RawRunConsumer, RawJson>()
            );
    }

    public sealed class RawRunConsumer : IConsume<RawJson>
    {
        public Channel<(string? TenantId, string Body)> Received { get; } =
            Channel.CreateUnbounded<(string? TenantId, string Body)>();

        public async ValueTask<Result> ConsumeAsync(
            ConsumeContext<RawJson> context,
            CancellationToken cancellationToken
        )
        {
            await Received.Writer.WriteAsync((context.TenantId, context.Message.ToString()), cancellationToken);

            return Result.Success;
        }
    }
}
