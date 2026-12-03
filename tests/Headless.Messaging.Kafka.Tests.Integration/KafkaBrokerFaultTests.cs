// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Headless.Messaging.Kafka;

namespace Tests;

[Collection("Kafka")]
public sealed class KafkaBrokerFaultTests(KafkaFixture fixture) : BrokerFaultTestsBase
{
    protected override string ProviderName => "Kafka";

    // Set by the read-fault leaf, whose session must learn of a deleted topic well inside the test's 30 s window.
    private bool _refreshesMetadataQuickly;

    protected override ValueTask<TransportConsumerConformanceSession> CreateSessionAsync(
        CancellationToken cancellationToken
    )
    {
        return _refreshesMetadataQuickly
            ? fixture.CreateConformanceSessionAsync(
                cancellationToken,
                configure: options => options.MainConfig["topic.metadata.refresh.interval.ms"] = "1000"
            )
            : fixture.CreateConformanceSessionAsync(cancellationToken);
    }

    /// <summary>
    /// Deletes the session's topic while the client listens. librdkafka reports the deleted topic through its error
    /// handler on its next metadata refresh, which ends listening with a missing-topic fault; the replacement session
    /// creates the topic again, as a deploy that restores it does.
    /// </summary>
    protected override async Task FaultReadsAsync(
        TransportConsumerConformanceSession session,
        CancellationToken cancellationToken
    )
    {
        var topic = KafkaPhysicalAddress.Topic("", session.Destination);
        using var admin = new AdminClientBuilder(
            new AdminClientConfig { BootstrapServers = fixture.ConnectionString }
        ).Build();
        await admin.DeleteTopicsAsync([topic]).WaitAsync(cancellationToken);

        // The broker finishes a delete in the background. A create that lands before it finishes is answered with
        // TopicAlreadyExists and then loses its topic, so wait until the topic is gone, as a deploy that restores it
        // would come after the delete.
        using var deleteWindow = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deleteWindow.CancelAfter(TimeSpan.FromSeconds(10));

        while (!await _IsMissingAsync(admin, topic, deleteWindow.Token))
        {
            // real-wait: the delete is the broker's state, read over the wire; no client event announces it.
            await Task.Delay(TimeSpan.FromMilliseconds(100), deleteWindow.Token);
        }
    }

    private static async Task<bool> _IsMissingAsync(
        IAdminClient admin,
        string topic,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var result = await admin
                .DescribeTopicsAsync(TopicCollection.OfTopicNames([topic]))
                .WaitAsync(cancellationToken);

            return result.TopicDescriptions.TrueForAll(static t => t.Error.Code is ErrorCode.UnknownTopicOrPart);
        }
        catch (DescribeTopicsException e)
        {
            return e.Results.TopicDescriptions.TrueForAll(static t => t.Error.Code is ErrorCode.UnknownTopicOrPart);
        }
    }

    protected override async ValueTask<InterruptibleTransportSession> CreateInterruptibleSessionAsync(
        CancellationToken cancellationToken
    )
    {
        // A broker of its own at a stable address: a restart must not disturb the collection's broker, and the
        // session must find the restarted broker at the address it already holds.
        var broker = new FixedPortKafkaFixture();

        try
        {
            await broker.StartAsync(cancellationToken);
            var group = $"group-{Guid.NewGuid():N}";
            var session = await fixture.CreateConformanceSessionAsync(
                cancellationToken,
                group: group,
                createReplacement: false,
                configure: options =>
                {
                    options.Servers = broker.ConnectionString;
                    options.MainConfig["auto.commit.interval.ms"] = "100";
                }
            );

            return new InterruptibleTransportSession(
                session,
                async token =>
                {
                    // CommitAsync only stores the offset; auto-commit sends it to the broker later. Restarting first
                    // loses it, and the broker then correctly replays the settled delivery, so wait for it to land.
                    await _WaitForCommittedOffsetAsync(broker.ConnectionString, group, session.Destination, token);
                    await broker.Container.StopAsync(token);
                    await broker.PortCheck.StartAsync(broker.Container, token);
                },
                broker.DisposeAsync
            );
        }
        catch
        {
            await broker.DisposeAsync();
            throw;
        }
    }

    private static async Task _WaitForCommittedOffsetAsync(
        string servers,
        string group,
        string topic,
        CancellationToken cancellationToken
    )
    {
        using var reader = new ConsumerBuilder<Ignore, Ignore>(
            new ConsumerConfig { BootstrapServers = servers, GroupId = group }
        ).Build();
        var partition = new TopicPartition(topic, new Partition(0));
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);

        while (DateTime.UtcNow < deadline)
        {
            if (reader.Committed([partition], TimeSpan.FromSeconds(5))[0].Offset.Value > 0)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        }

        throw new TimeoutException($"Group {group} committed no offset on {topic} within 30 s.");
    }

    [Fact]
    public override Task should_resume_delivery_once_after_consumer_pause()
    {
        return base.should_resume_delivery_once_after_consumer_pause();
    }

    [Fact]
    public override Task should_resume_delivery_once_after_broker_restart()
    {
        return base.should_resume_delivery_once_after_broker_restart();
    }

    [Fact]
    public override Task should_end_listening_on_a_read_fault_and_resume_on_a_rebuilt_subscription()
    {
        _refreshesMetadataQuickly = true;
        return base.should_end_listening_on_a_read_fault_and_resume_on_a_rebuilt_subscription();
    }
}
