// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Text;
using Headless;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Transactions;
using Headless.Messaging.Transport;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tests.ClaimCheck;

namespace Tests.Internal;

/// <summary>
/// A store batch holds the rows of a run of enlisted publishes and writes them together on its flush, in publish
/// order, while a publish that middleware wraps, or that the storage cannot batch, is stored on its own after the rows
/// held before it.
/// </summary>
public sealed class OutboxStoreBatchTests : TestBase
{
    [Fact]
    public async Task should_write_held_rows_in_publish_order_in_one_store_when_flushed()
    {
        // given
        var harness = _CreateHarness();
        await using var unitOfWork = harness.CreateUnit();
        await using var batch = new OutboxStoreBatch(harness.Publisher, unitOfWork);

        // when
        var receipts = new List<PublishReceipt>();
        for (var i = 0; i < 3; i++)
        {
            receipts.Add(await batch.PublishAsync(new BatchMessage($"m{i}"), options: null, AbortToken));
        }

        var heldBeforeFlush = harness.Log.Count;
        await batch.FlushAsync(AbortToken);
        await unitOfWork.CompleteAsync(AbortToken);

        // then
        heldBeforeFlush.Should().Be(0, "a held row is written only by the flush");
        harness.Log.Should().Equal("batch:3");
        harness.BatchedRows.Should().Equal(receipts, (row, receipt) => row.Message.StorageId == receipt.StorageId);
        harness.BatchedTransactions.Should().ContainSingle().Which.Should().BeSameAs(harness.Transaction);
        harness.Dispatcher.CommittedMessages.Should().Equal(harness.BatchedRows.Select(row => row.Message));
        harness
            .WorkObserver.PublishedRows.Should()
            .Equal(receipts.Select(receipt => receipt.StorageId.GetValueOrDefault()));
    }

    [Fact]
    public async Task should_flush_held_rows_before_a_publish_that_middleware_wraps()
    {
        // given — middleware registered straight into DI for one message type only, so the other publishes may be
        // held
        var harness = _CreateHarness(services =>
            services.AddScoped<IPublishMiddleware<PublishContext<WrappedMessage>>, RecordingMiddleware>()
        );
        await using var unitOfWork = harness.CreateUnit();
        await using var batch = new OutboxStoreBatch(harness.Publisher, unitOfWork);

        // when
        await batch.PublishAsync(new BatchMessage("a"), options: null, AbortToken);
        await batch.PublishAsync(new BatchMessage("b"), options: null, AbortToken);
        await batch.PublishAsync(new WrappedMessage("c"), options: null, AbortToken);
        await batch.PublishAsync(new BatchMessage("d"), options: null, AbortToken);
        await batch.FlushAsync(AbortToken);
        await unitOfWork.CompleteAsync(AbortToken);

        // then — the held rows land before the middleware runs, so it sees only its own store
        harness.Log.Should().Equal("batch:2", "middleware:before", "single", "middleware:after", "batch:1");
        harness
            .Dispatcher.CommittedMessages.Select(message =>
                message.Origin.Value switch
                {
                    BatchMessage batched => batched.Value,
                    WrappedMessage wrapped => wrapped.Value,
                    _ => null,
                }
            )
            .Should()
            .Equal("a", "b", "c", "d");
    }

    [Fact]
    public async Task should_hold_rows_a_builder_registered_typed_middleware_does_not_target()
    {
        // given — the builder registers middleware for one message type only, so it wraps only that type's publish
        var harness = _CreateHarness(services =>
            new MessagingBuilder(services).AddPublishMiddlewareFor<RecordingMiddleware, WrappedMessage>(MessageLane.Bus)
        );
        await using var unitOfWork = harness.CreateUnit();
        await using var batch = new OutboxStoreBatch(harness.Publisher, unitOfWork);

        // when
        await batch.PublishAsync(new BatchMessage("a"), options: null, AbortToken);
        await batch.PublishAsync(new BatchMessage("b"), options: null, AbortToken);
        await batch.PublishAsync(new WrappedMessage("c"), options: null, AbortToken);
        await batch.PublishAsync(new BatchMessage("d"), options: null, AbortToken);
        await batch.FlushAsync(AbortToken);

        // then — the targeted publish is stored on its own inside its middleware; the others are held
        harness.Log.Should().Equal("batch:2", "middleware:before", "single", "middleware:after", "batch:1");
    }

