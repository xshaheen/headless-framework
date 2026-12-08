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
        await using var fakeUnitOfWork = FakeUnitOfWorks.CreateActive();
        await using var transaction = Substitute.For<System.Data.Common.DbTransaction>();
        var resolver = Substitute.For<IDeliveryCoordinationResolver>();
        resolver.Resolve(fakeUnitOfWork).Returns(DeliveryCoordination.Compatible(fakeUnitOfWork, transaction));
        var now = new DateTimeOffset(2026, 9, 12, 12, 0, 0, TimeSpan.Zero);
        await using var harness = _CreateHarness(new FakeTimeProvider(now), coordinationResolver: () => resolver);
        MediumMessage? stored = null;
        var storageId = Guid.NewGuid();
#pragma warning disable AsyncFixer04 // Substitute configuration completes before the awaited publish.
        harness
            .Storage.StoreMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<System.Data.Common.DbTransaction?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                stored = call.ArgAt<MediumMessage>(1);
                stored.StorageId = storageId;
                return ValueTask.FromResult(stored);
            });
        harness
            .Storage.StoreScheduledMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<DateTimeOffset>(),
                Arg.Any<System.Data.Common.DbTransaction?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                stored = call.ArgAt<MediumMessage>(1);
                stored.StorageId = storageId;
                return ValueTask.FromResult(stored);
            });
#pragma warning restore AsyncFixer04
        DateTimeOffset? scheduledAt = scheduled ? now.AddMinutes(5) : null;
        // The publisher is the surface that carries a caller's unit of work; the registered facades are
        // autonomous, so a coordinated publish is expressed here rather than through IBus / IQueue.
        var receipt = await harness.Publisher.PublishAsync(
            lane,
            new DeliveryMessage("receipt"),
            new PublishOptions
            {
                DeliveryMode = mode,
                MessageId = messageId,
                ScheduledAt = scheduledAt,
            },
            coordinated ? fakeUnitOfWork : null,
            requireCoordination: false,
            AbortToken
        );

        receipt.MessageId.Should().NotBeNullOrEmpty();
        if (messageId is not null)
        {
            receipt.MessageId.Should().Be(messageId);
        }

        if (mode != DeliveryMode.Direct)
        {
            stored.Should().NotBeNull();
            receipt.StorageId.Should().Be(storageId);
            receipt.MessageId.Should().Be(stored!.Origin.Headers[Headers.MessageId]);
            stored.Lane.Should().Be(lane);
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
#pragma warning disable AsyncFixer04 // Substitute configuration completes before the awaited publish.
        harness
            .Storage.StoreMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<System.Data.Common.DbTransaction?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var stored = call.ArgAt<MediumMessage>(1);
                stored.StorageId = Guid.NewGuid();
                return ValueTask.FromResult(stored);
            });
