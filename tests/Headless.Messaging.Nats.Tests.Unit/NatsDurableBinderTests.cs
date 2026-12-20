// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Messaging.Nats;
using Headless.Testing.Tests;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace Tests;

public sealed class NatsDurableBinderTests : TestBase
{
    private const string _Stream = "headless-bus-orders";
    private const string _Durable = "bus_billing";
    private const string _LegacyCreated = "bus-billing-orders-created";
    private const string _LegacyUpdated = "bus-billing-orders-updated";

    private readonly INatsJSContext _js = Substitute.For<INatsJSContext>();
    private readonly List<string> _warnings = [];

    public NatsDurableBinderTests()
    {
        _js.GetConsumerAsync(_Stream, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<INatsJSConsumer>>(_ => throw _NotFound());
        _js.GetStreamAsync(_Stream, Arg.Any<StreamInfoRequest?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var stream = Substitute.For<INatsJSStream>();
                stream.Info.Returns(new StreamInfo { State = new StreamState { LastSeq = 900 } });
                return new ValueTask<INatsJSStream>(stream);
            });
        _js.CreateConsumerAsync(_Stream, Arg.Any<ConsumerConfig>(), Arg.Any<CancellationToken>())
            .Returns(call => new ValueTask<INatsJSConsumer>(_Consumer(call.Arg<ConsumerConfig>())));
        _js.CreateOrUpdateConsumerAsync(_Stream, Arg.Any<ConsumerConfig>(), Arg.Any<CancellationToken>())
            .Returns(call => new ValueTask<INatsJSConsumer>(_Consumer(call.Arg<ConsumerConfig>())));
    }

    #region MergeFilters

    [Fact]
    public void should_keep_disjoint_filters_in_order()
    {
        NatsDurableBinder
            .MergeFilters(["headless.bus.orders.created", "headless.bus.orders.created.>", "headless.bus.orders.paid"])
            .Should()
            .Equal("headless.bus.orders.created", "headless.bus.orders.created.>", "headless.bus.orders.paid");
    }

    [Fact]
    public void should_drop_a_filter_another_filter_covers()
    {
        NatsDurableBinder
            .MergeFilters(["acme.*.runs.*.result", "acme.t1.runs.r1.result", "acme.*.runs.*.result"])
            .Should()
            .Equal("acme.*.runs.*.result");
    }

    [Fact]
    public void should_refuse_filters_that_overlap_without_one_covering_the_other()
    {
        var act = () => NatsDurableBinder.MergeFilters(["acme.*.runs", "acme.t1.*"]);

        act.Should().Throw<InvalidOperationException>().WithMessage("*'acme.*.runs'*'acme.t1.*'*overlap*");
    }

    #endregion

    #region HandOffSequenceAsync

    [Fact]
    public async Task should_not_hand_off_when_no_legacy_durable_exists()
    {
        var start = await NatsDurableBinder.HandOffSequenceAsync(_js, _Stream, [_LegacyCreated], AbortToken);

        start.Should().BeNull();
    }

    [Fact]
    public async Task should_start_after_the_lowest_acknowledgement_floor_of_a_legacy_durable_with_pending_messages()
    {
        // given - "created" still has messages to deliver; "updated" stopped further on
        _Legacy(_LegacyCreated, ackFloor: 120, numPending: 3, numAckPending: 0);
        _Legacy(_LegacyUpdated, ackFloor: 400, numPending: 0, numAckPending: 2);

        // when
        var start = await NatsDurableBinder.HandOffSequenceAsync(
            _js,
            _Stream,
            [_LegacyCreated, _LegacyUpdated],
            AbortToken
        );

        // then
        start.Should().Be(121UL);
    }

    [Fact]
    public async Task should_treat_a_caught_up_legacy_durable_as_stopped_at_the_stream_end()
    {
        // given - a rarely published subject's ack floor stays far behind the stream although nothing is pending
        _Legacy(_LegacyCreated, ackFloor: 5, numPending: 0, numAckPending: 0);
        _Legacy(_LegacyUpdated, ackFloor: 890, numPending: 0, numAckPending: 0);

        // when
        var start = await NatsDurableBinder.HandOffSequenceAsync(
            _js,
            _Stream,
            [_LegacyCreated, _LegacyUpdated],
            AbortToken
        );

        // then - no replay of the busy subject's history
        start.Should().Be(901UL);
    }

