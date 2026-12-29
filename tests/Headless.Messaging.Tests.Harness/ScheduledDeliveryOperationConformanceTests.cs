// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tests.Guarantees;

namespace Tests;

public abstract class ScheduledDeliveryOperationConformanceTests : TestBase
{
    protected abstract void ConfigureStorage(MessagingSetupBuilder setup);

    protected virtual TimeProvider CreateHistoryClock() => TimeProvider.System;

    protected abstract Task AgeHistoryAsync(ServiceProvider provider, TimeSpan age);

    [Fact]
    public async Task should_list_only_pending_scheduled_deliveries_and_filter_by_storage_ids()
    {
        await using var provider = _CreateProvider();
        var (storage, operations, clock) = await _InitAsync(provider);

        // 1. Pending Delayed row (unleased)
        var delayedRow = await _StoreScheduledAsync(
            storage,
            "orders.delayed",
            clock.GetUtcNow().AddHours(2),
            MessageLane.Bus
        );

        // 2. Pending Queued row (leased)
        var queuedRow = await _StoreScheduledAsync(
            storage,
            "orders.queued",
            clock.GetUtcNow().AddHours(3),
            MessageLane.Queue
        );
        await storage.ChangePublishStateAsync(queuedRow, StatusName.Queued, cancellationToken: AbortToken);
        await storage.LeasePublishAsync(queuedRow, TimeSpan.FromMinutes(10), AbortToken);

        // 3. Succeeded row (not pending)
        var succeededRow = await _StoreScheduledAsync(
            storage,
            "orders.succeeded",
            clock.GetUtcNow().AddHours(1),
            MessageLane.Bus
        );
        await storage.ChangePublishStateAsync(succeededRow, StatusName.Succeeded, cancellationToken: AbortToken);

        // Query all
        var page = await operations.QueryAsync(new ScheduledDeliveryQuery(), _Authorization(), AbortToken);

        // Only delayedRow and queuedRow appear; both are "Pending"
        page.Items.Should().Contain(x => x.StorageId == delayedRow.StorageId);
        page.Items.Should().Contain(x => x.StorageId == queuedRow.StorageId);
        page.Items.Should().NotContain(x => x.StorageId == succeededRow.StorageId);

        var delayedView = page.Items.Single(x => x.StorageId == delayedRow.StorageId);
        delayedView.Status.Should().Be("Pending");
        delayedView.IsLeased.Should().BeFalse();
        delayedView.Lane.Should().Be(MessageLane.Bus);
        delayedView.MessageName.Should().Be("orders.delayed");

        var queuedView = page.Items.Single(x => x.StorageId == queuedRow.StorageId);
        queuedView.Status.Should().Be("Pending");
        queuedView.IsLeased.Should().BeTrue();
        queuedView.Lane.Should().Be(MessageLane.Queue);
        queuedView.MessageName.Should().Be("orders.queued");

        // Filter by StorageIds
        var filteredPage = await _QueryByIdAsync(operations, delayedRow.StorageId);
        filteredPage.Items.Should().ContainSingle(x => x.StorageId == delayedRow.StorageId);
    }

    [Fact]
    public async Task should_apply_revoke_delete_row_and_record_receipt_and_audit()
    {
        await using var provider = _CreateProvider();
        var (storage, operations, clock) = await _InitAsync(provider);
        var (stored, view) = await _StoreAndReadAsync(
            storage,
            operations,
            "orders.revoke",
            clock.GetUtcNow().AddHours(2)
        );

        var operationId = Guid.NewGuid();
        var request = _ScheduledRequest(
            stored.StorageId,
            view.ExpectedDueAt,
            "operator revoke test",
            "operator-alice",
            operationId
        );

        var result = await operations.RevokeAsync(request, AbortToken);
        result.Outcome.Should().Be(InboxOperationOutcome.Applied);
        result.IsReplay.Should().BeFalse();
        result.Actor.Should().Be("operator-alice");
        result.StorageId.Should().Be(stored.StorageId);
        result.MessageName.Should().Be("orders.revoke");
        result.Lane.Should().Be(MessageLane.Bus);

        // Row is deleted from listing
        (await _QueryByIdAsync(operations, stored.StorageId)).Items.Should().BeEmpty();

        // Replay of identical request returns same result flagged as replay
        var replay = await operations.RevokeAsync(request, AbortToken);
        replay.Outcome.Should().Be(InboxOperationOutcome.Applied);
        replay.IsReplay.Should().BeTrue();
        replay.OperationId.Should().Be(operationId);
        replay.Actor.Should().Be("operator-alice");
        replay.CreatedAt.Should().Be(result.CreatedAt);
    }