#pragma warning restore AsyncFixer04
        var receipt = await harness.Publisher.PublishAsync(
            lane,
            new DeliveryMessage("middleware"),
            new PublishOptions { DeliveryMode = mode, MessageId = "caller-id" },
            unitOfWork: null,
            requireCoordination: false,
            AbortToken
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
        var stored = _CaptureStoredMessage(harness.Storage);
        var message = new DeliveryMessage("durable-default");
        if (lane == MessageLane.Bus)
        {
            IBus bus = new Bus(harness.Publisher);
            await bus.PublishAsync(message, AbortToken);
        }
        else
        {
            IQueue queue = new Queue(harness.Publisher);
            await queue.EnqueueAsync(message, AbortToken);
        }

        harness.TransportMessages.Should().BeEmpty("a default publish never reaches the transport directly");
        stored.Value.Should().NotBeNull();
        stored.Value!.Lane.Should().Be(lane);
        stored.Value.Origin.Headers[Headers.RequestedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
        stored.Value.Origin.Headers[Headers.ResolvedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
        stored
            .Value.Origin.Headers[Headers.DeliveryEnlisted]
            .Should()
            .Be("false", "an autonomous publish records that the row is not inside a caller's transaction");
        harness.Dispatcher.CommittedMessages.Should().ContainSingle().Which.Should().BeSameAs(stored.Value);
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_store_a_default_publish_inside_a_compatible_unit_of_work_on_the_captured_transaction(
        MessageLane lane
    )
    {
        await using var fakeUnitOfWork = FakeUnitOfWorks.CreateActive();
        await using var transaction = Substitute.For<System.Data.Common.DbTransaction>();
        var resolver = Substitute.For<IDeliveryCoordinationResolver>();
        resolver.Resolve(fakeUnitOfWork).Returns(DeliveryCoordination.Compatible(fakeUnitOfWork, transaction));
        await using var harness = _CreateHarness(coordinationResolver: () => resolver);
        var stored = _CaptureStoredMessage(harness.Storage);

        await harness.Publisher.PublishAsync(
            lane,
            new DeliveryMessage("coordinated-default"),
            null,
            fakeUnitOfWork,
            requireCoordination: false,
            AbortToken
        );

        harness.TransportMessages.Should().BeEmpty();
        stored.Value.Should().NotBeNull();
        stored.Value!.Origin.Headers[Headers.RequestedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
        stored.Value.Origin.Headers[Headers.ResolvedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
        stored.Value.Origin.Headers[Headers.DeliveryEnlisted].Should().Be("true");
        await harness
            .Storage.Received(1)
            .StoreMessageAsync(Arg.Any<string>(), Arg.Any<MediumMessage>(), transaction, Arg.Any<CancellationToken>());
        // Dispatch waits for the caller's commit; nothing is handed to the dispatcher while the scope is open.
        harness.Dispatcher.CommittedMessages.Should().BeEmpty();
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_ignore_a_type_registered_direct_mode_on_an_enlisted_publish(MessageLane lane)
    {
        // Per-type delivery policy governs the autonomous surface only. An enlisted publish is durable by
        // construction — durable capture is the enlistment mechanism — so a registration-time mode must not be
        // able to reach this path and turn a coordinated publish into a refusal.
        await using var fakeUnitOfWork = FakeUnitOfWorks.CreateActive();
        await using var transaction = Substitute.For<System.Data.Common.DbTransaction>();
        var resolver = Substitute.For<IDeliveryCoordinationResolver>();
        resolver.Resolve(fakeUnitOfWork).Returns(DeliveryCoordination.Compatible(fakeUnitOfWork, transaction));
        await using var harness = _CreateHarness(
            coordinationResolver: () => resolver,
            registrations: [_Registration(lane, DeliveryMode.Direct)]
        );
        var stored = _CaptureStoredMessage(harness.Storage);

        await harness.Publisher.PublishAsync(
            lane,
            new DeliveryMessage("direct-registered-but-enlisted"),
            null,
            fakeUnitOfWork,
            requireCoordination: true,
            AbortToken
        );

        harness.TransportMessages.Should().BeEmpty("an enlisted publish never reaches the transport directly");
        stored.Value.Should().NotBeNull();
        stored.Value!.Origin.Headers[Headers.RequestedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
        stored.Value.Origin.Headers[Headers.ResolvedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
        stored.Value.Origin.Headers[Headers.DeliveryEnlisted].Should().Be("true");
        await harness
            .Storage.Received(1)
            .StoreMessageAsync(Arg.Any<string>(), Arg.Any<MediumMessage>(), transaction, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_ignore_a_per_call_direct_mode_on_an_enlisted_publish(MessageLane lane)
    {
        // The same boundary for a per-call mode. The enlisted option records carry none, but an autonomous
        // record reaching this entry point must not be able to steer the coordinated path either.
        await using var fakeUnitOfWork = FakeUnitOfWorks.CreateActive();
        await using var transaction = Substitute.For<System.Data.Common.DbTransaction>();
        var resolver = Substitute.For<IDeliveryCoordinationResolver>();
        resolver.Resolve(fakeUnitOfWork).Returns(DeliveryCoordination.Compatible(fakeUnitOfWork, transaction));
        await using var harness = _CreateHarness(coordinationResolver: () => resolver);
        var stored = _CaptureStoredMessage(harness.Storage);
        MessageOptions options =
            lane == MessageLane.Bus
                ? new PublishOptions { DeliveryMode = DeliveryMode.Direct }
                : new QueueOptions { DeliveryMode = DeliveryMode.Direct };

        await harness.Publisher.PublishAsync(
            lane,
            new DeliveryMessage("per-call-direct-but-enlisted"),
            options,
            fakeUnitOfWork,
            requireCoordination: true,
            AbortToken
        );

        harness.TransportMessages.Should().BeEmpty();
        stored.Value.Should().NotBeNull();
        stored.Value!.Origin.Headers[Headers.ResolvedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
        stored.Value.Origin.Headers[Headers.DeliveryEnlisted].Should().Be("true");
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_ignore_a_direct_host_default_on_an_enlisted_publish(MessageLane lane)
    {
        // And for the host default, which is the input a consumer is least likely to associate with a publish
        // they made through the outbox.
        await using var fakeUnitOfWork = FakeUnitOfWorks.CreateActive();
        await using var transaction = Substitute.For<System.Data.Common.DbTransaction>();
        var resolver = Substitute.For<IDeliveryCoordinationResolver>();
        resolver.Resolve(fakeUnitOfWork).Returns(DeliveryCoordination.Compatible(fakeUnitOfWork, transaction));
        await using var harness = _CreateHarness(
            coordinationResolver: () => resolver,
            defaultDeliveryMode: DeliveryMode.Direct
        );
        var stored = _CaptureStoredMessage(harness.Storage);

        await harness.Publisher.PublishAsync(
            lane,
            new DeliveryMessage("direct-default-but-enlisted"),
            null,
            fakeUnitOfWork,
            requireCoordination: true,
            AbortToken
        );

        harness.TransportMessages.Should().BeEmpty();
        stored.Value.Should().NotBeNull();
        stored.Value!.Origin.Headers[Headers.ResolvedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
        stored.Value.Origin.Headers[Headers.DeliveryEnlisted].Should().Be("true");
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
        // Replay re-runs the block that owns the unit. An owned unit (BeginAsync / RunAsync) is the caller's own
        // block, which re-runs this publish, so it stays replayable. An observed unit belongs to someone else's
        // commit edge — the EF save pipeline's own save — which replays without re-running the handler that
        // published, so the write must end replay; the pipeline's own retained integration events are exempt.
        var resource = Substitute.For<IRelationalUnitOfWorkResource>();
        resource.IsOwned.Returns(owned);
        await using var fakeUnitOfWork = new FakeUnitOfWork { Resource = resource };
        await using var transaction = Substitute.For<System.Data.Common.DbTransaction>();
        var resolver = Substitute.For<IDeliveryCoordinationResolver>();
        resolver.Resolve(fakeUnitOfWork).Returns(DeliveryCoordination.Compatible(fakeUnitOfWork, transaction));
        await using var harness = _CreateHarness(coordinationResolver: () => resolver);
        _CaptureStoredMessage(harness.Storage);

        await harness.Publisher.PublishAsync(
            MessageLane.Bus,
            new DeliveryMessage("replay"),
            new OutboxOptions { IsRetainedForTransactionReplay = retainedForReplay },
            fakeUnitOfWork,
            requireCoordination: true,
            AbortToken
        );

        fakeUnitOfWork.IsRetryPrevented.Should().Be(expectRetryPrevented);
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_coordinate_with_a_resource_less_unit_when_the_storage_joins_it(MessageLane lane)
    {
        // The refusal is storage-decided, not publisher-decided: the in-memory storage captures rows on the unit
        // itself, so a unit with no relational resource is still joinable and a required coordination succeeds.
        await using var fakeUnitOfWork = FakeUnitOfWorks.CreateActive();
        var resolver = Substitute.For<IDeliveryCoordinationResolver>();
        resolver.Resolve(fakeUnitOfWork).Returns(DeliveryCoordination.Compatible(fakeUnitOfWork, transaction: null));
        await using var harness = _CreateHarness(coordinationResolver: () => resolver);
        var capture = new StoredMessageCapture();
#pragma warning disable AsyncFixer04 // Substitute configuration completes before the awaited publish.
        ((ICoordinatedMessageStore)harness.Storage)
            .StoreCoordinatedMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<DateTimeOffset?>(),
                Arg.Any<IUnitOfWork>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var stored = call.ArgAt<MediumMessage>(1);
                stored.StorageId = Guid.NewGuid();
                capture.Value = stored;
                return ValueTask.FromResult(stored);
            });
#pragma warning restore AsyncFixer04

        await harness.Publisher.PublishAsync(
            lane,
            new DeliveryMessage("resource-less-coordinated"),
            null,
            fakeUnitOfWork,
            requireCoordination: true,
            AbortToken
        );

        capture.Value.Should().NotBeNull();
        capture.Value!.Origin.Headers[Headers.DeliveryEnlisted].Should().Be("true");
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

        var act = () =>
            harness.Publisher.PublishAsync(
                lane,
                new DeliveryMessage("required"),
                options: null,
                unitOfWork: null,
                requireCoordination: true,
                AbortToken
            );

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
        await using var fakeUnitOfWork = FakeUnitOfWorks.CreateActive();
        await using var transaction = Substitute.For<System.Data.Common.DbTransaction>();
        var resolver = Substitute.For<IDeliveryCoordinationResolver>();
        resolver.Resolve(fakeUnitOfWork).Returns(DeliveryCoordination.Compatible(fakeUnitOfWork, transaction));
        await using var harness = _CreateHarness(
            coordinationResolver: () => resolver,
            registrations: [_Registration(lane, DeliveryMode.Durable)]
        );
        var stored = _CaptureStoredMessage(harness.Storage);

        await harness.Publisher.PublishAsync(
            lane,
            new DeliveryMessage("type-coordinated"),
            null,
            fakeUnitOfWork,
            requireCoordination: true,
            AbortToken
        );

        harness.TransportMessages.Should().BeEmpty();
        stored.Value.Should().NotBeNull();
        stored.Value!.Lane.Should().Be(lane);
        stored.Value.Origin.Headers[Headers.RequestedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
        await harness
            .Storage.Received(1)
            .StoreMessageAsync(Arg.Any<string>(), Arg.Any<MediumMessage>(), transaction, Arg.Any<CancellationToken>());
        harness.Dispatcher.CommittedMessages.Should().BeEmpty();
    }

    [Fact]
    public async Task should_send_a_per_call_direct_on_a_type_registered_durable_without_storage_side_effects()
    {
        await using var harness = _CreateHarness(registrations: [_Registration(MessageLane.Bus, DeliveryMode.Durable)]);

        await harness.Publisher.PublishAsync(
            MessageLane.Bus,
            new DeliveryMessage("per-call-direct"),
            new PublishOptions { DeliveryMode = DeliveryMode.Direct },
            unitOfWork: null,
            requireCoordination: false,
            AbortToken
        );

        harness.TransportMessages.Should().ContainSingle();
        harness.Storage.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_reject_a_per_call_delay_on_a_type_registered_direct_before_any_side_effect()
    {
        await using var harness = _CreateHarness(registrations: [_Registration(MessageLane.Bus, DeliveryMode.Direct)]);

        var act = () =>
            harness.Publisher.PublishAsync(
                MessageLane.Bus,
                new DeliveryMessage("delayed-direct"),
                new PublishOptions { Delay = TimeSpan.FromSeconds(30) },
                unitOfWork: null,
                requireCoordination: false,
                AbortToken
            );

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*Direct delivery cannot specify a delay*");
        harness.TransportMessages.Should().BeEmpty();
        harness.Storage.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_resolve_type_policy_by_the_declared_message_type_and_lane()
    {
        // Mirrors a callback response: the payload is typed as object and the declared type travels in the options.
        await using var harness = _CreateHarness(registrations: [_Registration(MessageLane.Bus, DeliveryMode.Direct)]);
        object content = new DeliveryMessage("callback-response");

        await harness.Publisher.PublishAsync(
            MessageLane.Bus,
            content,
            new PublishOptions
            {
                MessageType = MessageTypeHandle.For<DeliveryMessage>(),
                MessageName = "delivery.message",
            },
            unitOfWork: null,
            requireCoordination: false,
            AbortToken
        );

        harness.TransportMessages.Should().ContainSingle("the Bus policy for the declared type is Direct");
        harness.Storage.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_fall_back_to_the_host_default_when_the_declared_type_or_lane_has_no_policy()
    {
        await using var harness = _CreateHarness(registrations: [_Registration(MessageLane.Bus, DeliveryMode.Direct)]);
        var stored = _CaptureStoredMessage(harness.Storage);
        object content = new DeliveryMessage("no-policy");

        // Same runtime type, but the declared type is object and the Queue lane has no policy: both take Durable.
        await harness.Publisher.PublishAsync(
            MessageLane.Bus,
            content,
            new PublishOptions { MessageName = "delivery.message" },
            unitOfWork: null,
            requireCoordination: false,
            AbortToken
        );
        await harness.Publisher.PublishAsync(
            MessageLane.Queue,
            new DeliveryMessage("queue"),
            null,
            unitOfWork: null,
            requireCoordination: false,
            AbortToken
        );

        harness.TransportMessages.Should().BeEmpty();
        stored.Value.Should().NotBeNull();
        await harness
            .Storage.Received(2)
            .StoreMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<System.Data.Common.DbTransaction?>(),
                Arg.Any<CancellationToken>()
            );
    }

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

    [Fact]
    public async Task should_reject_durable_delivery_through_incompatible_unit_of_work_before_any_side_effect()
    {
        await using var fakeUnitOfWork = FakeUnitOfWorks.CreateActive();
        await using var harness = _CreateHarness(coordinationResolver: static () =>
            new IncompatibleCoordinationResolver()
        );

#pragma warning disable CA2025 // The NSubstitute IUnitOfWork fake carries no real resource; disposal is a no-op.
        var act = () =>
            harness.Publisher.PublishAsync(
                MessageLane.Bus,
                new DeliveryMessage("coordinated"),
                new PublishOptions { DeliveryMode = DeliveryMode.Durable },
                fakeUnitOfWork,
                requireCoordination: false,
                AbortToken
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
        IBus bus = new Bus(harness.Publisher);
        IQueue queue = new Queue(harness.Publisher);
        var message = new DeliveryMessage("invalid");

        Func<Task<PublishReceipt>> publish = () =>
            lane == MessageLane.Bus
                ? bus.PublishAsync(
                    message,
                    options => options.WithHeader(name, value).WithTenantId(tenantId),
                    AbortToken
                )
                : queue.EnqueueAsync(
                    message,
                    options => options.WithHeader(name, value).WithTenantId(tenantId),
                    AbortToken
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
        await using var harness = _CreateHarness(new FakeTimeProvider(now), defaultDeliveryMode: DeliveryMode.Durable);
        using var caller = new CancellationTokenSource();
        TimeSpan? delay = delayMinutes < 0 ? null : TimeSpan.FromMinutes(delayMinutes);
#pragma warning disable AsyncFixer04 // Substitute setup is synchronous; the publish operation is awaited before disposing the harness.
        harness
            .Storage.StoreMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<System.Data.Common.DbTransaction?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                call.ArgAt<CancellationToken>(3).Should().Be(caller.Token);
                var stored = call.ArgAt<MediumMessage>(1);
                stored.StorageId = Guid.NewGuid();
                return ValueTask.FromResult(stored);
            });
        harness
            .Storage.StoreScheduledMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<DateTimeOffset>(),
                Arg.Any<System.Data.Common.DbTransaction?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                call.ArgAt<DateTimeOffset>(2).Should().Be(now.AddMinutes(delayMinutes));
                call.ArgAt<CancellationToken>(4).Should().Be(caller.Token);
                var stored = call.ArgAt<MediumMessage>(1);
                stored.StorageId = Guid.NewGuid();
                return ValueTask.FromResult(stored);
            });
#pragma warning restore AsyncFixer04
        IBus bus = new Bus(harness.Publisher);
        IQueue queue = new Queue(harness.Publisher);
        var message = new DeliveryMessage("fluent");
        Func<Task<PublishReceipt>> publish = () =>
            lane == MessageLane.Bus
                ? bus.PublishAsync(
                    message,
                    options =>
                        options
                            .WithDelay(delay)
                            .WithHeader("source", "checkout")
                            .WithCorrelationId("corr")
                            .WithCausationId("cause")
                            .WithTenantId("tenant")
                            .WithMessageId("id"),
                    caller.Token
                )
                : queue.EnqueueAsync(
                    message,
                    options =>
                        options
                            .WithDelay(delay)
                            .WithHeader("source", "checkout")
                            .WithCorrelationId("corr")
                            .WithCausationId("cause")
                            .WithTenantId("tenant")
                            .WithMessageId("id"),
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
        await using var harness = _CreateHarness(new FakeTimeProvider(now));
#pragma warning disable AsyncFixer04 // Substitute setup is synchronous; the publish is awaited before disposal.
        harness
            .Storage.StoreScheduledMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<DateTimeOffset>(),
                Arg.Any<System.Data.Common.DbTransaction?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                call.ArgAt<DateTimeOffset>(2).Should().Be(scheduledAt);
                var stored = call.ArgAt<MediumMessage>(1);
                stored.StorageId = Guid.NewGuid();
                return ValueTask.FromResult(stored);
            });
#pragma warning restore AsyncFixer04
        IBus bus = new Bus(harness.Publisher);
        IQueue queue = new Queue(harness.Publisher);
        var message = new DeliveryMessage("absolute");

        if (lane == MessageLane.Bus)
        {
            await bus.PublishAsync(message, options => options.WithScheduledAt(scheduledAt), AbortToken);
        }
        else
        {
            await queue.EnqueueAsync(message, options => options.WithScheduledAt(scheduledAt), AbortToken);
        }

        // Assert the scheduled-store call itself: ExpiresAt is stamped by the real provider, so a substituted
        // storage never populates it and asserting on it would prove nothing here.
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
        // The delay header describes a relative offset that was never supplied.
        stored.Origin.Headers.Should().NotContainKey(Headers.DelayTime);
        harness.TransportMessages.Should().BeEmpty();
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_reject_supplying_both_a_delay_and_an_absolute_schedule(MessageLane lane)
    {
        await using var harness = _CreateHarness();
        IBus bus = new Bus(harness.Publisher);
        IQueue queue = new Queue(harness.Publisher);
        var message = new DeliveryMessage("both");
        var scheduledAt = DateTimeOffset.UnixEpoch.AddYears(60);

        Func<Task<PublishReceipt>> publish = () =>
            lane == MessageLane.Bus
                ? bus.PublishAsync(
                    message,
                    options => options.WithDelay(TimeSpan.FromMinutes(5)).WithScheduledAt(scheduledAt),
                    AbortToken
                )
                : queue.EnqueueAsync(
                    message,
                    options => options.WithDelay(TimeSpan.FromMinutes(5)).WithScheduledAt(scheduledAt),
                    AbortToken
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
        await using var harness = _CreateHarness();
        var serializer = new JsonUtf8Serializer(Options.Create(new MessagingOptions()));
        var storage = harness.Storage;
        storage
            .StoreMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<System.Data.Common.DbTransaction?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var stored = call.ArgAt<MediumMessage>(1);
                stored.StorageId = Guid.NewGuid();
                stored.Content = serializer.Serialize(stored.Origin);
                stored.Origin = serializer.Deserialize(stored.Content)!;
                return ValueTask.FromResult(stored);
            });
        MessageOptions buildOptions(DeliveryMode mode) =>
            lane == MessageLane.Bus
                ? new PublishOptions
                {
                    MessageName = "delivery.message",
                    RoutingAffinityKey = "order-42",
                    DeliveryMode = mode,
                }
                : new QueueOptions
                {
                    MessageName = "delivery.message",
                    RoutingAffinityKey = "order-42",
                    DeliveryMode = mode,
                };

        await harness.Publisher.PublishAsync(
            lane,
            new DeliveryMessage("payload"),
            buildOptions(DeliveryMode.Direct),
            unitOfWork: null,
            requireCoordination: false,
            AbortToken
        );
        await harness.Publisher.PublishAsync(
            lane,
            new DeliveryMessage("payload"),
            buildOptions(DeliveryMode.Durable),
            unitOfWork: null,
            requireCoordination: false,
            AbortToken
        );

        var sent = harness.TransportMessages.Should().ContainSingle().Subject;
        var committed = harness.Dispatcher.CommittedMessages.Should().ContainSingle().Subject;
        sent.RoutingAffinityKey.Should().Be("order-42");
        committed.RoutingAffinityKey.Should().Be(sent.RoutingAffinityKey);
        committed.Lane.Should().Be(lane);
        var restored = await serializer.SerializeToTransportMessageAsync(committed.Origin, AbortToken);
        restored.RoutingAffinityKey.Should().Be(sent.RoutingAffinityKey);
    }

    [Fact]
    public async Task should_send_explicit_direct_without_coordination_or_storage_side_effects()
    {
        await using var harness = _CreateHarness();

        await harness.Publisher.PublishAsync(
            MessageLane.Bus,
            new DeliveryMessage("direct"),
            new PublishOptions { DeliveryMode = DeliveryMode.Direct },
            unitOfWork: null,
            requireCoordination: false,
            AbortToken
        );

        harness.TransportLanes.Should().ContainSingle().Which.Should().Be(MessageLane.Bus);
        var sent = harness.TransportMessages.Should().ContainSingle().Which;
        sent.Headers[Headers.RequestedDeliveryMode].Should().Be(nameof(DeliveryMode.Direct));
        sent.Headers[Headers.ResolvedDeliveryMode].Should().Be(nameof(DeliveryMode.Direct));
        await harness
            .Storage.DidNotReceive()
            .StoreMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<System.Data.Common.DbTransaction?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_drop_direct_send_without_reaching_transport_when_deadline_passes_before_send()
    {
        // given — building the transport message takes long enough for the delivery deadline to pass
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 15, 12, 0, 0, TimeSpan.Zero));
        var real = new JsonUtf8Serializer(Options.Create(new MessagingOptions()));
        var slowSerializer = Substitute.For<IMessageSerializer>();
        slowSerializer
            .SerializeToTransportMessageAsync(Arg.Any<Message>(), Arg.Any<CancellationToken>())
            .Returns(call =>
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
        var receipt = await harness.Publisher.PublishAsync(
            MessageLane.Queue,
            new DeliveryMessage("late"),
            new QueueOptions { DeliveryMode = DeliveryMode.Direct, DeliverWithin = TimeSpan.FromSeconds(1) },
            unitOfWork: null,
            requireCoordination: false,
            AbortToken
        );

        // then — nobody may consume it now, so the broker never sees it; the caller still gets its identity
        harness.TransportMessages.Should().BeEmpty();
        receipt.MessageId.Should().NotBeNullOrWhiteSpace();
        receipt.StorageId.Should().BeNull();
        expiredLanes.Should().Contain("queue");
        loggerProvider.Entries.Should().ContainSingle(x => x.EventId.Id == 4128);
    }

    [Fact]
    public async Task should_send_direct_with_deliver_by_header_when_deadline_is_still_ahead()
    {
        // given
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 15, 12, 0, 0, TimeSpan.Zero));
        await using var harness = _CreateHarness(clock);

        // when
        await harness.Publisher.PublishAsync(
            MessageLane.Bus,
            new DeliveryMessage("on-time"),
            new PublishOptions { DeliveryMode = DeliveryMode.Direct, DeliverWithin = TimeSpan.FromSeconds(30) },
            unitOfWork: null,
            requireCoordination: false,
            AbortToken
        );

        // then
        var sent = harness.TransportMessages.Should().ContainSingle().Which;
        sent.Headers[Headers.DeliverBy]
            .Should()
            .Be(clock.GetUtcNow().AddSeconds(30).ToString("O", CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task should_carry_deliver_by_header_into_the_durable_row()
    {
        // given
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 15, 12, 0, 0, TimeSpan.Zero));
        await using var harness = _CreateHarness(clock);
        var stored = _CaptureStoredMessage(harness.Storage);

        // when
        await harness.Publisher.PublishAsync(
            MessageLane.Bus,
            new DeliveryMessage("durable"),
            new PublishOptions { DeliverWithin = TimeSpan.FromMinutes(1) },
            unitOfWork: null,
            requireCoordination: false,
            AbortToken
        );

        // then — the relay reads the deadline from the stored envelope
        stored
            .Value!.Origin.Headers[Headers.DeliverBy]
            .Should()
            .Be(clock.GetUtcNow().AddMinutes(1).ToString("O", CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task should_send_transport_direct_through_incompatible_unit_of_work_without_storage_side_effects()
    {
        await using var fakeUnitOfWork = FakeUnitOfWorks.CreateActive();
        await using var harness = _CreateHarness(coordinationResolver: static () =>
            new IncompatibleCoordinationResolver()
        );

        await harness.Publisher.PublishAsync(
            MessageLane.Bus,
            new DeliveryMessage("direct"),
            new PublishOptions { DeliveryMode = DeliveryMode.Direct },
            fakeUnitOfWork,
            requireCoordination: false,
            AbortToken
        );

        harness.TransportLanes.Should().ContainSingle().Which.Should().Be(MessageLane.Bus);
        var sent = harness.TransportMessages.Should().ContainSingle().Which;
        sent.Headers[Headers.RequestedDeliveryMode].Should().Be(nameof(DeliveryMode.Direct));
        sent.Headers[Headers.ResolvedDeliveryMode].Should().Be(nameof(DeliveryMode.Direct));
        await harness
            .Storage.DidNotReceive()
            .StoreMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<System.Data.Common.DbTransaction?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_capture_durable_without_coordination_and_preserve_queue_lane()
    {
        await using var harness = _CreateHarness();
        var storage = harness.Storage;
        MediumMessage? stored = null;
        storage
            .StoreMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<System.Data.Common.DbTransaction?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                stored = call.ArgAt<MediumMessage>(1);
                stored.StorageId = Guid.NewGuid();
                return ValueTask.FromResult(stored);
            });

        await harness.Publisher.PublishAsync(
            MessageLane.Queue,
            new DeliveryMessage("durable"),
            new QueueOptions { DeliveryMode = DeliveryMode.Durable },
            unitOfWork: null,
            requireCoordination: false,
            AbortToken
        );

        harness.TransportLanes.Should().BeEmpty();
        stored.Should().NotBeNull();
        stored!.Lane.Should().Be(MessageLane.Queue);
        stored.Origin.Headers[Headers.RequestedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
        stored.Origin.Headers[Headers.ResolvedDeliveryMode].Should().Be(nameof(DeliveryMode.Durable));
        harness.Dispatcher.CommittedMessages.Should().ContainSingle().Which.Should().BeSameAs(stored);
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
        await using var harness = _CreateHarness(defaultDeliveryMode: DeliveryMode.Durable);
        using var caller = new CancellationTokenSource();
        var storage = harness.Storage;
        storage
            .StoreMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<System.Data.Common.DbTransaction?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                call.ArgAt<System.Data.Common.DbTransaction?>(2).Should().BeNull();
                call.ArgAt<CancellationToken>(3).Should().Be(caller.Token);
                var stored = call.ArgAt<MediumMessage>(1);
                stored.StorageId = Guid.NewGuid();
                return ValueTask.FromResult(stored);
            });
        var message = new DeliveryMessage("durable-default");

        if (lane == MessageLane.Bus)
        {
            IBus bus = new Bus(harness.Publisher);
            if (explicitOptions)
            {
                await bus.PublishAsync(message, new PublishOptions(), caller.Token);
            }
            else
            {
                await bus.PublishAsync(message, caller.Token);
            }
        }
        else
        {
            IQueue queue = new Queue(harness.Publisher);
            if (explicitOptions)
            {
                await queue.EnqueueAsync(message, new QueueOptions(), caller.Token);
            }
            else
            {
                await queue.EnqueueAsync(message, caller.Token);
            }
        }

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
        await using var harness = _CreateHarness(defaultDeliveryMode: DeliveryMode.Durable);
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();
        var storage = harness.Storage;
        storage
            .StoreMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<System.Data.Common.DbTransaction?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call => ValueTask.FromCanceled<MediumMessage>(call.ArgAt<CancellationToken>(3)));
        var message = new DeliveryMessage("canceled");
        IBus bus = new Bus(harness.Publisher);
        IQueue queue = new Queue(harness.Publisher);

        var act = () =>
            lane == MessageLane.Bus
                ? bus.PublishAsync(message, caller.Token)
                : queue.EnqueueAsync(message, caller.Token);

        var exception = await act.Should().ThrowAsync<OperationCanceledException>();
        exception.Which.CancellationToken.Should().Be(caller.Token);
        harness.Dispatcher.CommittedMessages.Should().BeEmpty();
        harness.TransportMessages.Should().BeEmpty();
    }

    [Fact]
    public async Task should_reject_delayed_transport_direct_before_any_side_effect()
    {
        await using var harness = _CreateHarness();

        var act = () =>
            harness.Publisher.PublishAsync(
                MessageLane.Bus,
                new DeliveryMessage("invalid"),
                new PublishOptions { DeliveryMode = DeliveryMode.Direct, Delay = TimeSpan.FromMinutes(1) },
                unitOfWork: null,
                requireCoordination: false,
                AbortToken
            );

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Direct*delay*");
        harness.TransportLanes.Should().BeEmpty();
        await harness
            .Storage.DidNotReceive()
            .StoreMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<System.Data.Common.DbTransaction?>(),
                Arg.Any<CancellationToken>()
            );
        harness.Dispatcher.SchedulerCalls.Should().Be(0);
    }

    [Fact]
    public async Task should_schedule_a_default_mode_delay_at_the_single_resolved_timestamp()
    {
        var now = new DateTimeOffset(2026, 7, 26, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        await using var harness = _CreateHarness(timeProvider);
        var storage = harness.Storage;
        var stored = new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Origin = new Message(new Dictionary<string, string?>(StringComparer.Ordinal), value: null),
            Content = "{}",
            Lane = MessageLane.Bus,
        };
        storage
            .StoreScheduledMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                now.AddMinutes(5),
                transaction: null,
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult(stored));

        await harness.Publisher.PublishAsync(
            MessageLane.Bus,
            new DeliveryMessage("delayed"),
            new PublishOptions { Delay = TimeSpan.FromMinutes(5) },
            unitOfWork: null,
            requireCoordination: false,
            AbortToken
        );

        harness.TransportLanes.Should().BeEmpty();
        harness.Dispatcher.CommittedDelayedMessages.Should().ContainSingle().Which.Should().BeSameAs(stored);
        harness.Dispatcher.SchedulerCalls.Should().Be(0);
    }

    [Fact]
    public async Task should_cancel_direct_transport_when_publish_timeout_elapses()
    {
        // given
        var backoffClock = new FakeTimeProvider();
        var transport = new BlockingTransport();
        var timeout = TimeSpan.FromSeconds(5);
        await using var harness = _CreateHarness(
            new FakeTimeProvider(),
            timeout,
            transport,
            backoffClock: backoffClock
        );

        // when
        var publishTask = harness.Publisher.PublishAsync(
            MessageLane.Bus,
            new DeliveryMessage("timeout"),
            new PublishOptions { DeliveryMode = DeliveryMode.Direct },
            unitOfWork: null,
            requireCoordination: false,
            AbortToken
        );
        await transport.Started.Task.Bounded();
        backoffClock.Advance(timeout);
        var act = async () => await publishTask;

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_not_time_out_direct_transport_when_only_the_app_clock_advances()
    {
        // given
        var appClock = new FakeTimeProvider();
        var backoffClock = new FakeTimeProvider();
        var transport = new BlockingTransport();
        var timeout = TimeSpan.FromSeconds(5);
        await using var harness = _CreateHarness(appClock, timeout, transport, backoffClock: backoffClock);

        // when
        var publishTask = harness.Publisher.PublishAsync(
            MessageLane.Bus,
            new DeliveryMessage("app-clock"),
            new PublishOptions { DeliveryMode = DeliveryMode.Direct },
            unitOfWork: null,
            requireCoordination: false,
            AbortToken
        );
        await transport.Started.Task.Bounded();
        appClock.Advance(timeout * 2);

        // then
        publishTask.IsCompleted.Should().BeFalse("the publish timeout waits on the back-off clock, not the app clock");

        backoffClock.Advance(timeout);
        var act = async () => await publishTask;
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_preserve_caller_token_when_direct_transport_is_canceled_by_caller()
    {
        // given
        var timeProvider = new FakeTimeProvider();
        var transport = new BlockingTransport();
        await using var harness = _CreateHarness(timeProvider, TimeSpan.FromHours(1), transport);
        using var callerCts = new CancellationTokenSource();

        // when
        var publishTask = harness.Publisher.PublishAsync(
            MessageLane.Bus,
            new DeliveryMessage("caller-canceled"),
            new PublishOptions { DeliveryMode = DeliveryMode.Direct },
            unitOfWork: null,
            requireCoordination: false,
            callerCts.Token
        );
        await transport.Started.Task.Bounded();
        await callerCts.CancelAsync();
        var act = async () => await publishTask;

        // then
        var exception = await act.Should().ThrowAsync<OperationCanceledException>();
        exception.Which.CancellationToken.Should().Be(callerCts.Token);
    }

    [Fact]
    public async Task should_start_transport_timeout_only_after_serialization_completes()
    {
        // given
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

        // when
        var publishTask = harness.Publisher.PublishAsync(
            MessageLane.Bus,
            new DeliveryMessage("slow-serialization"),
            new PublishOptions { DeliveryMode = DeliveryMode.Direct },
            unitOfWork: null,
            requireCoordination: false,
            AbortToken
        );
        await serializer.Started.Task.Bounded();
        backoffClock.Advance(timeout);

        // then
        publishTask.IsCompleted.Should().BeFalse("serialization uses only the caller cancellation token");

        serializer.Release();
        await transport.Started.Task.Bounded();
        publishTask.IsCompleted.Should().BeFalse("the transport receives a fresh timeout budget");

        backoffClock.Advance(timeout);
        var act = async () => await publishTask;
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private static MessagePublisherHarness _CreateHarness(
        TimeProvider? timeProvider = null,
        TimeSpan? transportPublishTimeout = null,
        ITransport? busTransport = null,
        IMessageSerializer? serializer = null,
        Func<IDeliveryCoordinationResolver?>? coordinationResolver = null,
        DeliveryMode defaultDeliveryMode = DeliveryMode.Durable,
        IPublishMiddleware<PublishContext>? middleware = null,
        IEnumerable<Headless.Messaging.MessageRegistration>? registrations = null,
        ILogger? logger = null,
        TimeProvider? backoffClock = null
    )
    {
        timeProvider ??= TimeProvider.System;
        // Both interfaces: the real in-memory storage captures rows on a resource-less unit through
        // ICoordinatedMessageStore, and the publisher must be exercised against a storage that can.
        var storage = Substitute.For<IDataStorage, ICoordinatedMessageStore>();
#pragma warning disable CA2000 // MessagePublisherHarness owns the dispatcher and disposes it after all publisher assertions complete.
        var dispatcher = new RecordingCommittedDispatcher();
#pragma warning restore CA2000

        var options = Options.Create(new MessagingOptions());
        var registry = new ConsumerRegistry();
        registry.RegisterMessageName(typeof(DeliveryMessage), "delivery.message");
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
            registry,
            new NullCurrentTenant(),
            new MessageMetadataRegistry([
                new Headless.Messaging.MessageRegistration(
                    typeof(DeliveryMessage),
                    MessageLane.Bus,
                    "delivery.message",
                    null,
                    new Dictionary<Type, object>(),
                    []
                ),
                new Headless.Messaging.MessageRegistration(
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
        var pipeline = new PublishMiddlewarePipeline(services);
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
            [MessageLane.Bus] =
                busTransport ?? new RecordingTransport(MessageLane.Bus, transportLanes, transportMessages),
            [MessageLane.Queue] = new RecordingTransport(MessageLane.Queue, transportLanes, transportMessages),
        };
        var publisher = new MessagePublisher(
            serializer ?? new JsonUtf8Serializer(options),
            lane => transports[lane],
            requestFactory,
            pipeline,
            timeProvider,
            capabilities,
            coordinationResolver ?? (static () => null),
            () => writer,
            telemetry: null,
            transportPublishTimeout,
            defaultDeliveryMode,
            registrations,
            logger,
            backoffClock: backoffClock
        );

        return new MessagePublisherHarness(
            publisher,
            storage,
            dispatcher,
            transportLanes,
            transportMessages,
            [.. transports.Values],
            services
        );
    }

    private sealed class ReceiptMiddleware(bool suppress) : IPublishMiddleware<PublishContext>
    {
        public async ValueTask InvokeAsync(PublishContext context, Func<ValueTask> next)
        {
            if (suppress)
            {
                return;
            }

            context.WithOptions(context.Options! with { MessageId = "middleware-id" });
            await next();
            throw new InvalidOperationException("Post-success middleware failure");
        }
    }

    private sealed record DeliveryMessage(string Value);

    private sealed class IncompatibleCoordinationResolver : IDeliveryCoordinationResolver
    {
        public DeliveryCoordination Resolve(IUnitOfWork unitOfWork)
        {
            return DeliveryCoordination.Incompatible(DeliveryCoordinationMismatch.MissingRelationalCapability);
        }
    }

    private sealed class StoredMessageCapture
    {
        public MediumMessage? Value { get; set; }
    }

    private static StoredMessageCapture _CaptureStoredMessage(IDataStorage storage)
    {
        var capture = new StoredMessageCapture();
        storage
            .StoreMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<System.Data.Common.DbTransaction?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var stored = call.ArgAt<MediumMessage>(1);
                stored.StorageId = Guid.NewGuid();
                capture.Value = stored;
                return ValueTask.FromResult(stored);
            });
        return capture;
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

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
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

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BlockingTransportSerializer : IMessageSerializer
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Serialize(Message message)
        {
            throw new NotSupportedException();
        }

        public async ValueTask<TransportMessage> SerializeToTransportMessageAsync(
            Message message,
            CancellationToken cancellationToken = default
        )
        {
            Started.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            return new TransportMessage(message.Headers, body: null);
        }

        public Message Deserialize(string json)
        {
            throw new NotSupportedException();
        }

        public ValueTask<Message> DeserializeAsync(
            TransportMessage transportMessage,
            Type? valueType,
            CancellationToken cancellationToken = default
        )
        {
            throw new NotSupportedException();
        }

        public object Deserialize(object value, Type valueType)
        {
            throw new NotSupportedException();
        }

        public bool IsJsonType(object jsonObject)
        {
            return false;
        }

        internal void Release()
        {
            _release.TrySetResult();
        }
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

        public ValueTask EnqueueCommittedMessageAsync(MediumMessage message, long waitStartedAt)
        {
            CommittedMessages.Add(message);
            return ValueTask.CompletedTask;
        }

        public bool IsSchedulerFull => false;

        public bool EnqueueCommittedDelayedMessage(MediumMessage message)
        {
            CommittedDelayedMessages.Add(message);
            return true;
        }

        public bool HandOffCommittedDelayedMessage(MediumMessage message)
        {
            return EnqueueCommittedDelayedMessage(message);
        }

        public ValueTask EnqueueToPublish(MediumMessage message, CancellationToken cancellationToken = default)
        {
            PublishCalls++;
            return ValueTask.CompletedTask;
        }

        public ValueTask EnqueueToExecute(
            MediumMessage message,
            ConsumerExecutorDescriptor? descriptor = null,
            CancellationToken cancellationToken = default
        )
        {
            return ValueTask.CompletedTask;
        }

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

        public ValueTask StartAsync(CancellationToken stoppingToken)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed record MessagePublisherHarness(
        MessagePublisher Publisher,
        IDataStorage Storage,
        RecordingCommittedDispatcher Dispatcher,
        List<MessageLane> TransportLanes,
        List<TransportMessage> TransportMessages,
        IReadOnlyCollection<ITransport> Transports,
        ServiceProvider Services
    ) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            foreach (var transport in Transports)
            {
                await transport.DisposeAsync().ConfigureAwait(false);
            }

            await Dispatcher.DisposeAsync().ConfigureAwait(false);
            await Services.DisposeAsync().ConfigureAwait(false);
        }
    }
}
