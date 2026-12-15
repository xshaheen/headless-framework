// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Transport;
using Headless.Testing;
using Headless.Testing.Tests;
using MessagingHeaders = Headless.Messaging.Headers;

namespace Tests;

[Collection("Kafka")]
public sealed class KafkaConsumerLagMetricTests(KafkaFixture fixture) : TestBase
{
    private const string _InstrumentName = "headless.messaging.kafka.consumer.lag";

    [Fact]
    public async Task should_report_committed_lag_from_broker_statistics()
    {
        // given: statistics every 200ms and a fast auto-commit, so the gauge follows commits within a second
        var group = $"group-{Guid.NewGuid():N}";
        await using var session = await fixture.CreateConformanceSessionAsync(
            AbortToken,
            group: group,
            createReplacement: false,
            configure: options =>
            {
                options.MainConfig["statistics.interval.ms"] = "200";
                options.MainConfig["auto.commit.interval.ms"] = "100";
            }
        );
        await session.StartAsync(cancellationToken: AbortToken);

        (await session.PublishAsync(_CreateMessage(session.Destination), AbortToken)).Succeeded.Should().BeTrue();
        (await session.PublishAsync(_CreateMessage(session.Destination), AbortToken)).Succeeded.Should().BeTrue();
        var first = await session.ReceiveAsync(TimeSpan.FromSeconds(10), AbortToken);
        var second = await session.ReceiveAsync(TimeSpan.FromSeconds(10), AbortToken);

        // when: only the first record settles, the committed offset stops one short of the end
        await session.Consumer.CommitAsync(first.SettlementValue, AbortToken);

        // then
        using var recorder = new TelemetryRecorder(MessagingDiagnostics.SourceName, spans: false);
        var lagAfterFirst = await _WaitForLagAsync(recorder, group, session.Destination, expected: 1);
        lagAfterFirst.Should().Be(1);

        await session.Consumer.CommitAsync(second.SettlementValue, AbortToken);
        var lagAfterSecond = await _WaitForLagAsync(recorder, group, session.Destination, expected: 0);
        lagAfterSecond.Should().Be(0);
    }

    private static Task<double?> _WaitForLagAsync(
        TelemetryRecorder recorder,
        string group,
        string topic,
        double expected
    ) =>
        Eventually.UntilAsync(
            () =>
            {
                recorder.Clear();
                recorder.Observe();
                return recorder
                    .Of(_InstrumentName)
                    .SingleOrDefault(m =>
                        Equals(m.Tags["messaging.consumer.group.name"], group)
                        && Equals(m.Tags["messaging.destination.name"], topic)
                        && Equals(m.Tags["messaging.destination.partition.id"], "0")
                    )
                    ?.Value;
            },
            lag => lag == expected,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(200)
        );

    private static TransportMessage _CreateMessage(string destination)
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [MessagingHeaders.MessageId] = Guid.NewGuid().ToString("N"),
            [MessagingHeaders.MessageName] = destination,
            [MessagingHeaders.Intent] = nameof(MessageLane.Queue),
        };

        return new TransportMessage(headers, "lag"u8.ToArray());
    }
}
