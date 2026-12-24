// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Confluent.Kafka;
using Headless.Messaging;

namespace Tests;

[Collection("Kafka")]
public sealed class KafkaConsumerClientConformanceTests(KafkaFixture fixture) : TransportConsumerConformanceTestsBase
{
    protected override string ProviderName => "Kafka";

    protected override void ConfigureTransport(MessagingSetupBuilder setup)
    {
        setup.UseKafka(fixture.ConnectionString);
    }

    protected override ValueTask<TransportConsumerConformanceSession> CreateSessionAsync(
        CancellationToken cancellationToken
    )
    {
        return fixture.CreateConformanceSessionAsync(cancellationToken);
    }

    protected override ValueTask<TransportConsumerConformanceSession> CreateSessionAsync(
        TransportConformanceSessionOptions options,
        CancellationToken cancellationToken
    )
    {
        return fixture.CreateConformanceSessionAsync(
            cancellationToken,
            configure: kafka =>
            {
                // One partition would order every message whatever its key; several make the key decide.
                if (options.RoutingAffinity)
                {
                    kafka.TopicOptions.NumPartitions = 3;
                }

                if (options.HeaderBuilder is { } headerBuilder)
                {
                    kafka.CustomHeadersBuilder = (result, _) =>
                    {
                        headerBuilder(
                            result.Message.Headers.TryGetLastBytes(
                                Headless.Messaging.Headers.MessageId,
                                out var messageId
                            )
                                ? Encoding.UTF8.GetString(messageId)
                                : null
                        );
                        return [];
                    };
                }

                if (options.DeliveryLimit is { } deliveryLimit)
                {
                    kafka.MaxDeliveryCount = deliveryLimit;
                }
            },
            concurrency: options.Concurrency
        );
    }

    /// <summary>
    /// The producer's <c>message.max.bytes</c> of 1,000,000, which bounds a record's wire size: the conformance envelope's
    /// key, headers, and record framing take 229 bytes of it, and the client refuses a larger record before sending it.
    /// </summary>
    protected override int MaximumBodySize => 1_000_000 - 229;

    [Fact]
    public Task should_deliver_one_owned_queue_copy_across_replicas()
    {
        return TransportProviderConformance.AssertQueueOwnershipAsync(
            new KafkaProviderConformanceDriver(fixture),
            AbortToken
        );
    }

    [Fact]
    public async Task should_terminally_commit_missing_required_headers_across_consumer_restart()
    {
        var destination = $"malformed-{Guid.NewGuid():N}";
        var group = $"group-{Guid.NewGuid():N}";
        var terminalLogs = 0;
        var terminallyCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await fixture.CreateConformanceSessionAsync(AbortToken, destination, group);
        await session.StartAsync(
            onLog: log =>
            {
                if (log.Reason?.Contains("terminally committed", StringComparison.Ordinal) == true)
                {
                    Interlocked.Increment(ref terminalLogs);
                    terminallyCommitted.TrySetResult();
                }
            },
            cancellationToken: AbortToken
        );
        using var producer = new ProducerBuilder<string, byte[]>(
            new ProducerConfig { BootstrapServers = fixture.ConnectionString }
        ).Build();

        await producer.ProduceAsync(
            destination,
            new Message<string, byte[]>
            {
                Key = "poison",
                Value = "valid-body"u8.ToArray(),
                Headers = [],
            },
            AbortToken
        );

        await terminallyCommitted.Task.Bounded();

        await session.StopAsync(TimeSpan.FromSeconds(2));
        await using var replacement = await session.CreateReplacementAsync(AbortToken);
        await replacement.StartAsync(cancellationToken: AbortToken);

        (await replacement.RemainsEmptyAsync(TimeSpan.FromSeconds(5), AbortToken)).Should().BeTrue();
        Volatile.Read(ref terminalLogs).Should().Be(1);
    }
}
