// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Nats;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.Core;
using NATS.Client.JetStream;
using MsOptions = Microsoft.Extensions.Options;

namespace Tests;

public sealed class NatsRawPayloadTests : TestBase
{
    private const string _RawName = "runs.result";
    private const string _StrictName = "orders.placed";
    private const string _RawSubject = "headless.bus.runs.result";

    // 2026-10-09T12:00:00.123Z plus 456789 ns, which NATS.Net's metadata truncates to the millisecond.
    private const long _StoredNanos = 1_791_633_600_123_456_789;

    private readonly MsOptions.IOptions<NatsMessagingOptions> _options = MsOptions.Options.Create(
        new NatsMessagingOptions { Servers = "nats://localhost:4222" }
    );

    [Theory]
    [InlineData(MessageLane.Bus, new[] { _RawName, _StrictName }, null, _RawSubject, _RawName)]
    [InlineData(MessageLane.Queue, new[] { "orders" }, new[] { "orders" }, "headless.queue.orders.tenant-a", "orders")]
    public void should_resolve_subscribed_subject_to_its_message_name(
        MessageLane lane,
        string[] subscribed,
        string[]? sharded,
        string subject,
        string expectedName
    )
    {
        // given
        var shardSet = sharded is not null ? new HashSet<string>(sharded, StringComparer.Ordinal) : _NoShards();
        var arrivals = NatsArrivalNames.Create(lane, subscribed, shardSet, []);

        // when
        var name = arrivals.Resolve(subject);

        // then
        name.Should().Be(expectedName);
    }

    [Theory]
    [InlineData("headless.bus.orders.tenant-a", "the name is not sharded")]
    [InlineData("headless.bus.unknown", "no subscription names it")]
    [InlineData("headless.queue.orders", "the subject is on another lane")]
    public void should_not_resolve_a_subject_no_subscription_names(string subject, string because)
    {
        // given
        var arrivals = NatsArrivalNames.Create(MessageLane.Bus, ["orders"], _NoShards(), []);

        // when
        var name = arrivals.Resolve(subject);

        // then
        name.Should().BeNull(because);
    }

    [Fact]
    public void should_not_claim_another_message_subject_or_a_multi_token_tail_for_a_sharded_name()
    {
        // given: 'orders' is sharded, so its 'orders.>' filter also matches the dotted name 'orders.audit'
        var arrivals = NatsArrivalNames.Create(
            MessageLane.Bus,
            ["orders"],
            new HashSet<string>(StringComparer.Ordinal) { "orders" },
            ["orders", "orders.audit"]
        );

        // when & then
        arrivals.Resolve("headless.bus.orders.audit").Should().BeNull("the subject is another message's own address");
        arrivals.Resolve("headless.bus.orders.a.b").Should().BeNull("a shard is a single token");
    }

    [Fact]
    public void should_take_the_producer_id_from_nats_msg_id()
    {
        // given
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal) { ["Nats-Msg-Id"] = "producer-7" };

        // when
        var facts = NatsConsumerClient.NativeFacts(headers, _JetStreamMsg(_V1ReplyTo(42)));