    [Fact]
    public async Task should_store_every_row_on_its_own_when_the_app_registered_bus_publish_middleware()
    {
        // given — an app's bus-scope middleware wraps every publish on the lane, and nothing says it only writes
        // headers, so it may need to see its own row stored
        var harness = _CreateHarness(services =>
            new MessagingBuilder(services).AddBusPublishMiddleware<AppBusPublishMiddleware>()
        );
        await using var unitOfWork = harness.CreateUnit();
        await using var batch = new OutboxStoreBatch(harness.Publisher, unitOfWork);

        // when
        await batch.PublishAsync(new BatchMessage("a"), options: null, AbortToken);
        await batch.PublishAsync(new WrappedMessage("b"), options: null, AbortToken);
        await batch.FlushAsync(AbortToken);

        // then
        harness.Log.Should().Equal("app:before", "single", "app:after", "app:before", "single", "app:after");
    }

    [Fact]
    public async Task should_hold_rows_and_stamp_the_tenant_when_tenant_propagation_is_on()
    {
        // given — tenant propagation registers its publish middleware on both lanes
        var currentTenant = Substitute.For<ICurrentTenant>();
        currentTenant.Id.Returns("tenant-a");
        var harness = _CreateHarness(services =>
        {
            new MessagingBuilder(services).AddTenantPropagationServices();
            services.AddSingleton(currentTenant);
        });
        await using var unitOfWork = harness.CreateUnit();
        await using var batch = new OutboxStoreBatch(harness.Publisher, unitOfWork);

        // when
        await batch.PublishAsync(new BatchMessage("a"), options: null, AbortToken);
        await batch.PublishAsync(new WrappedMessage("b"), options: null, AbortToken);
        await batch.FlushAsync(AbortToken);

        // then — both rows go in one store, and each carries the ambient tenant
        harness.Log.Should().Equal("batch:2");
        harness
            .BatchedRows.Select(row => row.Message.Origin.Headers[Headers.TenantId])
            .Should()
            .Equal("tenant-a", "tenant-a");
    }

    [Fact]
    public async Task should_store_every_row_on_its_own_when_the_app_added_publish_middleware_straight_into_di_beside_tenant_propagation()
    {
        // given — tenant propagation is batch-safe, but the app's own middleware shares its service type and is not
        var currentTenant = Substitute.For<ICurrentTenant>();
        currentTenant.Id.Returns("tenant-a");
        var harness = _CreateHarness(services =>
        {
            new MessagingBuilder(services).AddTenantPropagationServices();
            services.AddSingleton(currentTenant);
            services.AddScoped<IPublishMiddleware<PublishContext>, AppBusPublishMiddleware>();
        });
        await using var unitOfWork = harness.CreateUnit();
        await using var batch = new OutboxStoreBatch(harness.Publisher, unitOfWork);

        // when
        await batch.PublishAsync(new BatchMessage("a"), options: null, AbortToken);
        await batch.FlushAsync(AbortToken);

        // then
        harness.Log.Should().Equal("app:before", "single", "app:after");
    }

    [Fact]
    public async Task should_store_only_the_targeted_row_on_its_own_when_the_app_added_typed_middleware_straight_into_di_beside_tenant_propagation()
    {
        // given — the app's typed middleware wraps one message type only, so the other type stays batch-safe
        var currentTenant = Substitute.For<ICurrentTenant>();
        currentTenant.Id.Returns("tenant-a");
        var harness = _CreateHarness(services =>
        {
            new MessagingBuilder(services).AddTenantPropagationServices();
            services.AddSingleton(currentTenant);
            services.AddScoped<IPublishMiddleware<PublishContext<WrappedMessage>>, RecordingMiddleware>();
        });
        await using var unitOfWork = harness.CreateUnit();
        await using var batch = new OutboxStoreBatch(harness.Publisher, unitOfWork);

        // when
        await batch.PublishAsync(new BatchMessage("a"), options: null, AbortToken);
        await batch.PublishAsync(new WrappedMessage("b"), options: null, AbortToken);
        await batch.PublishAsync(new BatchMessage("c"), options: null, AbortToken);
        await batch.FlushAsync(AbortToken);

        // then
        harness.Log.Should().Equal("batch:1", "middleware:before", "single", "middleware:after", "batch:1");
    }

    [Fact]
    public async Task should_surface_the_store_error_from_the_flush_and_hand_off_no_row()
    {
        // given
        var failure = new InvalidOperationException("duplicate key");
        var harness = _CreateHarness(batchFailure: failure);
        await using var unitOfWork = harness.CreateUnit();
        await using var batch = new OutboxStoreBatch(harness.Publisher, unitOfWork);
        await batch.PublishAsync(new BatchMessage("a"), options: null, AbortToken);

        // when
        var act = async () => await batch.FlushAsync(AbortToken);

        // then
        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
        await unitOfWork.CompleteAsync(AbortToken);
        harness.Dispatcher.CommittedMessages.Should().BeEmpty();
    }

