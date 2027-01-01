// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Headless;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Transport;
using Headless.MultiTenancy;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Tests.Helpers;

namespace Tests.Internal;

public sealed class MessagePublisherDeliveryTests : TestBase
{
    [Theory]
    [InlineData(MessageLane.Bus, DeliveryMode.Direct, false, false, null)]
    [InlineData(MessageLane.Queue, DeliveryMode.Direct, false, false, "caller-id")]
    [InlineData(MessageLane.Bus, DeliveryMode.Durable, false, false, null)]
    [InlineData(MessageLane.Queue, DeliveryMode.Durable, false, false, "caller-id")]
    [InlineData(MessageLane.Bus, DeliveryMode.Durable, true, false, "caller-id")]
    [InlineData(MessageLane.Queue, DeliveryMode.Durable, true, false, null)]
    [InlineData(MessageLane.Bus, DeliveryMode.Durable, false, true, null)]
    [InlineData(MessageLane.Queue, DeliveryMode.Durable, false, true, "caller-id")]
    public async Task should_return_the_accepted_message_identity_and_actual_storage_handle(
        MessageLane lane,
        DeliveryMode mode,
        bool coordinated,
        bool scheduled,
        string? messageId
    )
    {
        await using var coordination = new CompatibleCoordination();
        var now = new DateTimeOffset(2026, 9, 12, 12, 0, 0, TimeSpan.Zero);
        var storageId = Guid.NewGuid();
        await using var harness = _CreateHarness(
            new FakeTimeProvider(now),
            coordination: coordination,
            storageId: storageId
        );

        // The publisher is the surface that carries a caller's unit of work; the registered facades are autonomous.
        var receipt = await harness.PublishAsync(
            lane,
            "receipt",
            new PublishOptions
            {
                DeliveryMode = mode,
                MessageId = messageId,
                ScheduledAt = scheduled ? now.AddMinutes(5) : null,
            },
            coordinated ? coordination.UnitOfWork : null
        );

        receipt.MessageId.Should().NotBeNullOrEmpty();
        if (messageId is not null)
        {
            receipt.MessageId.Should().Be(messageId);
        }

        if (mode != DeliveryMode.Direct)
        {
            harness.StoredMessage.Should().NotBeNull();
            receipt.StorageId.Should().Be(storageId);
            receipt.MessageId.Should().Be(harness.StoredMessage!.Origin.Headers[Headers.MessageId]);
            harness.StoredMessage.Lane.Should().Be(lane);
            harness.TransportMessages.Should().BeEmpty();
            harness.Storage.ReceivedCalls().Should().ContainSingle();
        }
        else
        {
            receipt.StorageId.Should().BeNull();
            receipt
                .MessageId.Should()
                .Be(harness.TransportMessages.Should().ContainSingle().Subject.Headers[Headers.MessageId]);
            harness.Storage.ReceivedCalls().Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData(MessageLane.Bus, DeliveryMode.Direct, true)]
    [InlineData(MessageLane.Queue, DeliveryMode.Durable, true)]
    [InlineData(MessageLane.Bus, DeliveryMode.Direct, false)]
    [InlineData(MessageLane.Queue, DeliveryMode.Durable, false)]
    public async Task should_preserve_suppression_and_capture_receipts_before_post_success_middleware_failures(
        MessageLane lane,
        DeliveryMode mode,
        bool suppress
    )
    {
        await using var harness = _CreateHarness(middleware: new ReceiptMiddleware(suppress));

        var receipt = await harness.PublishAsync(
            lane,
            "middleware",
            new PublishOptions { DeliveryMode = mode, MessageId = "caller-id" }
        );

        if (suppress)
        {
            receipt.MessageId.Should().BeNull();
            receipt.StorageId.Should().BeNull();
            harness.TransportMessages.Should().BeEmpty();
            harness.Storage.ReceivedCalls().Should().BeEmpty();
        }
        else
        {
            receipt.MessageId.Should().Be("middleware-id");
            if (mode == DeliveryMode.Durable)
            {
                receipt
                    .StorageId.Should()
                    .Be(harness.Dispatcher.CommittedMessages.Should().ContainSingle().Subject.StorageId);
            }
            else
            {
                receipt.StorageId.Should().BeNull();
                receipt
                    .MessageId.Should()
                    .Be(harness.TransportMessages.Should().ContainSingle().Subject.Headers[Headers.MessageId]);
            }
        }
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_store_durably_by_default_outside_coordination(MessageLane lane)
    {
        await using var harness = _CreateHarness();

        await harness.PublishViaFacadeAsync(lane, "durable-default");

        harness.TransportMessages.Should().BeEmpty("a default publish never reaches the transport directly");
        harness.StoredMessage.Should().NotBeNull();
        harness.StoredMessage!.Lane.Should().Be(lane);
        harness.StoredMessage.Origin.Headers[Headers.RequestedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
        harness.StoredMessage.Origin.Headers[Headers.ResolvedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
        harness
            .StoredMessage.Origin.Headers[Headers.DeliveryEnlisted]
            .Should()
            .Be("false", "an autonomous publish records that the row is not inside a caller's transaction");
        harness.Dispatcher.CommittedMessages.Should().ContainSingle().Which.Should().BeSameAs(harness.StoredMessage);
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_store_a_default_publish_inside_a_compatible_unit_of_work_on_the_captured_transaction(
        MessageLane lane
    )
    {
        await using var coordination = new CompatibleCoordination();
        await using var harness = _CreateHarness(coordination: coordination);

        await harness.PublishAsync(lane, "coordinated-default", unitOfWork: coordination.UnitOfWork);

        harness.TransportMessages.Should().BeEmpty();
        harness.StoredMessage.Should().NotBeNull();
        harness.StoredMessage!.Origin.Headers[Headers.RequestedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
        harness.StoredMessage.Origin.Headers[Headers.ResolvedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
        harness.StoredMessage.Origin.Headers[Headers.DeliveryEnlisted].Should().Be("true");
        await harness.AssertStoredWithTransactionAsync(coordination.Transaction);
        // Dispatch waits for the caller's commit; nothing is handed to the dispatcher while the scope is open.
        harness.Dispatcher.CommittedMessages.Should().BeEmpty();
    }

    [Theory]
    [InlineData(MessageLane.Bus, "type-registered")]
    [InlineData(MessageLane.Queue, "type-registered")]
    [InlineData(MessageLane.Bus, "per-call")]
    [InlineData(MessageLane.Queue, "per-call")]
    [InlineData(MessageLane.Bus, "host-default")]
    [InlineData(MessageLane.Queue, "host-default")]
    public async Task should_ignore_direct_mode_on_an_enlisted_publish(MessageLane lane, string directModeSource)
    {
        // An enlisted publish is durable by construction — durable capture is the enlistment mechanism — so neither
        // type-registered policy, per-call Direct, nor a Direct host default may steer the coordinated path.
        await using var coordination = new CompatibleCoordination();
        await using var harness = _CreateHarness(
            coordination: coordination,
            defaultDeliveryMode: string.Equals(directModeSource, "host-default", StringComparison.Ordinal)
                ? DeliveryMode.Direct
                : DeliveryMode.Durable,
            registrations: string.Equals(directModeSource, "type-registered", StringComparison.Ordinal)
                ? [_Registration(lane, DeliveryMode.Direct)]
                : null
        );
        var options = string.Equals(directModeSource, "per-call", StringComparison.Ordinal)
            ? _LaneOptions(lane, DeliveryMode.Direct)
            : null;

        await harness.PublishAsync(
            lane,
            $"direct-{directModeSource}-enlisted",
            options,
            coordination.UnitOfWork,
            requireCoordination: true
        );

        harness.TransportMessages.Should().BeEmpty("an enlisted publish never reaches the transport directly");
        harness.StoredMessage.Should().NotBeNull();
        harness.StoredMessage!.Origin.Headers[Headers.RequestedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
        harness.StoredMessage.Origin.Headers[Headers.ResolvedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
        harness.StoredMessage.Origin.Headers[Headers.DeliveryEnlisted].Should().Be("true");
        await harness.AssertStoredWithTransactionAsync(coordination.Transaction);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    public async Task should_end_replay_only_for_an_enlisted_publish_into_an_observed_mode_unit(
        bool owned,
        bool retainedForReplay,
        bool expectRetryPrevented
    )
    {
        // An owned unit (BeginAsync/RunAsync) re-runs the caller's block so it stays replayable; an observed unit
        // replays without re-running the handler, so the write ends replay unless marked retained for replay.
        await using var coordination = new CompatibleCoordination(resourceOwned: owned);
        await using var harness = _CreateHarness(coordination: coordination);

        await harness.PublishAsync(
            MessageLane.Bus,
            "replay",
            new OutboxOptions { IsRetainedForTransactionReplay = retainedForReplay },
            coordination.UnitOfWork,
            requireCoordination: true
        );

        coordination.UnitOfWork.IsRetryPrevented.Should().Be(expectRetryPrevented);
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_coordinate_with_a_resource_less_unit_when_the_storage_joins_it(MessageLane lane)
    {
        // The refusal is storage-decided: in-memory storage captures rows on the unit itself, so a resource-less unit joins.
        await using var coordination = new CompatibleCoordination(withTransaction: false);
        await using var harness = _CreateHarness(coordination: coordination);

        await harness.PublishAsync(
            lane,
            "resource-less-coordinated",
            unitOfWork: coordination.UnitOfWork,
            requireCoordination: true
        );

        harness.StoredMessage.Should().NotBeNull();
        harness.StoredMessage!.Origin.Headers[Headers.DeliveryEnlisted].Should().Be("true");
        harness.Dispatcher.CommittedMessages.Should().BeEmpty();
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_reject_required_coordination_without_a_unit_of_work_before_any_side_effect(
        MessageLane lane
    )
    {
        await using var harness = _CreateHarness();

        var act = () => harness.PublishAsync(lane, "required", requireCoordination: true);

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*requires an active unit of work*none was supplied*");
        harness.TransportMessages.Should().BeEmpty();
        harness.Storage.ReceivedCalls().Should().BeEmpty();
        harness.Dispatcher.CommittedMessages.Should().BeEmpty();
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_resolve_a_type_registered_durable_mode_inside_a_compatible_unit_without_a_per_call_mode(
        MessageLane lane
    )
    {
        await using var coordination = new CompatibleCoordination();
        await using var harness = _CreateHarness(
            coordination: coordination,
            registrations: [_Registration(lane, DeliveryMode.Durable)]
        );

        await harness.PublishAsync(
            lane,
            "type-coordinated",
            unitOfWork: coordination.UnitOfWork,
            requireCoordination: true
        );

        harness.TransportMessages.Should().BeEmpty();
        harness.StoredMessage.Should().NotBeNull();
        harness.StoredMessage!.Lane.Should().Be(lane);
        harness.StoredMessage.Origin.Headers[Headers.RequestedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
        await harness.AssertStoredWithTransactionAsync(coordination.Transaction);
        harness.Dispatcher.CommittedMessages.Should().BeEmpty();
    }

    [Fact]
    public async Task should_send_a_per_call_direct_on_a_type_registered_durable_without_storage_side_effects()
    {
        await using var harness = _CreateHarness(registrations: [_Registration(MessageLane.Bus, DeliveryMode.Durable)]);

        await harness.PublishAsync(
            MessageLane.Bus,
            "per-call-direct",
            new PublishOptions { DeliveryMode = DeliveryMode.Direct }
        );

        harness.TransportMessages.Should().ContainSingle();
        harness.Storage.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_reject_delayed_direct_delivery_before_any_side_effect(bool typeRegistered)
    {
        await using var harness = _CreateHarness(
            registrations: typeRegistered ? [_Registration(MessageLane.Bus, DeliveryMode.Direct)] : null
        );
        var options = typeRegistered
            ? new PublishOptions { Delay = TimeSpan.FromSeconds(30) }
            : new PublishOptions { DeliveryMode = DeliveryMode.Direct, Delay = TimeSpan.FromMinutes(1) };

        var act = () => harness.PublishAsync(MessageLane.Bus, "delayed-direct", options);

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*Direct delivery cannot specify a delay*");
        harness.TransportMessages.Should().BeEmpty();
        harness.TransportLanes.Should().BeEmpty();
        harness.Storage.ReceivedCalls().Should().BeEmpty();
        harness.Dispatcher.SchedulerCalls.Should().Be(0);
    }

    [Fact]
    public async Task should_resolve_type_policy_by_the_declared_message_type_and_lane()
    {
        // Mirrors a callback response: the payload is typed as object and the declared type travels in the options.
        await using var harness = _CreateHarness(registrations: [_Registration(MessageLane.Bus, DeliveryMode.Direct)]);
        object content = new DeliveryMessage("callback-response");

        await harness.Publisher.PublishCallbackAsync(
            DeliveryMessage.Topic.Name,
            content,
            new PublishOptions { MessageType = MessageTypeHandle.For<DeliveryMessage>() },
            unitOfWork: null,
            AbortToken
        );

        harness.TransportMessages.Should().ContainSingle("the Bus policy for the declared type is Direct");
        harness.Storage.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_fall_back_to_the_host_default_when_the_declared_type_or_lane_has_no_policy()
    {
        await using var harness = _CreateHarness(registrations: [_Registration(MessageLane.Bus, DeliveryMode.Direct)]);
        object content = new DeliveryMessage("no-policy");

        // Same runtime type, but the declared type is object and the Queue lane has no policy: both take Durable.
        await harness.Publisher.PublishCallbackAsync(
            DeliveryMessage.Topic.Name,
            content,
            new PublishOptions(),
            unitOfWork: null,
            AbortToken
        );
        await harness.PublishAsync(MessageLane.Queue, "queue");

        harness.TransportMessages.Should().BeEmpty();
        harness.StoredMessage.Should().NotBeNull();
        await harness
            .Storage.ReceivedWithAnyArgs(2)
            .StoreMessageAsync(default!, (MediumMessage)default!, default, AbortToken);
    }

    [Fact]
    public async Task should_reject_durable_delivery_through_incompatible_unit_of_work_before_any_side_effect()
    {
        await using var fakeUnitOfWork = FakeUnitOfWorks.CreateActive();
        await using var harness = _CreateHarness(coordinationResolver: static () =>
            new IncompatibleCoordinationResolver()
        );

#pragma warning disable CA2025 // The NSubstitute IUnitOfWork fake carries no real resource; disposal is a no-op.
        var act = () =>
            harness.PublishAsync(
                MessageLane.Bus,
                "coordinated",
                new PublishOptions { DeliveryMode = DeliveryMode.Durable },
                fakeUnitOfWork
            );
#pragma warning restore CA2025

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*cannot join the active unit of work*MissingRelationalCapability*");
        harness.TransportMessages.Should().BeEmpty();
        harness.Storage.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(MessageLane.Bus, Headers.MessageName, "forbidden", null)]
    [InlineData(MessageLane.Queue, Headers.MessageName, "forbidden", null)]
    [InlineData(MessageLane.Bus, "bad\r\nname", "value", null)]
    [InlineData(MessageLane.Queue, "bad\r\nname", "value", null)]
    [InlineData(MessageLane.Bus, "custom", "bad\nvalue", null)]
    [InlineData(MessageLane.Queue, "custom", "bad\nvalue", null)]
    [InlineData(MessageLane.Bus, Headers.TenantId, "raw", null)]
    [InlineData(MessageLane.Queue, Headers.TenantId, "raw", null)]
    [InlineData(MessageLane.Bus, Headers.TenantId, "raw", "different")]
    [InlineData(MessageLane.Queue, Headers.TenantId, "raw", "different")]
    public async Task should_reject_invalid_fluent_headers_through_the_existing_publisher(
        MessageLane lane,
        string name,
        string value,
        string? tenantId
    )
    {
        await using var harness = _CreateHarness();

        Func<Task<PublishReceipt>> publish = () =>
            harness.PublishViaFacadeAsync(
                lane,
                "invalid",
                new FacadeFluentOptions { Header = (name, value), TenantId = tenantId }
            );

        await publish.Should().ThrowAsync<InvalidOperationException>();
        harness.Storage.ReceivedCalls().Should().BeEmpty();
        harness.TransportMessages.Should().BeEmpty();
        harness.Dispatcher.CommittedMessages.Should().BeEmpty();
    }

    [Theory]
    [InlineData(MessageLane.Bus, -1)]
    [InlineData(MessageLane.Queue, -1)]
    [InlineData(MessageLane.Bus, 0)]
    [InlineData(MessageLane.Queue, 0)]
    [InlineData(MessageLane.Bus, 5)]
    [InlineData(MessageLane.Queue, 5)]
    public async Task should_inherit_global_durable_mode_with_fluent_metadata_and_validate_delay(
        MessageLane lane,
        int delayMinutes
    )
    {
        var now = new DateTimeOffset(2026, 7, 26, 12, 0, 0, TimeSpan.Zero);
        using var caller = new CancellationTokenSource();
        await using var harness = _CreateHarness(
            new FakeTimeProvider(now),
            defaultDeliveryMode: DeliveryMode.Durable,
            onStore: (_, _, ct) => ct.Should().Be(caller.Token),
            onScheduledStore: (_, publishAt, _, ct) =>
            {
                publishAt.Should().Be(now.AddMinutes(delayMinutes));
                ct.Should().Be(caller.Token);
            }
        );
        TimeSpan? delay = delayMinutes < 0 ? null : TimeSpan.FromMinutes(delayMinutes);

        Func<Task<PublishReceipt>> publish = () =>
            harness.PublishViaFacadeWithTokenAsync(
                lane,
                "fluent",
                new FacadeFluentOptions
                {
                    Delay = delay,
                    Header = ("source", "checkout"),
                    CorrelationId = "corr",
                    CausationId = "cause",
                    TenantId = "tenant",
                    MessageId = "id",
                },
                caller.Token
            );

        if (delayMinutes == 0)
        {
            await publish.Should().ThrowAsync<ArgumentOutOfRangeException>().WithParameterName("delay");
            harness.Storage.ReceivedCalls().Should().BeEmpty();
            harness.Dispatcher.CommittedMessages.Should().BeEmpty();
            harness.Dispatcher.CommittedDelayedMessages.Should().BeEmpty();
        }
        else
        {
            await publish();
            var stored = (
                delay is null ? harness.Dispatcher.CommittedMessages : harness.Dispatcher.CommittedDelayedMessages
            )
                .Should()
                .ContainSingle()
                .Subject;
            stored.Lane.Should().Be(lane);
            stored.Origin.Headers[Headers.RequestedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
            stored.Origin.Headers[Headers.ResolvedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
            stored.Origin.Headers["source"].Should().Be("checkout");
            stored.Origin.Headers[Headers.CorrelationId].Should().Be("corr");
            stored.Origin.Headers[Headers.CausationId].Should().Be("cause");
            stored.Origin.Headers[Headers.TenantId].Should().Be("tenant");
            stored.Origin.Headers[Headers.MessageId].Should().Be("id");
        }

        harness.TransportMessages.Should().BeEmpty();
    }

    [Theory]
    [InlineData(MessageLane.Bus, 3)]
    [InlineData(MessageLane.Queue, 3)]
    [InlineData(MessageLane.Bus, -2)]
    [InlineData(MessageLane.Queue, -2)]
    public async Task should_publish_an_absolute_schedule_without_a_relative_delay(MessageLane lane, int offsetHours)
    {
        var now = new DateTimeOffset(2026, 7, 26, 12, 0, 0, TimeSpan.Zero);
        var scheduledAt = now.AddHours(offsetHours);
        await using var harness = _CreateHarness(new FakeTimeProvider(now), onScheduledStore: (_, publishAt, _, _) =>
            publishAt.Should().Be(scheduledAt)
        );

        await harness.PublishViaFacadeAsync(lane, "absolute", new FacadeFluentOptions { ScheduledAt = scheduledAt });

        await harness
            .Storage.Received(1)
            .StoreScheduledMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                scheduledAt,
                Arg.Any<System.Data.Common.DbTransaction?>(),
                Arg.Any<CancellationToken>()
            );
        var stored = harness.Dispatcher.CommittedDelayedMessages.Should().ContainSingle().Subject;
        stored.Lane.Should().Be(lane);
        stored.Origin.Headers[Headers.ResolvedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
        stored.Origin.Headers.Should().NotContainKey(Headers.DelayTime);
        harness.TransportMessages.Should().BeEmpty();
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_reject_supplying_both_a_delay_and_an_absolute_schedule(MessageLane lane)
    {
        await using var harness = _CreateHarness();
        var scheduledAt = DateTimeOffset.UnixEpoch.AddYears(60);

        Func<Task<PublishReceipt>> publish = () =>
            harness.PublishViaFacadeAsync(
                lane,
                "both",
                new FacadeFluentOptions { Delay = TimeSpan.FromMinutes(5), ScheduledAt = scheduledAt }
            );

        await publish.Should().ThrowAsync<ArgumentException>();
        harness.Storage.ReceivedCalls().Should().BeEmpty();
        harness.Dispatcher.CommittedMessages.Should().BeEmpty();
        harness.Dispatcher.CommittedDelayedMessages.Should().BeEmpty();
        harness.TransportMessages.Should().BeEmpty();
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_preserve_same_affinity_in_direct_transport_and_committed_outbox(MessageLane lane)
    {
        var serializer = new JsonUtf8Serializer(Options.Create(new MessagingOptions()));
        await using var harness = _CreateHarness(
            onStore: (stored, _, _) =>
            {
                stored.Content = serializer.Serialize(stored.Origin);
                stored.Origin = serializer.Deserialize(stored.Content)!;
            }
        );

        await harness.PublishAsync(lane, "payload", _LaneOptions(lane, DeliveryMode.Direct, "order-42"));
        await harness.PublishAsync(lane, "payload", _LaneOptions(lane, DeliveryMode.Durable, "order-42"));

        var sent = harness.TransportMessages.Should().ContainSingle().Subject;
        var committed = harness.Dispatcher.CommittedMessages.Should().ContainSingle().Subject;
        sent.RoutingAffinityKey.Should().Be("order-42");
        committed.RoutingAffinityKey.Should().Be(sent.RoutingAffinityKey);
        committed.Lane.Should().Be(lane);
        var restored = await serializer.SerializeToTransportMessageAsync(committed.Origin, AbortToken);
        restored.RoutingAffinityKey.Should().Be(sent.RoutingAffinityKey);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_send_explicit_direct_without_storage_side_effects(bool withIncompatibleUnitOfWork)
    {
        await using var fakeUnitOfWork = withIncompatibleUnitOfWork ? FakeUnitOfWorks.CreateActive() : null;
        await using var harness = _CreateHarness(
            coordinationResolver: withIncompatibleUnitOfWork
                ? static () => new IncompatibleCoordinationResolver()
                : null
        );

        await harness.PublishAsync(
            MessageLane.Bus,
            "direct",
            new PublishOptions { DeliveryMode = DeliveryMode.Direct },
            fakeUnitOfWork
        );

        harness.TransportLanes.Should().ContainSingle().Which.Should().Be(MessageLane.Bus);
        var sent = harness.TransportMessages.Should().ContainSingle().Which;
        sent.Headers[Headers.RequestedDeliveryMode].Should().Be(nameof(DeliveryMode.Direct));
        sent.Headers[Headers.ResolvedDeliveryMode].Should().Be(nameof(DeliveryMode.Direct));
        await harness.AssertNotStoredAsync();
    }

    [Fact]
    public async Task should_drop_direct_send_without_reaching_transport_when_deadline_passes_before_send()
    {
        // given — building the transport message takes long enough for the delivery deadline to pass
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 15, 12, 0, 0, TimeSpan.Zero));
        var real = new JsonUtf8Serializer(Options.Create(new MessagingOptions()));
        var slowSerializer = Substitute.For<IMessageSerializer>();
        slowSerializer
            .SerializeToTransportMessageAsync(default!, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                clock.Advance(TimeSpan.FromSeconds(2));
                return real.SerializeToTransportMessageAsync(call.Arg<Message>(), call.Arg<CancellationToken>());
            });
        using var loggerProvider = new RecordingLoggerProvider();
        var expiredLanes = new ConcurrentQueue<string?>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (string.Equals(instrument.Name, MessagingMetrics.SendExpiredName, StringComparison.Ordinal))
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>(
            (_, _, tags, _) =>
            {
                foreach (var tag in tags)
                {
                    if (string.Equals(tag.Key, MessagingTags.Lane, StringComparison.Ordinal))
                    {
                        expiredLanes.Enqueue(tag.Value?.ToString());
                    }
                }
            }
        );
        listener.Start();
        await using var harness = _CreateHarness(
            clock,
            serializer: slowSerializer,
            logger: loggerProvider.CreateLogger(nameof(MessagePublisher))
        );

        // when
        var receipt = await harness.PublishAsync(
            MessageLane.Queue,
            "late",
            new QueueOptions { DeliveryMode = DeliveryMode.Direct, DeliverWithin = TimeSpan.FromSeconds(1) }
        );

        // then — nobody may consume it now, so the broker never sees it; the caller still gets its identity
        harness.TransportMessages.Should().BeEmpty();
        receipt.MessageId.Should().NotBeNullOrWhiteSpace();
        receipt.StorageId.Should().BeNull();
        expiredLanes.Should().Contain("queue");
        loggerProvider.Entries.Should().ContainSingle(x => x.EventId.Id == 4128);
    }

    [Theory]
    [InlineData(DeliveryMode.Direct, 30)]
    [InlineData(DeliveryMode.Durable, 60)]
    public async Task should_carry_deliver_by_header_for_direct_and_durable_delivery(DeliveryMode mode, int seconds)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 15, 12, 0, 0, TimeSpan.Zero));
        await using var harness = _CreateHarness(clock);

        await harness.PublishAsync(
            MessageLane.Bus,
            "deadline",
            new PublishOptions { DeliveryMode = mode, DeliverWithin = TimeSpan.FromSeconds(seconds) }
        );

        var expected = clock.GetUtcNow().AddSeconds(seconds).ToString("O", CultureInfo.InvariantCulture);
        if (mode == DeliveryMode.Direct)
        {
            harness.TransportMessages.Should().ContainSingle().Which.Headers[Headers.DeliverBy].Should().Be(expected);
        }
        else
        {
            harness.StoredMessage!.Origin.Headers[Headers.DeliverBy].Should().Be(expected);
        }
    }

    [Fact]
    public async Task should_capture_durable_without_coordination_and_preserve_queue_lane()
    {
        await using var harness = _CreateHarness();

        await harness.PublishAsync(
            MessageLane.Queue,
            "durable",
            new QueueOptions { DeliveryMode = DeliveryMode.Durable }
        );

        harness.TransportLanes.Should().BeEmpty();
        harness.StoredMessage.Should().NotBeNull();
        harness.StoredMessage!.Lane.Should().Be(MessageLane.Queue);
        harness.StoredMessage.Origin.Headers[Headers.RequestedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
        harness.StoredMessage.Origin.Headers[Headers.ResolvedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
        harness.Dispatcher.CommittedMessages.Should().ContainSingle().Which.Should().BeSameAs(harness.StoredMessage);
        harness.Dispatcher.PublishCalls.Should().Be(0);
    }

    [Theory]
    [InlineData(MessageLane.Bus, false)]
    [InlineData(MessageLane.Bus, true)]
    [InlineData(MessageLane.Queue, false)]
    [InlineData(MessageLane.Queue, true)]
    public async Task should_capture_with_global_durable_mode_outside_coordination_and_forward_caller_token(
        MessageLane lane,
        bool explicitOptions
    )
    {
        using var caller = new CancellationTokenSource();
        await using var harness = _CreateHarness(defaultDeliveryMode: DeliveryMode.Durable, onStore: (_, tx, ct) =>
        {
            tx.Should().BeNull();
            ct.Should().Be(caller.Token);
        });

        await harness.PublishViaFacadeWithTokenAsync(lane, "durable-default", caller.Token, explicitOptions);

        harness.TransportMessages.Should().BeEmpty();
        var committed = harness.Dispatcher.CommittedMessages.Should().ContainSingle().Subject;
        committed.Lane.Should().Be(lane);
        committed.Origin.Headers[Headers.RequestedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
        committed.Origin.Headers[Headers.ResolvedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_forward_cancellation_from_short_overload_to_durable_storage(MessageLane lane)
    {
        await using var harness = _CreateHarness(defaultDeliveryMode: DeliveryMode.Durable, cancelStore: true);
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();

        var act = () => harness.PublishViaFacadeWithTokenAsync(lane, "canceled", caller.Token);

        var exception = await act.Should().ThrowAsync<OperationCanceledException>();
        exception.Which.CancellationToken.Should().Be(caller.Token);
        harness.Dispatcher.CommittedMessages.Should().BeEmpty();
        harness.TransportMessages.Should().BeEmpty();
    }

    [Fact]
    public async Task should_schedule_a_default_mode_delay_at_the_single_resolved_timestamp()
    {
        var now = new DateTimeOffset(2026, 7, 26, 12, 0, 0, TimeSpan.Zero);
        await using var harness = _CreateHarness(new FakeTimeProvider(now), onScheduledStore: (_, publishAt, tx, _) =>
        {
            publishAt.Should().Be(now.AddMinutes(5));
            tx.Should().BeNull();
        });

        await harness.PublishAsync(MessageLane.Bus, "delayed", new PublishOptions { Delay = TimeSpan.FromMinutes(5) });

        harness.TransportLanes.Should().BeEmpty();
        harness
            .Dispatcher.CommittedDelayedMessages.Should()
            .ContainSingle()
            .Which.Should()
            .BeSameAs(harness.StoredMessage);
        harness.Dispatcher.SchedulerCalls.Should().Be(0);
    }

    [Fact]
    public async Task should_cancel_direct_transport_when_publish_timeout_elapses()
    {
        var backoffClock = new FakeTimeProvider();
        var transport = new BlockingTransport();
        var timeout = TimeSpan.FromSeconds(5);
        await using var harness = _CreateHarness(
            new FakeTimeProvider(),
            timeout,
            transport,
            backoffClock: backoffClock
        );

        var publishTask = harness.PublishAsync(
            MessageLane.Bus,
            "timeout",
            new PublishOptions { DeliveryMode = DeliveryMode.Direct }
        );
        await transport.Started.Task.Bounded();
        backoffClock.Advance(timeout);

        await FluentActions.Awaiting(() => publishTask).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_not_time_out_direct_transport_when_only_the_app_clock_advances()
    {
        var appClock = new FakeTimeProvider();
        var backoffClock = new FakeTimeProvider();
        var transport = new BlockingTransport();
        var timeout = TimeSpan.FromSeconds(5);
        await using var harness = _CreateHarness(appClock, timeout, transport, backoffClock: backoffClock);

        var publishTask = harness.PublishAsync(
            MessageLane.Bus,
            "app-clock",
            new PublishOptions { DeliveryMode = DeliveryMode.Direct }
        );
        await transport.Started.Task.Bounded();
        appClock.Advance(timeout * 2);

        publishTask.IsCompleted.Should().BeFalse("the publish timeout waits on the back-off clock, not the app clock");

        backoffClock.Advance(timeout);
        await FluentActions.Awaiting(() => publishTask).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_preserve_caller_token_when_direct_transport_is_canceled_by_caller()
    {
        var transport = new BlockingTransport();
        await using var harness = _CreateHarness(new FakeTimeProvider(), TimeSpan.FromHours(1), transport);
        using var callerCts = new CancellationTokenSource();

        var publishTask = harness.PublishWithTokenAsync(
            MessageLane.Bus,
            "caller-canceled",
            new PublishOptions { DeliveryMode = DeliveryMode.Direct },
            callerCts.Token
        );
        await transport.Started.Task.Bounded();
        await callerCts.CancelAsync();

        var exception = await FluentActions
            .Awaiting(() => publishTask)
            .Should()
            .ThrowAsync<OperationCanceledException>();
        exception.Which.CancellationToken.Should().Be(callerCts.Token);
    }

    [Fact]
    public async Task should_throw_send_failed_when_direct_transport_cancels_on_its_own()
    {
        var transportCancellation = new TaskCanceledException("SDK internal request timeout");
        var transport = new SelfCancelingTransport(transportCancellation);
        await using var harness = _CreateHarness(
            new FakeTimeProvider(),
            TimeSpan.FromHours(1),
            transport,
            backoffClock: new FakeTimeProvider()
        );

        var act = () =>
            harness.PublishAsync(
                MessageLane.Bus,
                "self-canceled",
                new PublishOptions { DeliveryMode = DeliveryMode.Direct }
            );

        var exception = await act.Should().ThrowAsync<MessageSendFailedException>();
        exception.Which.Message.Should().Be("The transport cancelled the publish on its own.");
        exception.Which.InnerException.Should().BeSameAs(transportCancellation);
    }

    [Fact]
    public async Task should_start_transport_timeout_only_after_serialization_completes()
    {
        var backoffClock = new FakeTimeProvider();
        var serializer = new BlockingTransportSerializer();
        var transport = new BlockingTransport();
        var timeout = TimeSpan.FromSeconds(5);
        await using var harness = _CreateHarness(
            new FakeTimeProvider(),
            timeout,
            transport,
            serializer,
            backoffClock: backoffClock
        );

        var publishTask = harness.PublishAsync(
            MessageLane.Bus,
            "slow-serialization",
            new PublishOptions { DeliveryMode = DeliveryMode.Direct }
        );
        await serializer.Started.Task.Bounded();
        backoffClock.Advance(timeout);

        publishTask.IsCompleted.Should().BeFalse("serialization uses only the caller cancellation token");

        serializer.Release();
        await transport.Started.Task.Bounded();
        publishTask.IsCompleted.Should().BeFalse("the transport receives a fresh timeout budget");

        backoffClock.Advance(timeout);
        await FluentActions.Awaiting(() => publishTask).Should().ThrowAsync<OperationCanceledException>();
    }

    private static MessageOptions _LaneOptions(
        MessageLane lane,
        DeliveryMode mode,
        string? routingAffinityKey = null
    ) =>
        lane == MessageLane.Bus
            ? new PublishOptions { DeliveryMode = mode, RoutingAffinityKey = routingAffinityKey }
            : new QueueOptions { DeliveryMode = mode, RoutingAffinityKey = routingAffinityKey };

    private static Headless.Messaging.MessageRegistration _Registration(MessageLane lane, DeliveryMode deliveryMode) =>
        new(
            typeof(DeliveryMessage),
            lane,
            "delivery.message",
            CorrelationSelector: null,
            ProviderConfigs: new Dictionary<Type, object>(),
            Consumers: [],
            DeliveryMode: deliveryMode
        );

    private static MessagePublisherHarness _CreateHarness(
        TimeProvider? timeProvider = null,
        TimeSpan? transportPublishTimeout = null,
        ITransport? busTransport = null,
        IMessageSerializer? serializer = null,
        CompatibleCoordination? coordination = null,
        Func<IDeliveryCoordinationResolver?>? coordinationResolver = null,
        DeliveryMode defaultDeliveryMode = DeliveryMode.Durable,
        IPublishMiddleware<PublishContext>? middleware = null,
        IEnumerable<Headless.Messaging.MessageRegistration>? registrations = null,
        ILogger? logger = null,
        TimeProvider? backoffClock = null,
        Guid? storageId = null,
        Action<MediumMessage, System.Data.Common.DbTransaction?, CancellationToken>? onStore = null,
        Action<MediumMessage, DateTimeOffset, System.Data.Common.DbTransaction?, CancellationToken>? onScheduledStore =
            null,
        bool cancelStore = false
    )
    {
        timeProvider ??= TimeProvider.System;
        var storage = Substitute.For<IDataStorage, ICoordinatedMessageStore>();
        var dispatcher = new RecordingCommittedDispatcher();

        var options = Options.Create(new MessagingOptions());
        var capabilities = MessagingCapabilityModel.Compose([
            MessagingProviderCapabilities.Transport(
                "TestTransport",
                [MessageLane.Bus, MessageLane.Queue],
                supportsIndependentLaneTopology: true,
                routingAffinityRoutes:
                [
                    new(MessageLane.Bus, "delivery.message", new MessagingRoutingAffinityMapping("native-key")),
                    new(MessageLane.Queue, "delivery.message", new MessagingRoutingAffinityMapping("native-key")),
                ]
            ),
            MessagingProviderCapabilities.Storage(
                "TestStorage",
                [MessageLane.Bus, MessageLane.Queue],
                supportsDelayedScheduling: true,
                inboxGuarantee: InboxGuarantee.Transactional
            ),
        ]);
        var requestFactory = new MessagePublishRequestFactory(
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            timeProvider,
            options,
            new ConsumerRegistry(),
            new NullCurrentTenant(),
            new MessageMetadataRegistry([
                new(
                    typeof(DeliveryMessage),
                    MessageLane.Bus,
                    "delivery.message",
                    null,
                    new Dictionary<Type, object>(),
                    []
                ),
                new(
                    typeof(DeliveryMessage),
                    MessageLane.Queue,
                    "delivery.message",
                    null,
                    new Dictionary<Type, object>(),
                    []
                ),
            ]),
            capabilityGate: capabilities
        );
        var collection = new ServiceCollection();
        if (middleware is not null)
        {
            collection.AddSingleton(middleware);
        }

        var services = collection.BuildServiceProvider();
        var writer = new OutboxMessageWriter(
            storage,
            dispatcher,
            new JsonUtf8Serializer(Options.Create(new MessagingOptions())),
            timeProvider
        );

        var transportLanes = new List<MessageLane>();
        var transportMessages = new List<TransportMessage>();
        var transports = new Dictionary<MessageLane, ITransport>
        {
            [MessageLane.Bus] = busTransport
                ?? new RecordingTransport(MessageLane.Bus, transportLanes, transportMessages),
            [MessageLane.Queue] = new RecordingTransport(MessageLane.Queue, transportLanes, transportMessages),
        };
        var publisher = new MessagePublisher(
            serializer ?? new JsonUtf8Serializer(options),
            lane => transports[lane],
            requestFactory,
            new PublishMiddlewarePipeline(services),
            timeProvider,
            capabilities,
            coordinationResolver ?? coordination?.ResolverFactory ?? (static () => null),
            () => writer,
            telemetry: null,
            transportPublishTimeout,
            defaultDeliveryMode,
            registrations,
            logger,
            backoffClock: backoffClock
        );

        var harness = new MessagePublisherHarness(
            publisher,
            storage,
            dispatcher,
            transportLanes,
            transportMessages,
            [.. transports.Values],
            services
        );

        if (cancelStore)
        {
            storage
                .StoreMessageAsync(default!, (MediumMessage)default!, default, AbortToken)
                .ReturnsForAnyArgs(call => ValueTask.FromCanceled<MediumMessage>(call.ArgAt<CancellationToken>(3)));
        }
        else
        {
            storage
                .StoreMessageAsync(default!, (MediumMessage)default!, default, AbortToken)
                .ReturnsForAnyArgs(call =>
                {
                    var stored = call.ArgAt<MediumMessage>(1);
                    stored.StorageId = storageId ?? Guid.NewGuid();
                    onStore?.Invoke(
                        stored,
                        call.ArgAt<System.Data.Common.DbTransaction?>(2),
                        call.ArgAt<CancellationToken>(3)
                    );
                    harness.StoredMessage = stored;
                    return ValueTask.FromResult(stored);
                });
        }

        storage
            .StoreScheduledMessageAsync(default!, default!, default, default, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                var stored = call.ArgAt<MediumMessage>(1);
                stored.StorageId = storageId ?? Guid.NewGuid();
                onScheduledStore?.Invoke(
                    stored,
                    call.ArgAt<DateTimeOffset>(2),
                    call.ArgAt<System.Data.Common.DbTransaction?>(3),
                    call.ArgAt<CancellationToken>(4)
                );
                harness.StoredMessage = stored;
                return ValueTask.FromResult(stored);
            });

        ((ICoordinatedMessageStore)storage)
            .StoreCoordinatedMessageAsync(default!, default!, default, default!, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                var stored = call.ArgAt<MediumMessage>(1);
                stored.StorageId = storageId ?? Guid.NewGuid();
                harness.StoredMessage = stored;
                return ValueTask.FromResult(stored);
            });

        return harness;
    }

    private sealed class CompatibleCoordination : IAsyncDisposable
    {
        public CompatibleCoordination(bool withTransaction = true, bool? resourceOwned = null)
        {
            if (resourceOwned is { } owned)
            {
                var resource = Substitute.For<IRelationalUnitOfWorkResource>();
                resource.IsOwned.Returns(owned);
                UnitOfWork = new FakeUnitOfWork { Resource = resource };
            }
            else
            {
                UnitOfWork = new FakeUnitOfWork();
            }

            Transaction = withTransaction ? Substitute.For<System.Data.Common.DbTransaction>() : null;
            Resolver = Substitute.For<IDeliveryCoordinationResolver>();
            Resolver.Resolve(UnitOfWork).Returns(DeliveryCoordination.Compatible(UnitOfWork, Transaction));
        }

        public FakeUnitOfWork UnitOfWork { get; }
        public System.Data.Common.DbTransaction? Transaction { get; }
        public IDeliveryCoordinationResolver Resolver { get; }
        public Func<IDeliveryCoordinationResolver?> ResolverFactory => () => Resolver;

        public async ValueTask DisposeAsync()
        {
            if (Transaction is not null)
            {
                await Transaction.DisposeAsync().ConfigureAwait(false);
            }

            await UnitOfWork.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class FacadeFluentOptions
    {
        public (string Name, string? Value)? Header { get; init; }
        public TimeSpan? Delay { get; init; }
        public DateTimeOffset? ScheduledAt { get; init; }
        public string? CorrelationId { get; init; }
        public string? CausationId { get; init; }
        public string? TenantId { get; init; }
        public string? MessageId { get; init; }

        public void Apply(PublishOptionsBuilder builder)
        {
            if (Header is { } header)
            {
                builder.WithHeader(header.Name, header.Value);
            }

            builder
                .WithDelay(Delay)
                .WithScheduledAt(ScheduledAt)
                .WithCorrelationId(CorrelationId)
                .WithCausationId(CausationId)
                .WithTenantId(TenantId)
                .WithMessageId(MessageId);
        }

        public void Apply(QueueOptionsBuilder builder)
        {
            if (Header is { } header)
            {
                builder.WithHeader(header.Name, header.Value);
            }

            builder
                .WithDelay(Delay)
                .WithScheduledAt(ScheduledAt)
                .WithCorrelationId(CorrelationId)
                .WithCausationId(CausationId)
                .WithTenantId(TenantId)
                .WithMessageId(MessageId);
        }
    }

    private sealed class ReceiptMiddleware(bool suppress) : IPublishMiddleware<PublishContext>
    {
        public async ValueTask InvokeAsync(
            PublishContext context,
            PublishNext next,
            CancellationToken cancellationToken
        )
        {
            if (suppress)
            {
                return;
            }

            context.WithOptions(context.Options! with { MessageId = "middleware-id" });
            await next(cancellationToken);
            throw new InvalidOperationException("Post-success middleware failure");
        }
    }

    private sealed record DeliveryMessage(string Value)
    {
        public static readonly SignalTopic<DeliveryMessage> Topic = new("delivery.message");
    }

    private sealed class IncompatibleCoordinationResolver : IDeliveryCoordinationResolver
    {
        public DeliveryCoordination Resolve(IUnitOfWork unitOfWork) =>
            DeliveryCoordination.Incompatible(DeliveryCoordinationMismatch.MissingRelationalCapability);
    }

    private sealed class RecordingTransport(MessageLane lane, List<MessageLane> lanes, List<TransportMessage> messages)
        : ITransport
    {
        public BrokerAddress BrokerAddress { get; } = new("Test", "localhost");

        public Task<OperateResult> SendAsync(TransportMessage message, CancellationToken cancellationToken = default)
        {
            lanes.Add(lane);
            messages.Add(message);
            return Task.FromResult(OperateResult.Success);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class BlockingTransport : ITransport
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public BrokerAddress BrokerAddress { get; } = new("Test", "localhost");

        public async Task<OperateResult> SendAsync(
            TransportMessage message,
            CancellationToken cancellationToken = default
        )
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return OperateResult.Success;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SelfCancelingTransport(OperationCanceledException exception) : ITransport
    {
        public BrokerAddress BrokerAddress { get; } = new("Test", "localhost");

        public Task<OperateResult> SendAsync(TransportMessage message, CancellationToken cancellationToken = default) =>
            Task.FromException<OperateResult>(exception);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class BlockingTransportSerializer : IMessageSerializer
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Serialize(Message message) => throw new NotSupportedException();

        public async ValueTask<TransportMessage> SerializeToTransportMessageAsync(
            Message message,
            CancellationToken cancellationToken = default
        )
        {
            Started.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            return new TransportMessage(message.Headers, body: null);
        }

        public Message Deserialize(string json) => throw new NotSupportedException();

        public ValueTask<Message> DeserializeAsync(
            TransportMessage transportMessage,
            Type? valueType,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public object Deserialize(object value, Type valueType) => throw new NotSupportedException();

        public bool IsJsonType(object jsonObject) => false;

        internal void Release() => _release.TrySetResult();
    }

    private sealed class RecordingCommittedDispatcher
        : IDispatcher,
            ICommittedMessageDispatcher,
            ICommittedDelayedMessageDispatcher
    {
        public List<MediumMessage> CommittedMessages { get; } = [];
        public List<MediumMessage> CommittedDelayedMessages { get; } = [];
        public int PublishCalls { get; private set; }
        public int SchedulerCalls { get; private set; }
        public bool IsSchedulerFull => false;

        public long StartCommittedCapacityWait() => 0;

        public ValueTask EnqueueCommittedMessageAsync(MediumMessage message, long waitStartedAt)
        {
            CommittedMessages.Add(message);
            return ValueTask.CompletedTask;
        }

        public bool EnqueueCommittedDelayedMessage(MediumMessage message)
        {
            CommittedDelayedMessages.Add(message);
            return true;
        }

        public bool HandOffCommittedDelayedMessage(MediumMessage message) => EnqueueCommittedDelayedMessage(message);

        public ValueTask EnqueueToPublish(MediumMessage message, CancellationToken cancellationToken = default)
        {
            PublishCalls++;
            return ValueTask.CompletedTask;
        }

        public ValueTask EnqueueToExecute(
            MediumMessage message,
            ConsumerExecutorDescriptor? descriptor = null,
            CancellationToken cancellationToken = default
        ) => ValueTask.CompletedTask;

        public Task EnqueueToScheduler(
            MediumMessage message,
            DateTimeOffset publishTime,
            System.Data.Common.DbTransaction? transaction = null,
            CancellationToken cancellationToken = default
        )
        {
            SchedulerCalls++;
            return Task.CompletedTask;
        }

        public ValueTask StartAsync(CancellationToken stoppingToken) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class MessagePublisherHarness(
        MessagePublisher publisher,
        IDataStorage storage,
        RecordingCommittedDispatcher dispatcher,
        List<MessageLane> transportLanes,
        List<TransportMessage> transportMessages,
        IReadOnlyCollection<ITransport> transports,
        ServiceProvider services
    ) : IAsyncDisposable
    {
        public MessagePublisher Publisher { get; } = publisher;
        public IDataStorage Storage { get; } = storage;
        public RecordingCommittedDispatcher Dispatcher { get; } = dispatcher;
        public List<MessageLane> TransportLanes { get; } = transportLanes;
        public List<TransportMessage> TransportMessages { get; } = transportMessages;
        public MediumMessage? StoredMessage { get; set; }

        public Task<PublishReceipt> PublishAsync(
            MessageLane lane,
            string payload,
            MessageOptions? options = null,
            IUnitOfWork? unitOfWork = null,
            bool requireCoordination = false
        ) =>
            Publisher.PublishAsync(
                lane,
                DeliveryMessage.Topic,
                new DeliveryMessage(payload),
                options,
                unitOfWork,
                requireCoordination,
                AbortToken
            );

        public Task<PublishReceipt> PublishWithTokenAsync(
            MessageLane lane,
            string payload,
            MessageOptions? options,
            CancellationToken cancellationToken
        ) =>
            Publisher.PublishAsync(
                lane,
                DeliveryMessage.Topic,
                new DeliveryMessage(payload),
                options,
                null,
                false,
                cancellationToken
            );

        public Task<PublishReceipt> PublishViaFacadeAsync(
            MessageLane lane,
            string payload,
            bool explicitEmptyOptions = false
        ) => PublishViaFacadeWithTokenAsync(lane, payload, AbortToken, explicitEmptyOptions);

        public Task<PublishReceipt> PublishViaFacadeWithTokenAsync(
            MessageLane lane,
            string payload,
            CancellationToken cancellationToken,
            bool explicitEmptyOptions = false
        )
        {
            var message = new DeliveryMessage(payload);
            return lane == MessageLane.Bus
                ? explicitEmptyOptions
                    ? ((IBus)new Bus(Publisher)).PublishAsync(
                        DeliveryMessage.Topic,
                        message,
                        new PublishOptions(),
                        cancellationToken
                    )
                    : ((IBus)new Bus(Publisher)).PublishAsync(DeliveryMessage.Topic, message, cancellationToken)
                : explicitEmptyOptions
                    ? ((IQueue)new Queue(Publisher)).EnqueueAsync(
                        DeliveryMessage.Topic,
                        message,
                        new QueueOptions(),
                        cancellationToken
                    )
                    : ((IQueue)new Queue(Publisher)).EnqueueAsync(DeliveryMessage.Topic, message, cancellationToken);
        }

        public Task<PublishReceipt> PublishViaFacadeAsync(
            MessageLane lane,
            string payload,
            FacadeFluentOptions options
        ) => PublishViaFacadeWithTokenAsync(lane, payload, options, AbortToken);

        public Task<PublishReceipt> PublishViaFacadeWithTokenAsync(
            MessageLane lane,
            string payload,
            FacadeFluentOptions options,
            CancellationToken cancellationToken
        )
        {
            var message = new DeliveryMessage(payload);
            return lane == MessageLane.Bus
                ? ((IBus)new Bus(Publisher)).PublishAsync(
                    DeliveryMessage.Topic,
                    message,
                    options.Apply,
                    cancellationToken
                )
                : ((IQueue)new Queue(Publisher)).EnqueueAsync(
                    DeliveryMessage.Topic,
                    message,
                    options.Apply,
                    cancellationToken
                );
        }

        public async Task AssertStoredWithTransactionAsync(System.Data.Common.DbTransaction? transaction) =>
            await Storage
                .Received(1)
                .StoreMessageAsync(
                    Arg.Any<string>(),
                    Arg.Any<MediumMessage>(),
                    transaction,
                    Arg.Any<CancellationToken>()
                );

        public async Task AssertNotStoredAsync() =>
            await Storage
                .DidNotReceiveWithAnyArgs()
                .StoreMessageAsync(default!, (MediumMessage)default!, default, AbortToken);

        public async ValueTask DisposeAsync()
        {
            foreach (var transport in transports)
            {
                await transport.DisposeAsync().ConfigureAwait(false);
            }

            await Dispatcher.DisposeAsync().ConfigureAwait(false);
            await services.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Fact]
    public async Task should_use_post_configured_transport_publish_timeout_for_direct_publishes()
    {
        // given: AddHeadlessMessaging keeps the default 10s timeout, then a later Configure<MessagingOptions> lowers it to 5s
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var transport = Substitute.For<IBusTransport>();
        transport.BrokerAddress.Returns(new BrokerAddress("test", "localhost"));
        transport
            .SendAsync(Arg.Any<TransportMessage>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var ct = call.ArgAt<CancellationToken>(1);
                var tcs = new TaskCompletionSource<OperateResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                ct.Register(static state => ((TaskCompletionSource<OperateResult>)state!).TrySetCanceled(), tcs);
                return tcs.Task;
            });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddKeyedSingleton<TimeProvider>(MessagingOptions.BackoffClockServiceKey, clock);
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });
        services.ConfigureMessaging(m => m.Message(DeliveryMessage.Topic, MessageLanes.Bus));
        services.AddSingleton(transport);
        services.Configure<MessagingOptions>(o => o.TransportPublishTimeout = TimeSpan.FromSeconds(5));

        await using var provider = services.BuildServiceProvider();
        var bus = provider.GetRequiredService<IBus>();

        // when
        var publishTask = bus.PublishAsync(
            DeliveryMessage.Topic,
            new DeliveryMessage("direct-timeout"),
            new PublishOptions { DeliveryMode = DeliveryMode.Direct },
            AbortToken
        );

        var armedDelay = await clock.WaitForTimerAsync(AbortToken);
        clock.Advance(armedDelay);

        // then: the direct publish used the post-configured 5s timeout rather than the stale 10s registration default
        armedDelay.Should().Be(TimeSpan.FromSeconds(5));
        await FluentActions.Awaiting(() => publishTask).Should().ThrowAsync<OperationCanceledException>();
    }
}