        // then
        facts.ProducerMessageId.Should().Be("producer-7");
    }

    [Fact]
    public void should_derive_the_position_from_stream_sequence_and_full_stored_nanos()
    {
        // given
        var headers = _EmptyHeaders();

        // when
        var v1 = NatsConsumerClient.NativeFacts(headers, _JetStreamMsg(_V1ReplyTo(42)));
        var v2 = NatsConsumerClient.NativeFacts(headers, _JetStreamMsg(_V2ReplyTo(42)));

        // then
        v1.ProducerMessageId.Should().BeNull();
        v1.PositionId.Should().Be($"nats:HEADLESS-BUS-RUNS:42:{_StoredNanos}");
        v2.PositionId.Should().Be(v1.PositionId);
        v1.StoredAt.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(_StoredNanos / 1_000_000));
    }

    [Fact]
    public void should_give_no_position_to_a_jetstream_delivery_without_metadata()
    {
        // when
        var facts = NatsConsumerClient.NativeFacts(_EmptyHeaders(), _JetStreamMsgWithoutMetadata(_RawSubject));

        // then
        facts.PositionId.Should().BeNull();
        facts.StoredAt.Should().BeNull();
    }

    [Fact]
    public void should_give_a_core_delivery_a_fresh_version_7_id()
    {
        // given
        var headers = _EmptyHeaders();

        // when
        var first = NatsConsumerClient.NativeFacts(headers, jetStream: null);
        var second = NatsConsumerClient.NativeFacts(headers, jetStream: null);

        // then
        Guid.Parse(first.PositionId!).Version.Should().Be(7);
        first.PositionId.Should().NotBe(second.PositionId);
    }

    [Fact]
    public async Task should_complete_a_headerless_jetstream_delivery_on_a_raw_route()
    {
        // given
        var msg = _JetStreamMsg(_V1ReplyTo(42));

        // when
        var received = await _DispatchAsync(_RawSubject, jsMsg: msg);

        // then
        received.Should().NotBeNull();
        var headers = received!.Value.Headers;
        headers[Headers.MessageName].Should().Be(_RawName);
        headers[Headers.MessageId].Should().Be($"nats:HEADLESS-BUS-RUNS:42:{_StoredNanos}");
        headers[Headers.ContractVersion].Should().Be("2");
        headers[Headers.TransportAddress].Should().Be(_RawSubject);
    }

    [Fact]
    public async Task should_prefer_nats_msg_id_over_the_position_for_a_raw_delivery()
    {
        // given
        var msg = _JetStreamMsg(_V1ReplyTo(42));
        var headers = new NatsHeaders { ["Nats-Msg-Id"] = "producer-7" };

        // when
        var received = await _DispatchAsync(_RawSubject, headers, msg);

        // then
        received!.Value.Headers[Headers.MessageId].Should().Be("producer-7");
    }

    [Fact]
    public async Task should_complete_a_headerless_core_delivery_on_a_raw_route()
    {
        // when
        var received = await _DispatchAsync(_RawSubject, settlement: new object());

        // then
        received.Should().NotBeNull();
        Guid.Parse(received!.Value.Headers[Headers.MessageId]!).Version.Should().Be(7);
    }

    [Theory]
    [InlineData("headless.bus.orders.placed", null, true)]
    [InlineData(_RawSubject, _StrictName, true)]
    [InlineData(_RawSubject, null, false)]
    public async Task should_terminate_malformed_or_unroutable_jetstream_delivery(
        string subject,
        string? headerMessageName,
        bool hasMetadata
    )
    {
        // given
        var msg = hasMetadata ? _JetStreamMsg(_V1ReplyTo(42), subject) : _JetStreamMsgWithoutMetadata(subject);
        var headers = headerMessageName is not null
            ? new NatsHeaders { [Headers.MessageName] = headerMessageName, [Headers.MessageId] = "m-1" }
            : null;

        // when
        var received = await _DispatchAsync(subject, headers, msg);

        // then
        received.Should().BeNull();
        await msg.Received(1).AckTerminateAsync(Arg.Any<AckOpts?>(), CancellationToken.None);
    }

    private async Task<TransportMessage?> _DispatchAsync(
        string subject,
        NatsHeaders? natsHeaders = null,
        INatsJSMsg<ReadOnlyMemory<byte>>? jsMsg = null,
        object? settlement = null
    )
    {
        await using var services = _Services();
        await using var client = new NatsConsumerClient("test-group", 0, _options, services)
        {
            OnLogCallback = _ => { },
        };
        await client.SubscribeAsync([_RawName, _StrictName], AbortToken);

        TransportMessage? received = null;
        client.OnMessageCallback = (message, _) =>
        {
            received = message;
            return Task.CompletedTask;
        };

        await client.DispatchEnvelopeAsync(
            subject,
            natsHeaders,
            "{}"u8.ToArray(),
            jsMsg,
            settlement ?? jsMsg!,
            AbortToken
        );

        return received;
    }

    private static ServiceProvider _Services()
    {
        MessageMetadata[] routes = [_Route(_RawName, "2", raw: true), _Route(_StrictName, "1", raw: false)];
        var registry = Substitute.For<IMessageMetadataRegistry>();
        registry.GetAll().Returns(routes);

        return new ServiceCollection()
            .AddSingleton(registry)
            .AddSingleton(new TransportEnvelopeGate(routes))
            .BuildServiceProvider();
    }

    private static MessageMetadata _Route(string name, string version, bool raw) =>
        new(
            new MessageRouteKey(typeof(object), name, MessageLane.Bus),
            typeof(object),
            version,
            correlationSelector: null,
            new Dictionary<Type, object>(),
            rawPayload: raw
        );

    private static Dictionary<string, string?> _EmptyHeaders() => [with(StringComparer.Ordinal)];

    private static HashSet<string> _NoShards() => [with(StringComparer.Ordinal)];

    private static INatsJSMsg<ReadOnlyMemory<byte>> _JetStreamMsgWithoutMetadata(string subject)
    {
        var msg = Substitute.For<INatsJSMsg<ReadOnlyMemory<byte>>>();
        msg.Subject.Returns(subject);
        msg.Metadata.Returns((NatsJSMsgMetadata?)null);
        return msg;
    }

    private static INatsJSMsg<ReadOnlyMemory<byte>> _JetStreamMsg(string replyTo, string subject = _RawSubject)
    {
        var msg = Substitute.For<INatsJSMsg<ReadOnlyMemory<byte>>>();
        msg.Subject.Returns(subject);
        msg.ReplyTo.Returns(replyTo);
        msg.Metadata.Returns(
            new NatsJSMsgMetadata(
                new NatsJSSequencePair(42, 7),
                NumDelivered: 1,
                NumPending: 0,
                DateTimeOffset.FromUnixTimeMilliseconds(_StoredNanos / 1_000_000),
                "HEADLESS-BUS-RUNS",
                "consumer",
                string.Empty
            )
        );
        return msg;
    }

    private static string _V1ReplyTo(ulong streamSequence) =>
        $"$JS.ACK.HEADLESS-BUS-RUNS.consumer.1.{streamSequence}.7.{_StoredNanos}.0";

    private static string _V2ReplyTo(ulong streamSequence) =>
        $"$JS.ACK._.ACCHASH.HEADLESS-BUS-RUNS.consumer.1.{streamSequence}.7.{_StoredNanos}.0.rand";
}