    [Fact]
    public async Task should_rethrow_a_cancelled_flush_and_hand_off_no_row()
    {
        // given
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var harness = _CreateHarness(batchFailure: new OperationCanceledException(cancelled.Token));
        await using var unitOfWork = harness.CreateUnit();
        await using var batch = new OutboxStoreBatch(harness.Publisher, unitOfWork);
        await batch.PublishAsync(new BatchMessage("a"), options: null, AbortToken);

        // when
        var act = async () => await batch.FlushAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        await unitOfWork.CompleteAsync(AbortToken);
        harness.Dispatcher.CommittedMessages.Should().BeEmpty();
    }

    [Fact]
    public async Task should_flush_held_rows_before_holding_a_row_of_another_transaction()
    {
        // given — the unit's resource reports a new transaction for each publish
        var harness = _CreateHarness();
        await using var unitOfWork = harness.CreateUnit(transactionPerRead: true);
        await using var batch = new OutboxStoreBatch(harness.Publisher, unitOfWork);

        // when
        await batch.PublishAsync(new BatchMessage("a"), options: null, AbortToken);
        await batch.PublishAsync(new BatchMessage("b"), options: null, AbortToken);
        await batch.FlushAsync(AbortToken);

        // then — each transaction's rows are written in that transaction, in publish order
        harness.Log.Should().Equal("batch:1", "batch:1");
        harness.BatchedTransactions.Should().HaveCount(2).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task should_drop_held_rows_when_disposed_without_a_flush()
    {
        // given
        var harness = _CreateHarness();
        await using var unitOfWork = harness.CreateUnit();
        await using var batch = new OutboxStoreBatch(harness.Publisher, unitOfWork);
        await batch.PublishAsync(new BatchMessage("a"), options: null, AbortToken);

        // when
        await batch.DisposeAsync();
        await batch.FlushAsync(AbortToken);
        await unitOfWork.CompleteAsync(AbortToken);

        // then
        harness.Log.Should().BeEmpty();
        harness.Dispatcher.CommittedMessages.Should().BeEmpty();
    }

    [Fact]
    public async Task should_store_each_row_on_its_own_when_the_storage_cannot_batch()
    {
        // given
        var harness = _CreateHarness(storageBatches: false);
        await using var unitOfWork = harness.CreateUnit();
        await using var batch = new OutboxStoreBatch(harness.Publisher, unitOfWork);

        // when
        var first = await batch.PublishAsync(new BatchMessage("a"), options: null, AbortToken);
        var second = await batch.PublishAsync(new BatchMessage("b"), options: null, AbortToken);
        await batch.FlushAsync(AbortToken);

        // then
        harness.Log.Should().Equal("single", "single");
        harness
            .WorkObserver.PublishedRows.Should()
            .Equal(first.StorageId.GetValueOrDefault(), second.StorageId.GetValueOrDefault());
    }

    [Fact]
    public async Task should_claim_an_over_threshold_body_when_a_batched_outbox_store_holds_the_row()
    {
        // given
        var claimCheck = new FakeMessageClaimCheck();
        var harness = _CreateHarness(claimCheck: claimCheck, claimCheckThresholdBytes: 1);
        await using var unitOfWork = harness.CreateUnit();
        await using var batch = new OutboxStoreBatch(harness.Publisher, unitOfWork);

        // when
        await batch.PublishAsync(new BatchMessage("secret-a"), options: null, AbortToken);
        await batch.PublishAsync(new BatchMessage("secret-b"), options: null, AbortToken);
        await batch.FlushAsync(AbortToken);
        await unitOfWork.CompleteAsync(AbortToken);

        // then: both rows went through the batched store carrying only the claim-check reference and placeholder body
        harness.Log.Should().Equal("batch:2");
        claimCheck.Stores.Should().HaveCount(2);
        harness.BatchedRows.Should().HaveCount(2);
        foreach (var (_, row) in harness.BatchedRows)
        {
            row.Origin.Headers.Should().ContainKey(Headers.ClaimCheck);
            row.Origin.Value.Should().BeNull();
            row.Content.Should().Contain(Headers.ClaimCheck).And.NotContain("secret-");
        }

        harness.Dispatcher.CommittedMessages.Should().HaveCount(2);
        foreach (var committed in harness.Dispatcher.CommittedMessages)
        {
            committed.PreparedTransport.Should().NotBeNull();
            var transport = committed.PreparedTransport!.Value.Transport;
            Encoding.UTF8.GetString(transport.Body.Span).Should().Be("null");
            transport.Headers.Should().ContainKey(Headers.ClaimCheck);
        }
    }

    #region Harness

    private static Harness _CreateHarness(
        Action<ServiceCollection>? configureServices = null,
        Exception? batchFailure = null,
        bool storageBatches = true,
        IMessageClaimCheck? claimCheck = null,
        int? claimCheckThresholdBytes = null
    )
    {
        var log = new List<string>();
        var batchedRows = new List<(string Name, MediumMessage Message)>();
        var batchedTransactions = new List<DbTransaction>();
        var storage = storageBatches
            ? Substitute.For<IDataStorage, IBatchPublishedMessageStore>()
            : Substitute.For<IDataStorage>();
        storage
            .StoreMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<DbTransaction?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                log.Add("single");
                return ValueTask.FromResult(_Stored(call.ArgAt<MediumMessage>(1)));
            });

