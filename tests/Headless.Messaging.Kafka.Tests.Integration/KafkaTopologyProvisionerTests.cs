// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Kafka;
using Headless.Messaging.Transport;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tests.Helpers;
using MessagingHeaders = Headless.Messaging.Headers;

namespace Tests;

/// <summary>
/// The Kafka topics as a deploy-time resource: provision creates what the registered consumers and Queue messages
/// need, the host only checks it, purge empties it, and delete removes the topics this host consumes.
/// </summary>
[Collection("Kafka")]
public sealed class KafkaTopologyProvisionerTests(KafkaFixture fixture) : TestBase
{
    [Fact]
    public async Task should_provision_check_purge_and_delete_the_topics_this_host_consumes()
    {
        // given
        var (provider, topic) = _Build();
        await using var _ = provider;
        var resource = (await _ResourcesAsync(provider)).Should().ContainSingle(r => r.Kind == "Kafka").Which;
        resource.Name.Should().Be("topology");

        // when — the check runs before any deployment step
        var beforeProvision = () => resource.VerifyAsync(AbortToken);

        // then — it fails naming the topic and the deploy step, and creates nothing while it reads
        await beforeProvision
            .Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage($"Kafka topic '{topic}' does not exist. Run 'resources provision'*");
        await beforeProvision.Should().ThrowAsync<ResourceProvisioningException>();
        (await _TopicExistsAsync(topic)).Should().BeFalse("the check reads metadata and never asks to create a topic");
        (await resource.GetStatusAsync(AbortToken))
            .Should()
            .BeEquivalentTo(new Dictionary<string, string> { [topic] = "missing" });

        // and when
        await provider.ProvisionResourcesAsync(AbortToken);
        await provider.ProvisionResourcesAsync(AbortToken);

        // then — provisioning twice leaves one topic with the configured partitions
        (await _PartitionsAsync(topic))
            .Should()
            .Be(2);
        await resource.VerifyAsync(AbortToken);
        (await resource.GetStatusAsync(AbortToken))
            .Should()
            .BeEquivalentTo(new Dictionary<string, string> { [topic] = "2 partitions" });

        // and when — a record waits in the topic, then the state is purged
        await _ProduceAsync(topic);
        await provider.PurgeResourcesAsync(AbortToken);

        // then — the topic stays, and every partition starts past the records it held
        (await _TopicExistsAsync(topic))
            .Should()
            .BeTrue();
        _RetainedRecords(topic, partitions: 2).Should().Be(0);

        // and when
        await provider.DeleteResourcesAsync(AbortToken);
        await provider.DeleteResourcesAsync(AbortToken);

        // then — deleting twice succeeds, and the check fails again
        (await _TopicExistsAsync(topic))
            .Should()
            .BeFalse();
        await FluentActions
            .Awaiting(() => resource.VerifyAsync(AbortToken))
            .Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage("*does not exist. Run 'resources provision'*");
    }

    [Fact]
    public async Task should_leave_a_topic_this_host_only_publishes_to_untouched_by_purge_and_delete()
    {
        // given — the consumer service owns the topic; the publisher only sends to it
        var (consumer, topic) = _Build();
        await using var _ = consumer;
        var (publisher, _) = _Build(topic, consume: false);
        await using var __ = publisher;
        await consumer.ProvisionResourcesAsync(AbortToken);
        await publisher.ProvisionResourcesAsync(AbortToken);
        await _ProduceAsync(topic);

        // when
        await publisher.PurgeResourcesAsync(AbortToken);
        await publisher.DeleteResourcesAsync(AbortToken);

        // then
        (await _TopicExistsAsync(topic))
            .Should()
            .BeTrue();
        _RetainedRecords(topic, partitions: 2).Should().Be(1, "the publisher neither purged nor deleted the topic");

        await consumer.DeleteResourcesAsync(AbortToken);
    }