    [Fact]
    public async Task should_return_active_when_revoking_row_with_reserved_attempt()
    {
        await using var provider = _CreateProvider();
        var (storage, operations, clock) = await _InitAsync(provider);

        // The store keeps its own precision (microseconds on PostgreSQL), so the operator's expected due time is the one
        // the store reports, not the instant the test asked for.
        var (stored, view) = await _StoreAndReadAsync(
            storage,
            operations,
            "orders.active_attempt",
            clock.GetUtcNow().AddHours(2)
        );

        // Reserve attempt
        stored.InlineAttempts = 1;
        (await storage.LeasePublishAndReserveAttemptAsync(stored, TimeSpan.FromMinutes(1), 0, AbortToken))
            .Should()
            .BeTrue();

        var result = await operations.RevokeAsync(
            _ScheduledRequest(stored.StorageId, view.ExpectedDueAt, "revoke active attempt"),
            AbortToken
        );
        result.Outcome.Should().Be(InboxOperationOutcome.Active);
    }

    [Fact]
    public async Task should_apply_dispatch_now_on_unleased_delayed_row()
    {
        await using var provider = _CreateProvider();
        var (storage, operations, clock) = await _InitAsync(provider);
        var (stored, view) = await _StoreAndReadAsync(
            storage,
            operations,
            "orders.dispatch_now",
            clock.GetUtcNow().AddHours(5)
        );

        var result = await operations.DispatchNowAsync(
            _ScheduledRequest(stored.StorageId, view.ExpectedDueAt, "dispatch now test", "operator-bob"),
            AbortToken
        );
        result.Outcome.Should().Be(InboxOperationOutcome.Applied);
        result.IsReplay.Should().BeFalse();
        result.Actor.Should().Be("operator-bob");

        // The row's due instant should now be at or before provider clock
        var updatedView = (await _QueryByIdAsync(operations, stored.StorageId)).Items.Should().ContainSingle().Which;
        updatedView.ExpectedDueAt.Should().BeOnOrBefore(clock.GetUtcNow().AddSeconds(10));
        updatedView.IsLeased.Should().BeFalse();
    }

    [Fact]
    public async Task should_return_active_when_dispatching_now_on_leased_row()
    {
        await using var provider = _CreateProvider();
        var (storage, operations, clock) = await _InitAsync(provider);
        var stored = await _StoreScheduledAsync(
            storage,
            "orders.leased_dispatch",
            clock.GetUtcNow().AddHours(5),
            MessageLane.Bus
        );

        // Lease the row
        (await storage.LeasePublishAsync(stored, TimeSpan.FromMinutes(10), AbortToken)).Should().BeTrue();

        var view = (await _QueryByIdAsync(operations, stored.StorageId)).Items.Single();
        view.IsLeased.Should().BeTrue();

        var result = await operations.DispatchNowAsync(
            _ScheduledRequest(stored.StorageId, view.ExpectedDueAt, "dispatch leased row"),
            AbortToken
        );
        result.Outcome.Should().Be(InboxOperationOutcome.Active);
    }

    [Fact]
    public async Task should_record_operation_conflict_when_same_operation_id_has_different_request()
    {
        await using var provider = _CreateProvider();
        var (storage, operations, clock) = await _InitAsync(provider);
        var (stored, view) = await _StoreAndReadAsync(
            storage,
            operations,
            "orders.conflict",
            clock.GetUtcNow().AddHours(2)
        );

        var operationId = Guid.NewGuid();
        var request1 = _ScheduledRequest(
            stored.StorageId,
            view.ExpectedDueAt,
            "initial reason",
            "operator-alice",
            operationId
        );
        (await operations.RevokeAsync(request1, AbortToken)).Outcome.Should().Be(InboxOperationOutcome.Applied);

        // Same operation ID with different reason
        var result2 = await operations.RevokeAsync(request1 with { Reason = "conflicting reason" }, AbortToken);
        result2.Outcome.Should().Be(InboxOperationOutcome.OperationConflict);
        result2.IsReplay.Should().BeTrue();
    }