        if (storage is IBatchPublishedMessageStore batchStore)
        {
            batchStore
                .CreatePublishedMessage(Arg.Any<MediumMessage>(), Arg.Any<DateTimeOffset?>())
                .Returns(call => _Stored(call.ArgAt<MediumMessage>(0)));
            batchStore
                .StorePublishedMessagesAsync(
                    Arg.Any<IReadOnlyList<(string Name, MediumMessage Message)>>(),
                    Arg.Any<DbTransaction>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(call =>
                {
                    if (batchFailure is not null)
                    {
                        return ValueTask.FromException(batchFailure);
                    }

                    var rows = call.ArgAt<IReadOnlyList<(string Name, MediumMessage Message)>>(0);
                    log.Add($"batch:{rows.Count}");
                    batchedRows.AddRange(rows);
                    batchedTransactions.Add(call.ArgAt<DbTransaction>(1));
                    return ValueTask.CompletedTask;
                });
        }

        var services = new ServiceCollection();
        services.AddSingleton(log);
        configureServices?.Invoke(services);
        var provider = services.BuildServiceProvider();
        var pipeline = new PublishMiddlewarePipeline(provider, provider.GetService<IMiddlewareDescriptorRegistry>());

        var dispatcher = new RecordingCommittedDispatcher();
        var optionsAccessor = Options.Create(new MessagingOptions());
        var workObserver = new RecordingWorkObserver();
        var writer = new OutboxMessageWriter(
            storage,
            dispatcher,
            new JsonUtf8Serializer(optionsAccessor),
            TimeProvider.System,
            workObserver: workObserver,
            claimCheck: claimCheck
        );
        IMessageMetadataRegistry? metadataRegistry = null;
        if (claimCheckThresholdBytes is { } threshold)
        {
            var route = new MessageRouteKey(typeof(BatchMessage), "batch.message", MessageLane.Bus);
            var metadata = new MessageMetadata(
                route,
                typeof(BatchMessage),
                "batch.message",
                null,
                new Dictionary<Type, object> { [typeof(TestClaimCheckLane)] = new TestClaimCheckLane(threshold) }
            );
            metadataRegistry = Substitute.For<IMessageMetadataRegistry>();
            metadataRegistry
                .TryGet(route, out Arg.Any<MessageMetadata?>())
                .Returns(call =>
                {
                    call[1] = metadata;
                    return true;
                });
        }

        var registry = new ConsumerRegistry();
        registry.RegisterTopic(_Declaration(BatchMessage.Topic));
        registry.RegisterTopic(_Declaration(WrappedMessage.Topic));

        var publishRequestFactory = new MessagePublishRequestFactory(
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            TimeProvider.System,
            optionsAccessor,
            registry,
            new NullCurrentTenant(),
            metadataRegistry: metadataRegistry,
            hostRegistry: registry
        );
        var capabilities = MessagingCapabilityModel.Compose([
            MessagingProviderCapabilities.Transport(
                "TestTransport",
                [MessageLane.Bus],
                supportsIndependentLaneTopology: true
            ),
            MessagingProviderCapabilities.Storage(
                "TestStorage",
                [MessageLane.Bus],
                supportsDelayedScheduling: true,
                inboxGuarantee: InboxGuarantee.Transactional
            ),
        ]);
        var publisher = new MessagePublisher(
            new JsonUtf8Serializer(optionsAccessor),
            _ => throw new InvalidOperationException("An enlisted publish never sends directly."),
            publishRequestFactory,
            pipeline,
            TimeProvider.System,
            capabilities,
            static () => new RelationalCoordinationResolver(),
            () => writer
        );

        var transaction = new TestDbTransaction();

        return new Harness(publisher, dispatcher, transaction, log, batchedRows, batchedTransactions, workObserver);
    }

