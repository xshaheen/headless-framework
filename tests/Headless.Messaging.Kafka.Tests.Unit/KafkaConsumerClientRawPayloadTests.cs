// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Confluent.Kafka;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Kafka;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MessagingHeaders = Headless.Messaging.Headers;

namespace Tests;

public sealed class KafkaConsumerClientRawPayloadTests : TestBase
{
    private const string _RawName = "runs.result";
    private const string _StrictName = "orders.placed";
    private const long _StoredAtMs = 1_791_547_200_000;

    private readonly IOptions<KafkaMessagingOptions> _options = Options.Create(
        new KafkaMessagingOptions { Servers = "localhost:9092" }
    );

    private readonly TransportEnvelopeGate _gate = new([_Route(_RawName, "2", raw: true), _Route(_StrictName, "1")]);

    [Fact]
    public async Task should_name_the_arrival_message_only_when_its_topic_was_subscribed()
    {
        // given
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        await using var client = _CreateClient(consumer);

        // when
        await client.SubscribeAsync([_RawName], AbortToken);

        // then
        client.ArrivalName(_RawName).Should().Be(_RawName);
        client.ArrivalName("runs.other").Should().BeNull();
    }

    [Fact]
    public async Task should_name_no_arrival_message_when_nothing_was_subscribed()
    {
        // given
        await using var client = _CreateClient(Substitute.For<IConsumer<string, byte[]>>());

        // when
        var arrivalName = client.ArrivalName(_RawName);

        // then
        arrivalName.Should().BeNull();
    }

    [Theory]
    [InlineData(_StoredAtMs, TimestampType.CreateTime, true)]
    [InlineData(0L, TimestampType.NotAvailable, false)]
    public void should_derive_native_facts_from_kafka_record(
        long timestampMs,
        TimestampType timestampType,
        bool hasStoredAt
    )
    {
        // given
        var record = _Record(_RawName, timestamp: new Timestamp(timestampMs, timestampType));

        // when
        var facts = KafkaConsumerClient.NativeFacts(record);

        // then
        facts.ProducerMessageId.Should().BeNull();
        facts.PositionId.Should().Be($"kafka:{_RawName}:3:42:{timestampMs}");
        facts.StoredAt.Should().Be(hasStoredAt ? DateTimeOffset.FromUnixTimeMilliseconds(timestampMs) : null);
    }

    [Fact]
    public async Task should_complete_a_headerless_record_when_its_topic_is_a_raw_contract()
    {
        // given
        var record = _Record(_RawName, timestamp: new Timestamp(_StoredAtMs, TimestampType.LogAppendTime));

        // when
        var (delivered, committed) = await _ConsumeOneAsync(record, subscribed: [_RawName]);

        // then
        committed.Should().BeFalse();
        var headers = delivered!.Value.Headers;
        var expectedId = $"kafka:{_RawName}:3:42:{_StoredAtMs}";
        headers[MessagingHeaders.MessageName].Should().Be(_RawName);
        headers[MessagingHeaders.MessageId].Should().Be(expectedId);
        headers[MessagingHeaders.ContractVersion].Should().Be("2");
        headers[MessagingHeaders.CorrelationId].Should().Be(expectedId);
        headers[MessagingHeaders.SentTime]
            .Should()
            .Be(DateTimeOffset.FromUnixTimeMilliseconds(_StoredAtMs).ToString("O", CultureInfo.InvariantCulture));
        headers[MessagingHeaders.TransportAddress].Should().Be(_RawName);
        delivered.Value.Body.ToArray().Should().Equal("{}"u8.ToArray());
    }

    [Fact]
    public async Task should_complete_raw_record_when_kafka_message_headers_are_null()
    {
        // Confluent.Kafka sets Message.Headers to null when dotnet.consumer.consume.result.fields omits headers.
        var record = new ConsumeResult<string, byte[]>
        {
            TopicPartitionOffset = new TopicPartitionOffset(_RawName, new Partition(3), new Offset(42)),
            Message = new Message<string, byte[]>
            {
                Value = "{}"u8.ToArray(),
                Headers = null!,
                Timestamp = new Timestamp(_StoredAtMs, TimestampType.LogAppendTime),
            },
        };

        var (delivered, committed) = await _ConsumeOneAsync(record, subscribed: [_RawName]);

        committed.Should().BeFalse();
        delivered.Should().NotBeNull();
        delivered!.Value.Headers[MessagingHeaders.MessageName].Should().Be(_RawName);
    }

