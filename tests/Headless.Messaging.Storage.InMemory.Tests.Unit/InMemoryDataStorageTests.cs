// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Security.Claims;
using Headless;
using Headless.Fencing;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Storage.InMemory;
using Headless.Primitives;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Tests.Capabilities;

namespace Tests;

/// <summary>
/// Unit tests for the in-memory <see cref="IDataStorage"/> implementation. Inherits from
/// <see cref="DataStorageTestsBase"/> so the cross-provider parity matrix (single-branch
/// retry pickup, lease/Retries CAS, terminal-row guards, concurrent state updates) runs
/// against InMemory the same way it does for PostgreSQL and SQL Server.
/// </summary>
public sealed partial class InMemoryDataStorageTests : DataStorageTestsBase
{
    private InMemoryStorageTableNames? _tableNames;
    private InMemoryDataStorage? _storage;
    private IMessageSerializer? _serializer;
    private static readonly DateTimeOffset _StartedAt = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private FakeTimeProvider? _fakeTimeProvider;
    private IOptions<MessagingOptions>? _messagingOptions;

    public InMemoryDataStorageTests() => _EnsureInitialized();

    /// <inheritdoc />
    protected override TimeProvider TimeProvider => _fakeTimeProvider!;

    /// <inheritdoc />
    protected override bool SupportsControllableClock => true;

    /// <inheritdoc />
    protected override bool TrySetDispatchTimeout(TimeSpan dispatchTimeout)
    {
        _messagingOptions!.Value.RetryPolicy.DispatchTimeout = dispatchTimeout;
        return true;
    }

    /// <inheritdoc />
    protected override DataStorageCapabilities Capabilities =>
        new()
        {
            SupportsExpiration = true,
            SupportsConcurrentOperations = true,
            SupportsDelayedScheduling = true,
            SupportsMonitoringApi = true,
        };

    /// <inheritdoc />
    protected override IDataStorage GetStorage() => _storage!;

    /// <inheritdoc />
    protected override IDataStorage CreateStorageWithRetryBatchSize(int retryBatchSize) =>
        _CreateStorage(retryBatchSize);

    /// <inheritdoc />
    protected override IStorageTableNames GetTableNames() => _tableNames!;

    /// <inheritdoc />
    protected override IMessageSerializer GetSerializer() => _serializer!;

    /// <inheritdoc />
    protected override Task<int> CountReceivedMessagesByIdentityAsync(
        string messageId,
        string consumerIdentity,
        CancellationToken cancellationToken
    ) =>
        Task.FromResult(
            _storage!.ReceivedMessages.Values.Count(m =>
                string.Equals(m.Origin.Id, messageId, StringComparison.Ordinal)
                && string.Equals(m.ConsumerIdentity, consumerIdentity, StringComparison.Ordinal)
            )
        );

    /// <inheritdoc />
    protected override Task<Guid?> SeedUnsupportedLaneRetryRowAsync(
        IDataStorage storage,
        bool published,
        short rawLane,
        DateTimeOffset nextRetryAt,
        CancellationToken cancellationToken,
        string? correlationId = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var inMemoryStorage = storage.Should().BeOfType<InMemoryDataStorage>().Subject;
        var id = Guid.NewGuid();
        var origin = CreateMessage($"unsupported-lane-{id:N}");
        if (correlationId is not null)
        {
            origin.Headers[Headers.CorrelationId] = correlationId;
        }

        var raw = new MemoryMessage
        {
            StorageId = id,
            Origin = origin,
            Content = GetSerializer().Serialize(origin),
            Lane = (MessageLane)rawLane,
            Added = TimeProvider.GetUtcNow(),
            NextRetryAt = nextRetryAt,
            Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, nextRetryAt, "stale-unsupported-lane-owner", 0),
            Name = "unsupported-lane",
            ConsumerIdentity = published ? null! : "unsupported-lane-consumer",
            StatusName = StatusName.Failed,
        };