    [Fact]
    public async Task should_record_state_conflict_on_due_instant_mismatch()
    {
        await using var provider = _CreateProvider();
        var (storage, operations, clock) = await _InitAsync(provider);
        var due = clock.GetUtcNow().AddHours(2);
        var stored = await _StoreScheduledAsync(storage, "orders.mismatch", due, MessageLane.Bus);

        var result = await operations.RevokeAsync(
            _ScheduledRequest(stored.StorageId, due.AddMinutes(15), "mismatch test"),
            AbortToken
        );
        result.Outcome.Should().Be(InboxOperationOutcome.StateConflict);

        // Row is still there
        (await _QueryByIdAsync(operations, stored.StorageId)).Items.Should().ContainSingle();
    }

    [Fact]
    public async Task should_round_trip_sub_millisecond_due_instant_through_listing_to_fenced_action()
    {
        await using var provider = _CreateProvider();
        var (storage, operations, clock) = await _InitAsync(provider);

        // High-precision sub-millisecond instant
        const long ticks = 1234567L; // non-zero sub-millisecond ticks
        var due = clock.GetUtcNow().AddHours(2) + TimeSpan.FromTicks(ticks);
        var (stored, view) = await _StoreAndReadAsync(storage, operations, "orders.precision", due);

        // Exact round-trip check
        var result = await operations.RevokeAsync(
            _ScheduledRequest(stored.StorageId, view.ExpectedDueAt, "precision test"),
            AbortToken
        );
        result.Outcome.Should().Be(InboxOperationOutcome.Applied);
    }

    [Fact]
    public async Task should_outlive_row_and_delete_scheduled_audits_before_receipts_at_retention_cutoffs()
    {
        await using var provider = _CreateProvider(CreateHistoryClock());
        var (storage, operations, clock) = await _InitAsync(provider);
        var options = provider.GetRequiredService<IOptions<MessagingOptions>>().Value;
        options.InboxOperatorAuditRetention = TimeSpan.FromDays(30);
        options.InboxOperatorReceiptRetention = TimeSpan.FromDays(30);

        var (stored, view) = await _StoreAndReadAsync(
            storage,
            operations,
            "orders.retention",
            clock.GetUtcNow().AddHours(2)
        );
        (
            await operations.RevokeAsync(
                _ScheduledRequest(stored.StorageId, view.ExpectedDueAt, "retention test"),
                AbortToken
            )
        )
            .Outcome.Should()
            .Be(InboxOperationOutcome.Applied);

        // Also create a young inbox audit
        await storage
            .GetInboxOperationsApi()
            .HoldAsync(
                new InboxOperationRequest(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    StatusName.Succeeded,
                    "young inbox",
                    _Authorization()
                ),
                AbortToken
            );

        // Age past operator retention cutoffs
        await AgeHistoryAsync(provider, TimeSpan.FromDays(40));
        var cutoffs = await storage.GetInboxHistoryRetentionCutoffsAsync(AbortToken);

        // Scheduled audit should be deleted, then scheduled receipt becomes eligible for deletion
        (await storage.DeleteExpiredInboxAuditsAsync(cutoffs, 10, AbortToken)).Should().BeGreaterThanOrEqualTo(1);
        (await storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 10, AbortToken)).Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    [Guarantee("MSG-DASH-02")]
    public async Task should_allow_exactly_one_action_when_concurrent_revoke_and_dispatch_now_race()
    {
        await using var provider = _CreateProvider();
        var (storage, operations, clock) = await _InitAsync(provider);
        var (stored, view) = await _StoreAndReadAsync(
            storage,
            operations,
            "orders.race",
            clock.GetUtcNow().AddHours(3)
        );

        var revokeTask = operations
            .RevokeAsync(_ScheduledRequest(stored.StorageId, view.ExpectedDueAt, "race revoke"), AbortToken)
            .AsTask();
        var dispatchTask = operations
            .DispatchNowAsync(_ScheduledRequest(stored.StorageId, view.ExpectedDueAt, "race dispatch"), AbortToken)
            .AsTask();

        var results = await Task.WhenAll(revokeTask, dispatchTask);
        results.Count(r => r.Outcome == InboxOperationOutcome.Applied).Should().Be(1);

        var other = results.Single(r => r.Outcome != InboxOperationOutcome.Applied);
        other.Outcome.Should().BeOneOf(InboxOperationOutcome.NotFound, InboxOperationOutcome.StateConflict);
    }