    [Fact]
    public async Task should_create_no_topic_hold_readiness_and_recover_when_a_default_host_starts_before_provisioning()
    {
        // given — default options: broker topic auto-creation stays off for the consumer
        using var log = new ProvisioningFailureLog();
        var (provider, topic) = _Build(log: log);
        await using var _ = provider;

        // when, then
        await StartBeforeProvisioningScenario.RunAsync(
            provider,
            missing: $"*Kafka topic '{topic}' does not exist. Run '",
            publishAsync: _ => _ProduceAsync(topic),
            received: () => provider.GetRequiredService<OrderConsumer>().Received.Task,
            AbortToken,
            beforeProvisioningAsync: async cancellationToken =>
            {
                // The listener reports the missing topic once librdkafka learns of it, and that leaves the host running.
                var listenerFailure = await log.Failure.WaitAsync(TimeSpan.FromSeconds(90), cancellationToken);
                listenerFailure.Message.Should().Contain("does not exist").And.Contain("Run 'resources provision'");
                (await _TopicExistsAsync(topic)).Should().BeFalse("a default host creates no shared topic at start");
            },
            describe: () => "the host logged:" + Environment.NewLine + log.Transcript
        );
        await provider.DeleteResourcesAsync(AbortToken);
    }

    [Fact]
    public async Task should_create_no_topic_when_a_default_host_publishes_to_a_missing_one()
    {
        // given — default options against a broker that creates any topic a client asks it to
        var topic = $"topology-{Guid.NewGuid():N}";
        var options = Options.Create(new KafkaMessagingOptions { Servers = fixture.ConnectionString });
        using var producers = new KafkaProducerProvider(NullLogger<KafkaProducerProvider>.Instance, options);
        await using var transport = new KafkaTransport(NullLogger<KafkaTransport>.Instance, producers);
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [MessagingHeaders.MessageId] = Guid.NewGuid().ToString("N"),
            [MessagingHeaders.MessageName] = topic,
            [MessagingHeaders.Intent] = nameof(MessageLane.Queue),
        };

        // when
        var result = await transport.SendAsync(new TransportMessage(headers, "{}"u8.ToArray()), AbortToken);