    private static MessageTopicDeclaration _Declaration<T>(Topic<T> topic)
        where T : class => new(typeof(T), topic.Name, topic.Capture, $"{typeof(T).Name}.Topic");

    private static MediumMessage _Stored(MediumMessage envelope)
    {
        return new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Origin = envelope.Origin,
            Content = string.IsNullOrEmpty(envelope.Content) ? "{}" : envelope.Content,
            Lane = envelope.Lane,
            Added = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        };
    }

    private sealed record Harness(
        MessagePublisher Publisher,
        RecordingCommittedDispatcher Dispatcher,
        TestDbTransaction Transaction,
        List<string> Log,
        List<(string Name, MediumMessage Message)> BatchedRows,
        List<DbTransaction> BatchedTransactions,
        RecordingWorkObserver WorkObserver
    )
    {
        public FakeUnitOfWork CreateUnit(bool transactionPerRead = false)
        {
            var resource = Substitute.For<IRelationalUnitOfWorkResource>();
            if (transactionPerRead)
            {
                resource.Transaction.Returns(_ => new TestDbTransaction());
            }
            else
            {
                resource.Transaction.Returns(Transaction);
            }

            return new FakeUnitOfWork { Resource = resource };
        }
    }

    private sealed record BatchMessage(string Value)
    {
        public static readonly CommittedTopic<BatchMessage> Topic = new("batch.message");
    }

    private sealed class RecordingWorkObserver : IMessageWorkObserver
    {
        public List<Guid> PublishedRows { get; } = [];

        public void OnWorkTaken(MessageType messageType, Guid storageId, IUnitOfWork? unitOfWork)
        {
            messageType.Should().Be(MessageType.Publish);
            PublishedRows.Add(storageId);
        }
    }

    private sealed record WrappedMessage(string Value)
    {
        public static readonly CommittedTopic<WrappedMessage> Topic = new("wrapped.message");
    }

    private sealed class RecordingMiddleware(List<string> log) : IPublishMiddleware<PublishContext<WrappedMessage>>
    {
        public async ValueTask InvokeAsync(
            PublishContext<WrappedMessage> context,
            PublishNext next,
            CancellationToken cancellationToken
        )
        {
            log.Add("middleware:before");
            await next(cancellationToken);
            log.Add("middleware:after");
        }
    }

    private sealed class AppBusPublishMiddleware(List<string> log) : IPublishMiddleware<PublishContext>
    {
        public async ValueTask InvokeAsync(
            PublishContext context,
            PublishNext next,
            CancellationToken cancellationToken
        )
        {
            log.Add("app:before");
            await next(cancellationToken);
            log.Add("app:after");
        }
    }

    private sealed class RelationalCoordinationResolver : IDeliveryCoordinationResolver
    {
        public DeliveryCoordination Resolve(IUnitOfWork unitOfWork)
        {
            return unitOfWork.Resource is IRelationalUnitOfWorkResource { Transaction: { } transaction }
                ? DeliveryCoordination.Compatible(unitOfWork, transaction)
                : DeliveryCoordination.Incompatible(DeliveryCoordinationMismatch.MissingRelationalCapability);
        }
    }

    private sealed class RecordingCommittedDispatcher : IDispatcher, ICommittedMessageDispatcher
    {
        public List<MediumMessage> CommittedMessages { get; } = [];

        public long StartCommittedCapacityWait() => 0;

        public ValueTask EnqueueCommittedMessageAsync(MediumMessage message, long waitStartedAt)
        {
            CommittedMessages.Add(message);
            return ValueTask.CompletedTask;
        }

        public ValueTask EnqueueToPublish(MediumMessage message, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask EnqueueToExecute(
            MediumMessage message,
            ConsumerExecutorDescriptor? descriptor = null,
            CancellationToken cancellationToken = default
        ) => ValueTask.CompletedTask;

        public Task EnqueueToScheduler(
            MediumMessage message,
            DateTimeOffset publishTime,
            DbTransaction? transaction = null,
            CancellationToken cancellationToken = default
        ) => Task.CompletedTask;

        public ValueTask StartAsync(CancellationToken stoppingToken) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TestDbTransaction : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection? DbConnection => null;

        public override void Commit() { }

        public override void Rollback() { }
    }

    #endregion
}
