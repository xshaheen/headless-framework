// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.RequestReply;
using Headless.Messaging.Transport;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Internal;

public sealed class DeliverWithinPublishTests : TestBase
{
    private static readonly DateTimeOffset _Now = new(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void should_stamp_absolute_utc_deadline_from_publish_time_when_deliver_within_is_set()
    {
        // given
        var factory = _CreateFactory(new FakeTimeProvider(_Now));

        // when
        var prepared = factory.Create(
            OrderPlaced.Topic,
            new OrderPlaced("o-1"),
            new PublishOptions { DeliverWithin = TimeSpan.FromMinutes(5) }
        );

        // then
        var stamped = prepared.Message.Headers[Headers.DeliverBy];
        stamped.Should().Be(_Now.AddMinutes(5).ToString("O", CultureInfo.InvariantCulture));
        DeliverByEnvelope.GetDeadline(prepared.Message.Headers).Should().Be(_Now.AddMinutes(5));
    }

    [Fact]
    public void should_not_stamp_deadline_when_deliver_within_is_not_set()
    {
        // given
        var factory = _CreateFactory(new FakeTimeProvider(_Now));

        // when
        var prepared = factory.Create(OrderPlaced.Topic, new OrderPlaced("o-1"), new PublishOptions());

        // then
        prepared.Message.Headers.Should().NotContainKey(Headers.DeliverBy);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void should_reject_non_positive_deliver_within_when_publishing(int seconds)
    {
        // given
        var factory = _CreateFactory(new FakeTimeProvider(_Now));
        var options = new PublishOptions { DeliverWithin = TimeSpan.FromSeconds(seconds) };

        // when
        var act = () => factory.Create(OrderPlaced.Topic, new OrderPlaced("o-1"), options);

        // then
        act.Should().Throw<ArgumentOutOfRangeException>().WithMessage("*DeliverWithin*positive*");
    }

    [Theory]
    [InlineData(5, 5)]
    [InlineData(10, 5)]
    public void should_reject_delay_that_reaches_the_deadline_when_publishing(
        int delayMinutes,
        int deliverWithinMinutes
    )
    {
        // given — a message due at or after its deadline could never be delivered
        var factory = _CreateFactory(new FakeTimeProvider(_Now));
        var options = new QueueOptions { DeliverWithin = TimeSpan.FromMinutes(deliverWithinMinutes) };

        // when
        var act = () =>
            factory.Create(
                OrderPlaced.Topic,
                new OrderPlaced("o-1"),
                options,
                delayTime: TimeSpan.FromMinutes(delayMinutes),
                lane: MessageLane.Queue
            );

        // then
        act.Should().Throw<ArgumentException>().WithMessage("*DeliverWithin*could never be delivered*");
    }

    [Fact]
    public void should_accept_delay_shorter_than_deliver_within_and_measure_deadline_from_publish_time()
    {
        // given
        var factory = _CreateFactory(new FakeTimeProvider(_Now));
        var options = new OutboxOptions { DeliverWithin = TimeSpan.FromMinutes(10) };

        // when
        var prepared = factory.Create(
            OrderPlaced.Topic,
            new OrderPlaced("o-1"),
            options,
            delayTime: TimeSpan.FromMinutes(3)
        );

        // then — the deadline counts from the publish call, not from when the delay ends
        DeliverByEnvelope.GetDeadline(prepared.Message.Headers).Should().Be(_Now.AddMinutes(10));
    }

    [Fact]
    public void should_reject_absolute_schedule_at_or_after_the_deadline_when_publishing()
    {
        // given
        var factory = _CreateFactory(new FakeTimeProvider(_Now));
        var options = new PublishOptions { DeliverWithin = TimeSpan.FromMinutes(1) };

        // when
        var act = () =>
            factory.Create(
                new OrderPlaced("o-1"),
                typeof(OrderPlaced),
                OrderPlaced.Topic.Name,
                options,
                delayTime: null,
                publishAt: _Now.AddMinutes(2),
                MessageLane.Bus
            );

        // then
        act.Should().Throw<ArgumentException>().WithMessage("*scheduled at*");
    }

    [Fact]
    public void should_reject_custom_deliver_by_header_when_publishing()
    {
        // given — the literal pins the wire name so a renamed constant cannot free it for custom headers
        var factory = _CreateFactory(new FakeTimeProvider(_Now));
        var options = new PublishOptions
        {
            Headers = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["headless-deliver-by"] = _Now.AddYears(1).ToString("O", CultureInfo.InvariantCulture),
            },
        };

        // when
        var act = () => factory.Create(OrderPlaced.Topic, new OrderPlaced("o-1"), options);

        // then
        Headers.DeliverBy.Should().Be("headless-deliver-by");
        act.Should().Throw<InvalidOperationException>().WithMessage("*headless-deliver-by*reserved*");
    }

    [Fact]
    public void should_not_stamp_deadline_on_a_request_when_middleware_sets_deliver_within()
    {
        // given — a request is never dropped before it is sent, or its caller would wait out the timeout for nothing
        var factory = _CreateFactory(new FakeTimeProvider(_Now));
        var options = new QueueOptions { DeliverWithin = TimeSpan.FromMilliseconds(1) };
        var stamp = new RequestStamp("request-1", "reply-address", _Now.AddSeconds(30), _ => { });

        // when
        var prepared = factory.CreateRequest(
            new OrderPlaced("o-1"),
            typeof(OrderPlaced),
            OrderPlaced.Topic.Name,
            options,
            stamp
        );

        // then
        prepared.Message.Headers.Should().NotContainKey(Headers.DeliverBy);
    }

    [Fact]
    public void should_carry_deliver_within_when_built_by_publish_and_queue_builders()
    {
        // when
        var publish = new PublishOptionsBuilder().WithDeliverWithin(TimeSpan.FromSeconds(30)).Build();
        var queue = new QueueOptionsBuilder().WithDeliverWithin(TimeSpan.FromSeconds(45)).Build();
        var cleared = new QueueOptionsBuilder()
            .WithDeliverWithin(TimeSpan.FromSeconds(45))
            .WithDeliverWithin(null)
            .Build();

        // then
        publish.DeliverWithin.Should().Be(TimeSpan.FromSeconds(30));
        queue.DeliverWithin.Should().Be(TimeSpan.FromSeconds(45));
        cleared.DeliverWithin.Should().BeNull();
    }

    [Fact]
    public void should_compare_deliver_within_in_option_equality_and_hash_code()
    {
        // given
        var a = new PublishOptions { DeliverWithin = TimeSpan.FromSeconds(30) };
        var same = new PublishOptions { DeliverWithin = TimeSpan.FromSeconds(30) };
        var different = new PublishOptions { DeliverWithin = TimeSpan.FromSeconds(31) };

        // then
        a.Should().Be(same);
        a.GetHashCode().Should().Be(same.GetHashCode());
        a.Should().NotBe(different);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("not-a-date", false)]
    [InlineData("2026-10-15T11:59:59.0000000+00:00", true)]
    [InlineData("2026-10-15T12:00:00.0000000+00:00", true)]
    [InlineData("2026-10-15T12:00:01.0000000+00:00", false)]
    public void should_treat_only_a_readable_past_deadline_as_expired(string? value, bool expired)
    {
        // given — an unreadable value is ignored, so a malformed foreign header cannot discard messages
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (value is not null)
        {
            headers[Headers.DeliverBy] = value;
        }

        // then
        DeliverByEnvelope.IsExpired(headers, _Now).Should().Be(expired);
    }

    [Theory]
    [InlineData(MessageLane.Queue, 90, null, false, 90)] // deliver-by alone
    [InlineData(MessageLane.Queue, null, 20, true, 20)] // a request's reply deadline alone
    [InlineData(MessageLane.Queue, 90, 20, true, 20)] // both: the earlier wins
    [InlineData(MessageLane.Queue, 20, 90, true, 20)] // both, other order
    [InlineData(MessageLane.Bus, null, 20, true, null)] // request headers on a Bus message make no request
    [InlineData(MessageLane.Queue, null, 20, false, null)] // a deadline without a reply address is no request
    [InlineData(MessageLane.Queue, -5, null, false, null)] // already passed
    [InlineData(MessageLane.Queue, null, -5, true, null)] // request already expired
    [InlineData(MessageLane.Queue, null, null, false, null)] // no deadline at all
    public void should_derive_broker_time_to_live_from_the_earliest_deadline(
        MessageLane lane,
        int? deliverBySeconds,
        int? requestDeadlineSeconds,
        bool hasReplyTo,
        int? expectedSeconds
    )
    {
        // given
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (deliverBySeconds is { } deliverBy)
        {
            headers[Headers.DeliverBy] = _Now.AddSeconds(deliverBy).ToString("O", CultureInfo.InvariantCulture);
        }

        if (requestDeadlineSeconds is { } requestDeadline)
        {
            headers[Headers.RequestDeadline] = _Now.AddSeconds(requestDeadline)
                .ToString("O", CultureInfo.InvariantCulture);
        }

        if (hasReplyTo)
        {
            headers[Headers.ReplyTo] = "reply-address";
        }

        // when
        var timeToLive = DeliverByEnvelope.GetTimeToLive(lane, headers, _Now);

        // then
        timeToLive.Should().Be(expectedSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null);
    }

    [Fact]
    public void should_stamp_contract_deliver_within_on_every_lane_when_the_publish_sets_none()
    {
        // given
        using var provider = _CreateProviderWithContractDeliverWithin(TimeSpan.FromMinutes(2));
        var factory = provider.GetRequiredService<IMessagePublishRequestFactory>();

        // when
        var bus = factory.Create(OrderPlaced.Topic, new OrderPlaced("o-1"), new PublishOptions());
        var queue = factory.Create(
            OrderPlaced.Topic,
            new OrderPlaced("o-1"),
            new QueueOptions(),
            lane: MessageLane.Queue
        );
        var outbox = factory.Create(OrderPlaced.Topic, new OrderPlaced("o-1"), new OutboxOptions());
        var delayed = factory.Create(
            OrderPlaced.Topic,
            new OrderPlaced("o-1"),
            new QueueOptions(),
            TimeSpan.FromMinutes(1),
            MessageLane.Queue
        );
        var named = factory.Create(OrderPlaced.Topic, new OrderPlaced("o-1"), new PublishOptions());

        // then — the contract default counts from the publish call, as a per-call value does
        DeliverByEnvelope.GetDeadline(bus.Message.Headers).Should().Be(_Now.AddMinutes(2));
        DeliverByEnvelope.GetDeadline(named.Message.Headers).Should().Be(_Now.AddMinutes(2));
        DeliverByEnvelope.GetDeadline(queue.Message.Headers).Should().Be(_Now.AddMinutes(2));
        DeliverByEnvelope.GetDeadline(outbox.Message.Headers).Should().Be(_Now.AddMinutes(2));
        DeliverByEnvelope.GetDeadline(delayed.Message.Headers).Should().Be(_Now.AddMinutes(2));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(1)]
    public void should_let_a_per_call_deliver_within_override_the_contract_default(int perCallMinutes)
    {
        // given
        using var provider = _CreateProviderWithContractDeliverWithin(TimeSpan.FromMinutes(2));
        var factory = provider.GetRequiredService<IMessagePublishRequestFactory>();

        // when
        var prepared = factory.Create(
            OrderPlaced.Topic,
            new OrderPlaced("o-1"),
            new PublishOptions { DeliverWithin = TimeSpan.FromMinutes(perCallMinutes) }
        );

        // then
        DeliverByEnvelope.GetDeadline(prepared.Message.Headers).Should().Be(_Now.AddMinutes(perCallMinutes));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void should_reject_a_delay_or_schedule_that_reaches_the_contract_deliver_within(bool absoluteSchedule)
    {
        // given
        using var provider = _CreateProviderWithContractDeliverWithin(TimeSpan.FromMinutes(2));
        var factory = provider.GetRequiredService<IMessagePublishRequestFactory>();

        // when
        Action act = absoluteSchedule
            ? () =>
                factory.Create(
                    new OrderPlaced("o-1"),
                    typeof(OrderPlaced),
                    OrderPlaced.Topic.Name,
                    new PublishOptions(),
                    delayTime: null,
                    publishAt: _Now.AddMinutes(5),
                    MessageLane.Bus
                )
            : () =>
                factory.Create(
                    OrderPlaced.Topic,
                    new OrderPlaced("o-1"),
                    new QueueOptions(),
                    TimeSpan.FromMinutes(5),
                    MessageLane.Queue
                );

        // then — the message names the contract default, so the caller knows a longer per-call value fixes it
        act.Should().Throw<ArgumentException>().WithMessage("*contract*DeliverWithin*could never be delivered*");
    }

    [Fact]
    public void should_not_stamp_the_contract_deliver_within_on_a_request()
    {
        // given — a dropped request would leave its caller waiting out the timeout for a reply that cannot come
        using var provider = _CreateProviderWithContractDeliverWithin(TimeSpan.FromMilliseconds(1));
        var factory = provider.GetRequiredService<IMessagePublishRequestFactory>();
        var stamp = new RequestStamp("request-1", "reply-address", _Now.AddSeconds(30), _ => { });

        // when
        var prepared = factory.CreateRequest(
            new OrderPlaced("o-1"),
            typeof(OrderPlaced),
            OrderPlaced.Topic.Name,
            new QueueOptions(),
            stamp
        );

        // then
        prepared.Message.Headers.Should().NotContainKey(Headers.DeliverBy);
    }

    [Fact]
    public void should_keep_the_contract_deliver_within_when_a_consumer_registration_joins_the_route()
    {
        // given — a generated consumer joins the contract's route and declares no deadline of its own
        var contract = new MessageRegistration(
            typeof(OrderPlaced),
            MessageLane.Bus,
            "orders.placed",
            CorrelationSelector: null,
            new Dictionary<Type, object>(),
            [],
            DeliverWithin: TimeSpan.FromMinutes(2)
        );
        var consumer = MessageRegistration.ConsumerOnly(
            typeof(OrderPlaced),
            MessageLane.Bus,
            "orders.placed",
            new MessageConsumerRegistration(typeof(object), MessageLane.Bus, "billing", Dispatch: null),
            MessageOptions.InitialContractVersion
        );
        var route = new MessageRouteKey(typeof(OrderPlaced), "orders.placed", MessageLane.Bus);

        // when — the fold must not let the consumer's missing deadline erase the contract's, in either order
        new MessageMetadataRegistry([contract, consumer]).TryGet(route, out var contractFirst);
        new MessageMetadataRegistry([consumer, contract]).TryGet(route, out var consumerFirst);

        // then
        contractFirst!.DeliverWithin.Should().Be(TimeSpan.FromMinutes(2));
        consumerFirst!.DeliverWithin.Should().Be(TimeSpan.FromMinutes(2));
    }

    private static ServiceProvider _CreateProviderWithContractDeliverWithin(TimeSpan deliverWithin)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(_Now));
        services.ConfigureMessaging(messaging =>
            messaging.Message(OrderPlaced.Topic, MessageLanes.Both).DeliverWithin(deliverWithin)
        );
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });

        return services.BuildServiceProvider();
    }

    private static MessagePublishRequestFactory _CreateFactory(TimeProvider timeProvider)
    {
        return new MessagePublishRequestFactory(
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            timeProvider,
            Options.Create(new MessagingOptions()),
            new ConsumerRegistry(),
            new NullCurrentTenant()
        );
    }

    public sealed record OrderPlaced(string OrderId)
    {
        public static readonly SignalTopic<OrderPlaced> Topic = new("orders.placed");
    }
}