    [Theory]
    [InlineData(_StrictName, _StrictName, null)]
    [InlineData(_RawName, _RawName, _StrictName)]
    public async Task should_terminally_commit_malformed_or_unroutable_record(
        string topic,
        string subscribed,
        string? headerMessageName
    )
    {
        // given
        Confluent.Kafka.Headers headers = headerMessageName is not null
            ? [new Header(MessagingHeaders.MessageName, Encoding.UTF8.GetBytes(headerMessageName))]
            : [];
        var record = _Record(topic, headers);

        // when
        var (delivered, committed) = await _ConsumeOneAsync(record, [subscribed]);

        // then
        delivered.Should().BeNull();
        committed.Should().BeTrue();
    }

    private KafkaConsumerClient _CreateClient(IConsumer<string, byte[]> consumer) =>
        new(
            "test-group",
            1,
            _options,
            new ServiceCollection().AddSingleton(_gate).BuildServiceProvider(),
            consumerFactory: _ => consumer
        );

    private async Task<(TransportMessage? Delivered, bool Committed)> _ConsumeOneAsync(
        ConsumeResult<string, byte[]> record,
        string[] subscribed
    )
    {
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        var consumeCallCount = 0;
        consumer
            .Consume(TimeSpan.Zero)
            .ReturnsForAnyArgs(_ =>
                Interlocked.Increment(ref consumeCallCount) == 1 ? record : throw new OperationCanceledException()
            );

        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer
            .When(c => c.StoreOffset(Arg.Is<TopicPartitionOffset>(offset => offset.Offset == record.Offset + 1)))
            .Do(_ => committed.TrySetResult());

        await using var client = _CreateClient(consumer);
        await client.SubscribeAsync(subscribed, AbortToken);

        var delivered = new TaskCompletionSource<TransportMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageCallback = (message, _) =>
        {
            delivered.TrySetResult(message);
            return Task.CompletedTask;
        };
        client.OnLogCallback = _ => { };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // Consume blocks, so run the loop off the test thread the way the consumer register does.
        var listeningTask = Task.Run(
            () => client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask(),
            AbortToken
        );

        try
        {
            _ = await Task.WhenAny(delivered.Task, committed.Task).WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

            return (
                delivered.Task.IsCompletedSuccessfully ? delivered.Task.Result : null,
                committed.Task.IsCompletedSuccessfully
            );
        }
        finally
        {
            await cts.CancelAsync();
            try
            {
                await listeningTask.WaitAsync(TimeSpan.FromSeconds(1), AbortToken);
            }
#pragma warning disable ERP022 // Best-effort cleanup observes the expected mocked cancellation.
            catch
            {
                // Best-effort cleanup only.
            }
#pragma warning restore ERP022
        }
    }

    private static ConsumeResult<string, byte[]> _Record(
        string topic,
        Confluent.Kafka.Headers? headers = null,
        Timestamp? timestamp = null
    ) =>
        new()
        {
            TopicPartitionOffset = new TopicPartitionOffset(topic, new Partition(3), new Offset(42)),
            Message = new Message<string, byte[]>
            {
                Value = "{}"u8.ToArray(),
                Headers = headers ?? [],
                Timestamp = timestamp ?? new Timestamp(_StoredAtMs, TimestampType.CreateTime),
            },
        };

    private static Headless.Messaging.Transport.MessageMetadata _Route(string name, string version, bool raw = false) =>
        new(
            new MessageRouteKey(typeof(object), name, MessageLane.Queue),
            typeof(object),
            version,
            correlationSelector: null,
            new Dictionary<Type, object>(),
            rawPayload: raw
        );
}