    #endregion

    #region BindAsync

    [Fact]
    public async Task should_create_or_update_a_queue_durable_as_configured()
    {
        var config = new ConsumerConfig("queue-orders") { FilterSubject = "headless.queue.orders" };

        await NatsDurableBinder.BindAsync(_js, _Stream, config, [], _warnings.Add, AbortToken);

        await _js.Received(1).CreateOrUpdateConsumerAsync(_Stream, config, Arg.Any<CancellationToken>());
        await _js.DidNotReceiveWithAnyArgs().CreateConsumerAsync(default!, default!, AbortToken);
    }

    [Fact]
    public async Task should_create_a_new_bus_durable_at_the_hand_off_sequence_and_delete_the_legacy_durables()
    {
        // given
        _Legacy(_LegacyCreated, ackFloor: 120, numPending: 3, numAckPending: 0);

        // when
        await NatsDurableBinder.BindAsync(
            _js,
            _Stream,
            _BusConfig(),
            [_LegacyCreated, _LegacyUpdated],
            _warnings.Add,
            AbortToken
        );

        // then
        await _js.Received(1)
            .CreateConsumerAsync(
                _Stream,
                Arg.Is<ConsumerConfig>(c =>
                    c.DeliverPolicy == ConsumerConfigDeliverPolicy.ByStartSequence && c.OptStartSeq == 121
                ),
                Arg.Any<CancellationToken>()
            );
        await _js.Received(1).DeleteConsumerAsync(_Stream, _LegacyCreated, Arg.Any<CancellationToken>());
        await _js.Received(1).DeleteConsumerAsync(_Stream, _LegacyUpdated, Arg.Any<CancellationToken>());
        _warnings.Should().ContainSingle().Which.Should().Contain("stream sequence 121");
    }

