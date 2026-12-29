// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Dashboard;
using Headless.Messaging;
using Headless.Messaging.Dashboard;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Tests.Module;

/// <summary>
/// The module's reads over a store set of the in-memory main store and one additional outbox, named <c>billing</c>:
/// counts, Needs you, lookup, and change reads answer for the stores that answer and name the ones that do not.
/// </summary>
public sealed class MessagingModuleSourcesTests : TestBase
{
    private const string _Outbox = "billing";
    private const string _TraceId = "order-7f3a";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero));
    private readonly MessagingMetricsEventListener _metrics = new();
    private readonly ServiceProvider _emptyServices = new ServiceCollection().BuildServiceProvider();
    private readonly List<ServiceProvider> _providers = [];

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var provider in _providers)
        {
            await provider.DisposeAsync();
        }

        _metrics.Dispose();
        await _emptyServices.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_report_an_unavailable_outbox_and_keep_the_main_store_counts_current(bool slowTimeout)
    {
        var primary = _MainStore();
        await MessagingRows.PublishedAsync(primary, "p-1", StatusName.Succeeded, AbortToken);
        await MessagingRows.ReceivedFailureAsync(primary, "r-1", cancellationToken: AbortToken);
        var outbox = slowTimeout
            ? _StorageStub(m =>
                m.CountMessagesAsync(default!, default, AbortToken)
                    .ReturnsForAnyArgs(call => new ValueTask<MessageCount>(
                        HangingReads.NeverAnswerAsync<MessageCount>(call.Arg<CancellationToken>())
                    ))
            )
            : _FailingOutbox();
        var module = _Module(primary, outbox, slowTimeout ? TimeSpan.FromMilliseconds(200) : null);

        var counts = await module
            .GetCountsAsync(new DashboardCountsRequest { User = new() }, AbortToken)
            .WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        counts[MessagingCounts.PublishedAll].Count.Should().Be(1);
        counts[MessagingCounts.PublishedAll].UnavailableSources.Should().Equal(_Outbox);
        counts[MessagingCounts.PublishedSucceeded].Count.Should().Be(1);
        counts[MessagingCounts.ReceivedFailed].Count.Should().Be(1);
        counts[MessagingCounts.ReceivedFailed]
            .UnavailableSources.Should()
            .BeEmpty("received rows live in the main store");
    }

    [Fact]
    public async Task should_list_one_needs_you_item_per_fingerprint_and_consumer_and_name_a_failing_outbox()
    {
        var primary = _MainStore();
        await MessagingRows.ReceivedFailureAsync(primary, "r-1", "v1:declined", cancellationToken: AbortToken);
        await MessagingRows.ReceivedFailureAsync(primary, "r-2", "v1:declined", cancellationToken: AbortToken);
        await MessagingRows.ReceivedFailureAsync(primary, "r-3", "v1:timeout", cancellationToken: AbortToken);
        var module = _Module(primary, _FailingOutbox());

        var answer = await ((IDashboardAttentionSource)module).GetAttentionAnswerAsync(
            new DashboardAttentionRequest { User = new() },
            AbortToken
        );

        answer.UnavailableSources.Should().Equal(_Outbox);
        answer.Items.Should().HaveCount(2);
        var declined = answer
            .Items.Should()
            .ContainSingle(item => item.GroupKey.Contains("v1:declined", StringComparison.Ordinal))
            .Subject;
        declined.Count.Should().Be(2);
        declined.Severity.Should().Be(DashboardAttentionSeverity.Critical);
        declined.Target!.Id.Should().Be($"node-a~{MessagingRows.Consumer}");
        declined.GroupFilter!.Value.GetProperty("fingerprint").GetString().Should().Be("v1:declined");
        declined.GroupFilter!.Value.GetProperty("store").GetString().Should().Be("primary");
    }

    [Fact]
    public async Task should_resolve_an_outbox_row_with_its_store_name_in_the_id()
    {
        var primary = _MainStore();
        var storageId = Guid.NewGuid();
        var row = MessagingRows.Medium("invoice-1");
        row.StorageId = storageId;
        row.StatusName = StatusName.Succeeded;
        var outbox = _StorageStub(m =>
        {
            m.GetPublishedMessageAsync(storageId, Arg.Any<CancellationToken>()).Returns(row);
            m.ListMessagesAsync(default!, default, default, AbortToken)
                .ReturnsForAnyArgs(new MessageListPage { Items = [] });
        });
        var module = _Module(primary, outbox);

        var bare = await module.ResolveAsync(
            new DashboardResolveRequest { Query = storageId.ToString(), User = new() },
            AbortToken
        );
        var full = await module.ResolveAsync(
            new DashboardResolveRequest { Query = $"node-a~billing~{storageId:D}", User = new() },
            AbortToken
        );

        var found = bare.Should().ContainSingle().Subject;
        found.Target.Kind.Should().Be("published");
        found.Target.Id.Should().Be($"node-a~billing~{storageId:D}");
        found.Title.Should().Contain(_Outbox);
        full.Should().ContainSingle().Which.Target.Id.Should().Be(found.Target.Id);
    }

    [Fact]
    public async Task should_stream_main_store_changes_while_an_outbox_fails_and_keep_the_outbox_position()
    {
        var primary = _MainStore();
        var module = _Module(primary, _FailingOutbox());
        var cursor = await module.GetStartCursorAsync(AbortToken);
        _time.Advance(TimeSpan.FromSeconds(1));
        var failed = await MessagingRows.ReceivedFailureAsync(primary, "r-1", cancellationToken: AbortToken);

        var batch = await module.ReadChangesAsync(cursor, AbortToken);

        batch.UnavailableSources.Should().Equal(_Outbox);
        var change = batch
            .Changes.Should()
            .ContainSingle(c =>
                string.Equals(c.Target.Id, $"node-a~primary~{failed.StorageId:D}", StringComparison.Ordinal)
            )
            .Subject;
        change.Target.Kind.Should().Be("received");
        change.Target.Node.Should().BeNull("every node reads the shared store, so the change goes to the plain topic");
        change.Projection!.Value.GetProperty("status").GetString().Should().Be("Failed");
        change.AffectsAttention.Should().BeTrue();
        batch.Cursor.Should().Contain("|billing=-", "a store that never answered starts once it does");
    }

    [Fact]
    public async Task should_stream_outbox_changes_under_the_outbox_name_with_one_projection_read()
    {
        var primary = _MainStore();
        var storageId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        var markedAt = _time.GetUtcNow();
        var outbox = Substitute.For<IDataStorage>();
        var monitoring = Substitute.For<IMonitoringApi, IStorageIdMonitoringApi>();
        var exact = (IStorageIdMonitoringApi)monitoring;
        outbox.GetMonitoringApi().Returns(monitoring);
        outbox.GetMessageChangeStartCursorAsync(AbortToken).ReturnsForAnyArgs(MessageChangeCursor.StartAt(null));
        outbox
            .GetMessageChangesAsync(default!, default, default, AbortToken)
            .ReturnsForAnyArgs(call => new MessageChangePage
            {
                Changes =
                [
                    _PublishedChange(storageId, markedAt, StatusName.Failed),
                    _PublishedChange(otherId, markedAt.AddTicks(1), StatusName.Succeeded),
                ],
                Cursor = call.Arg<MessageChangeCursor>(),
            });
        exact
            .GetMessageViewsAsync(MessageType.Publish, Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>())
            .Returns([
                new StoredMessageView(
                    _View(storageId, "invoice-2", StatusName.Failed),
                    "InvalidOperationException: broker refused"
                ),
                new StoredMessageView(_View(otherId, "invoice-3", StatusName.Succeeded), null),
            ]);
        var module = _Module(primary, outbox, storeTimeout: Timeout.InfiniteTimeSpan);
        var cursor = await module.GetStartCursorAsync(AbortToken);

        var batch = await module.ReadChangesAsync(cursor, AbortToken);

        batch.UnavailableSources.Should().BeEmpty();
        batch
            .Changes.Select(static item => item.Target.Id)
            .Should()
            .Equal($"node-a~billing~{storageId:D}", $"node-a~billing~{otherId:D}");
        var change = batch.Changes[0];
        change.Target.Kind.Should().Be("published");
        change.Version.Should().Be(markedAt.UtcTicks.ToString("D19", CultureInfo.InvariantCulture));
        var projection = change.Projection!.Value;
        projection.GetProperty("store").GetString().Should().Be(_Outbox);
        projection.GetProperty("reason").GetString().Should().Be("InvalidOperationException: broker refused");
        await exact
            .Received(1)
            .GetMessageViewsAsync(
                MessageType.Publish,
                Arg.Is<IReadOnlyList<Guid>>(ids => ids.Count == 2 && ids[0] == storageId && ids[1] == otherId),
                Arg.Any<CancellationToken>()
            );
        await monitoring.DidNotReceiveWithAnyArgs().GetPublishedMessagesAsync(default!, AbortToken);
        await monitoring.DidNotReceiveWithAnyArgs().ListMessagesAsync(default!, default, default, AbortToken);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task should_follow_every_custom_provider_page_until_it_finds_the_exact_storage_id(
        bool exists,
        bool hasMessageId
    )
    {
        var newer = _View(Guid.NewGuid(), "invoice-2", StatusName.Succeeded);
        var older = _View(Guid.NewGuid(), newer.MessageId, StatusName.Failed, isHeld: true);
        var continuation = MessageListPosition.Of(newer);
        var messageId = hasMessageId ? older.MessageId : null;
        var query = new MessageListQuery { MessageType = MessageType.Subscribe, MessageId = messageId };
        var storage = _StorageStub(m =>
        {
            m.ListMessagesAsync(query, after: null, Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(new MessageListPage { Items = [newer], Next = continuation });
            m.ListMessagesAsync(query, continuation, Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(new MessageListPage { Items = exists ? [older] : [] });
        });
        var store = new MessagingStore("primary", storage, HoldsReceived: true);

        var found = await MessagingViews.ReadViewAsync(
            store,
            MessageType.Subscribe,
            older.StorageId,
            messageId,
            AbortToken
        );

        found.Should().BeSameAs(exists ? older : null);
    }

    [Fact]
    public async Task should_publish_a_row_a_pipeline_wrote_on_this_node_with_its_change_marker_as_version()
    {
        var primary = _MainStore();
        var failed = await MessagingRows.ReceivedFailureAsync(primary, "r-7", cancellationToken: AbortToken);
        var events = new NotifyingEventPublisher();
        await using var publisher = _CreatePublisher(primary, events);

        publisher.OnStateWritten(MessageType.Subscribe, failed);

        var change = await events.WaitForAsync(failed.StorageId).Bounded();
        change.Target.Kind.Should().Be("received");
        change.Projection!.Value.GetProperty("status").GetString().Should().Be("Failed");
        var stored = (
            await primary
                .GetMonitoringApi()
                .ListMessagesAsync(
                    new MessageListQuery { MessageType = MessageType.Subscribe, MessageId = "r-7" },
                    after: null,
                    pageSize: 10,
                    AbortToken
                )
        )
            .Items.Should()
            .ContainSingle()
            .Subject;
        change.Version.Should().Be(stored.ChangedAt!.Value.UtcTicks.ToString("D19", CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task should_publish_a_failed_row_live_with_its_reason()
    {
        var primary = _MainStore();
        var stored = await primary.StoreReceivedMessageAsync(
            MessagingRows.Name,
            MessagingRows.Consumer,
            MessagingRows.Medium("r-reason"),
            AbortToken
        );
        stored.FailureFingerprint = "v1:card-declined";
        stored.ExceptionInfo = "InvalidOperationException: Card declined\n   at Orders.Charge()";
        (await primary.ChangeReceiveStateAsync(stored, StatusName.Failed, cancellationToken: AbortToken))
            .Should()
            .BeTrue();
        var events = new NotifyingEventPublisher();
        await using var publisher = _CreatePublisher(primary, events);

        publisher.OnStateWritten(MessageType.Subscribe, stored);

        var change = await events.WaitForAsync(stored.StorageId).Bounded();
        var projection = change.Projection!.Value;
        projection.GetProperty("status").GetString().Should().Be("Failed");
        projection.TryGetProperty("reason", out var reason).Should().BeTrue();
        reason.GetString().Should().Be("InvalidOperationException: Card declined");
    }

    [Fact]
    public async Task should_read_back_only_the_rows_written_while_a_stream_is_open()
    {
        // given: the shell's own publisher, on a node with no stream open
        var read = new List<string?>();
        var watchedRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var storage = _StorageStub(m =>
            m.ListMessagesAsync(default!, default, default, AbortToken)
                .ReturnsForAnyArgs(call =>
                {
                    var messageId = call.Arg<MessageListQuery>().MessageId;
                    read.Add(messageId);

                    if (string.Equals(messageId, "watched", StringComparison.Ordinal))
                    {
                        watchedRead.TrySetResult();
                    }

                    return new MessageListPage { Items = [] };
                })
        );
        using var events = new DashboardEventPublisher(new EventRingBuffer(), _time);
        await using var publisher = _CreatePublisher(storage, events);
        publisher.OnStateWritten(MessageType.Subscribe, MessagingRows.Medium("unwatched"));

        // when
        events.HasOpenStreams = true;
        publisher.OnStateWritten(MessageType.Subscribe, MessagingRows.Medium("watched"));
        await watchedRead.Task.Bounded();

        // then: the rows are read back in the order they were queued, so an earlier one would have been read by now
        read.Should().Equal("watched");
    }

    [Fact]
    public async Task should_dispose_the_host_without_throwing_after_a_pipeline_reported_a_state_write()
    {
        var events = new NotifyingEventPublisher();
        var app = await MessagingModuleTestHost.StartAsync(_time, AbortToken, configure: services =>
            services.AddSingleton<IDashboardEventPublisher>(events)
        );
        var storage = app.Services.GetRequiredService<IDataStorage>();
        var failed = await MessagingRows.ReceivedFailureAsync(storage, "r-8", cancellationToken: AbortToken);
        var observer = app.Services.GetServices<IMessageStateObserver>().Should().ContainSingle().Subject;
        observer.OnStateWritten(MessageType.Subscribe, failed);
        await events.WaitForAsync(failed.StorageId).Bounded();

        var dispose = async () => await app.DisposeAsync();

        await dispose.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_dispose_the_change_publisher_twice_without_throwing_after_its_reader_started()
    {
        var primary = _MainStore();
        var failed = await MessagingRows.ReceivedFailureAsync(primary, "r-9", cancellationToken: AbortToken);
        var events = new NotifyingEventPublisher();
        await using var publisher = _CreatePublisher(primary, events);
        publisher.OnStateWritten(MessageType.Subscribe, failed);
        await events.WaitForAsync(failed.StorageId).Bounded();
        await publisher.DisposeAsync();

        var again = async () => await publisher.DisposeAsync();

        await again.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_map_a_published_message_and_its_two_generations_to_three_items_with_their_causation_keys()
    {
        // given: a message a job run published, delivered to two consumers
        var primary = _MainStore();
        var runId = Guid.NewGuid().ToString("D");
        var published = await primary.StoreMessageAsync(
            MessagingRows.Name,
            _Correlated("m-1", runId),
            cancellationToken: AbortToken
        );
        await primary.ChangePublishStateAsync(published, StatusName.Succeeded, cancellationToken: AbortToken);
        var first = await primary.StoreReceivedMessageAsync(
            MessagingRows.Name,
            "billing.charge",
            _Correlated("m-1", runId),
            AbortToken
        );
        var second = await primary.StoreReceivedMessageAsync(
            MessagingRows.Name,
            "billing.audit",
            _Correlated("m-1", runId),
            AbortToken
        );

        var answer = await _Module(primary).GetTraceAsync(_TraceRequest(), AbortToken);

        answer.Items.Should().HaveCount(3);
        answer.Limited.Should().BeFalse();
        answer.UnavailableSources.Should().BeEmpty();
        var message = answer
            .Items.Should()
            .ContainSingle(item => string.Equals(item.Target.Kind, "published", StringComparison.Ordinal))
            .Subject;
        message.Target.Id.Should().Be($"node-a~primary~{published.StorageId:D}");
        message.Key.Should().Be(_Key(DashboardTraceKeyKind.Message, "m-1"));
        message.Causation.Should().Be(_Key(DashboardTraceKeyKind.Run, runId));
        message.DeliversMessageId.Should().BeNull();
        message.Status.Should().Be("Succeeded");
        message.StatusRole.Should().Be("ok");
        message.CorrelationId.Should().Be(_TraceId);
        message.Node.Should().Be("node-a");
        var generations = answer
            .Items.Where(item => string.Equals(item.Target.Kind, "received", StringComparison.Ordinal))
            .ToList();
        generations
            .Select(item => item.Key)
            .Should()
            .BeEquivalentTo([
                _Key(DashboardTraceKeyKind.Delivery, first.StorageId.ToString("D")),
                _Key(DashboardTraceKeyKind.Delivery, second.StorageId.ToString("D")),
            ]);
        generations
            .Should()
            .OnlyContain(item => string.Equals(item.DeliversMessageId, "m-1", StringComparison.Ordinal));
        generations.Should().OnlyContain(item => item.Causation == _Key(DashboardTraceKeyKind.Run, runId));
        answer.ListLink!.Path.Should().Be("published");
        answer.ListLink.State!.Value.GetProperty("correlationId").GetString().Should().Be(_TraceId);
    }

    [Fact]
    public async Task should_key_a_message_published_inside_a_consumer_to_the_message_it_consumed()
    {
        var primary = _MainStore();
        await primary.StoreReceivedMessageAsync(
            MessagingRows.Name,
            MessagingRows.Consumer,
            _Correlated("m-1"),
            AbortToken
        );
        await primary.StoreMessageAsync(MessagingRows.Name, _Correlated("m-2", "m-1"), cancellationToken: AbortToken);

        var answer = await _Module(primary).GetTraceAsync(_TraceRequest(), AbortToken);

        answer
            .Items.Single(item => string.Equals(item.Target.Kind, "published", StringComparison.Ordinal))
            .Causation.Should()
            .Be(_Key(DashboardTraceKeyKind.Message, "m-1"));
    }

    [Fact]
    public async Task should_show_a_pending_scheduled_delivery_with_its_due_time()
    {
        var primary = _MainStore();
        var dueAt = _time.GetUtcNow().AddHours(3);
        var scheduled = await primary.StoreScheduledMessageAsync(
            MessagingRows.Name,
            _Correlated("m-later"),
            dueAt,
            cancellationToken: AbortToken
        );

        var answer = await _Module(primary).GetTraceAsync(_TraceRequest(), AbortToken);

        var item = answer.Items.Should().ContainSingle().Subject;
        item.Target.Id.Should().Be($"node-a~primary~{scheduled.StorageId:D}");
        item.Status.Should().Be("Delayed");
        item.StatusRole.Should().Be("sched");
        item.TimestampKind.Should().Be(DashboardTraceTimestampKind.Due);
        item.At.Should().Be(dueAt);
    }

    [Fact]
    public async Task should_list_the_oldest_500_items_and_set_limited_when_two_stores_each_return_400_rows()
    {
        // given: the main store holds the even minutes and the outbox the odd ones
        var start = _time.GetUtcNow();
        var primary = _TraceStore(Enumerable.Range(0, 400).Select(i => _Row(start.AddMinutes(i * 2))));
        var outbox = _TraceStore(Enumerable.Range(0, 400).Select(i => _Row(start.AddMinutes((i * 2) + 1))));

        var answer = await _Module(primary, outbox).GetTraceAsync(_TraceRequest(), AbortToken);

        answer.Items.Should().HaveCount(500);
        answer.Limited.Should().BeTrue();
        answer
            .Items.Should()
            .Equal(Enumerable.Range(0, 500).Select(i => start.AddMinutes(i)), (item, at) => item.At == at);
    }

    [Fact]
    public async Task should_name_a_custom_store_without_the_lookup_unavailable_as_not_supported()
    {
        var primary = _MainStore();
        await primary.StoreMessageAsync(MessagingRows.Name, _Correlated("m-1"), cancellationToken: AbortToken);
        var outbox = _StorageStub(m =>
            m.GetCorrelatedMessagesAsync(default!, AbortToken)
                .ReturnsForAnyArgs(_ =>
                    ValueTask.FromException<MessageTraceResult>(
                        new NotSupportedException(
                            "The monitoring API does not support reading the messages of a correlation id."
                        )
                    )
                )
        );

        var answer = await _Module(primary, outbox).GetTraceAsync(_TraceRequest(), AbortToken);

        answer.UnavailableSources.Should().Equal($"{_Outbox} (correlation lookup not supported)");
        answer.Items.Should().ContainSingle().Which.Key.Value.Should().Be("m-1");
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private IDataStorage _MainStore()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_time);
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
        });
        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        return provider.GetRequiredService<IDataStorage>();
    }

    private MessagingModule _Module(IDataStorage primary, IDataStorage? outbox = null, TimeSpan? storeTimeout = null) =>
        new(
            _Stores(primary, outbox, storeTimeout),
            _metrics,
            new MessagingDashboardOptions { NodeName = "node-a" },
            _emptyServices
        );

    private static IDataStorage _StorageStub(Action<IMonitoringApi> configure)
    {
        var storage = Substitute.For<IDataStorage>();
        var monitoring = Substitute.For<IMonitoringApi>();
        configure(monitoring);
        storage.GetMonitoringApi().Returns(monitoring);
        return storage;
    }

    private static IDataStorage _FailingOutbox()
    {
        var failure = new InvalidOperationException("billing is down");
        var outbox = Substitute.For<IDataStorage>();
        outbox.GetMonitoringApi().Throws(failure);
        outbox
            .GetMessageChangeStartCursorAsync(AbortToken)
            .ReturnsForAnyArgs(_ => ValueTask.FromException<MessageChangeCursor>(failure));
        outbox
            .GetMessageChangesAsync(default!, default, default, AbortToken)
            .ReturnsForAnyArgs(_ => ValueTask.FromException<MessageChangePage>(failure));
        return outbox;
    }

    private static IDataStorage _TraceStore(IEnumerable<MessageTraceRow> published)
    {
        var rows = published.ToList();
        return _StorageStub(m =>
            m.GetCorrelatedMessagesAsync(default!, AbortToken)
                .ReturnsForAnyArgs(call =>
                    ValueTask.FromResult(
                        new MessageTraceResult
                        {
                            Published = [.. rows.Take(call.Arg<MessageTraceQuery>().Limit + 1)],
                            Received = [],
                        }
                    )
                )
        );
    }

    private static MessagingStores _Stores(
        IDataStorage primary,
        IDataStorage? outbox = null,
        TimeSpan? storeTimeout = null
    ) =>
        new(
            "node-a",
            outbox is null
                ? [new("primary", primary, HoldsReceived: true)]
                : [new("primary", primary, HoldsReceived: true), new(_Outbox, outbox, HoldsReceived: false)],
            storeTimeout ?? TimeSpan.FromSeconds(5)
        );

    private static MessagingChangePublisher _CreatePublisher(IDataStorage primary, IDashboardEventPublisher events) =>
        new(_Stores(primary), events, NullLogger<MessagingChangePublisher>.Instance);

    private static DashboardTraceRequest _TraceRequest() => new() { CorrelationId = _TraceId, User = new() };

    private static DashboardTraceKey _Key(DashboardTraceKeyKind kind, string value) =>
        new() { Kind = kind, Value = value };

    private static MessageView _View(Guid storageId, string messageId, StatusName status, bool isHeld = false) =>
        new()
        {
            StorageId = storageId,
            MessageId = messageId,
            Name = "invoice.sent",
            StatusName = status,
            IsHeld = isHeld,
        };

    private static MessageChange _PublishedChange(Guid id, DateTimeOffset changedAt, StatusName status) =>
        new()
        {
            Kind = MessageChangeKind.Published,
            Id = id,
            ChangedAt = changedAt,
            Status = status,
        };

    private static MediumMessage _Correlated(string messageId, string? causationId = null)
    {
        var message = MessagingRows.Medium(messageId);
        message.Origin.Headers[Headers.CorrelationId] = _TraceId;
        if (causationId is not null)
        {
            message.Origin.Headers[Headers.CausationId] = causationId;
        }

        return message;
    }

    private static MessageTraceRow _Row(DateTimeOffset added) =>
        new()
        {
            StorageId = Guid.NewGuid(),
            MessageId = Guid.NewGuid().ToString("D"),
            Name = MessagingRows.Name,
            Added = added,
            Status = StatusName.Succeeded,
        };

    // Completes a wait when the matching change is published, instead of polling the list of what was published.
    private sealed class NotifyingEventPublisher : IDashboardEventPublisher
    {
        private readonly Lock _lock = new();
        private readonly List<DashboardChange> _changes = [];
        private readonly List<(string Suffix, TaskCompletionSource<DashboardChange> Signal)> _waiters = [];

        public void Publish(DashboardChange change)
        {
            lock (_lock)
            {
                _changes.Add(change);
                foreach (var (suffix, signal) in _waiters)
                {
                    if (change.Target.Id.EndsWith(suffix, StringComparison.Ordinal))
                    {
                        signal.TrySetResult(change);
                    }
                }
            }
        }

        public Task<DashboardChange> WaitForAsync(Guid storageId)
        {
            var suffix = storageId.ToString("D");
            lock (_lock)
            {
                if (_changes.FirstOrDefault(c => c.Target.Id.EndsWith(suffix, StringComparison.Ordinal)) is { } hit)
                {
                    return Task.FromResult(hit);
                }

                var signal = new TaskCompletionSource<DashboardChange>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                _waiters.Add((suffix, signal));
                return signal.Task;
            }
        }
    }
}