    [Fact]
    public async Task should_refuse_undefined_lane_on_scheduled_queries_even_when_empty()
    {
        await using var provider = _CreateProvider();
        var (_, operations, _) = await _InitAsync(provider);
        var invalidQuery = new ScheduledDeliveryQuery { Lane = (MessageLane)99 };

        var queryAct = async () => await operations.QueryAsync(invalidQuery, _Authorization(), AbortToken);
        var countAct = async () =>
            await operations.CountAsync(invalidQuery, _Authorization(), cancellationToken: AbortToken);

        await queryAct.Should().ThrowAsync<InvalidOperationException>();
        await countAct.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task should_return_empty_page_with_total_count_when_scheduled_page_offset_exceeds_int_max()
    {
        await using var provider = _CreateProvider();
        var (storage, operations, clock) = await _InitAsync(provider);
        var due = clock.GetUtcNow().AddHours(2);
        await _StoreScheduledAsync(storage, "orders.overflow.one", due, MessageLane.Bus);
        await _StoreScheduledAsync(storage, "orders.overflow.two", due.AddMinutes(1), MessageLane.Bus);

        var page = await operations.QueryAsync(
            new ScheduledDeliveryQuery { CurrentPage = 20_000_000, PageSize = 200 },
            _Authorization(),
            AbortToken
        );

        page.Items.Should().BeEmpty();
        page.TotalItems.Should().Be(2);
        page.Index.Should().Be(20_000_000);
        page.Size.Should().Be(200);
    }

    private static async Task<(
        IDataStorage Storage,
        IScheduledDeliveryOperationsApi Operations,
        TimeProvider Clock
    )> _InitAsync(ServiceProvider provider)
    {
        await provider.ApplyMessagingSchemaAsync(AbortToken);
        var storage = provider.GetRequiredService<IDataStorage>();
        return (storage, storage.GetScheduledDeliveryOperationsApi(), provider.GetRequiredService<TimeProvider>());
    }

    private static ValueTask<IndexPage<ScheduledDeliveryView>> _QueryByIdAsync(
        IScheduledDeliveryOperationsApi operations,
        Guid storageId
    ) => operations.QueryAsync(new ScheduledDeliveryQuery { StorageIds = [storageId] }, _Authorization(), AbortToken);

    private static async Task<(MediumMessage Stored, ScheduledDeliveryView View)> _StoreAndReadAsync(
        IDataStorage storage,
        IScheduledDeliveryOperationsApi operations,
        string messageName,
        DateTimeOffset due,
        MessageLane lane = MessageLane.Bus
    )
    {
        var stored = await _StoreScheduledAsync(storage, messageName, due, lane);
        var view = (await _QueryByIdAsync(operations, stored.StorageId)).Items.Single();
        return (stored, view);
    }

    private static ScheduledDeliveryOperationRequest _ScheduledRequest(
        Guid storageId,
        DateTimeOffset expectedDueAt,
        string reason,
        string actor = "scheduled-operator",
        Guid? operationId = null
    ) => new(operationId ?? Guid.NewGuid(), storageId, expectedDueAt, reason, _Authorization(actor));

    protected ServiceProvider _CreateProvider(TimeProvider? timeProvider = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (timeProvider is not null)
        {
            services.AddSingleton(timeProvider);
        }

        services.AddHeadlessMessaging(ConfigureStorage);
        return services.BuildServiceProvider();
    }

    protected static async ValueTask<MediumMessage> _StoreScheduledAsync(
        IDataStorage storage,
        string messageName,
        DateTimeOffset publishAt,
        MessageLane lane
    )
    {
        var origin = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = Guid.NewGuid().ToString(),
                [Headers.MessageName] = messageName,
            },
            "payload"
        );
        return await storage.StoreScheduledMessageAsync(
            messageName,
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Content = string.Empty,
                Lane = lane,
                Origin = origin,
            },
            publishAt,
            cancellationToken: default
        );
    }

    protected static OperatorAuthorizationContext _Authorization(string actor = "scheduled-operator") =>
        new(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, actor)], "test")));
}