        var added = published
            ? inMemoryStorage.PublishedMessages.TryAdd(id, raw)
            : inMemoryStorage.ReceivedMessages.TryAdd(id, raw);
        added.Should().BeTrue();
        return Task.FromResult<Guid?>(id);
    }

    /// <inheritdoc />
    protected override Task<PersistedPoisonRetryState?> GetPersistedPoisonRetryStateAsync(
        IDataStorage storage,
        bool published,
        Guid storageId,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var inMemoryStorage = storage.Should().BeOfType<InMemoryDataStorage>().Subject;
        var found = published
            ? inMemoryStorage.PublishedMessages.TryGetValue(storageId, out var message)
            : inMemoryStorage.ReceivedMessages.TryGetValue(storageId, out message);
        if (!found)
        {
            return Task.FromResult<PersistedPoisonRetryState?>(null);
        }

        return Task.FromResult<PersistedPoisonRetryState?>(
            new PersistedPoisonRetryState(
                (short)message!.Lane,
                message.StatusName.ToString("G"),
                message.ExpiresAt,
                message.NextRetryAt,
                message.Lease.Generation,
                (short)message.Lease.State,
                message.Lease.ExpiresAt,
                message.Lease.Holder,
                message.ExceptionInfo
            )
        );
    }

    [Fact]
    public async Task should_project_delivery_metadata_for_published_and_received_messages()
    {
        var explicitlyDirect = CreateMessage();
        explicitlyDirect.Headers[Headers.RequestedDeliveryMode] = nameof(DeliveryMode.Direct);
        explicitlyDirect.Headers[Headers.ResolvedDeliveryMode] = nameof(DeliveryMode.Direct);

        var published = await _storage!.StoreMessageAsync(
            "delivery-metadata-published",
            explicitlyDirect,
            cancellationToken: AbortToken
        );
        var received = await _storage.StoreReceivedMessageAsync(
            "delivery-metadata-received",
            "delivery-metadata-group",
            CreateMessage(),
            AbortToken
        );

        var publishedPage = await _GetMessagesPageAsync(MessageType.Publish);
        var receivedPage = await _GetMessagesPageAsync(MessageType.Subscribe);

        var publishedView = publishedPage.Items.Single(x => x.StorageId == published.StorageId);
        publishedView.RequestedDeliveryMode.Should().Be(DeliveryMode.Direct);
        publishedView.ResolvedDeliveryMode.Should().Be(DeliveryMode.Direct);

        var receivedView = receivedPage.Items.Single(x => x.StorageId == received.StorageId);
        receivedView.RequestedDeliveryMode.Should().BeNull();
        receivedView.ResolvedDeliveryMode.Should().Be(DeliveryMode.Durable);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData(null, null)]
    public async Task should_project_enlisted_header_as_three_state_is_enlisted(string? headerValue, bool? expected)
    {
        var message = CreateMessage();
        message.Headers[Headers.ResolvedDeliveryMode] = nameof(DeliveryMode.Durable);
        if (headerValue is not null)
        {
            message.Headers[Headers.DeliveryEnlisted] = headerValue;
        }

        var stored = await _storage!.StoreMessageAsync("delivery-enlisted", message, cancellationToken: AbortToken);
        var page = await _GetMessagesPageAsync(MessageType.Publish);

        page.Items.Single(x => x.StorageId == stored.StorageId).IsEnlisted.Should().Be(expected);
    }

    [Fact]
    public async Task should_page_messages_from_a_zero_based_index()
    {
        var first = await _storage!.StoreMessageAsync("paging", CreateMessage(), cancellationToken: AbortToken);
        var second = await _storage.StoreMessageAsync("paging", CreateMessage(), cancellationToken: AbortToken);

        var firstPage = await _GetMessagesPageAsync(MessageType.Publish, page: 0, size: 1);
        var secondPage = await _GetMessagesPageAsync(MessageType.Publish, page: 1, size: 1);
        var negativePage = await _GetMessagesPageAsync(MessageType.Publish, page: -1, size: 1);

        // Page zero is the first page: both rows are reachable through indexes 0 and 1.
        firstPage.Index.Should().Be(0);
        firstPage.TotalItems.Should().Be(2);
        secondPage.Index.Should().Be(1);
        firstPage
            .Items.Concat(secondPage.Items)
            .Select(x => x.StorageId)
            .Should()
            .BeEquivalentTo([first.StorageId, second.StorageId]);

        // A negative index reads the first page instead of throwing.
        negativePage.Index.Should().Be(0);
        negativePage
            .Items.Should()
            .ContainSingle()
            .Which.StorageId.Should()
            .Be(firstPage.Items.Should().ContainSingle().Subject.StorageId);
    }

    [Fact]
    public async Task should_return_bounded_deterministic_unknown_lane_pages_without_content()
    {
        var added = TimeProvider.GetUtcNow();
        var last = _AddUnknownRow(
            _storage!.PublishedMessages,
            92,
            added.AddSeconds(1),
            Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff")
        );
        var first = _AddUnknownRow(
            _storage.PublishedMessages,
            90,
            added,
            Guid.Parse("00000000-0000-0000-0000-000000000001")
        );
        var second = _AddUnknownRow(
            _storage.PublishedMessages,
            91,
            added,
            Guid.Parse("00000000-0000-0000-0000-000000000002")
        );

        var firstPage = await _GetUnknownLanePageAsync(MessageType.Publish, page: 0, size: 2);
        var secondPage = await _GetUnknownLanePageAsync(MessageType.Publish, page: 2, size: 2);

        firstPage.Index.Should().Be(0);
        firstPage.Size.Should().Be(2);
        firstPage.TotalItems.Should().Be(3);
        firstPage.Items.Select(message => message.StorageId).Should().Equal(first.StorageId, second.StorageId);
        secondPage.Items.Should().ContainSingle().Which.StorageId.Should().Be(last.StorageId);
    }

    [Fact]
    public async Task should_hide_malformed_unknown_lane_from_ordinary_monitoring_reads()
    {
        var unknown = _AddUnknownRow(_storage!.PublishedMessages, 99, TimeProvider.GetUtcNow(), Guid.NewGuid());
        unknown.Content = "not-a-message-envelope";
        var monitoring = _storage.GetMonitoringApi();

        (await monitoring.GetPublishedMessageAsync(unknown.StorageId, AbortToken)).Should().BeNull();
        (await monitoring.GetPublishedMessagesAsync([unknown.StorageId], AbortToken)).Should().BeEmpty();
        (await _GetMessagesPageAsync(MessageType.Publish)).Items.Should().BeEmpty();
        (await monitoring.GetPublishedFailedCountAsync(AbortToken)).Should().Be(0);
        (await monitoring.GetStatisticsAsync(AbortToken)).PublishedFailed.Should().Be(0);

        var diagnostics = await _GetUnknownLanePageAsync(MessageType.Publish);
        diagnostics.Items.Should().ContainSingle().Which.StorageId.Should().Be(unknown.StorageId);
    }

    [Fact]
    public async Task should_reject_undefined_message_type_when_querying_unknown_lanes()
    {
        var act = async () => await _GetUnknownLanePageAsync((MessageType)99);
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task should_not_delete_or_claim_unknown_lane_rows_during_automatic_maintenance()
    {
        var now = TimeProvider.GetUtcNow();
        var published = _AddUnknownRow(_storage!.PublishedMessages, 97, now.AddHours(-2), Guid.NewGuid());
        published.StatusName = StatusName.Failed;
        published.ExpiresAt = now.AddHours(-1);
        published.NextRetryAt = null;
        published.Lease = new RowLeaseSnapshot(1, RowLeaseState.Released, null, "unknown-published-owner", 0);

        var received = _AddUnknownRow(_storage.ReceivedMessages, 98, now.AddHours(-2), Guid.NewGuid());
        received.StatusName = StatusName.Failed;
        received.ExpiresAt = now.AddHours(-1);
        received.NextRetryAt = null;
        received.Lease = new RowLeaseSnapshot(1, RowLeaseState.Released, null, "unknown-received-owner", 0);

        (await _storage.DeleteExpiresAsync(nameof(_storage.PublishedMessages), now, cancellationToken: AbortToken))
            .Should()
            .Be(0);
        (await _storage.DeleteExpiresAsync(nameof(_storage.ReceivedMessages), now, cancellationToken: AbortToken))
            .Should()
            .Be(0);
        _storage.PublishedMessages.Should().ContainKey(published.StorageId);
        _storage.ReceivedMessages.Should().ContainKey(received.StorageId);

        published.NextRetryAt = now.AddMinutes(-1);
        published.Lease = new RowLeaseSnapshot(
            2,
            RowLeaseState.Active,
            now.AddMinutes(5),
            "unknown-published-owner",
            0
        );
        received.NextRetryAt = now.AddMinutes(-1);
        received.Lease = new RowLeaseSnapshot(2, RowLeaseState.Active, now.AddMinutes(5), "unknown-received-owner", 0);
        (await _storage.ReclaimDeadPublishedOwnersAsync(["unknown-published-owner"], AbortToken)).Should().Be(0);
        (await _storage.ReclaimDeadReceivedOwnersAsync(["unknown-received-owner"], AbortToken)).Should().Be(0);
        published.Lease.State.Should().Be(RowLeaseState.Active);
        received.Lease.State.Should().Be(RowLeaseState.Active);

        published.StatusName = StatusName.Delayed;
        published.ExpiresAt = now.AddMinutes(-1);
        var stateBeforeClaim = (published.StatusName, published.ExpiresAt, published.NextRetryAt, published.Lease);

        await _storage.ChangePublishStateToDelayedAsync([published], AbortToken);
        (await _storage.ClaimDelayedMessagesAsync(AbortToken)).Should().BeEmpty();
        (published.StatusName, published.ExpiresAt, published.NextRetryAt, published.Lease)
            .Should()
            .Be(stateBeforeClaim);

        var scheduled = new List<MediumMessage>();
        await _storage.ScheduleMessagesOfDelayedAsync(
            (_, messages) =>
            {
                scheduled.AddRange(messages);
                return ValueTask.CompletedTask;
            },
            AbortToken
        );
        scheduled.Should().BeEmpty();
    }

    [Fact]
    public async Task should_yield_snapshots_in_due_time_order_from_schedule_messages_of_delayed()
    {
        var now = TimeProvider.GetUtcNow();
        _messagingOptions!.Value.SchedulerBatchSize = 2;

        var late = await _StoreDelayedRowAsync("delayed-late", now.AddSeconds(30));
        var earliest = await _StoreDelayedRowAsync("delayed-earliest", now.AddSeconds(10));
        var middle = await _StoreDelayedRowAsync("delayed-middle", now.AddSeconds(20));

        List<MediumMessage> yielded = [];
        await _storage!.ScheduleMessagesOfDelayedAsync(
            (_, messages) =>
            {
                yielded.AddRange(messages);
                return ValueTask.CompletedTask;
            },
            AbortToken
        );

        yielded.Select(static m => m.StorageId).Should().Equal(earliest.StorageId, middle.StorageId);
        yielded.Should().NotContain(m => m.StorageId == late.StorageId);

        var first = yielded[0];
        var stored = _storage.PublishedMessages[first.StorageId];
        ReferenceEquals(first, stored).Should().BeFalse();

        // Simulate pre-write mutation performed by Dispatcher / IMessageSender before reserving an inline attempt.
        var originalExpiresAt = stored.ExpiresAt;
        first.ExpiresAt = now.AddMinutes(5);
        first.InlineAttempts++;

        stored.ExpiresAt.Should().Be(originalExpiresAt);
        stored.InlineAttempts.Should().Be(0);
        (
            await _storage.LeasePublishAndReserveAttemptAsync(
                first,
                TimeSpan.FromMinutes(1),
                originalInlineAttempts: 0,
                AbortToken
            )
        )
            .Should()
            .BeTrue();

        async Task<MediumMessage> _StoreDelayedRowAsync(string name, DateTimeOffset expiresAt)
        {
            var storedRow = await _storage!.StoreMessageAsync(
                name,
                new MediumMessage
                {
                    StorageId = Guid.Empty,
                    Origin = CreateMessage(),
                    Content = string.Empty,
                    Lane = MessageLane.Bus,
                    ExpiresAt = expiresAt,
                },
                cancellationToken: AbortToken
            );
            storedRow.ExpiresAt = expiresAt;
            (await _storage.ChangePublishStateAsync(storedRow, StatusName.Delayed, cancellationToken: AbortToken))
                .Should()
                .BeTrue();
            return storedRow;
        }
    }

    #region Data Storage Tests (DataStorageTestsBase parity matrix)

    [Fact]
    public async Task should_return_committed_claim_when_cancellation_arrives_during_candidate_lock_wait()
    {
        var now = TimeProvider.GetUtcNow();
        var first = await _StoreDelayedAsync("cancelled-claim-first", now.AddSeconds(10));
        _ = await _StoreDelayedAsync("cancelled-claim-second", now.AddSeconds(20));
        var firstRow = _storage!.PublishedMessages[first.StorageId];
        var lockAcquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var blocker = Task.Run(
            () =>
            {
                lock (firstRow)
                {
                    lockAcquired.TrySetResult();
                    releaseLock.Task.GetAwaiter().GetResult();
                }
            },
            AbortToken
        );

        await lockAcquired.Task.Bounded();
        using var cancellation = new CancellationTokenSource();

        var claim = Task.Run(async () => await _storage.ClaimDelayedMessagesAsync(cancellation.Token), AbortToken);
        // real-wait: the claim must block on the row's monitor first, which raises no signal
        await Task.Delay(TimeSpan.FromMilliseconds(50), AbortToken);
        await cancellation.CancelAsync();
        releaseLock.TrySetResult();

        var claimed = await claim.WaitAsync(AbortToken).Bounded();
        await blocker.WaitAsync(AbortToken).Bounded();

        claimed.Should().ContainSingle().Which.StorageId.Should().Be(first.StorageId);

        async Task<MediumMessage> _StoreDelayedAsync(string name, DateTimeOffset expiresAt)
        {
            var stored = await _storage!.StoreMessageAsync(
                name,
                new MediumMessage
                {
                    StorageId = Guid.Empty,
                    Origin = CreateMessage(),
                    Content = string.Empty,
                    Lane = MessageLane.Bus,
                    ExpiresAt = expiresAt,
                },
                cancellationToken: AbortToken
            );
            stored.ExpiresAt = expiresAt;
            (await _storage.ChangePublishStateAsync(stored, StatusName.Delayed, cancellationToken: AbortToken))
                .Should()
                .BeTrue();
            return stored;
        }
    }

    [Fact]
    public override Task should_not_return_leased_published_message_until_lease_expires() =>
        _AssertLeasedMessageNotReturnedUntilLeaseExpiresAsync(published: true);

    [Fact]
    public override Task should_not_return_leased_received_message_until_lease_expires() =>
        _AssertLeasedMessageNotReturnedUntilLeaseExpiresAsync(published: false);

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task should_stamp_lease_from_injected_clock(bool published, bool combined)
    {
        var now = _fakeTimeProvider!.GetUtcNow();
        var leaseDuration = TimeSpan.FromMinutes(7);
        var message = await _StoreAsync(published, $"clocked-{published}-{combined}");

        if (combined)
        {
            message.InlineAttempts = 1;
            (await _LeaseAndReserveAsync(published, message, leaseDuration, 0)).Should().BeTrue();
        }
        else
        {
            (await _LeaseAsync(published, message, leaseDuration)).Should().BeTrue();
        }

        message.Lease.ExpiresAt.Should().Be(now.Add(leaseDuration));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_reserve_attempt_with_inline_attempt_compare_and_swap(bool published)
    {
        var message = await _StoreAsync(published, "inline-cas");
        (await _LeaseAsync(published, message, TimeSpan.FromMinutes(1))).Should().BeTrue();
        message.InlineAttempts = 1;

        var reserved = await _ReserveAsync(published, message, originalInlineAttempts: 0);
        message.InlineAttempts = 2;
        var staleReservation = await _ReserveAsync(published, message, originalInlineAttempts: 0);

        reserved.Should().BeTrue();
        staleReservation.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_reject_stale_retry_transition_after_inline_attempt_advances(bool published)
    {
        var message = await _StoreAsync(published, "inline-transition-cas");
        (await _LeaseAsync(published, message, TimeSpan.FromMinutes(1))).Should().BeTrue();
        message.InlineAttempts = 1;
        (await _ReserveAsync(published, message, originalInlineAttempts: 0)).Should().BeTrue();

        message.InlineAttempts = 2;
        var updated = await _ChangeRetryStateAsync(
            message,
            StatusName.Failed,
            published: published,
            contentWrite: MessageContentWrite.Refresh,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            originalInlineAttempts: 0
        );

        updated.Should().BeFalse();
    }

    [Fact]
    public async Task should_keep_persisted_origin_and_content_consistent_after_refresh_on_a_retry_picked_row()
    {
        // Retry pickup hands out a snapshot whose Origin is cloned from the row, so Refresh must keep Origin and Content aligned.
        var stored = await _StoreAsync(published: false, "refresh-origin-consistency");
        var dueNow = RetryDelay.Exactly(TimeSpan.Zero);
        await _storage!.ChangeReceiveStateAsync(
            stored,
            StatusName.Failed,
            retryDelay: dueNow,
            cancellationToken: AbortToken
        );

        var picked = (await _GetNeedRetryAsync(published: false)).Single(m => m.StorageId == stored.StorageId);
        picked.Origin.AddOrUpdateException(new InvalidOperationException("retry-probe"));
        (await _ChangeStateAsync(published: false, picked, StatusName.Failed, dueNow, MessageContentWrite.Refresh))
            .Should()
            .BeTrue();

        var repicked = (await _GetNeedRetryAsync(published: false)).Single(m => m.StorageId == stored.StorageId);
        repicked
            .Origin.Headers.Should()
            .ContainKey(Headers.Exception, "Refresh persisted an envelope that carries the failure")
            .WhoseValue.Should()
            .Be(nameof(InvalidOperationException));
        GetSerializer()
            .Serialize(repicked.Origin)
            .Should()
            .Be(repicked.Content, "the row must satisfy `persisted Content == Serialize(Origin)` after a Refresh");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_reject_attempt_reservation_after_lease_expires(bool published)
    {
        var message = await _StoreAsync(published, "expired-reservation");
        var lease = TimeSpan.FromSeconds(10);
        (await _LeaseAsync(published, message, lease)).Should().BeTrue();
        message.InlineAttempts = 1;
        _fakeTimeProvider!.Advance(lease);

        (await _ReserveAsync(published, message, originalInlineAttempts: 0)).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_reject_stale_success_after_replacement_lease_is_acquired(bool published)
    {
        NodeMembership.SetIdentity("owner-a");
        var message = await _StoreAsync(published, "stale-success");
        var lease = TimeSpan.FromSeconds(10);
        (await _LeaseAsync(published, message, lease)).Should().BeTrue();
        message.InlineAttempts = 1;
        (await _ReserveAsync(published, message, originalInlineAttempts: 0)).Should().BeTrue();
        var staleLease = message.Lease;

        // The reservation renewed the lease, so the replacement waits out the renewed lease, not the first one.
        _fakeTimeProvider!.Advance(staleLease.ExpiresAt!.Value - _fakeTimeProvider.GetUtcNow());
        NodeMembership.SetIdentity("owner-b");
        (await _LeaseAsync(published, message, lease)).Should().BeTrue();
        message.Lease = staleLease;

        var updated = await _ChangeRetryStateAsync(
            message,
            StatusName.Succeeded,
            published: published,
            contentWrite: published ? MessageContentWrite.Preserve : MessageContentWrite.Refresh,
            originalRetries: message.Retries,
            originalInlineAttempts: message.InlineAttempts
        );

        updated.Should().BeFalse();
    }

    [Fact]
    public async Task should_preserve_durable_retry_counters_on_expired_lease_redelivery()
    {
        var origin = CreateMessage();
        var message = await _storage!.StoreReceivedMessageAsync("redelivery-budget", "group", origin, AbortToken);
        (await _LeaseAsync(published: false, message, TimeSpan.FromMinutes(1))).Should().BeTrue();
        message.InlineAttempts = 1;
        (await _ReserveAsync(published: false, message, originalInlineAttempts: 0)).Should().BeTrue();
        message.Retries = 1;
        message.InlineAttempts = 0;
        (
            await _ChangeRetryStateAsync(
                message,
                StatusName.Failed,
                contentWrite: MessageContentWrite.Refresh,
                retryDelay: RetryDelay.Exactly(TimeSpan.Zero)
            )
        )
            .Should()
            .BeTrue();

        var redelivered = await _storage.StoreReceivedMessageAsync("redelivery-budget", "group", origin, AbortToken);

        redelivered.Retries.Should().Be(1);
        redelivered.InlineAttempts.Should().Be(0);
    }

    [Fact]
    public async Task should_store_a_redelivery_again_when_its_row_is_deleted_while_it_waits()
    {
        // given: a received message whose dispatch grace has passed, so a redelivery would refresh its row
        var storage = _storage!;
        var origin = CreateMessage();
        var deletedRow = await storage.StoreReceivedMessageAsync("deleted-redelivery", "group", origin, AbortToken);
        _fakeTimeProvider!.Advance(_messagingOptions!.Value.RetryPolicy.InitialDispatchGrace);
        var redelivery = new TaskCompletionSource<MediumMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var broker = new Thread(() =>
        {
            try
            {
                var stored = storage.StoreReceivedMessageAsync("deleted-redelivery", "group", origin, AbortToken);
                redelivery.SetResult(stored.Result);
            }
            catch (Exception exception)
            {
                redelivery.SetException(exception);
            }
        });

        // when: the redelivery waits for the received rows while an operator deletes the message
        var deleted = storage.ReadReceived(_ =>
        {
            broker.Start();

            while (broker.IsAlive && !broker.ThreadState.HasFlag(ThreadState.WaitSleepJoin))
            {
                Thread.Yield();
            }

            return storage.DeleteReceivedMessageAsync(deletedRow.StorageId, AbortToken).Result;
        });

        // then: the redelivery is a stored row that a consumer can claim
        var redelivered = await redelivery.Task;
        deleted.Should().Be(1);
        storage.ReceivedMessages.Should().ContainSingle().Which.Key.Should().Be(redelivered.StorageId);
        (await _LeaseAsync(published: false, redelivered, TimeSpan.FromMinutes(1))).Should().BeTrue();
    }

    #endregion

    [Fact]
    public async Task should_respect_configured_retry_batch_size()
    {
        var storage = _CreateStorage(retryBatchSize: 3);
        var messages = new List<MediumMessage>();

        for (var i = 0; i < 5; i++)
        {
            var stored = await storage.StoreMessageAsync(
                "retry-batch-size",
                CreateMessage(),
                cancellationToken: AbortToken
            );
            stored.Retries = i;
            await storage.ChangePublishStateAsync(
                stored,
                StatusName.Failed,
                retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
                cancellationToken: AbortToken
            );
            messages.Add(stored);
        }

        var retriable = (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken)).ToList();

        retriable.Should().HaveCount(3);
        retriable
            .Select(message => message.StorageId)
            .Should()
            .BeSubsetOf(messages.Select(message => message.StorageId));
    }

    [Theory]
    [InlineData(StatusName.Succeeded, InboxAdmissionDisposition.SucceededDuplicate)]
    [InlineData(StatusName.Failed, InboxAdmissionDisposition.TerminalFailedDuplicate)]
    public async Task inbox_admission_should_suppress_redelivery_after_terminal_settlement(
        StatusName terminalStatus,
        InboxAdmissionDisposition expectedDisposition
    )
    {
        var origin = CreateMessage($"inbox-{terminalStatus}", "orders.created");
        var settled = await _AdmitAndSettleInboxAsync(origin, terminalStatus);

        var duplicate = await _AdmitAsync(origin);
        duplicate.Disposition.Should().Be(expectedDisposition);
        duplicate.ShouldDispatch.Should().BeFalse();
        duplicate.Message.StorageId.Should().Be(settled.StorageId);
    }

    [Fact]
    public async Task inbox_admission_should_converge_n_way_race_on_one_generation()
    {
        var origin = CreateMessage("inbox-race", "orders.created");

        var admissions = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => _AdmitAsync(origin).AsTask()));

        admissions.Should().ContainSingle(result => result.Disposition == InboxAdmissionDisposition.Winner);
        admissions
            .Where(result => result.Disposition != InboxAdmissionDisposition.Winner)
            .Should()
            .OnlyContain(result => result.Disposition == InboxAdmissionDisposition.InFlightDuplicate);
        admissions.Select(result => result.Message.StorageId).Distinct().Should().ContainSingle();
        admissions.Select(result => result.Message.InboxGeneration).Distinct().Should().ContainSingle();
    }

    [Fact]
    public async Task inbox_should_recover_after_settled_duplicate_without_redelivery_and_reject_stale_fence()
    {
        var origin = CreateMessage("inbox-no-redelivery", "orders.created");
        var winner = (await _AdmitAsync(origin)).Message;
        winner.InlineAttempts++;
        (await _LeaseAndReserveAsync(published: false, winner, TimeSpan.FromMinutes(1), 0)).Should().BeTrue();
        var staleFence = winner.InboxAttemptFence;

        (await _AdmitAsync(origin)).Disposition.Should().Be(InboxAdmissionDisposition.InFlightDuplicate);

        _fakeTimeProvider!.Advance(TimeSpan.FromMinutes(5));
        var recovered = (await _GetNeedRetryAsync(published: false)).Single();

        recovered.StorageId.Should().Be(winner.StorageId);
        recovered.InlineAttempts.Should().Be(1, "the crashed reservation remains spent");
        recovered.InboxAttemptFence.Should().NotBe(staleFence);

        (await _ChangeRetryStateAsync(winner, StatusName.Succeeded))
            .Should()
            .BeFalse("a successor claim replaced the complete generation fence");
        (await _ChangeRetryStateAsync(recovered, StatusName.Failed, retryDelay: RetryDelay.Exactly(TimeSpan.Zero)))
            .Should()
            .BeTrue();

        var successor = (await _GetNeedRetryAsync(published: false)).Single();
        var originalAttempts = successor.InlineAttempts;
        successor.InlineAttempts++;
        (await _ReserveAsync(published: false, successor, originalAttempts)).Should().BeTrue();
        successor.InlineAttempts.Should().Be(2, "lease recovery must not grant a fresh attempt budget");
    }

    [Fact]
    public async Task inbox_key_should_isolate_tenant_lane_contract_version_consumer_and_generation()
    {
        const string messageId = "inbox-isolation";

        static Message WithTenant(string? tenantId)
        {
            var message = CreateMessage(messageId, "orders.created");
            if (tenantId is null)
            {
                message.Headers.Remove(Headers.TenantId);
            }
            else
            {
                message.Headers[Headers.TenantId] = tenantId;
            }

            return message;
        }

        var winners = new[]
        {
            await _AdmitAsync(WithTenant(null)),
            await _AdmitAsync(WithTenant("tenant-a")),
            await _AdmitAsync(WithTenant("tenant-b")),
            await _AdmitAsync(WithTenant(null), lane: MessageLane.Queue),
            await _AdmitAsync(WithTenant(null), contractVersion: "v2"),
            await _AdmitAsync(WithTenant(null), consumerIdentity: "orders.consumer-b"),
            await _AdmitAsync(WithTenant(null), generation: 1),
        };
        var normalizedTenantlessDuplicate = await _AdmitAsync(WithTenant("   "));

        winners.Should().OnlyContain(result => result.Disposition == InboxAdmissionDisposition.Winner);
        normalizedTenantlessDuplicate.Disposition.Should().Be(InboxAdmissionDisposition.InFlightDuplicate);
    }

    [Fact]
    public async Task force_reprocess_should_give_the_child_its_own_copy_of_a_request_envelope()
    {
        var origin = CreateMessage("inbox-replayed-request", "orders.quote");
        origin.Headers[Headers.RequestId] = "req-1";
        origin.Headers[Headers.ReplyTo] = "headless.reply.caller";
        origin.Headers[Headers.RequestDeadline] = _fakeTimeProvider!
            .GetUtcNow()
            .ToString("O", CultureInfo.InvariantCulture);
        var admitted = await _AdmitAndSettleInboxAsync(origin, StatusName.Failed, lane: MessageLane.Queue);

        var forced = await _storage!
            .GetInboxOperationsApi()
            .ForceReprocessAsync(
                _InboxOp(admitted.InboxGeneration!.IncarnationId, "replay after repair", _OperatorAuthorization()),
                AbortToken
            );
        var child = (await _storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Queue, null, AbortToken)).Single();

        forced.Outcome.Should().Be(InboxOperationOutcome.Applied);
        child.StorageId.Should().Be(forced.ChildStorageId!.Value);
        child.InboxKey!.Generation.Should().Be(1);
        child.Origin.Headers.Should().Contain(Headers.ReplyTo, "headless.reply.caller");
        child.Origin.Headers.Should().ContainKey(Headers.RequestDeadline);

        // Stripping the reply address from the child does not mutate the parent's envelope.
        child.Origin.Headers.Remove(Headers.ReplyTo);
        var parent = await _storage.GetMonitoringApi().GetReceivedMessageAsync(admitted.StorageId, AbortToken);
        parent!.Origin.Headers.Should().Contain(Headers.ReplyTo, "headless.reply.caller");
    }

    [Fact]
    public async Task inbox_operations_should_force_once_reject_reused_identity_and_preserve_hold_through_cleanup()
    {
        var admitted = await _AdmitAndSettleInboxAsync(
            CreateMessage("inbox-operations", "orders.created"),
            StatusName.Failed,
            inboxRetention: TimeSpan.FromDays(2)
        );
        var authorization = _OperatorAuthorization();
        var incarnation = admitted.InboxGeneration!.IncarnationId;
        var request = _InboxOp(incarnation, "retry after repair", authorization);
        var operations = _storage!.GetInboxOperationsApi();

        var deniedRequest = request with
        {
            OperationId = Guid.NewGuid(),
            Authorization = new OperatorAuthorizationContext(new ClaimsPrincipal(new ClaimsIdentity())),
        };
        Func<Task> denied = async () => await operations.HoldAsync(deniedRequest, AbortToken);
        await denied.Should().ThrowAsync<UnauthorizedAccessException>();

        var attempts = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => operations.ForceReprocessAsync(request, AbortToken).AsTask())
        );
        var first = attempts.Should().ContainSingle(result => !result.IsReplay).Which;
        attempts.Should().OnlyContain(result => result.Outcome == InboxOperationOutcome.Applied);
        attempts.Select(result => result.ChildIncarnationId).Distinct().Should().ContainSingle();
        var replay = await operations.ForceReprocessAsync(request, AbortToken);
        var conflict = await operations.ForceReprocessAsync(request with { Reason = "different request" }, AbortToken);

        first.Outcome.Should().Be(InboxOperationOutcome.Applied);
        replay.IsReplay.Should().BeTrue();
        replay.ChildIncarnationId.Should().Be(first.ChildIncarnationId);
        conflict.Outcome.Should().Be(InboxOperationOutcome.OperationConflict);

        var page = await operations.QueryAsync(new InboxGenerationQuery(), authorization, AbortToken);
        page.Items.Should().HaveCount(2);
        var parent = page.Items.Single(x => x.IncarnationId == incarnation);
        parent.IsHeld.Should().BeFalse();
        (parent.EffectiveExpiresAt - parent.TerminalAt).Should().Be(TimeSpan.FromDays(2));
        page.Items.Single(x => x.IncarnationId == first.ChildIncarnationId)
            .ReplayParentIncarnationId.Should()
            .Be(incarnation);

        (await operations.HoldAsync(_InboxOp(incarnation, "legal hold", authorization), AbortToken))
            .Outcome.Should()
            .Be(InboxOperationOutcome.Applied);
        _fakeTimeProvider!.Advance(TimeSpan.FromDays(3));
        var receivedTable = _tableNames!.GetReceivedTableName();
        (await _storage.DeleteExpiresAsync(receivedTable, _fakeTimeProvider.GetUtcNow(), cancellationToken: AbortToken))
            .Should()
            .Be(0);

        (await operations.ReleaseHoldAsync(_InboxOp(incarnation, "hold complete", authorization), AbortToken))
            .Outcome.Should()
            .Be(InboxOperationOutcome.Applied);
        (await _storage.DeleteExpiresAsync(receivedTable, _fakeTimeProvider.GetUtcNow(), cancellationToken: AbortToken))
            .Should()
            .Be(1);
    }

    private async Task _AssertLeasedMessageNotReturnedUntilLeaseExpiresAsync(bool published)
    {
        // InMemory storage reads pickup time from the injected FakeTimeProvider, so drive the fake clock directly.
        var storedMessage = await _StoreAsync(published, published ? "leased-published" : "leased-received");
        await _ChangeStateAsync(published, storedMessage, StatusName.Failed, RetryDelay.Exactly(TimeSpan.Zero));

        var leaseWindow = TimeSpan.FromMilliseconds(500);
        (await _LeaseAsync(published, storedMessage, leaseWindow)).Should().BeTrue();
        (await _GetNeedRetryAsync(published)).Should().NotContain(m => m.StorageId == storedMessage.StorageId);

        _fakeTimeProvider!.Advance(leaseWindow + TimeSpan.FromMilliseconds(250));

        (await _GetNeedRetryAsync(published)).Should().Contain(m => m.StorageId == storedMessage.StorageId);
    }

    private ValueTask<IndexPage<MessageView>> _GetMessagesPageAsync(MessageType type, int page = 0, int size = 10) =>
        _storage!
            .GetMonitoringApi()
            .GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = type,
                    CurrentPage = page,
                    PageSize = size,
                },
                AbortToken
            );

    private ValueTask<IndexPage<UnknownLaneMessageView>> _GetUnknownLanePageAsync(
        MessageType type,
        int page = 0,
        int size = 10
    ) =>
        _storage!
            .GetMonitoringApi()
            .GetUnknownLaneMessagesAsync(
                new UnknownLaneMessageQuery
                {
                    MessageType = type,
                    CurrentPage = page,
                    PageSize = size,
                },
                AbortToken
            );

    private ValueTask<MediumMessage> _StoreAsync(bool published, string name) =>
        published
            ? _storage!.StoreMessageAsync(name, CreateMessage(), cancellationToken: AbortToken)
            : _storage!.StoreReceivedMessageAsync(name, "group", CreateMessage(), AbortToken);

    private ValueTask<bool> _LeaseAsync(bool published, MediumMessage message, TimeSpan duration) =>
        published
            ? _storage!.LeasePublishAsync(message, duration, AbortToken)
            : _storage!.LeaseReceiveAsync(message, duration, AbortToken);

    private ValueTask<bool> _LeaseAndReserveAsync(
        bool published,
        MediumMessage message,
        TimeSpan duration,
        int originalInlineAttempts
    ) =>
        published
            ? _storage!.LeasePublishAndReserveAttemptAsync(message, duration, originalInlineAttempts, AbortToken)
            : _storage!.LeaseReceiveAndReserveAttemptAsync(message, duration, originalInlineAttempts, AbortToken);

    private ValueTask<bool> _ReserveAsync(bool published, MediumMessage message, int originalInlineAttempts) =>
        published
            ? _storage!.ReservePublishAttemptAsync(message, originalInlineAttempts, AbortToken)
            : _storage!.ReserveReceiveAttemptAsync(message, originalInlineAttempts, AbortToken);

    private ValueTask<bool> _ChangeStateAsync(
        bool published,
        MediumMessage message,
        StatusName status,
        RetryDelay? retryDelay = null,
        MessageContentWrite contentWrite = MessageContentWrite.Preserve
    ) =>
        published
            ? _storage!.ChangePublishStateAsync(
                message,
                status,
                contentWrite,
                retryDelay: retryDelay,
                cancellationToken: AbortToken
            )
            : _storage!.ChangeReceiveStateAsync(
                message,
                status,
                contentWrite,
                retryDelay: retryDelay,
                cancellationToken: AbortToken
            );

    private ValueTask<bool> _ChangeRetryStateAsync(
        MediumMessage message,
        StatusName status,
        bool published = false,
        MessageContentWrite contentWrite = MessageContentWrite.Preserve,
        RetryDelay? retryDelay = null,
        bool keepLease = false,
        int originalRetries = 0,
        int originalInlineAttempts = 1
    ) =>
        published
            ? _storage!.ChangePublishRetryStateAsync(
                message,
                status,
                contentWrite,
                retryDelay,
                keepLease,
                originalRetries,
                originalInlineAttempts,
                AbortToken
            )
            : _storage!.ChangeReceiveRetryStateAsync(
                message,
                status,
                contentWrite,
                retryDelay,
                keepLease,
                originalRetries,
                originalInlineAttempts,
                AbortToken
            );

    private ValueTask<IEnumerable<MediumMessage>> _GetNeedRetryAsync(bool published) =>
        published
            ? _storage!.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken)
            : _storage!.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken);

    private async Task<MediumMessage> _AdmitAndSettleInboxAsync(
        Message origin,
        StatusName terminalStatus,
        MessageLane lane = MessageLane.Bus,
        TimeSpan? inboxRetention = null
    )
    {
        var admitted = await _AdmitAsync(origin, lane: lane, inboxRetention: inboxRetention);
        admitted.Disposition.Should().Be(InboxAdmissionDisposition.Winner);
        admitted.Message.InlineAttempts++;
        (await _LeaseAndReserveAsync(published: false, admitted.Message, TimeSpan.FromMinutes(1), 0)).Should().BeTrue();
        admitted.Message.InboxAttemptFence.Should().NotBeNull();
        (await _ChangeRetryStateAsync(admitted.Message, terminalStatus)).Should().BeTrue();
        return admitted.Message;
    }

    private static InboxOperationRequest _InboxOp(
        Guid incarnation,
        string reason,
        OperatorAuthorizationContext authorization
    ) => new(Guid.NewGuid(), incarnation, StatusName.Failed, reason, authorization);

    private static OperatorAuthorizationContext _OperatorAuthorization() =>
        new(
            new ClaimsPrincipal(
                new ClaimsIdentity([new Claim(ClaimTypes.Name, "operator-a")], authenticationType: "test")
            )
        );

    private MemoryMessage _AddUnknownRow(
        IDictionary<Guid, MemoryMessage> target,
        short rawLane,
        DateTimeOffset added,
        Guid storageId
    )
    {
        var origin = CreateMessage($"unknown-lane-{storageId:N}");
        var message = new MemoryMessage
        {
            StorageId = storageId,
            Origin = origin,
            Content = _serializer!.Serialize(origin),
            Lane = (MessageLane)rawLane,
            Added = added,
            NextRetryAt = added.AddMinutes(-1),
            Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, added.AddMinutes(-1), "unknown-lane-owner", 0),
            Name = $"unknown-lane-{rawLane}",
            ConsumerIdentity = "unknown-lane-consumer",
            StatusName = StatusName.Failed,
        };
        target.Add(storageId, message);
        return message;
    }

    private void _EnsureInitialized()
    {
        if (_tableNames is not null)
        {
            return;
        }

        (_storage, _messagingOptions) = _BuildStorage(_StartedAt, retryBatchSize: null);
        _tableNames = new InMemoryStorageTableNames();
    }

    private ValueTask<InboxAdmissionResult> _AdmitAsync(
        Message origin,
        string consumerIdentity = "orders.consumer-a",
        string contractVersion = "v1",
        MessageLane lane = MessageLane.Bus,
        long generation = 0,
        TimeSpan? inboxRetention = null
    ) =>
        _storage!.AdmitReceivedMessageAsync(
            origin.Name,
            consumerIdentity,
            contractVersion,
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = origin,
                Content = string.Empty,
                Lane = lane,
            },
            generation,
            inboxRetention,
            cancellationToken: AbortToken
        );

    private InMemoryDataStorage _CreateStorage(int retryBatchSize) => _BuildStorage(_StartedAt, retryBatchSize).Storage;

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task should_let_exactly_one_of_ending_and_waiting_apply_at_the_missing_subscription_limit(
        long ticksPastLimit,
        bool waits
    )
    {
        // given: a row stored and due the limit ago, to the tick or one tick longer
        var limit = TimeSpan.FromHours(24);
        var stored = await _storage!.StoreReceivedMessageAsync("limit", "runtime", CreateMessage(), AbortToken);
        var row = _storage.ReceivedMessages[stored.StorageId];
        row.Added = _fakeTimeProvider!.GetUtcNow() - limit - TimeSpan.FromTicks(ticksPastLimit);
        row.NextRetryAt = row.Added;
        var filter = new ReceivedRetryFilter
        {
            ConsumerIdentities = [],
            LimitsInboxRows = false,
            MissingSubscriptionTimeout = limit,
        };

        // when: a host without the subscription polls, and one with the identity puts the row back
        var toEnd = await _storage.GetReceivedMessagesOfNeedRetryAsync(row.Lane, filter, AbortToken);
        var claimed = toEnd.SingleOrDefault()
            ?? (await _storage.GetReceivedMessagesOfNeedRetryAsync(row.Lane, filter: null, AbortToken)).Single();
        var keptDue = await _storage.DeferReceivedMissingSubscriptionAsync(claimed, limit, delay: null, AbortToken);
        if (keptDue)
        {
            claimed = (await _storage.GetReceivedMessagesOfNeedRetryAsync(row.Lane, filter: null, AbortToken)).Single();
        }

        var movedDue = await _storage.DeferReceivedMissingSubscriptionAsync(
            claimed,
            limit,
            TimeSpan.FromSeconds(1),
            AbortToken
        );

        // then
        toEnd.Any().Should().Be(!waits);
        keptDue.Should().Be(waits);
        movedDue.Should().Be(waits);
    }

    [Fact]
    public async Task should_match_message_name_case_sensitively_on_get_messages()
    {
        var storage = GetStorage();
        var monitoring = storage.GetMonitoringApi();
        await storage.StoreMessageAsync("Orders.Created", CreateMessage(), cancellationToken: AbortToken);
        await storage.StoreReceivedMessageAsync("Orders.Created", "orders-consumer", CreateMessage(), AbortToken);

        (
            await monitoring.GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Publish,
                    Name = "orders.created",
                    PageSize = 10,
                },
                AbortToken
            )
        )
            .Items.Should()
            .BeEmpty();
        (
            await monitoring.GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Subscribe,
                    Name = "orders.created",
                    PageSize = 10,
                },
                AbortToken
            )
        )
            .Items.Should()
            .BeEmpty();
        (
            await monitoring.GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Publish,
                    Name = "Orders.Created",
                    PageSize = 10,
                },
                AbortToken
            )
        )
            .Items.Should()
            .ContainSingle();
        (
            await monitoring.GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Subscribe,
                    Name = "Orders.Created",
                    PageSize = 10,
                },
                AbortToken
            )
        )
            .Items.Should()
            .ContainSingle();
    }

    [Fact]
    public async Task should_saturate_change_marker_at_max_value_without_throwing()
    {
        // given: two stored rows, then the store's clock reaches DateTimeOffset.MaxValue
        var (storage, _) = _BuildStorage(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero), retryBatchSize: null);
        var first = await storage.StoreMessageAsync("max-clock-1", CreateMessage(), cancellationToken: AbortToken);
        var second = await storage.StoreMessageAsync("max-clock-2", CreateMessage(), cancellationToken: AbortToken);
        _fakeTimeProvider!.SetUtcNow(DateTimeOffset.MaxValue);

        // when: two state-changing writes run at DateTimeOffset.MaxValue
        var firstUpdated = await storage.ChangePublishStateAsync(
            first,
            StatusName.Succeeded,
            cancellationToken: AbortToken
        );
        var secondUpdated = await storage.ChangePublishStateAsync(
            second,
            StatusName.Succeeded,
            cancellationToken: AbortToken
        );

        // then: neither write throws and the marker saturates at DateTimeOffset.MaxValue
        firstUpdated.Should().BeTrue();
        secondUpdated.Should().BeTrue();
        (await storage.GetLatestMessageChangeMarkerAsync(AbortToken)).Should().Be(DateTimeOffset.MaxValue);
    }

    [Fact]
    public async Task should_not_claim_a_delayed_row_that_was_removed_after_candidate_collection()
    {
        // given: two delayed rows due within the claim window; a hook deletes the second row while the first is claimed
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        InMemoryDataStorage? storageRef = null;
        Guid secondId = Guid.Empty;
        var getUtcNowCalls = 0;
        var hookClock = new CallbackTimeProvider(now, () =>
        {
            if (storageRef is not null && secondId != Guid.Empty && ++getUtcNowCalls == 2)
            {
                storageRef.PublishedMessages.TryRemove(secondId, out _);
            }
        });

        var options = Options.Create(new MessagingOptions());
        var serializer = new JsonUtf8Serializer(options);
        var storage = new InMemoryDataStorage(
            options,
            serializer,
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            hookClock,
            NodeMembership
        );

        var first = await storage.StoreScheduledMessageAsync(
            "delayed.first",
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = CreateMessage("delayed-1", "delayed.first"),
                Content = string.Empty,
                Lane = MessageLane.Bus,
            },
            now.AddSeconds(70),
            cancellationToken: AbortToken
        );
        var second = await storage.StoreScheduledMessageAsync(
            "delayed.second",
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = CreateMessage("delayed-2", "delayed.second"),
                Content = string.Empty,
                Lane = MessageLane.Bus,
            },
            now.AddSeconds(90),
            cancellationToken: AbortToken
        );

        // Arm the hook right before ClaimDelayedMessagesAsync runs (call 1 is `now`, call 2 is `_StampChange(first)`).
        getUtcNowCalls = 0;
        secondId = second.StorageId;
        storageRef = storage;

        // when
        var claimed = await storage.ClaimDelayedMessagesAsync(AbortToken);

        // then: only the live first row is claimed; the removed second row is skipped
        claimed.Select(m => m.StorageId).Should().Equal(first.StorageId);
    }

    [Fact]
    public async Task should_not_evict_non_inbox_identity_index_when_deleting_inbox_row_with_same_identity()
    {
        // given: a non-inbox failed-arrival row and an inbox row sharing (MessageId, ConsumerIdentity, Lane)
        var (storage, _) = _BuildStorage(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero), retryBatchSize: null);
        const string messageId = "shared-identity-msg-1";
        const string consumer = "orders.consumer";

        var firstPoison = await storage.StoreReceivedExceptionMessageAsync(
            "orders.created",
            consumer,
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = CreateMessage(messageId, "orders.created"),
                Content = string.Empty,
                Lane = MessageLane.Queue,
            },
            "bad-payload",
            AbortToken
        );
        firstPoison.Should().Be(ReceivedExceptionStoreOutcome.Stored);

        var inboxAdmission = await storage.AdmitReceivedMessageAsync(
            "orders.created",
            consumer,
            "v1",
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = CreateMessage(messageId, "orders.created"),
                Content = string.Empty,
                Lane = MessageLane.Queue,
            },
            cancellationToken: AbortToken
        );
        inboxAdmission.Disposition.Should().Be(InboxAdmissionDisposition.Winner);

        // when: the inbox row is deleted and another failed arrival arrives for the same identity
        (await storage.DeleteReceivedMessageAsync(inboxAdmission.Message.StorageId, AbortToken)).Should().Be(1);
        var secondPoison = await storage.StoreReceivedExceptionMessageAsync(
            "orders.created",
            consumer,
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = CreateMessage(messageId, "orders.created"),
                Content = string.Empty,
                Lane = MessageLane.Queue,
            },
            "bad-payload",
            AbortToken
        );

        // then: the non-inbox identity index stayed intact so the duplicate failed arrival is not stored twice
        secondPoison.Should().Be(ReceivedExceptionStoreOutcome.AlreadyFailed);
        storage.ReceivedMessages.Should().ContainSingle();
    }

    [Fact]
    public async Task should_preserve_original_added_timestamp_when_redelivery_refreshes_received_row()
    {
        // given: a received row stored at t0 whose initial dispatch grace has elapsed
        var t0 = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var (storage, _) = _BuildStorage(t0, retryBatchSize: null);
        const string messageId = "preserve-added-msg-1";
        var first = await storage.StoreReceivedMessageAsync(
            "orders.created",
            "orders.consumer",
            CreateMessage(messageId, "orders.created"),
            AbortToken
        );

        // when: time advances past initial grace and a broker redelivery refreshes the row
        _fakeTimeProvider!.Advance(TimeSpan.FromMinutes(10));
        var redelivered = await storage.StoreReceivedMessageAsync(
            "orders.created",
            "orders.consumer",
            CreateMessage(messageId, "orders.created"),
            AbortToken
        );

        // then: the existing row is refreshed in place without overwriting its original Added timestamp
        redelivered.StorageId.Should().Be(first.StorageId);
        redelivered.Added.Should().Be(t0);
    }

    [Fact]
    public async Task should_return_isolated_snapshots_from_monitoring_message_lookups()
    {
        // given: one published row and one received row
        var (storage, _) = _BuildStorage(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero), retryBatchSize: null);
        var monitoring = storage.GetMonitoringApi();
        var published = await storage.StoreMessageAsync("snap.pub", CreateMessage(), cancellationToken: AbortToken);
        var received = await storage.StoreReceivedMessageAsync(
            "snap.rec",
            "snap.consumer",
            CreateMessage(),
            AbortToken
        );

        // when: a caller fetches via each single and bulk lookup and mutates the returned MediumMessage objects
        var pubSingle = await monitoring.GetPublishedMessageAsync(published.StorageId, AbortToken);
        var pubBulk = await monitoring.GetPublishedMessagesAsync([published.StorageId], AbortToken);
        var recSingle = await monitoring.GetReceivedMessageAsync(received.StorageId, AbortToken);
        var recBulk = await monitoring.GetReceivedMessagesAsync([received.StorageId], AbortToken);

        pubSingle!.StatusName.Should().Be(StatusName.Scheduled);
        recSingle!.StatusName.Should().Be(StatusName.Scheduled);
        pubBulk.Should().ContainSingle().Which.StatusName.Should().Be(StatusName.Scheduled);
        recBulk.Should().ContainSingle().Which.StatusName.Should().Be(StatusName.Scheduled);

        foreach (var copy in new[] { pubSingle, pubBulk[0], recSingle, recBulk[0] })
        {
            copy.Retries = 99;
            copy.StatusName = StatusName.Failed;
            copy.ExceptionInfo = "tampered";
            copy.Origin.Headers["x-tampered"] = "1";
        }

        // then: the stored rows remain untouched
        var freshPub = await monitoring.GetPublishedMessageAsync(published.StorageId, AbortToken);
        var freshRec = await monitoring.GetReceivedMessageAsync(received.StorageId, AbortToken);

        freshPub!.Retries.Should().Be(0);
        freshPub.StatusName.Should().Be(StatusName.Scheduled);
        freshPub.ExceptionInfo.Should().BeNull();
        freshPub.Origin.Headers.Should().NotContainKey("x-tampered");

        freshRec!.Retries.Should().Be(0);
        freshRec.StatusName.Should().Be(StatusName.Scheduled);
        freshRec.ExceptionInfo.Should().BeNull();
        freshRec.Origin.Headers.Should().NotContainKey("x-tampered");
    }

    private sealed class CallbackTimeProvider(DateTimeOffset utcNow, Action onGetUtcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            onGetUtcNow();
            return utcNow;
        }
    }

    private (InMemoryDataStorage Storage, IOptions<MessagingOptions> Options) _BuildStorage(
        DateTimeOffset now,
        int? retryBatchSize
    )
    {
        _fakeTimeProvider = new FakeTimeProvider(now);
        var messagingOptions = new MessagingOptions
        {
            RetryPolicy = { MaxPersistedRetries = 4 },
            FailedMessageRetention = TimeSpan.FromHours(1),
        };
        if (retryBatchSize is { } batchSize)
        {
            messagingOptions.RetryBatchSize = batchSize;
        }

        var options = Options.Create(messagingOptions);
        _serializer = new JsonUtf8Serializer(options);
        var storage = new InMemoryDataStorage(
            options,
            _serializer,
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            _fakeTimeProvider,
            NodeMembership
        );
        return (storage, options);
    }
}