    [Fact]
    public async Task should_create_a_new_bus_durable_at_new_messages_when_nothing_to_hand_off()
    {
        await NatsDurableBinder.BindAsync(_js, _Stream, _BusConfig(), [_LegacyCreated], _warnings.Add, AbortToken);

        await _js.Received(1)
            .CreateConsumerAsync(
                _Stream,
                Arg.Is<ConsumerConfig>(c => c.DeliverPolicy == ConsumerConfigDeliverPolicy.New),
                Arg.Any<CancellationToken>()
            );
        _warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task should_keep_the_start_position_of_an_existing_bus_durable()
    {
        // given - the durable was created by a hand-off, so it starts at a sequence
        var existing = _Consumer(
            _BusConfig() with
            {
                DeliverPolicy = ConsumerConfigDeliverPolicy.ByStartSequence,
                OptStartSeq = 77,
            }
        );
        _js.GetConsumerAsync(_Stream, _Durable, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<INatsJSConsumer>(existing));

        // when
        await NatsDurableBinder.BindAsync(_js, _Stream, _BusConfig(), [_LegacyCreated], _warnings.Add, AbortToken);

        // then - updated in place without the start change JetStream refuses, and no second hand-off
        await _js.Received(1)
            .CreateOrUpdateConsumerAsync(
                _Stream,
                Arg.Is<ConsumerConfig>(c =>
                    c.DeliverPolicy == ConsumerConfigDeliverPolicy.ByStartSequence && c.OptStartSeq == 77
                ),
                Arg.Any<CancellationToken>()
            );
        await _js.DidNotReceiveWithAnyArgs().CreateConsumerAsync(default!, default!, AbortToken);
        await _js.DidNotReceiveWithAnyArgs().GetStreamAsync(default!, default, AbortToken);
        _warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task should_delete_legacy_durables_left_behind_when_binding_an_existing_bus_durable()
    {
        // given - an earlier hand-off created the durable but stopped before its deletes, or an old replica recreated a
        // legacy durable during a rolling deploy
        var existing = _Consumer(_BusConfig());
        _js.GetConsumerAsync(_Stream, _Durable, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<INatsJSConsumer>(existing));
        _Legacy(_LegacyUpdated, ackFloor: 3, numPending: 5, numAckPending: 0);

        // when
        await NatsDurableBinder.BindAsync(
            _js,
            _Stream,
            _BusConfig(),
            [_LegacyCreated, _LegacyUpdated],
            _warnings.Add,
            AbortToken
        );

        // then - both are deleted, and the existing durable keeps its own start
        await _js.Received(1).DeleteConsumerAsync(_Stream, _LegacyCreated, Arg.Any<CancellationToken>());
        await _js.Received(1).DeleteConsumerAsync(_Stream, _LegacyUpdated, Arg.Any<CancellationToken>());
        await _js.DidNotReceiveWithAnyArgs().CreateConsumerAsync(default!, default!, AbortToken);
        _warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task should_bind_the_durable_another_client_created_first()
    {
        // given - the create loses a race, then the lookup finds the winner's durable
        var lookups = 0;
        _js.GetConsumerAsync(_Stream, _Durable, Arg.Any<CancellationToken>())
            .Returns(_ =>
                Interlocked.Increment(ref lookups) == 1
                    ? throw _NotFound()
                    : new ValueTask<INatsJSConsumer>(_Consumer(_BusConfig()))
            );
        _js.CreateConsumerAsync(_Stream, Arg.Any<ConsumerConfig>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<INatsJSConsumer>>(_ =>
                throw new NatsJSApiException(new ApiError { Code = 400, ErrCode = 10148 })
            );

        // when
        await NatsDurableBinder.BindAsync(_js, _Stream, _BusConfig(), [_LegacyCreated], _warnings.Add, AbortToken);

        // then
        await _js.Received(1)
            .CreateOrUpdateConsumerAsync(_Stream, Arg.Any<ConsumerConfig>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_warn_and_continue_when_a_legacy_durable_cannot_be_deleted()
    {
        // given
        _Legacy(_LegacyCreated, ackFloor: 10, numPending: 1, numAckPending: 0);
        _js.DeleteConsumerAsync(_Stream, _LegacyCreated, Arg.Any<CancellationToken>())
            .Returns<ValueTask<bool>>(_ =>
                throw new NatsJSApiException(new ApiError { Code = 403, Description = "permissions violation" })
            );

        // when
        var consumer = await NatsDurableBinder.BindAsync(
            _js,
            _Stream,
            _BusConfig(),
            [_LegacyCreated],
            _warnings.Add,
            AbortToken
        );

        // then
        consumer.Should().NotBeNull();
        _warnings.Should().Contain(w => w.Contains($"nats consumer rm {_Stream} {_LegacyCreated}"));
    }

    [Fact]
    public async Task should_fail_when_the_server_drops_the_filter_subjects()
    {
        // given - a server before 2.10 echoes no FilterSubjects
        _js.CreateConsumerAsync(_Stream, Arg.Any<ConsumerConfig>(), Arg.Any<CancellationToken>())
            .Returns(call => new ValueTask<INatsJSConsumer>(
                _Consumer(call.Arg<ConsumerConfig>() with { FilterSubjects = null })
            ));

        // when
        var act = () =>
            NatsDurableBinder.BindAsync(_js, _Stream, _BusConfig(), [_LegacyCreated], _warnings.Add, AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*2.10*");
    }

    #endregion

    #region RequireAsync

    [Fact]
    public async Task should_bind_an_existing_durable_without_writing()
    {
        // given
        var config = _BusConfig();
        var live = _Consumer(config);
        _js.GetConsumerAsync(_Stream, _Durable, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<INatsJSConsumer>(live));

        // when
        var consumer = await NatsDurableBinder.RequireAsync(_js, _Stream, config, AbortToken);

        // then
        consumer.Info.Name.Should().Be(_Durable);
        await _js.DidNotReceive()
            .CreateOrUpdateConsumerAsync(Arg.Any<string>(), Arg.Any<ConsumerConfig>(), Arg.Any<CancellationToken>());
        await _js.DidNotReceive()
            .CreateConsumerAsync(Arg.Any<string>(), Arg.Any<ConsumerConfig>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_name_the_missing_durable_and_the_deploy_step_when_require()
    {
        // when - the server answers 404 with the consumer-not-found code
        var act = () => NatsDurableBinder.RequireAsync(_js, _Stream, _BusConfig(), AbortToken);

        // then
        await act.Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage($"*durable consumer '{_Stream}/{_Durable}' does not exist*resources provision*");
        await _js.DidNotReceive()
            .CreateConsumerAsync(Arg.Any<string>(), Arg.Any<ConsumerConfig>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_name_the_missing_stream_when_require()
    {
        // given
        _js.GetConsumerAsync(_Stream, _Durable, Arg.Any<CancellationToken>())
            .Returns<ValueTask<INatsJSConsumer>>(_ =>
                throw new NatsJSApiException(new ApiError { Code = 404, ErrCode = 10059 })
            );

        // when
        var act = () => NatsDurableBinder.RequireAsync(_js, _Stream, _BusConfig(), AbortToken);

        // then
        await act.Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage($"*stream '{_Stream}' does not exist*resources provision*");
    }

    [Fact]
    public async Task should_refuse_a_durable_that_filters_on_other_subjects_when_require()
    {
        // given - the live durable reads only one of the two subjects this host consumes
        var live = _Consumer(new ConsumerConfig(_Durable) { FilterSubject = "headless.bus.orders.created" });
        _js.GetConsumerAsync(_Stream, _Durable, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<INatsJSConsumer>(live));

        // when
        var act = () => NatsDurableBinder.RequireAsync(_js, _Stream, _BusConfig(), AbortToken);

        // then
        await act.Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage("*filters on other subjects*resources provision*");
    }

    [Theory]
    [InlineData(ConsumerConfigAckPolicy.All)]
    [InlineData(ConsumerConfigAckPolicy.None)]
    public async Task should_refuse_a_durable_without_explicit_ack_policy_when_require(
        ConsumerConfigAckPolicy ackPolicy
    )
    {
        // given - a live durable configured with a non-Explicit policy would lose concurrent deliveries
        var live = _Consumer(_BusConfig() with { AckPolicy = ackPolicy });
        _js.GetConsumerAsync(_Stream, _Durable, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<INatsJSConsumer>(live));

        // when
        var act = () => NatsDurableBinder.RequireAsync(_js, _Stream, _BusConfig(), AbortToken);

        // then
        await act.Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage($"*'{_Stream}/{_Durable}'*AckPolicy*Explicit*");
    }

    [Theory]
    [InlineData(ConsumerConfigAckPolicy.All)]
    [InlineData(ConsumerConfigAckPolicy.None)]
    public async Task should_refuse_an_existing_bus_durable_without_explicit_ack_policy_when_bind(
        ConsumerConfigAckPolicy ackPolicy
    )
    {
        // given
        var existing = _Consumer(_BusConfig() with { AckPolicy = ackPolicy });
        _js.GetConsumerAsync(_Stream, _Durable, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<INatsJSConsumer>(existing));

        // when
        var act = () =>
            NatsDurableBinder.BindAsync(_js, _Stream, _BusConfig(), [_LegacyCreated], _warnings.Add, AbortToken);

        // then - refused before updating the durable or deleting legacy durables
        await act.Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage($"*'{_Stream}/{_Durable}'*AckPolicy*Explicit*");
        await _js.DidNotReceive()
            .CreateOrUpdateConsumerAsync(Arg.Any<string>(), Arg.Any<ConsumerConfig>(), Arg.Any<CancellationToken>());
        await _js.DidNotReceive()
            .DeleteConsumerAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(ConsumerConfigAckPolicy.All)]
    [InlineData(ConsumerConfigAckPolicy.None)]
    public async Task should_refuse_a_queue_durable_without_explicit_ack_policy_when_bind(
        ConsumerConfigAckPolicy ackPolicy
    )
    {
        // given - the server rejects updating an immutable AckPolicy on an existing queue durable
        var config = new ConsumerConfig("queue-orders") { FilterSubject = "headless.queue.orders" };
        var existing = _Consumer(config with { AckPolicy = ackPolicy });
        _js.CreateOrUpdateConsumerAsync(_Stream, config, Arg.Any<CancellationToken>())
            .Returns<ValueTask<INatsJSConsumer>>(_ =>
                throw new NatsJSApiException(
                    new ApiError
                    {
                        Code = 400,
                        ErrCode = 10012,
                        Description = "consumer ack policy can not be updated",
                    }
                )
            );
        _js.GetConsumerAsync(_Stream, "queue-orders", Arg.Any<CancellationToken>())
            .Returns(new ValueTask<INatsJSConsumer>(existing));

        // when
        var act = () => NatsDurableBinder.BindAsync(_js, _Stream, config, [], _warnings.Add, AbortToken);

        // then
        await act.Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage($"*'{_Stream}/queue-orders'*AckPolicy*Explicit*");
    }

    [Fact]
    public async Task should_rethrow_original_api_error_when_queue_durable_bind_fails_and_lookup_finds_no_ack_policy_mismatch()
    {
        // given - CreateOrUpdateConsumerAsync fails for an unrelated reason (stream missing)
        var config = new ConsumerConfig("queue-orders") { FilterSubject = "headless.queue.orders" };
        var streamNotFound = new NatsJSApiException(
            new ApiError
            {
                Code = 404,
                ErrCode = 10059,
                Description = "stream not found",
            }
        );
        _js.CreateOrUpdateConsumerAsync(_Stream, config, Arg.Any<CancellationToken>())
            .Returns<ValueTask<INatsJSConsumer>>(_ => throw streamNotFound);
        _js.GetConsumerAsync(_Stream, "queue-orders", Arg.Any<CancellationToken>())
            .Returns<ValueTask<INatsJSConsumer>>(_ => throw streamNotFound);

        // when
        var act = () => NatsDurableBinder.BindAsync(_js, _Stream, config, [], _warnings.Add, AbortToken);

        // then
        var ex = await act.Should().ThrowAsync<NatsJSApiException>();
        ex.Which.Should().BeSameAs(streamNotFound);
    }

    [Fact]
    public async Task should_refuse_echoed_durable_without_explicit_ack_policy_when_bind()
    {
        // given - the server echoes a non-Explicit policy on the bound queue durable
        var config = new ConsumerConfig("queue-orders") { FilterSubject = "headless.queue.orders" };
        var echoed = _Consumer(config with { AckPolicy = ConsumerConfigAckPolicy.All });
        _js.CreateOrUpdateConsumerAsync(_Stream, config, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<INatsJSConsumer>(echoed));

        // when
        var act = () => NatsDurableBinder.BindAsync(_js, _Stream, config, [], _warnings.Add, AbortToken);

        // then
        await act.Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage($"*'{_Stream}/queue-orders'*AckPolicy*Explicit*");
    }

    #endregion

    private static ConsumerConfig _BusConfig() =>
        new(_Durable)
        {
            DeliverPolicy = ConsumerConfigDeliverPolicy.New,
            FilterSubjects = ["headless.bus.orders.created", "headless.bus.orders.updated"],
        };

    private void _Legacy(string durable, ulong ackFloor, ulong numPending, int numAckPending)
    {
        var consumer = Substitute.For<INatsJSConsumer>();
        consumer.Info.Returns(
            new ConsumerInfo
            {
                StreamName = _Stream,
                Name = durable,
                Config = new ConsumerConfig(durable),
                AckFloor = new SequenceInfo { StreamSeq = ackFloor },
                NumPending = numPending,
                NumAckPending = numAckPending,
            }
        );
        _js.GetConsumerAsync(_Stream, durable, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<INatsJSConsumer>(consumer));
    }

    private static INatsJSConsumer _Consumer(ConsumerConfig config)
    {
        var consumer = Substitute.For<INatsJSConsumer>();
        consumer.Info.Returns(
            new ConsumerInfo
            {
                StreamName = _Stream,
                Name = config.Name!,
                Config = config,
            }
        );
        return consumer;
    }

    private static NatsJSApiException _NotFound() =>
        new(
            new ApiError
            {
                Code = 404,
                ErrCode = 10014,
                Description = "consumer not found",
            }
        );
}
