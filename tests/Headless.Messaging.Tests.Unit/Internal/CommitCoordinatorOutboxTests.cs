// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Text.Json.Serialization;
using Headless;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Retry;
using Headless.Messaging.Transactions;
using Headless.Messaging.Transport;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Tests.Helpers;

namespace Tests.Internal;

public sealed class CommitCoordinatorOutboxTests : TestBase
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task should_buffer_message_and_only_signal_committed_dispatch_after_commit()
    {
        await using var transaction = new TestDbTransaction();
        await using var unitOfWork = new FakeUnitOfWork();

        var storage = Substitute.For<IDataStorage>();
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
                call[2].Should().BeSameAs(transaction);
                var mediumMessage = new MediumMessage
                {
                    StorageId = Guid.NewGuid(),
                    Origin = ((MediumMessage)call[1]).Origin,
                    Content = "{}",
                    Lane = MessageLane.Bus,
                    Added = _clock.GetUtcNow(),
                };
                stored = mediumMessage;

                return ValueTask.FromResult(mediumMessage);
            });

        await using var dispatcher = new RecordingCommittedDispatcher();
        var writer = new OutboxMessageWriter(
            storage,
            dispatcher,
            new JsonUtf8Serializer(Options.Create(new MessagingOptions())),
            _clock
        );
        var request = _CreatePublishRequestFactory()
            .Create(CoordinatorMessage.Topic, new CoordinatorMessage("value"), lane: MessageLane.Bus);
        var decision = DeliveryDecisionResolver.Resolve(
            MessageLane.Bus,
            DeliveryMode.Durable,
            requireCoordination: false,
            delay: null,
            DeliveryCoordination.Compatible(unitOfWork, transaction),
            _clock.GetUtcNow()
        );

        await writer.WriteAsync(request, decision, AbortToken);

        dispatcher.CommittedMessages.Should().BeEmpty();

        await unitOfWork.CompleteAsync(AbortToken);

        dispatcher.CommittedMessages.Should().ContainSingle().Which.Should().BeSameAs(stored);
        dispatcher.PublishCalls.Should().Be(0, "post-commit acceleration must not wait on transport dispatch");
    }

    [Fact]
    public async Task should_initialize_an_additional_outbox_before_writing_the_units_row_to_it()
    {
        // given — the shipping database was down at startup, so its outbox was never initialized
        await using var transaction = new TestDbTransaction();
        await using var unitOfWork = new FakeUnitOfWork();
        var shipping = AdditionalOutboxDoubles.CreateOutbox("shipping", initialized: false);
        shipping
            .Storage.StoreMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<DbTransaction?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call => ValueTask.FromResult(call.ArgAt<MediumMessage>(1)));
        var primary = Substitute.For<IDataStorage>();
        await using var dispatcher = new RecordingCommittedDispatcher();
        var writer = new OutboxMessageWriter(
            primary,
            dispatcher,
            new JsonUtf8Serializer(Options.Create(new MessagingOptions())),
            _clock
        );
        var request = _CreatePublishRequestFactory()
            .Create(CoordinatorMessage.Topic, new CoordinatorMessage("value"), lane: MessageLane.Bus);
        var decision = DeliveryDecisionResolver.Resolve(
            MessageLane.Bus,
            DeliveryMode.Durable,
            requireCoordination: false,
            delay: null,
            DeliveryCoordination.Compatible(unitOfWork, transaction).WithOutbox(shipping),
            _clock.GetUtcNow()
        );

        // when
        await writer.WriteAsync(request, decision, AbortToken);

        // then
        shipping.IsInitialized.Should().BeTrue();
        Received.InOrder(() =>
        {
            _ = shipping.Initializer.InitializeAsync(Arg.Any<CancellationToken>());
            _ = shipping.Storage.StoreMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                transaction,
                Arg.Any<CancellationToken>()
            );
        });
        await primary
            .DidNotReceive()
            .StoreMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<DbTransaction?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_fail_the_write_without_a_row_when_the_additional_outbox_cannot_initialize()
    {
        // given
        await using var transaction = new TestDbTransaction();
        await using var unitOfWork = new FakeUnitOfWork();
        var failure = new InvalidOperationException("permission denied to create the published table");
        var shipping = AdditionalOutboxDoubles.CreateOutbox("shipping", initialized: false);
        shipping.Initializer.InitializeAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException(failure));
        await using var dispatcher = new RecordingCommittedDispatcher();
        var writer = new OutboxMessageWriter(
            Substitute.For<IDataStorage>(),
            dispatcher,
            new JsonUtf8Serializer(Options.Create(new MessagingOptions())),
            _clock
        );
        var request = _CreatePublishRequestFactory()
            .Create(CoordinatorMessage.Topic, new CoordinatorMessage("value"), lane: MessageLane.Bus);
        var decision = DeliveryDecisionResolver.Resolve(
            MessageLane.Bus,
            DeliveryMode.Durable,
            requireCoordination: false,
            delay: null,
            DeliveryCoordination.Compatible(unitOfWork, transaction).WithOutbox(shipping),
            _clock.GetUtcNow()
        );

        // when
        var act = () => writer.WriteAsync(request, decision, AbortToken);

        // then
        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
        await shipping
            .Storage.DidNotReceive()
            .StoreMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<DbTransaction?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_capture_bus_and_queue_work_in_the_same_transaction_and_release_together()
    {
        await using var transaction = new TestDbTransaction();
        await using var unitOfWork = new FakeUnitOfWork();

        var storage = Substitute.For<IDataStorage>();
        var stored = new List<MediumMessage>();
        storage
            .StoreMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<DbTransaction?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                call.ArgAt<DbTransaction?>(2).Should().BeSameAs(transaction);
                var message = call.ArgAt<MediumMessage>(1);
                stored.Add(message);
                return ValueTask.FromResult(message);
            });

        await using var dispatcher = new RecordingCommittedDispatcher();
        var writer = new OutboxMessageWriter(
            storage,
            dispatcher,
            new JsonUtf8Serializer(Options.Create(new MessagingOptions())),
            _clock
        );
        var factory = _CreatePublishRequestFactory();

        foreach (var lane in new[] { MessageLane.Bus, MessageLane.Queue })
        {
            var request = factory.Create(CoordinatorMessage.Topic, new CoordinatorMessage(lane.ToString()), lane: lane);
            var decision = DeliveryDecisionResolver.Resolve(
                lane,
                DeliveryMode.Durable,
                requireCoordination: false,
                delay: null,
                DeliveryCoordination.Compatible(unitOfWork, transaction),
                _clock.GetUtcNow()
            );
            await writer.WriteAsync(request, decision, AbortToken);
        }

        stored.Select(message => message.Lane).Should().Equal(MessageLane.Bus, MessageLane.Queue);
        dispatcher.CommittedMessages.Should().BeEmpty();

        await unitOfWork.CompleteAsync(AbortToken);

        dispatcher.CommittedMessages.Should().Equal(stored);
    }

    [Fact]
    public void should_reject_active_coordination_with_null_transaction_before_side_effects()
    {
        // A torn-down relational capability must reject instead of silently falling back to a non-transactional
        // durable write.
        var coordination = DeliveryCoordination.Incompatible(DeliveryCoordinationMismatch.MissingRelationalCapability);
        var act = () =>
            DeliveryDecisionResolver.Resolve(
                MessageLane.Bus,
                DeliveryMode.Durable,
                requireCoordination: false,
                delay: null,
                coordination,
                _clock.GetUtcNow()
            );

        act.Should().Throw<InvalidOperationException>().WithMessage("*MissingRelationalCapability*");
    }

    [Fact]
    public async Task should_reject_non_relational_coordination_when_storage_cannot_capture_on_unit_of_work()
    {
        // A compatible unit without a relational handle is only valid for a storage that implements the
        // coordinated seam; a plain IDataStorage must fail before any durable write or dispatcher hand-off,
        // otherwise a standalone row would survive the caller's rollback.
        await using var unitOfWork = new FakeUnitOfWork();
        var storage = Substitute.For<IDataStorage>();
        await using var dispatcher = new RecordingCommittedDispatcher();
        var writer = new OutboxMessageWriter(
            storage,
            dispatcher,
            new JsonUtf8Serializer(Options.Create(new MessagingOptions())),
            _clock
        );
        var request = _CreatePublishRequestFactory()
            .Create(CoordinatorMessage.Topic, new CoordinatorMessage("value"), lane: MessageLane.Bus);
        var decision = DeliveryDecisionResolver.Resolve(
            MessageLane.Bus,
            DeliveryMode.Durable,
            requireCoordination: true,
            delay: null,
            DeliveryCoordination.Compatible(unitOfWork, transaction: null),
            _clock.GetUtcNow()
        );

        var act = () => writer.WriteAsync(request, decision, AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*relational transaction*");
        _ = storage
            .DidNotReceive()
            .StoreMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<DbTransaction?>(),
                Arg.Any<CancellationToken>()
            );
        _ = storage
            .DidNotReceive()
            .StoreScheduledMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<DateTimeOffset>(),
                Arg.Any<DbTransaction?>(),
                Arg.Any<CancellationToken>()
            );

        await unitOfWork.CompleteAsync(AbortToken);

        dispatcher.CommittedMessages.Should().BeEmpty();
    }

    [Fact]
    public async Task should_signal_delayed_message_after_commit_without_scheduler_io()
    {
        await using var unitOfWork = new FakeUnitOfWork();
        await using var dispatcher = new RecordingCommittedDispatcher();
        var buffer = new MessageOutboxBuffer(dispatcher);
        var message = _BuildMessage();
        message.ExpiresAt = _clock.GetUtcNow().AddMinutes(30);
        buffer.Add(unitOfWork, message);

        await unitOfWork.CompleteAsync(AbortToken);

        dispatcher.CommittedDelayedMessages.Should().ContainSingle().Which.Should().BeSameAs(message);
        dispatcher.SchedulerCalls.Should().Be(0, "the schedule state was already committed with the durable row");
    }

    [Fact]
    public async Task standalone_durable_should_return_after_storage_commit_without_transport_io()
    {
        var storage = Substitute.For<IDataStorage>();
        var stored = _BuildMessage();
        storage
            .StoreMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                transaction: null,
                Arg.Any<CancellationToken>()
            )
            .Returns(stored);
        await using var dispatcher = new RecordingCommittedDispatcher();
        var writer = new OutboxMessageWriter(
            storage,
            dispatcher,
            new JsonUtf8Serializer(Options.Create(new MessagingOptions())),
            _clock
        );
        var request = _CreatePublishRequestFactory()
            .Create(CoordinatorMessage.Topic, new CoordinatorMessage("value"), lane: MessageLane.Bus);
        var decision = DeliveryDecisionResolver.Resolve(
            MessageLane.Bus,
            DeliveryMode.Durable,
            requireCoordination: false,
            delay: null,
            DeliveryCoordination.None,
            _clock.GetUtcNow()
        );

        await writer.WriteAsync(request, decision, AbortToken);

        dispatcher.CommittedMessages.Should().ContainSingle().Which.Should().BeSameAs(stored);
        dispatcher.PublishCalls.Should().Be(0, "durable acceptance ends when the row commit succeeds");
    }

    [Theory]
    [InlineData(1, null, true)]
    [InlineData(0, null, false)]
    [InlineData(1, 30, false)]
    public async Task should_ask_the_insert_to_lease_only_a_row_its_host_sends_now_with_an_attempt_to_spare(
        int inlineRetries,
        int? delayMinutes,
        bool leases
    )
    {
        // given
        var storage = Substitute.For<IDataStorage>();
        List<MediumMessage> written = [];
        storage
            .StoreMessageAsync(default!, default(MediumMessage)!, default, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                written.Add(call.ArgAt<MediumMessage>(1));
                return ValueTask.FromResult(_BuildMessage());
            });
        storage
            .StoreScheduledMessageAsync(default!, default!, default, default, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                written.Add(call.ArgAt<MediumMessage>(1));
                return ValueTask.FromResult(_BuildMessage());
            });
        await using var dispatcher = new RecordingCommittedDispatcher();
        var options = Options.Create(
            new MessagingOptions { RetryPolicy = { RetryStrategy = TestRetryStrategies.ZeroDelay(inlineRetries) } }
        );
        var writer = new OutboxMessageWriter(
            storage,
            dispatcher,
            new JsonUtf8Serializer(options),
            _clock,
            options: options
        );
        var request = _CreatePublishRequestFactory()
            .Create(CoordinatorMessage.Topic, new CoordinatorMessage("value"), lane: MessageLane.Bus);
        var decision = DeliveryDecisionResolver.Resolve(
            MessageLane.Bus,
            DeliveryMode.Durable,
            requireCoordination: false,
            delayMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : null,
            DeliveryCoordination.None,
            _clock.GetUtcNow()
        );

        // when
        await writer.WriteAsync(request, decision, AbortToken);

        // then
        written
            .Should()
            .ContainSingle()
            .Which.FirstAttemptLease.Should()
            .Be(
                leases
                    ? new FirstAttemptLease(_clock.GetTimestamp(), options.Value.RetryPolicy.InitialDispatchGrace)
                    : null
            );
    }

    [Fact]
    public async Task coordinated_delay_should_store_schedule_state_atomically_and_signal_after_commit()
    {
        await using var transaction = new TestDbTransaction();
        await using var unitOfWork = new FakeUnitOfWork();

        var now = _clock.GetUtcNow();
        var publishAt = now.AddMinutes(30);
        var storage = Substitute.For<IDataStorage>();
        var stored = _BuildMessage();
        stored.ExpiresAt = publishAt;
        var commitTransaction = transaction;
        storage
            .StoreScheduledMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                publishAt,
                commitTransaction,
                Arg.Any<CancellationToken>()
            )
            .Returns(stored);
        await using var dispatcher = new RecordingCommittedDispatcher();
        var writer = new OutboxMessageWriter(
            storage,
            dispatcher,
            new JsonUtf8Serializer(Options.Create(new MessagingOptions())),
            _clock
        );
        var request = _CreatePublishRequestFactory()
            .Create(CoordinatorMessage.Topic, new CoordinatorMessage("value"), lane: MessageLane.Bus);
        var decision = DeliveryDecisionResolver.Resolve(
            MessageLane.Bus,
            DeliveryMode.Durable,
            requireCoordination: false,
            TimeSpan.FromMinutes(30),
            DeliveryCoordination.Compatible(unitOfWork, transaction),
            now
        );

        await writer.WriteAsync(request, decision, AbortToken);

        dispatcher.CommittedDelayedMessages.Should().BeEmpty();

        await unitOfWork.CompleteAsync(AbortToken);

        dispatcher.CommittedDelayedMessages.Should().ContainSingle().Which.Should().BeSameAs(stored);
        dispatcher.SchedulerCalls.Should().Be(0);
    }

    private MediumMessage _BuildMessage()
    {
        return new()
        {
            StorageId = Guid.NewGuid(),
            Origin = new Message(new Dictionary<string, string?>(StringComparer.Ordinal), value: null),
            Content = "{}",
            Lane = MessageLane.Bus,
            Added = _clock.GetUtcNow(),
        };
    }

    [Fact]
    public async Task should_serialize_the_payload_once_for_the_stored_row_and_the_send()
    {
        // given
        await using var transaction = new TestDbTransaction();
        await using var unitOfWork = new FakeUnitOfWork();
        var storage = Substitute.For<IDataStorage>();
        storage
            .StoreMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<DbTransaction?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call => ValueTask.FromResult(call.ArgAt<MediumMessage>(1)));
        var counter = new CountingCoordinatorMessageConverter();
        var options = new MessagingOptions();
        options.JsonSerializerOptions.Converters.Add(counter);
        var serializer = new JsonUtf8Serializer(Options.Create(options));
        await using var dispatcher = new RecordingCommittedDispatcher();
        var writer = new OutboxMessageWriter(storage, dispatcher, serializer, _clock);
        var request = _CreatePublishRequestFactory()
            .Create(CoordinatorMessage.Topic, new CoordinatorMessage("value"), lane: MessageLane.Bus);
        var decision = DeliveryDecisionResolver.Resolve(
            MessageLane.Bus,
            DeliveryMode.Durable,
            requireCoordination: false,
            delay: null,
            DeliveryCoordination.Compatible(unitOfWork, transaction),
            _clock.GetUtcNow()
        );

        // when
        await writer.WriteAsync(request, decision, AbortToken);

        // then
        counter.Writes.Should().Be(1);
        var stored = (MediumMessage)
            storage
                .ReceivedCalls()
                .Single(call =>
                    string.Equals(
                        call.GetMethodInfo().Name,
                        nameof(IDataStorage.StoreMessageAsync),
                        StringComparison.Ordinal
                    )
                )
                .GetArguments()[1]!;
        stored.PreparedTransport.Should().NotBeNull();
        var prepared = stored.PreparedTransport!.Value;
        prepared.Origin.Should().BeSameAs(stored.Origin);
        prepared.Transport.Headers.Should().BeSameAs(stored.Origin.Headers);
        Encoding.UTF8.GetString(prepared.Transport.Body.Span).Should().Be("""{"Value":"value"}""");

        stored.Content.Should().Be(serializer.Serialize(stored.Origin));
        var readBack = serializer.Deserialize(stored.Content)!;
        readBack.Id.Should().Be(stored.Origin.Id);
        serializer
            .Deserialize(readBack.Value!, typeof(CoordinatorMessage))
            .Should()
            .Be(new CoordinatorMessage("value"));
    }

    private sealed class CountingCoordinatorMessageConverter : JsonConverter<CoordinatorMessage>
    {
        public int Writes { get; private set; }

        public override CoordinatorMessage Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options
        )
        {
            using var document = JsonDocument.ParseValue(ref reader);
            return new CoordinatorMessage(document.RootElement.GetProperty("Value").GetString()!);
        }

        public override void Write(Utf8JsonWriter writer, CoordinatorMessage value, JsonSerializerOptions options)
        {
            Writes++;
            writer.WriteStartObject();
            writer.WriteString("Value", value.Value);
            writer.WriteEndObject();
        }
    }

    private MessagePublishRequestFactory _CreatePublishRequestFactory()
    {
        return new MessagePublishRequestFactory(
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            _clock,
            Options.Create(new MessagingOptions()),
            new ConsumerRegistry(),
            new NullCurrentTenant()
        );
    }

    private sealed record CoordinatorMessage(string Value)
    {
        public static readonly CommittedTopic<CoordinatorMessage> Topic = new("coordinator.message");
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

        public long StartCommittedCapacityWait() => 0;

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
            DbTransaction? transaction = null,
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

    private sealed class TestDbTransaction : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection? DbConnection => null;

        public override void Commit() { }

        public override void Rollback() { }
    }
}
