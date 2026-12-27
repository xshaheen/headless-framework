// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Nats;
using Headless.Testing.Tests;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using MsOptions = Microsoft.Extensions.Options;

namespace Tests;

public sealed class NatsStreamProvisionerTests : TestBase
{
    private static readonly HashSet<string> _NoShards = [with(StringComparer.Ordinal)];

    [Fact]
    public void should_declare_the_whole_stream_key_when_build_stream_subjects_for_a_prefixed_name()
    {
        NatsStreamProvisioner.BuildStreamSubjects("orders", ["orders.created"], _NoShards).Should().Equal("orders.>");
    }

    [Fact]
    public void should_declare_the_bare_key_only_for_a_name_equal_to_it_when_build_stream_subjects()
    {
        NatsStreamProvisioner.BuildStreamSubjects("orders", ["orders"], _NoShards).Should().Equal("orders");
        NatsStreamProvisioner
            .BuildStreamSubjects("orders", ["orders", "orders.created"], _NoShards)
            .Should()
            .Equal("orders", "orders.>");
    }

    [Fact]
    public void should_ask_for_the_same_subjects_whichever_names_a_host_declares_when_build_stream_subjects()
    {
        // given - a publisher that only knows one message and a consumer that knows two, on one stream key
        var publisher = NatsStreamProvisioner.BuildStreamSubjects("orders", ["orders.placed"], _NoShards);
        var consumer = NatsStreamProvisioner.BuildStreamSubjects(
            "orders",
            ["orders.placed", "orders.cancelled", "orders.placed.eu"],
            new HashSet<string>(StringComparer.Ordinal) { "orders.placed" }
        );

        // then - whichever service provisions the stream covers the other
        publisher.Should().Equal(consumer);
    }

    [Theory]
    [InlineData("orders.created", "orders")]
    [InlineData("orders.us.east.created", "orders")]
    [InlineData("orders", "orders")]
    public void should_take_the_first_name_segment_as_the_stream_key(string messageName, string expected)
    {
        NatsStreamProvisioner.StreamKey(messageName).Should().Be(expected);
    }

    [Fact]
    public void should_cover_every_consumer_filter_with_the_stream_subjects()
    {
        // given
        var sharded = new HashSet<string>(StringComparer.Ordinal) { "orders.created" };
        string[] names = ["orders", "orders.created", "orders.updated"];

        // when
        var streamSubjects = NatsStreamProvisioner.BuildStreamSubjects("orders", names, sharded);
        var consumerSubjects = NatsConsumerClient.BuildConsumerSubjects(names, sharded);

        // then - JetStream delivers nothing to a filter the stream does not carry
        NatsStreamReconciliation.FindUncoveredSubjects(consumerSubjects, [.. streamSubjects]).Should().BeEmpty();
    }

