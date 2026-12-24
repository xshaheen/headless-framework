// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless;
using Headless.Coordination;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Storage.InMemory;
using Headless.Messaging.Transport;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// In-memory storage takes part in a non-relational unit of work: rows written through the coordinated
/// publish path stay invisible until the unit completes and are discarded when it fails. A unit over a database
/// transaction is compatible too: its rows are promoted only when the unit completes, after the commit.
/// </summary>
public sealed class InMemoryDataStorageCoordinationTests : TestBase
{
    private readonly FakeTimeProvider _timeProvider = new(new DateTimeOffset(2026, 10, 9, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemoryDataStorage _storage;
    private readonly RecordingCommittedDispatcher _dispatcher;

    public InMemoryDataStorageCoordinationTests()
    {
        var options = Options.Create(new MessagingOptions { Version = "v1" });
        _storage = new InMemoryDataStorage(
            options,
            new JsonUtf8Serializer(options),
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            _timeProvider,
            new NullNodeMembership()
        );
        _dispatcher = new RecordingCommittedDispatcher(_storage);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _dispatcher.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_report_unit_of_work_compatible_without_transaction(bool relational)
    {
        // Rows wait on the unit and are promoted on completion, so both resource-less and relational units host publishes.
        await using var unitOfWork = relational ? _FakeRelationalUnitOfWork() : await _BeginUnitOfWorkAsync();

        var coordination = _Resolver(_storage).Resolve(unitOfWork);

        coordination.Status.Should().Be(DeliveryCoordinationStatus.Compatible);
        coordination.UnitOfWork.Should().BeSameAs(unitOfWork);
        coordination.Transaction.Should().BeNull("the row is captured on the unit, not written on the transaction");
    }

    [Fact]
    public async Task should_hide_coordinated_row_until_commit_then_expose_it()
    {
        var monitoring = new InMemoryMonitoringApi(_storage, _timeProvider);

        Guid storageId;
        await using (var unitOfWork = await _BeginUnitOfWorkAsync())
        {
            storageId = await _PublishCoordinatedAsync(unitOfWork);

            (await monitoring.GetPublishedMessageAsync(storageId, AbortToken)).Should().BeNull();
            _storage.PublishedMessages.Should().BeEmpty();
            _dispatcher.CommittedMessages.Should().BeEmpty();

            await unitOfWork.CompleteAsync(AbortToken);
        }

        var published = await monitoring.GetPublishedMessageAsync(storageId, AbortToken);
        published.Should().NotBeNull();
        published.StorageId.Should().Be(storageId);
        _storage.PublishedMessages.Should().ContainSingle().Which.Value.StatusName.Should().Be(StatusName.Scheduled);
        _dispatcher.CommittedMessages.Should().ContainSingle().Which.StorageId.Should().Be(storageId);
    }

    [Fact]
    public async Task should_discard_coordinated_row_on_rollback()
    {
        await using (var unitOfWork = await _BeginUnitOfWorkAsync())
        {
            await _PublishCoordinatedAsync(unitOfWork);
            await unitOfWork.RollbackAsync();
        }

        _storage.PublishedMessages.Should().BeEmpty();
        _dispatcher.CommittedMessages.Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_leak_rows_between_sequential_units_of_work()
    {
        await using (var rolledBack = await _BeginUnitOfWorkAsync())
        {
            await _PublishCoordinatedAsync(rolledBack);
            await rolledBack.RollbackAsync();
        }

        Guid committedId;
        await using (var committed = await _BeginUnitOfWorkAsync())
        {
            committedId = await _PublishCoordinatedAsync(committed);
            await committed.CompleteAsync(AbortToken);
        }

        _storage.PublishedMessages.Keys.Should().Equal(committedId);
        _dispatcher.CommittedMessages.Should().ContainSingle().Which.StorageId.Should().Be(committedId);
    }

    [Fact]
    public async Task should_expose_committed_row_before_dispatcher_hand_off()
    {
        // The storage buffer registers its completion callback when the row is captured, before the writer
        // obtains the outbox buffer; callbacks drain in registration order, so the dispatcher must already
        // see the row.
        await using (var unitOfWork = await _BeginUnitOfWorkAsync())
        {
            await _PublishCoordinatedAsync(unitOfWork);
            await _PublishCoordinatedAsync(unitOfWork);
            await unitOfWork.CompleteAsync(AbortToken);
        }

        _dispatcher.CommittedMessages.Should().HaveCount(2);
        _dispatcher.VisibleAtHandOff.Should().Equal(true, true);
    }

    [Fact]
    public async Task should_capture_delayed_coordinated_row_and_signal_scheduler_after_commit()
    {
        Guid storageId;
        await using (var unitOfWork = await _BeginUnitOfWorkAsync())
        {
            storageId = await _PublishCoordinatedAsync(unitOfWork, delay: TimeSpan.FromMinutes(30));

            _storage.PublishedMessages.Should().BeEmpty();
            _dispatcher.CommittedDelayedMessages.Should().BeEmpty();

            await unitOfWork.CompleteAsync(AbortToken);
        }

        var row = _storage.PublishedMessages.Should().ContainKey(storageId).WhoseValue;
        row.StatusName.Should().Be(StatusName.Delayed);
        row.ExpiresAt.Should().NotBeNull();
        _dispatcher.CommittedDelayedMessages.Should().ContainSingle().Which.StorageId.Should().Be(storageId);
        _dispatcher.VisibleAtHandOff.Should().Equal(true);
    }

    private async Task<Guid> _PublishCoordinatedAsync(IUnitOfWork unitOfWork, TimeSpan? delay = null)
    {
        var writer = new OutboxMessageWriter(
            _storage,
            _dispatcher,
            new JsonUtf8Serializer(Options.Create(new MessagingOptions())),
            _timeProvider
        );
        var request = _CreatePublishRequestFactory().Create(new CoordinatedMessage("value"), lane: MessageLane.Bus);
        var decision = DeliveryDecisionResolver.Resolve(
            MessageLane.Bus,
            DeliveryMode.Durable,
            requireCoordination: true,
            delay,
            _Resolver(_storage).Resolve(unitOfWork),
            _timeProvider.GetUtcNow()
        );

        return await writer.WriteAsync(request, decision, AbortToken);
    }

    private static IDeliveryCoordinationResolver _Resolver(InMemoryDataStorage storage) => storage;

    private static async Task<IUnitOfWork> _BeginUnitOfWorkAsync()
    {
        var services = new ServiceCollection();
        services.AddUnitOfWork();
        // A resource-less unit holds nothing the container owns, so the provider's lifetime is irrelevant once
        // the returned unit has been disposed.
        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        return await provider.GetRequiredService<IUnitOfWorkFactory>().BeginAsync();
    }

    private static IUnitOfWork _FakeRelationalUnitOfWork()
    {
        var unitOfWork = Substitute.For<IUnitOfWork>();
        unitOfWork.Resource.Returns(Substitute.For<IRelationalUnitOfWorkResource>());
        return unitOfWork;
    }

    private MessagePublishRequestFactory _CreatePublishRequestFactory()
    {
        var registry = new ConsumerRegistry();
        registry.RegisterMessageName(typeof(CoordinatedMessage), "coordinated.message");

        return new MessagePublishRequestFactory(
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            _timeProvider,
            Options.Create(new MessagingOptions()),
            registry,
            new NullCurrentTenant()
        );
    }

    private sealed record CoordinatedMessage(string Value);

    private sealed class RecordingCommittedDispatcher(InMemoryDataStorage storage)
        : IDispatcher,
            ICommittedMessageDispatcher,
            ICommittedDelayedMessageDispatcher
    {
        public List<MediumMessage> CommittedMessages { get; } = [];

        public List<MediumMessage> CommittedDelayedMessages { get; } = [];

        /// <summary>Whether the row was already in the published set when the dispatcher received it.</summary>
        public List<bool> VisibleAtHandOff { get; } = [];

        public bool IsSchedulerFull => false;

        public long StartCommittedCapacityWait() => 0;

        public ValueTask EnqueueCommittedMessageAsync(MediumMessage message, long waitStartedAt)
        {
            VisibleAtHandOff.Add(storage.PublishedMessages.ContainsKey(message.StorageId));
            CommittedMessages.Add(message);
            return ValueTask.CompletedTask;
        }

        public bool EnqueueCommittedDelayedMessage(MediumMessage message)
        {
            VisibleAtHandOff.Add(storage.PublishedMessages.ContainsKey(message.StorageId));
            CommittedDelayedMessages.Add(message);
            return true;
        }

        public bool HandOffCommittedDelayedMessage(MediumMessage message) => EnqueueCommittedDelayedMessage(message);

        public ValueTask EnqueueToPublish(MediumMessage message, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Coordinated capture must not dispatch through the transport path.");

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
        ) => throw new InvalidOperationException("Coordinated capture must not schedule through the transport path.");

        public ValueTask StartAsync(CancellationToken stoppingToken) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