        // then — the publish fails instead of creating the topic with the broker's defaults
        result.Succeeded.Should().BeFalse("the topic is the deployment's to create");
        (await _TopicExistsAsync(topic)).Should().BeFalse("a default host creates no shared topic when it publishes");
    }

    [Fact]
    public async Task should_consume_once_the_deployment_provisioned_the_topic()
    {
        // given
        var (provider, topic) = _Build();
        await using var _ = provider;
        await provider.ProvisionResourcesAsync(AbortToken);

        // when
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        await _ProduceAsync(topic);

        // then
        await provider
            .GetRequiredService<OrderConsumer>()
            .Received.Task.WaitAsync(TimeSpan.FromSeconds(60), AbortToken);
    }

    [Fact]
    public async Task should_serve_the_topic_when_provision_returns_even_right_after_a_delete()
    {
        // given — a broker that still deletes the topic when provision runs, and refuses its first two creates
        await using var broker = new DeletingBroker(fixture.ConnectionString, refusals: 2);
        var (provider, topic) = _Build(broker: broker);
        await using var _ = provider;

        // Round 0 provisions a fresh name. Every later round deletes the topic and provisions it again at once.
        for (var round = 0; round <= 3; round++)
        {
            // when
            var deleted = round > 0 ? await _TopicIdAsync(topic) : null;

            if (round > 0)
            {
                await provider.DeleteResourcesAsync(AbortToken);
            }

            await provider.ProvisionResourcesAsync(AbortToken);

            // then — the broker serves every partition the moment provision returns
            var description = await _DescribeAsync(topic);
            description.Error.Code.Should().Be(ErrorCode.NoError, "provision returned in round {0}", round);
            description
                .Partitions.Should()
                .HaveCount(2)
                .And.OnlyContain(partition => partition.Leader != null, "provision returned in round {0}", round);
            var created = await _TopicIdAsync(topic);
            created
                .Should()
                .NotBe(deleted, "provision returned the topic the broker was still deleting in round {0}", round);

            // and the topic provision created outlives the delete it raced
            await broker.FinishDeletesAsync(AbortToken);
            (await _TopicIdAsync(topic))
                .Should()
                .Be(created, "provision reported the topic created in round {0}", round);
        }

        broker.RefusedCreates.Should().Be(3 * 2, "every raced round retried through both refusals");

        // and when — a consumer subscribes right after the last provision
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        await _ProduceAsync(topic);

        // then
        await provider
            .GetRequiredService<OrderConsumer>()
            .Received.Task.WaitAsync(TimeSpan.FromSeconds(60), AbortToken);
        await provider.DeleteResourcesAsync(AbortToken);
        await broker.FinishDeletesAsync(AbortToken);
        await broker.ObserveWorkAsync();
    }

    private (ServiceProvider Provider, string Topic) _Build(
        string? topic = null,
        bool consume = true,
        ProvisioningFailureLog? log = null,
        DeletingBroker? broker = null
    )
    {
        topic ??= $"topology-{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            if (log is not null)
            {
                logging.AddProvider(log);
            }
        });
        services.AddSingleton<OrderConsumer>();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseKafka(options =>
            {
                options.Servers = fixture.ConnectionString;
                options.TopicOptions.NumPartitions = 2;
                options.TopicOptions.ReplicationFactor = 1;
            });
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message<Order>(topic, MessageLanes.Queue, "1").OnQueue(queue => queue.RawPayload());

            if (consume)
            {
                messaging.AddModule<OrderModule>();
            }
        });

        if (broker is not null)
        {
            services.RemoveAll<ITransportTopologyProvisioner>();
            services.AddSingleton<ITransportTopologyProvisioner>(sp => new KafkaTopologyProvisioner(
                sp.GetRequiredService<IOptions<KafkaMessagingOptions>>(),
                broker.Connect,
                broker.Describe
            ));
        }

        return (services.BuildServiceProvider(), topic);
    }

    private static async Task<List<IResourceProvisioner>> _ResourcesAsync(IServiceProvider provider)
    {
        var resources = new List<IResourceProvisioner>();

        foreach (var source in provider.GetServices<IResourceProvisionerSource>())
        {
            resources.AddRange(await source.GetProvisionersAsync(AbortToken));
        }

        return resources;
    }

    private async Task<bool> _TopicExistsAsync(string topic) => await _PartitionsAsync(topic) is not null;

    private async Task<TopicDescription> _DescribeAsync(string topic)
    {
        using var admin = KafkaTopics.BuildAdminClient(
            new AdminClientConfig { BootstrapServers = fixture.ConnectionString }
        );

        return (await KafkaTopics.DescribeAsync(admin, [topic], AbortToken)).Single();
    }

    // The broker's id for the topic now holding the name, which a delete and create of that name change; null when no
    // topic has it.
    private async Task<string?> _TopicIdAsync(string topic)
    {
        var description = await _DescribeAsync(topic);

        return KafkaTopics.IsMissing(description) ? null : description.TopicId.ToString();
    }

    private async Task<int?> _PartitionsAsync(string topic)
    {
        using var admin = KafkaTopics.BuildAdminClient(
            new AdminClientConfig { BootstrapServers = fixture.ConnectionString }
        );
        var description = (await KafkaTopics.DescribeAsync(admin, [topic], AbortToken)).Single();

        return KafkaTopics.IsMissing(description) ? null : description.Partitions.Count;
    }

    private async Task _ProduceAsync(string topic)
    {
        using var producer = new ProducerBuilder<string, byte[]>(
            new ProducerConfig { BootstrapServers = fixture.ConnectionString }
        ).Build();

        // Names match the contract: Order's constructor parameter is required, so a body without "Value" is poison.
        await producer.ProduceAsync(
            topic,
            new Message<string, byte[]> { Key = "order-1", Value = """{"Value":"first"}"""u8.ToArray() },
            AbortToken
        );
    }

    // The records a fresh reader would still see: the gap between each partition's log start and its end.
    private long _RetainedRecords(string topic, int partitions)
    {
        using var consumer = new ConsumerBuilder<string, byte[]>(
            new ConsumerConfig { BootstrapServers = fixture.ConnectionString, GroupId = $"probe-{Guid.NewGuid():N}" }
        ).Build();

        return Enumerable
            .Range(0, partitions)
            .Select(partition =>
                consumer.QueryWatermarkOffsets(
                    new TopicPartition(topic, new Partition(partition)),
                    TimeSpan.FromSeconds(10)
                )
            )
            .Sum(static offsets => offsets.High.Value - offsets.Low.Value);
    }

    public sealed record Order(string Value);

    public sealed class OrderModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog) =>
            catalog.AddQueueConsumer<OrderConsumer, Order>(
                "tests.kafka.topology",
                TestConsumerDispatch.FromServices<OrderConsumer, Order>()
            );
    }

    public sealed class OrderConsumer : IConsume<Order>
    {
        public TaskCompletionSource Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask ConsumeAsync(ConsumeContext<Order> context, CancellationToken cancellationToken)
        {
            Received.TrySetResult();

            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// Stands in front of the real broker and holds each delete the provisioner sends in the state a broker keeps while
    /// it deletes a topic: the old topic is still described and served, and a create of its name is refused as marked
    /// for deletion. The delete finishes on the real broker at the first create after the refused ones, or at
    /// <see cref="FinishDeletesAsync"/>, as a broker finishes it on its own whether or not anyone retries. A real
    /// broker decides how long that window lasts, so a test that waits for it proves nothing on a fast one.
    /// </summary>
    /// <remarks>
    /// The provisioner stops waiting for a create at its own deadline and then disposes the stand-in. Each create
    /// therefore runs on a client of its own, under a token the stand-in's dispose cancels, and the stand-in keeps every
    /// create it started, so a fault in one the provisioner abandoned still reaches the test.
    /// </remarks>
    private sealed class DeletingBroker(string servers, int refusals) : IAsyncDisposable
    {
        // Each name the broker is deleting, with the creates it still refuses.
        private readonly ConcurrentDictionary<string, int> _deleting = new(StringComparer.Ordinal);

        // The real client behind each stand-in the provisioner opened.
        private readonly ConditionalWeakTable<IAdminClient, IAdminClient> _brokers = [];

        // Every create the stand-ins started, and the lifetime each stand-in's dispose cancels.
        private readonly ConcurrentQueue<Task> _work = new();
        private readonly ConcurrentQueue<CancellationTokenSource> _lifetimes = new();
        private int _refusedCreates;

        public int RefusedCreates => Volatile.Read(ref _refusedCreates);

        /// <summary>The provisioner's admin client factory: each client it opens talks to the real broker.</summary>
        public IAdminClient Connect(AdminClientConfig config)
        {
            var broker = KafkaTopics.BuildAdminClient(config);
#pragma warning disable CA2000 // False positive: ownership moves to _lifetimes, which DisposeAsync disposes once the creates it cancels have finished.
            var lifetime = new CancellationTokenSource();
#pragma warning restore CA2000
            _lifetimes.Enqueue(lifetime);
            var admin = Substitute.For<IAdminClient>();

            admin
                .DeleteTopicsAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<DeleteTopicsOptions>())
                .Returns(call =>
                {
                    foreach (var name in call.Arg<IEnumerable<string>>())
                    {
                        _deleting[name] = refusals;
                    }

                    return Task.CompletedTask;
                });
            admin
                .CreateTopicsAsync(Arg.Any<IEnumerable<TopicSpecification>>(), Arg.Any<CreateTopicsOptions>())
                .Returns(call =>
                {
                    var work = _CreateAsync(
                        config,
                        [.. call.Arg<IEnumerable<TopicSpecification>>()],
                        call.Arg<CreateTopicsOptions>(),
                        lifetime.Token
                    );
                    _work.Enqueue(work);

                    return work;
                });
            admin
                .When(static a => a.Dispose())
                .Do(_ =>
                {
                    lifetime.Cancel();
                    broker.Dispose();
                });
            _brokers.Add(admin, broker);

            return admin;
        }

        /// <summary>
        /// The provisioner's describer: reads the real broker, which still serves a topic it is deleting. A describe is
        /// an extension method that only Confluent's own client implements, so it cannot go through the stand-in.
        /// </summary>
        public Task<List<TopicDescription>> Describe(
            IAdminClient admin,
            IReadOnlyCollection<string> names,
            CancellationToken cancellationToken
        ) =>
            KafkaTopics.DescribeSettlingAsync(
                _brokers.TryGetValue(admin, out var broker) ? broker : admin,
                names,
                cancellationToken
            );

        /// <summary>Finishes every delete still held, as the broker does once its own work completes.</summary>
        public async Task FinishDeletesAsync(CancellationToken cancellationToken)
        {
            using var broker = KafkaTopics.BuildAdminClient(new AdminClientConfig { BootstrapServers = servers });

            foreach (var name in _deleting.Keys)
            {
                if (_deleting.TryRemove(name, out _))
                {
                    await _FinishDeleteAsync(broker, name, cancellationToken);
                }
            }
        }

        /// <summary>
        /// Fails with every fault a create hit other than the answer it returned or the cancellation its stand-in's
        /// dispose caused, such as a call on a disposed client.
        /// </summary>
        public async Task ObserveWorkAsync()
        {
            await Task.WhenAll(_work).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            // A refused create is the answer the provisioner read, and a cancelled one is a create it abandoned.
            var faults = _work
                .SelectMany(static work => work.Exception?.InnerExceptions ?? [])
                .Where(static e => e is not CreateTopicsException)
                .ToList();

            if (faults.Count > 0)
            {
                throw new AggregateException("A create the stand-in started faulted.", faults);
            }
        }

        // Stops every create still running, so none outlives the test, and throws nothing that would hide the test's
        // own failure.
        public async ValueTask DisposeAsync()
        {
            foreach (var lifetime in _lifetimes)
            {
                await lifetime.CancelAsync();
            }

            await Task.WhenAll(_work).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            foreach (var lifetime in _lifetimes)
            {
                lifetime.Dispose();
            }
        }

        private async Task _CreateAsync(
            AdminClientConfig config,
            List<TopicSpecification> topics,
            CreateTopicsOptions? options,
            CancellationToken cancellationToken
        )
        {
            using var broker = KafkaTopics.BuildAdminClient(config);
            var refused = new List<CreateTopicReport>();

            foreach (var topic in topics)
            {
                if (!_deleting.TryGetValue(topic.Name, out var left))
                {
                    continue;
                }

                if (left > 0)
                {
                    _deleting[topic.Name] = left - 1;
                    Interlocked.Increment(ref _refusedCreates);
                    refused.Add(
                        new CreateTopicReport
                        {
                            Topic = topic.Name,
                            Error = new Error(
                                ErrorCode.TopicAlreadyExists,
                                $"Topic '{topic.Name}' is marked for deletion."
                            ),
                        }
                    );
                }
                else if (_deleting.TryRemove(topic.Name, out _))
                {
                    await _FinishDeleteAsync(broker, topic.Name, cancellationToken);
                }
            }

            if (refused.Count == 0)
            {
                await broker.CreateTopicsAsync(topics, options).WaitAsync(cancellationToken);

                return;
            }

            // The broker still creates every other name, and reports one result per name.
            var accepted = topics
                .Where(topic => refused.TrueForAll(r => !string.Equals(r.Topic, topic.Name, StringComparison.Ordinal)))
                .ToList();

            if (accepted.Count > 0)
            {
                try
                {
                    await broker.CreateTopicsAsync(accepted, options).WaitAsync(cancellationToken);
                    refused.AddRange(
                        accepted.Select(static topic => new CreateTopicReport
                        {
                            Topic = topic.Name,
                            Error = new Error(ErrorCode.NoError),
                        })
                    );
                }
                catch (CreateTopicsException e)
                {
                    refused.AddRange(e.Results);
                }
            }

            throw new CreateTopicsException(refused);
        }

        // The delete has finished once the broker no longer describes the name; a describe before that could still
        // read the old topic.
        private static async Task _FinishDeleteAsync(
            IAdminClient broker,
            string name,
            CancellationToken cancellationToken
        )
        {
            await broker.DeleteTopicsAsync([name]).WaitAsync(cancellationToken);
            await Eventually.UntilAsync(
                async token => KafkaTopics.IsMissing((await KafkaTopics.DescribeAsync(broker, [name], token)).Single()),
                TimeSpan.FromSeconds(30),
                TimeSpan.FromMilliseconds(20),
                cancellationToken: cancellationToken
            );
        }
    }

    /// <summary>
    /// Completes with the first <see cref="ResourceProvisioningException"/> any logger reports, and keeps every line,
    /// so a recovery that never comes names what the host did instead.
    /// </summary>
    private sealed class ProvisioningFailureLog : ILoggerProvider, ILogger
    {
        private readonly TaskCompletionSource<ResourceProvisioningException> _failure = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        private readonly ConcurrentQueue<string> _lines = new();

        public Task<ResourceProvisioningException> Failure => _failure.Task;

        public string Transcript => string.Join(Environment.NewLine, _lines);

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            // wall-clock: the transcript's timestamps show how the transport checks lined up with the failure.
            var at = DateTimeOffset.UtcNow;
            _lines.Enqueue(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{at:HH:mm:ss.fff} {logLevel} {eventId.Name}: {formatter(state, exception)} {exception?.Message}"
                )
            );

            if (exception is ResourceProvisioningException failure)
            {
                _failure.TrySetResult(failure);
            }
        }

        public void Dispose() { }
    }
}