    [Fact]
    public async Task should_create_the_stream_with_the_whole_key_when_ensuring_it()
    {
        // given
        var js = _CreateJetStreamWithoutStreams();
        var provisioner = _CreateProvisioner();

        // when
        await provisioner.EnsureAsync(js, MessageLane.Queue, ["orders.placed"], _NoShards, AbortToken);

        // then
        await js.Received(1)
            .CreateStreamAsync(
                Arg.Is<StreamConfig>(config =>
                    config.Name == "headless-queue-orders"
                    && config.Retention == StreamConfigRetention.Workqueue
                    && config.Subjects!.SequenceEqual(new[] { "headless.queue.orders.>" })
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_cancel_an_ensure_that_outlives_the_stream_create_timeout()
    {
        // given - the stream lookup never answers, so only StreamCreateTimeout ends it
        var js = _CreateJetStreamWithoutStreams();
        js.GetStreamAsync(Arg.Any<string>(), Arg.Any<StreamInfoRequest?>(), Arg.Any<CancellationToken>())
            .Returns(call => _NeverAnswerAsync(call.Arg<CancellationToken>()));
        var provisioner = new NatsStreamProvisioner(
            MsOptions.Options.Create(new NatsMessagingOptions { StreamCreateTimeout = TimeSpan.FromMilliseconds(50) })
        );

        // when
        var act = () => provisioner.EnsureAsync(js, MessageLane.Bus, ["orders.placed"], _NoShards, AbortToken);

        // then - the timeout surfaces as a cancellation the caller did not request
        await act.Should().ThrowAsync<OperationCanceledException>();
        await js.DidNotReceive().CreateStreamAsync(Arg.Any<StreamConfig>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_add_the_key_when_an_existing_stream_does_not_carry_it()
    {
        // given - a stream an earlier version created with one exact subject
        var js = Substitute.For<INatsJSContext>();
        var live = _CreateStream(
            new StreamConfig
            {
                Name = "headless-bus-orders",
                Subjects = ["headless.bus.orders.placed"],
                Storage = StreamConfigStorage.File,
                Retention = StreamConfigRetention.Interest,
                NoAck = false,
            }
        );
        js.GetStreamAsync("headless-bus-orders", Arg.Any<StreamInfoRequest?>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<INatsJSStream>(live));
        var provisioner = _CreateProvisioner();

        // when
        await provisioner.EnsureAsync(js, MessageLane.Bus, ["orders.cancelled"], _NoShards, AbortToken);
        var check = () =>
            provisioner.CheckStream(
                MessageLane.Bus,
                provisioner.Resolve(MessageLane.Bus, "orders.cancelled"),
                live.Info
            );

        // then - provisioning writes the missing key and keeps the subject the stream already carries; a check only
        // reports it
        await js.Received(1)
            .UpdateStreamAsync(
                Arg.Is<StreamConfig>(config =>
                    config.Subjects!.Contains("headless.bus.orders.>") && config.Subjects!.Count == 1
                ),
                Arg.Any<CancellationToken>()
            );
        check
            .Should()
            .Throw<ResourceProvisioningException>()
            .WithMessage("*headless.bus.orders.>*resources provision*");
    }

    [Fact]
    public void should_resolve_a_message_to_the_declared_stream_that_covers_its_subject()
    {
        // given
        var options = new NatsMessagingOptions();
        options.Streams.Own("ORDERS", stream => stream.Subjects("headless.queue.orders.>"));
        var provisioner = _CreateProvisioner(options);

        // then - a covered name uses the declared stream; others keep the derived one
        provisioner.StreamName(MessageLane.Queue, "orders.placed").Should().Be("ORDERS");
        provisioner.StreamName(MessageLane.Bus, "orders.placed").Should().Be("headless-bus-orders");
        provisioner.StreamName(MessageLane.Queue, "payments.settled").Should().Be("headless-queue-payments");
    }

    [Fact]
    public void should_return_the_same_spec_when_the_same_message_is_resolved_again()
    {
        // given
        var provisioner = _CreateProvisioner();
        var first = provisioner.Resolve(MessageLane.Bus, "orders", isSharded: false);

        // when
        var again = provisioner.Resolve(MessageLane.Bus, "orders", isSharded: false);
        var sharded = provisioner.Resolve(MessageLane.Bus, "orders", isSharded: true);

        // then - the shard flag is part of the resolution, so the sharded spec carries the shard wildcard
        again.Should().BeSameAs(first);
        first.Subjects.Should().Equal("headless.bus.orders");
        sharded.Should().NotBeSameAs(first);
        sharded.Subjects.Should().Equal("headless.bus.orders", "headless.bus.orders.>");
        provisioner.Resolve(MessageLane.Bus, "orders", isSharded: true).Should().BeSameAs(sharded);
    }

    [Fact]
    public async Task should_create_a_declared_owned_stream_with_its_subjects_limits_retention_and_default_max_age()
    {
        // given
        var js = _CreateJetStreamWithoutStreams();
        var options = new NatsMessagingOptions();
        options.Streams.Own("ORDERS", stream => stream.Subjects("headless.bus.orders.>").MaxBytes(1024));
        var provisioner = _CreateProvisioner(options);

        // when
        await provisioner.EnsureAsync(js, MessageLane.Bus, ["orders.placed"], _NoShards, AbortToken);

        // then
        await js.Received(1)
            .CreateStreamAsync(
                Arg.Is<StreamConfig>(config =>
                    config.Name == "ORDERS"
                    && config.Retention == StreamConfigRetention.Limits
                    && config.MaxAge == TimeSpan.FromDays(7)
                    && config.MaxBytes == 1024
                    && config.Subjects!.SequenceEqual(new[] { "headless.bus.orders.>" })
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_bound_a_derived_stream_by_the_default_max_age()
    {
        // given
        var js = _CreateJetStreamWithoutStreams();
        var provisioner = _CreateProvisioner(new NatsMessagingOptions { DefaultStreamMaxAge = TimeSpan.FromHours(1) });

        // when
        await provisioner.EnsureAsync(js, MessageLane.Bus, ["orders.placed"], _NoShards, AbortToken);

        // then
        await js.Received(1)
            .CreateStreamAsync(
                Arg.Is<StreamConfig>(config => config.MaxAge == TimeSpan.FromHours(1)),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_leave_the_age_unlimited_when_a_declared_stream_sets_max_age_zero()
    {
        // given
        var js = _CreateJetStreamWithoutStreams();
        var options = new NatsMessagingOptions();
        options.Streams.Own("ORDERS", stream => stream.Subjects("headless.bus.orders.>").MaxAge(TimeSpan.Zero));
        var provisioner = _CreateProvisioner(options);

        // when
        await provisioner.EnsureAsync(js, MessageLane.Bus, ["orders.placed"], _NoShards, AbortToken);

        // then
        await js.Received(1)
            .CreateStreamAsync(
                Arg.Is<StreamConfig>(config => config.MaxAge == TimeSpan.Zero),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_create_a_declared_owned_stream_with_its_duplicate_window()
    {
        // given
        var js = _CreateJetStreamWithoutStreams();
        var options = new NatsMessagingOptions();
        options.Streams.Own("ORDERS", stream =>
            stream.Subjects("headless.bus.orders.>").DuplicateWindow(TimeSpan.FromMinutes(30))
        );
        var provisioner = _CreateProvisioner(options);

        // when
        await provisioner.EnsureAsync(js, MessageLane.Bus, ["orders.placed"], _NoShards, AbortToken);

        // then
        await js.Received(1)
            .CreateStreamAsync(
                Arg.Is<StreamConfig>(config => config.DuplicateWindow == TimeSpan.FromMinutes(30)),
                Arg.Any<CancellationToken>()
            );
    }

    [Theory]
    [InlineData(10, 2)] // the default window
    [InlineData(1, 1)] // shrunk to a shorter age limit, which JetStream requires
    [InlineData(0, 2)] // no age limit leaves the default window
    public async Task should_give_a_derived_stream_the_default_duplicate_window_within_its_max_age(
        int maxAgeMinutes,
        int expectedWindowMinutes
    )
    {
        // given
        var js = _CreateJetStreamWithoutStreams();
        var provisioner = _CreateProvisioner(
            new NatsMessagingOptions { DefaultStreamMaxAge = TimeSpan.FromMinutes(maxAgeMinutes) }
        );

        // when
        await provisioner.EnsureAsync(js, MessageLane.Bus, ["orders.placed"], _NoShards, AbortToken);

        // then
        await js.Received(1)
            .CreateStreamAsync(
                Arg.Is<StreamConfig>(config => config.DuplicateWindow == TimeSpan.FromMinutes(expectedWindowMinutes)),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_fail_when_a_declared_duplicate_window_exceeds_the_default_max_age()
    {
        // given — the declaration sets a window but leaves the age to DefaultStreamMaxAge
        var js = _CreateJetStreamWithoutStreams();
        var options = new NatsMessagingOptions { DefaultStreamMaxAge = TimeSpan.FromMinutes(1) };
        options.Streams.Own("ORDERS", stream =>
            stream.Subjects("headless.bus.orders.>").DuplicateWindow(TimeSpan.FromMinutes(5))
        );
        var provisioner = _CreateProvisioner(options);

        // when
        var act = () => provisioner.EnsureAsync(js, MessageLane.Bus, ["orders.placed"], _NoShards, AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*duplicate window*MaxAge*");
        await js.DidNotReceive().CreateStreamAsync(Arg.Any<StreamConfig>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_report_and_reconcile_an_existing_stream_with_another_duplicate_window()
    {
        // given - a stream whose duplicate window someone else chose
        var js = Substitute.For<INatsJSContext>();
        var live = _CreateStream(
            new StreamConfig
            {
                Name = "headless-bus-orders",
                Subjects = ["headless.bus.orders.>"],
                Storage = StreamConfigStorage.File,
                Retention = StreamConfigRetention.Interest,
                NoAck = false,
                MaxAge = TimeSpan.FromDays(7),
                DuplicateWindow = TimeSpan.FromHours(1),
            }
        );
        js.GetStreamAsync("headless-bus-orders", Arg.Any<StreamInfoRequest?>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<INatsJSStream>(live));
        var provisioner = _CreateProvisioner();

        // when
        var check = () =>
            provisioner.CheckStream(MessageLane.Bus, provisioner.Resolve(MessageLane.Bus, "orders.placed"), live.Info);
        await provisioner.EnsureAsync(js, MessageLane.Bus, ["orders.placed"], _NoShards, AbortToken);

        // then - a check reports the field and names the fix; provisioning writes it
        check.Should().Throw<ResourceProvisioningException>().WithMessage("*DuplicateWindow*resources provision*");
        await js.Received(1).UpdateStreamAsync(Arg.Any<StreamConfig>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_report_and_reconcile_an_existing_stream_that_lacks_the_default_max_age()
    {
        // given - a stream created without an age limit
        var js = Substitute.For<INatsJSContext>();
        var live = _CreateStream(
            new StreamConfig
            {
                Name = "headless-bus-orders",
                Subjects = ["headless.bus.orders.>"],
                Storage = StreamConfigStorage.File,
                Retention = StreamConfigRetention.Interest,
                NoAck = false,
            }
        );
        js.GetStreamAsync("headless-bus-orders", Arg.Any<StreamInfoRequest?>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<INatsJSStream>(live));
        var provisioner = _CreateProvisioner();

        // when
        var check = () =>
            provisioner.CheckStream(MessageLane.Bus, provisioner.Resolve(MessageLane.Bus, "orders.placed"), live.Info);
        await provisioner.EnsureAsync(js, MessageLane.Bus, ["orders.placed"], _NoShards, AbortToken);

        // then - a check reports the field and names the fix; provisioning writes it
        check.Should().Throw<ResourceProvisioningException>().WithMessage("*MaxAge*resources provision*");
        await js.Received(1).UpdateStreamAsync(Arg.Any<StreamConfig>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_report_and_reconcile_an_existing_stream_when_max_age_is_cleared_to_zero()
    {
        // given - a live stream still has the 7-day default age limit, while the app opted out with TimeSpan.Zero
        var js = Substitute.For<INatsJSContext>();
        var live = _CreateStream(
            new StreamConfig
            {
                Name = "headless-bus-orders",
                Subjects = ["headless.bus.orders.>"],
                Storage = StreamConfigStorage.File,
                Retention = StreamConfigRetention.Interest,
                NoAck = false,
                MaxAge = TimeSpan.FromDays(7),
                DuplicateWindow = TimeSpan.FromMinutes(2),
            }
        );
        js.GetStreamAsync("headless-bus-orders", Arg.Any<StreamInfoRequest?>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<INatsJSStream>(live));
        var provisioner = _CreateProvisioner(new NatsMessagingOptions { DefaultStreamMaxAge = TimeSpan.Zero });

        // when
        var check = () =>
            provisioner.CheckStream(MessageLane.Bus, provisioner.Resolve(MessageLane.Bus, "orders.placed"), live.Info);
        await provisioner.EnsureAsync(js, MessageLane.Bus, ["orders.placed"], _NoShards, AbortToken);

        // then
        check.Should().Throw<ResourceProvisioningException>().WithMessage("*MaxAge*resources provision*");
        await js.Received(1)
            .UpdateStreamAsync(
                Arg.Is<StreamConfig>(config => config.MaxAge == TimeSpan.Zero),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_prune_single_token_wildcard_overlaps_when_reconciling_an_owned_stream()
    {
        // given - a live owned stream carries 'orders.*', while this host declares 'orders.placed' and updates MaxBytes
        var js = Substitute.For<INatsJSContext>();
        var live = _CreateStream(
            new StreamConfig
            {
                Name = "ORDERS",
                Subjects = ["orders.*"],
                Storage = StreamConfigStorage.File,
                Retention = StreamConfigRetention.Limits,
                NoAck = false,
                MaxAge = TimeSpan.FromDays(7),
                DuplicateWindow = TimeSpan.FromMinutes(2),
                MaxBytes = 512,
            }
        );
        js.GetStreamAsync("ORDERS", Arg.Any<StreamInfoRequest?>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<INatsJSStream>(live));
        var options = new NatsMessagingOptions();
        options.Streams.Own("ORDERS", stream => stream.Subjects("orders.placed").MaxBytes(1024));
        var provisioner = _CreateProvisioner(options);

        // when
        await provisioner.EnsureStreamAsync(js, MessageLane.Bus, provisioner.OwnedDeclaredStreams.Single(), AbortToken);

        // then - 'orders.placed' is covered by 'orders.*' and must be dropped before UpdateStreamAsync
        await js.Received(1)
            .UpdateStreamAsync(
                Arg.Is<StreamConfig>(config => config.Subjects!.SequenceEqual(new[] { "orders.*" })),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_apply_the_declared_configure_callback_before_stream_options()
    {
        // given
        var js = _CreateJetStreamWithoutStreams();
        var options = new NatsMessagingOptions
        {
            StreamOptions = config => config.NumReplicas = config.NumReplicas == 3 ? 5 : 1,
        };
        options.Streams.Own("ORDERS", stream =>
            stream.Subjects("headless.bus.orders.>").Configure(config => config.NumReplicas = 3)
        );
        var provisioner = _CreateProvisioner(options);

        // when
        await provisioner.EnsureAsync(js, MessageLane.Bus, ["orders.placed"], _NoShards, AbortToken);

        // then
        await js.Received(1)
            .CreateStreamAsync(Arg.Is<StreamConfig>(config => config.NumReplicas == 5), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_refuse_a_configure_callback_that_changes_declared_subjects()
    {
        // given
        var js = _CreateJetStreamWithoutStreams();
        var options = new NatsMessagingOptions();
        options.Streams.Own("ORDERS", stream =>
            stream.Subjects("headless.bus.orders.>").Configure(config => config.Subjects = ["other.>"])
        );
        var provisioner = _CreateProvisioner(options);

        // when
        var act = () => provisioner.EnsureAsync(js, MessageLane.Bus, ["orders.placed"], _NoShards, AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*'ORDERS' identity*");
        await js.DidNotReceive().CreateStreamAsync(Arg.Any<StreamConfig>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_never_change_a_bound_stream()
    {
        // given - a stream managed outside the application, with settings Headless would never choose
        var js = Substitute.For<INatsJSContext>();
        var live = _CreateStream(
            new StreamConfig
            {
                Name = "ORDERS",
                Subjects = ["headless.bus.orders.>"],
                Storage = StreamConfigStorage.Memory,
                Retention = StreamConfigRetention.Limits,
            },
            consumers: 2
        );
        js.GetStreamAsync("ORDERS", Arg.Any<StreamInfoRequest?>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<INatsJSStream>(live));
        var options = new NatsMessagingOptions();
        options.Streams.Bind("ORDERS", "headless.bus.orders.>");
        var provisioner = _CreateProvisioner(options);

        // when
        await provisioner.EnsureAsync(js, MessageLane.Bus, ["orders.placed"], _NoShards, AbortToken);
        provisioner.CheckStream(MessageLane.Bus, provisioner.Resolve(MessageLane.Bus, "orders.placed"), live.Info);

        // then
        await js.DidNotReceive().CreateStreamAsync(Arg.Any<StreamConfig>(), Arg.Any<CancellationToken>());
        await js.DidNotReceive().UpdateStreamAsync(Arg.Any<StreamConfig>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_fail_without_creating_it_when_a_bound_stream_is_missing()
    {
        // given
        var js = _CreateJetStreamWithoutStreams();
        var options = new NatsMessagingOptions();
        options.Streams.Bind("ORDERS", "headless.bus.orders.>");
        var provisioner = _CreateProvisioner(options);

        // when
        var act = () => provisioner.EnsureAsync(js, MessageLane.Bus, ["orders.placed"], _NoShards, AbortToken);

        // then
        await act.Should().ThrowAsync<ResourceProvisioningException>().WithMessage("*'ORDERS'*Bind*does not exist*");
        await js.DidNotReceive().CreateStreamAsync(Arg.Any<StreamConfig>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_fail_when_a_bound_stream_does_not_carry_its_declared_subjects()
    {
        // given
        var js = Substitute.For<INatsJSContext>();
        var live = _CreateStream(new StreamConfig { Name = "ORDERS", Subjects = ["headless.bus.orders.placed"] });
        js.GetStreamAsync("ORDERS", Arg.Any<StreamInfoRequest?>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<INatsJSStream>(live));
        var options = new NatsMessagingOptions();
        options.Streams.Bind("ORDERS", "headless.bus.orders.>");
        var provisioner = _CreateProvisioner(options);

        // when
        var act = () => provisioner.EnsureAsync(js, MessageLane.Bus, ["orders.placed"], _NoShards, AbortToken);

        // then
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*does not carry headless.bus.orders.>*");
    }

    [Fact]
    public async Task should_refuse_a_bound_work_queue_stream_for_bus_messages()
    {
        // given
        var js = Substitute.For<INatsJSContext>();
        var live = _CreateStream(
            new StreamConfig
            {
                Name = "ORDERS",
                Subjects = ["headless.bus.orders.>"],
                Retention = StreamConfigRetention.Workqueue,
            }
        );
        js.GetStreamAsync("ORDERS", Arg.Any<StreamInfoRequest?>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<INatsJSStream>(live));
        var options = new NatsMessagingOptions();
        options.Streams.Bind("ORDERS", "headless.bus.orders.>");
        var provisioner = _CreateProvisioner(options);

        // when
        var act = () => provisioner.EnsureAsync(js, MessageLane.Bus, ["orders.placed"], _NoShards, AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*work-queue*");
    }

    [Fact]
    public async Task should_ensure_a_declared_stream_once_for_every_name_it_covers_at_consumer_startup()
    {
        // given
        var js = _CreateJetStreamWithoutStreams();
        var options = new NatsMessagingOptions();
        options.Streams.Own("ORDERS", stream => stream.Subjects("headless.queue.orders.>"));
        var provisioner = _CreateProvisioner(options);

        // when
        await provisioner.EnsureAsync(
            js,
            MessageLane.Queue,
            ["orders.placed", "orders.cancelled", "payments.settled"],
            _NoShards,
            AbortToken
        );

        // then
        await js.Received(1)
            .CreateStreamAsync(Arg.Is<StreamConfig>(config => config.Name == "ORDERS"), Arg.Any<CancellationToken>());
        await js.Received(1)
            .CreateStreamAsync(
                Arg.Is<StreamConfig>(config => config.Name == "headless-queue-payments"),
                Arg.Any<CancellationToken>()
            );
    }

    private static NatsStreamProvisioner _CreateProvisioner() => _CreateProvisioner(new NatsMessagingOptions());

    private static NatsStreamProvisioner _CreateProvisioner(NatsMessagingOptions options) =>
        new(MsOptions.Options.Create(options));

    private static INatsJSContext _CreateJetStreamWithoutStreams()
    {
        var js = Substitute.For<INatsJSContext>();
        js.GetStreamAsync(Arg.Any<string>(), Arg.Any<StreamInfoRequest?>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<INatsJSStream>>(_ =>
                throw new NatsJSApiException(new ApiError { Code = 404, ErrCode = 10059 })
            );
        js.CreateStreamAsync(Arg.Any<StreamConfig>(), Arg.Any<CancellationToken>())
            .Returns(call => new ValueTask<INatsJSStream>(_CreateStream(call.Arg<StreamConfig>())));
        return js;
    }

    private static async ValueTask<INatsJSStream> _NeverAnswerAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);

        throw new InvalidOperationException("The delay ends only by cancellation.");
    }

    private static INatsJSStream _CreateStream(StreamConfig config, long consumers = 0)
    {
        var stream = Substitute.For<INatsJSStream>();
        stream.Info.Returns(
            new StreamInfo
            {
                Config = config,
                State = new StreamState { ConsumerCount = consumers },
            }
        );
        return stream;
    }
}
