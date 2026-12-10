// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Globalization;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Kafka;
using Headless.Messaging.Transport;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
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
        // given
        var (provider, topic) = _Build();
        await using var _ = provider;
        using var probe = KafkaTopics.BuildAdminClient(
            new AdminClientConfig { BootstrapServers = fixture.ConnectionString }
        );
        var racedDeletes = 0;

        // Round 0 provisions a fresh name. Every later round deletes the topic and provisions it again at once, inside
        // the window in which the broker still refuses a create because it marks the name for deletion.
        for (var round = 0; round <= 10; round++)
        {
            // when
            if (round > 0)
            {
                await provider.DeleteResourcesAsync(AbortToken);

                if (await _ProbeCreateAsync(probe, topic, AbortToken) is "deleting")
                {
                    racedDeletes++;
                }
            }

            await provider.ProvisionResourcesAsync(AbortToken);

            // then — the broker serves every partition the moment provision returns
            var description = await _DescribeAsync(topic);
            description.Error.Code.Should().Be(ErrorCode.NoError, "provision returned in round {0}", round);
            description
                .Partitions.Should()
                .HaveCount(2)
                .And.OnlyContain(partition => partition.Leader != null, "provision returned in round {0}", round);

            // and the topic provision created outlives any delete it raced
            (await _ExistsOnceNotDeletingAsync(topic))
                .Should()
                .BeTrue("provision reported the topic created in round {0}", round);
        }

        racedDeletes.Should().BePositive("a round proves the retry only when its provision raced the delete");

        // and when — a consumer subscribes right after the last provision
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        await _ProduceAsync(topic);

        // then
        await provider
            .GetRequiredService<OrderConsumer>()
            .Received.Task.WaitAsync(TimeSpan.FromSeconds(60), AbortToken);
        await provider.DeleteResourcesAsync(AbortToken);
    }

    private (ServiceProvider Provider, string Topic) _Build(
        string? topic = null,
        bool consume = true,
        ProvisioningFailureLog? log = null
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
            messaging.Message<Order>(topic, "1").OnQueue(queue => queue.RawPayload());

            if (consume)
            {
                messaging.AddModule<OrderModule>();
            }
        });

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

    // Waits until the broker no longer marks the name for deletion, then reports whether the topic exists. A
    // validate-only create answers both and creates nothing: the broker accepts it once the name is free, refuses it
    // as marked for deletion while a delete runs, and refuses it as existing otherwise.
    private async Task<bool> _ExistsOnceNotDeletingAsync(string topic)
    {
        using var admin = KafkaTopics.BuildAdminClient(
            new AdminClientConfig { BootstrapServers = fixture.ConnectionString }
        );

        var answer = await Eventually.UntilAsync(
            token => _ProbeCreateAsync(admin, topic, token),
            static answer => answer is not "deleting",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(20),
            cancellationToken: AbortToken
        );

        return answer is "exists";
    }

    // Answers "free", "deleting", or "exists" for a name without creating anything.
    private static async Task<string> _ProbeCreateAsync(
        IAdminClient admin,
        string topic,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await admin
                .CreateTopicsAsync(
                    [
                        new TopicSpecification
                        {
                            Name = topic,
                            NumPartitions = 1,
                            ReplicationFactor = 1,
                        },
                    ],
                    new CreateTopicsOptions { ValidateOnly = true }
                )
                .WaitAsync(cancellationToken);

            return "free";
        }
        catch (CreateTopicsException e) when (KafkaTopics.OnlyAlreadyExists(e))
        {
            return e.Results[0].Error.Reason.Contains("marked for deletion", StringComparison.OrdinalIgnoreCase)
                ? "deleting"
                : "exists";
        }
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
