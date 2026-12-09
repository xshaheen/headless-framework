// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Headless.Messaging.Kafka;
using Headless.Testing;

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

        // The broker finishes a delete in the background, and a create that lands before it finishes is answered with
        // TopicAlreadyExists and then loses its topic. The topic leaves the metadata a describe reads before the
        // delete finishes (a ZooKeeper-mode broker drops it from metadata first and from ZooKeeper last), so "describe
        // says missing" is not "the name is free". Wait until the broker would accept a create, as a deploy that
        // restores the topic would come after the delete.
        await Eventually.UntilAsync(
            token => _AcceptsCreateAsync(admin, topic, token),
            static accepted => accepted,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(100),
            cancellationToken: cancellationToken
        );
    }

    // A validate-only create runs the broker's create checks, which refuse a name still marked for deletion, and
    // creates nothing.
    private static async Task<bool> _AcceptsCreateAsync(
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

            return true;
        }
        catch (CreateTopicsException e) when (KafkaTopics.OnlyAlreadyExists(e))
        {
            return false;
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

        // Times out when the group committed no offset on the topic.
        await Eventually.UntilAsync(
            () => reader.Committed([partition], TimeSpan.FromSeconds(5))[0].Offset.Value,
            committedOffset => committedOffset > 0,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(100),
            cancellationToken: cancellationToken
        );
    }

    [Fact]
    public override Task should_end_listening_on_a_read_fault_and_resume_on_a_rebuilt_subscription()
    {
        _refreshesMetadataQuickly = true;
        return base.should_end_listening_on_a_read_fault_and_resume_on_a_rebuilt_subscription();
    }
}
