// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Transactions;
using Headless.Fencing;
using Headless.Hosting.Schema;
using Headless.Notifications;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Cross-provider conformance suite for <see cref="INotificationLedgerStore"/> and
/// <see cref="INotificationLedgerInspector"/> across InMemory, PostgreSQL, and SQL Server.
/// </summary>
public abstract partial class NotificationLedgerConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, INotificationLedgerFixture
{
    protected TFixture Fixture { get; } = fixture;

    protected async Task<ServiceProvider> BuildServicesAsync(Action<HeadlessNotificationsSetupBuilder>? extra = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessNotifications(setup =>
        {
            Fixture.ConfigureNotifications(setup);
            setup.UseMessagingDelivery();
            extra?.Invoke(setup);
        });

        var provider = services.BuildServiceProvider();

        if (Fixture.IsRelational)
        {
            await new SchemaRunner(provider.GetServices<SchemaContribution>()).ApplyAsync(AbortToken);
        }

        return provider;
    }

    [Fact]
    public async Task should_deduplicate_inserts_by_natural_key_across_tenants()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();

        var eventId = $"evt-{Guid.NewGuid():N}";
        var keyA = _Key("tenant-a", eventId, NotificationChannels.Email, "user", "u-1");
        var keyB = _Key("tenant-b", eventId, NotificationChannels.Email, "user", "u-1");

        var first = await store.TryInsertAsync(
            _PendingInsert(keyA, token: $"tok-{Guid.NewGuid():N}"),
            null,
            AbortToken
        );
        var duplicate = await store.TryInsertAsync(
            _PendingInsert(keyA, token: $"tok-{Guid.NewGuid():N}"),
            null,
            AbortToken
        );
        var otherTenant = await store.TryInsertAsync(
            _PendingInsert(keyB, token: $"tok-{Guid.NewGuid():N}"),
            null,
            AbortToken
        );

        first.Inserted.Should().BeTrue();
        first.SendId.Should().NotBeNull();
        duplicate.Inserted.Should().BeFalse();
        duplicate.SendId.Should().BeNull();
        otherTenant.Inserted.Should().BeTrue();

        var recordA = await inspector.GetByKeyAsync(
            "tenant-a",
            eventId,
            NotificationChannels.Email,
            "user",
            "u-1",
            AbortToken
        );
        recordA.Should().NotBeNull();
        recordA!.Id.Should().Be(first.SendId!.Value);
        recordA.SendStatus.Should().Be(NotificationSendStatus.Pending);
        recordA.DeliveryStatus.Should().Be(NotificationDeliveryStatus.None);
    }

    [Fact]
    public async Task should_keep_a_ledger_row_when_a_callers_transaction_scope_rolls_back()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var key = _Key("", $"evt-{Guid.NewGuid():N}", NotificationChannels.Email, "user", "u-1");
        NotificationLedgerInsertResult first;

        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            first = await store.TryInsertAsync(_PendingInsert(key), null, AbortToken);
        }

        var second = await store.TryInsertAsync(_PendingInsert(key), null, AbortToken);

        first.Inserted.Should().BeTrue();
        second.Inserted.Should().BeFalse("a second row would notify the recipient again");
    }

    [Fact]
    public async Task should_enforce_fenced_after_sweep_exclusion_and_refuse_stale_completion()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();

        var key = _Key("", $"evt-{Guid.NewGuid():N}", NotificationChannels.Sms, "user", "u-1");
        var inserted = await store.TryInsertAsync(_PendingInsert(key), null, AbortToken);
        var sendId = inserted.SendId!.Value;

        // First worker claims with a 2-minute lease.
        var claim1 = await store.ClaimForSendAsync(sendId, TimeSpan.FromMinutes(2), "worker-a", AbortToken);
        claim1.Status.Should().Be(NotificationClaimStatus.Claimed);
        claim1.AttemptCount.Should().Be(1);
        claim1.LeaseGeneration.Should().BePositive();

        // Concurrent worker sees Held while the lease is live — including same-holder re-claims on the same host.
        var heldSameHolder = await store.ClaimForSendAsync(sendId, TimeSpan.FromMinutes(2), "worker-a", AbortToken);
        heldSameHolder.Status.Should().Be(NotificationClaimStatus.Held);

        var held = await store.ClaimForSendAsync(sendId, TimeSpan.FromMinutes(2), "worker-b", AbortToken);
        held.Status.Should().Be(NotificationClaimStatus.Held);

        // Advance lease past expiry: AfterSweep MUST refuse takeover (never re-send!) and return ExpiredLease.
        await Fixture.ShiftLeaseIntoPastAsync(sendId, TimeSpan.FromMinutes(5), AbortToken);
        var expired = await store.ClaimForSendAsync(sendId, TimeSpan.FromMinutes(2), "worker-b", AbortToken);
        expired.Status.Should().Be(NotificationClaimStatus.ExpiredLease);

        // Sweep marks the expired active lease Abandoned + Unknown.
        var swept = await store.SweepAbandonedAsync(TimeSpan.FromHours(1), batchSize: 50, AbortToken);
        swept.ExpiredLeasesMarkedUnknown.Should().BeGreaterThanOrEqualTo(1);

        var afterSweep = await inspector.GetByIdAsync(sendId, AbortToken);
        afterSweep.Should().NotBeNull();
        afterSweep!.SendStatus.Should().Be(NotificationSendStatus.Unknown);
        afterSweep.LeaseState.Should().Be(RowLeaseState.Abandoned);

        // Late worker-a completion with superseded generation is refused by the fence.
        var lateWrite = await store.CompleteSendAsync(
            sendId,
            claim1.LeaseGeneration,
            NotificationChannelSendResult.Sent("provider-late-1"),
            canRetry: false,
            AbortToken
        );
        lateWrite.Applied.Should().BeFalse();

        var finalRecord = await inspector.GetByIdAsync(sendId, AbortToken);
        finalRecord!.SendStatus.Should().Be(NotificationSendStatus.Unknown);
        finalRecord.ProviderMessageId.Should().BeNull();
    }

    [Fact]
    public async Task should_release_for_retry_and_then_settle_as_sent()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();

        var key = _Key("", $"evt-{Guid.NewGuid():N}", NotificationChannels.Email, "user", "u-retry");
        var sendId = (await store.TryInsertAsync(_PendingInsert(key), null, AbortToken)).SendId!.Value;

        var claim1 = await store.ClaimForSendAsync(sendId, TimeSpan.FromMinutes(2), "worker-a", AbortToken);
        claim1.Status.Should().Be(NotificationClaimStatus.Claimed);
        claim1.AttemptCount.Should().Be(1);

        var retryWrite = await store.CompleteSendAsync(
            sendId,
            claim1.LeaseGeneration,
            NotificationChannelSendResult.Retry("Transient", "Connection refused"),
            canRetry: true,
            AbortToken
        );
        retryWrite.Applied.Should().BeTrue();

        var retryingRecord = await inspector.GetByIdAsync(sendId, AbortToken);
        retryingRecord!.SendStatus.Should().Be(NotificationSendStatus.Retrying);
        retryingRecord.LeaseState.Should().Be(RowLeaseState.Released);

        // Second attempt claims with a strictly greater generation and settles as Sent.
        var claim2 = await store.ClaimForSendAsync(sendId, TimeSpan.FromMinutes(2), "worker-b", AbortToken);
        claim2.Status.Should().Be(NotificationClaimStatus.Claimed);
        claim2.AttemptCount.Should().Be(2);
        claim2.LeaseGeneration.Should().BeGreaterThan(claim1.LeaseGeneration);

        var sentWrite = await store.CompleteSendAsync(
            sendId,
            claim2.LeaseGeneration,
            NotificationChannelSendResult.Sent($"msg-{Guid.NewGuid():N}"),
            canRetry: false,
            AbortToken
        );
        sentWrite.Applied.Should().BeTrue();

        // Redelivery after Sent sees AlreadyTerminal.
        var redelivered = await store.ClaimForSendAsync(sendId, TimeSpan.FromMinutes(2), "worker-c", AbortToken);
        redelivered.Status.Should().Be(NotificationClaimStatus.AlreadyTerminal);
        redelivered.CurrentSendStatus.Should().Be(NotificationSendStatus.Sent);
    }

    [Fact]
    public async Task should_hand_a_claim_the_stored_send_and_record_a_denial_at_send_time()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();

        var full = _PendingInsert(
            _Key("t-claim", $"evt-{Guid.NewGuid():N}", NotificationChannels.Sms, "user", "u-full"),
            token: $"tok-{Guid.NewGuid():N}"
        ) with
        {
            Locale = "ar-EG",
            SenderName = "otp",
            IsCritical = true,
        };
        var bare = _PendingInsert(_Key("", $"evt-{Guid.NewGuid():N}", NotificationChannels.Email, "user", "u-bare"));
        await store.TryInsertAsync(full, null, AbortToken);
        await store.TryInsertAsync(bare, null, AbortToken);

        var claim = await store.ClaimForSendAsync(full.Id, TimeSpan.FromMinutes(2), "worker-a", AbortToken);
        claim
            .Send.Should()
            .Be(
                new NotificationClaimedSend
                {
                    Key = full.Key,
                    NotificationType = full.NotificationType,
                    TemplateCode = full.TemplateCode,
                    Locale = "ar-EG",
                    CallbackToken = full.CallbackToken,
                    SenderName = "otp",
                    IsCritical = true,
                }
            );

        // Only a claim may send, so a refused one carries no row.
        var held = await store.ClaimForSendAsync(full.Id, TimeSpan.FromMinutes(2), "worker-b", AbortToken);
        held.Status.Should().Be(NotificationClaimStatus.Held);
        held.Send.Should().BeNull();

        var bareClaim = await store.ClaimForSendAsync(bare.Id, TimeSpan.FromMinutes(2), "worker-a", AbortToken);
        bareClaim
            .Send.Should()
            .Be(
                new NotificationClaimedSend
                {
                    Key = bare.Key,
                    NotificationType = bare.NotificationType,
                    TemplateCode = bare.TemplateCode,
                    IsCritical = false,
                }
            );

        var denied = await store.CompleteSendAsync(
            full.Id,
            claim.LeaseGeneration,
            NotificationChannelSendResult.Deny("recipient_not_found"),
            canRetry: false,
            AbortToken
        );
        denied.Applied.Should().BeTrue();

        var record = await inspector.GetByIdAsync(full.Id, AbortToken);
        record!.SendStatus.Should().Be(NotificationSendStatus.Denied);
        record.DenialReason.Should().Be("recipient_not_found");
        record.FailureKind.Should().BeNull();
        record.SentAt.Should().BeNull();
        record.SenderName.Should().Be("otp");
        record.IsCritical.Should().BeTrue();
        record.LeaseState.Should().Be(RowLeaseState.Settled);

        var redelivered = await store.ClaimForSendAsync(full.Id, TimeSpan.FromMinutes(2), "worker-c", AbortToken);
        redelivered.Status.Should().Be(NotificationClaimStatus.AlreadyTerminal);
        redelivered.CurrentSendStatus.Should().Be(NotificationSendStatus.Denied);
    }

    [Fact]
    public async Task should_sweep_idle_abandoned_pending_rows_as_failed()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();

        var key = _Key("", $"evt-{Guid.NewGuid():N}", NotificationChannels.Push, "user", "u-idle");
        var sendId = (await store.TryInsertAsync(_PendingInsert(key), null, AbortToken)).SendId!.Value;

        await Fixture.ShiftDueAtIntoPastAsync(sendId, TimeSpan.FromHours(2), AbortToken);

        var swept = await store.SweepAbandonedAsync(TimeSpan.FromHours(1), batchSize: 50, AbortToken);
        swept.AbandonedPendingMarkedFailed.Should().BeGreaterThanOrEqualTo(1);

        var record = await inspector.GetByIdAsync(sendId, AbortToken);
        record!.SendStatus.Should().Be(NotificationSendStatus.Failed);
        record.FailureKind.Should().Be("Abandoned");
    }

    [Fact]
    public async Task should_advance_delivery_status_monotonically_and_accept_repeated_callbacks_idempotently()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();

        var token = $"cb-{Guid.NewGuid():N}";
        var providerMsgId = $"sm-{Guid.NewGuid():N}";
        var key = _Key("t1", $"evt-{Guid.NewGuid():N}", NotificationChannels.Sms, "user", "u-cb");
        var sendId = (await store.TryInsertAsync(_PendingInsert(key, token), null, AbortToken)).SendId!.Value;

        // First callback arrives via callback token and binds provider_message_id.
        var first = await store.ApplyCallbackEventAsync(
            NotificationChannels.Sms,
            new NotificationCallbackEvent
            {
                CallbackToken = token,
                ProviderMessageId = providerMsgId,
                DeliveryStatus = NotificationDeliveryStatus.Delivered,
            },
            AbortToken
        );
        first.Outcome.Should().Be(NotificationCallbackOutcome.Applied);
        first.SendId.Should().Be(sendId);
        first.PreviousStatus.Should().Be(NotificationDeliveryStatus.None);
        first.CurrentStatus.Should().Be(NotificationDeliveryStatus.Delivered);

        // Repeated callback carrying the same provider_message_id MUST NOT fail and returns AlreadyAtOrBeyond.
        var repeated = await store.ApplyCallbackEventAsync(
            NotificationChannels.Sms,
            new NotificationCallbackEvent
            {
                CallbackToken = token,
                ProviderMessageId = providerMsgId,
                DeliveryStatus = NotificationDeliveryStatus.Delivered,
            },
            AbortToken
        );
        repeated.Outcome.Should().Be(NotificationCallbackOutcome.AlreadyAtOrBeyond);
        repeated.CurrentStatus.Should().Be(NotificationDeliveryStatus.Delivered);

        // Out-of-order regression (Sent after Delivered) looked up by provider_message_id MUST be ignored.
        var regressed = await store.ApplyCallbackEventAsync(
            NotificationChannels.Sms,
            new NotificationCallbackEvent
            {
                TenantId = "t1",
                ProviderMessageId = providerMsgId,
                DeliveryStatus = NotificationDeliveryStatus.Sent,
            },
            AbortToken
        );
        regressed.Outcome.Should().Be(NotificationCallbackOutcome.AlreadyAtOrBeyond);
        regressed.CurrentStatus.Should().Be(NotificationDeliveryStatus.Delivered);

        // Cross-tenant and cross-channel callback lookups MUST return NotFound without mutating t1's row.
        var wrongTenantById = await store.ApplyCallbackEventAsync(
            NotificationChannels.Sms,
            new NotificationCallbackEvent
            {
                TenantId = "t2",
                ProviderMessageId = providerMsgId,
                DeliveryStatus = NotificationDeliveryStatus.Opened,
            },
            AbortToken
        );
        wrongTenantById.Outcome.Should().Be(NotificationCallbackOutcome.NotFound);

        var wrongChannelByToken = await store.ApplyCallbackEventAsync(
            NotificationChannels.Email,
            new NotificationCallbackEvent { CallbackToken = token, DeliveryStatus = NotificationDeliveryStatus.Opened },
            AbortToken
        );
        wrongChannelByToken.Outcome.Should().Be(NotificationCallbackOutcome.NotFound);

        var wrongTenantByToken = await store.ApplyCallbackEventAsync(
            NotificationChannels.Sms,
            new NotificationCallbackEvent
            {
                TenantId = "t2",
                CallbackToken = token,
                DeliveryStatus = NotificationDeliveryStatus.Opened,
            },
            AbortToken
        );
        wrongTenantByToken.Outcome.Should().Be(NotificationCallbackOutcome.NotFound);

        var record = await inspector.GetByIdAsync(sendId, AbortToken);
        record!.DeliveryStatus.Should().Be(NotificationDeliveryStatus.Delivered);
        record.ProviderMessageId.Should().Be(providerMsgId);
        record.DeliveredAt.Should().NotBeNull();
    }

    [Fact]
    public async Task should_not_stamp_delivered_at_when_out_of_order_delivered_callback_binds_provider_id_on_failed_send()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();

        var token = $"cb-ooo-{Guid.NewGuid():N}";
        var providerMsgId = $"pm-ooo-{Guid.NewGuid():N}";
        var key = _Key("t1", $"evt-{Guid.NewGuid():N}", NotificationChannels.Email, "user", "u-ooo");
        var sendId = (await store.TryInsertAsync(_PendingInsert(key, token), null, AbortToken)).SendId!.Value;

        // First callback marks the delivery Failed without a ProviderMessageId.
        var failed = await store.ApplyCallbackEventAsync(
            NotificationChannels.Email,
            new NotificationCallbackEvent { CallbackToken = token, DeliveryStatus = NotificationDeliveryStatus.Failed },
            AbortToken
        );
        failed.Outcome.Should().Be(NotificationCallbackOutcome.Applied);
        failed.CurrentStatus.Should().Be(NotificationDeliveryStatus.Failed);

        // Late out-of-order Delivered callback binds ProviderMessageId without advancing status or stamping DeliveredAt.
        var lateDelivered = await store.ApplyCallbackEventAsync(
            NotificationChannels.Email,
            new NotificationCallbackEvent
            {
                CallbackToken = token,
                ProviderMessageId = providerMsgId,
                DeliveryStatus = NotificationDeliveryStatus.Delivered,
                OccurredAt = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero),
            },
            AbortToken
        );
        lateDelivered.Outcome.Should().Be(NotificationCallbackOutcome.AlreadyAtOrBeyond);
        lateDelivered.CurrentStatus.Should().Be(NotificationDeliveryStatus.Failed);

        var record = await inspector.GetByIdAsync(sendId, AbortToken);
        record!.DeliveryStatus.Should().Be(NotificationDeliveryStatus.Failed);
        record.ProviderMessageId.Should().Be(providerMsgId);
        record.DeliveredAt.Should().BeNull();
    }

    [Fact]
    public async Task should_reject_duplicate_provider_message_id_on_complete_send_without_hijacking_callbacks()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();

        var dupProviderId = $"dup-{Guid.NewGuid():N}";
        var key1 = _Key("t-dup", $"evt-{Guid.NewGuid():N}", NotificationChannels.Sms, "user", "u-1");
        var key2 = _Key("t-dup", $"evt-{Guid.NewGuid():N}", NotificationChannels.Sms, "user", "u-2");

        var sendId1 = (await store.TryInsertAsync(_PendingInsert(key1), null, AbortToken)).SendId!.Value;
        var sendId2 = (await store.TryInsertAsync(_PendingInsert(key2), null, AbortToken)).SendId!.Value;

        var claim1 = await store.ClaimForSendAsync(sendId1, TimeSpan.FromMinutes(2), "worker-a", AbortToken);
        (
            await store.CompleteSendAsync(
                sendId1,
                claim1.LeaseGeneration,
                NotificationChannelSendResult.Sent(dupProviderId),
                canRetry: false,
                AbortToken
            )
        )
            .Applied.Should()
            .BeTrue();

        var claim2 = await store.ClaimForSendAsync(sendId2, TimeSpan.FromMinutes(2), "worker-a", AbortToken);
        var duplicateComplete = async () =>
            await store.CompleteSendAsync(
                sendId2,
                claim2.LeaseGeneration,
                NotificationChannelSendResult.Sent(dupProviderId),
                canRetry: false,
                AbortToken
            );

        await duplicateComplete.Should().ThrowAsync<Exception>();

        // The second row must remain unmutated (still Pending with its active lease) and callbacks must still route
        // to the first send.
        var second = await inspector.GetByIdAsync(sendId2, AbortToken);
        second!.SendStatus.Should().Be(NotificationSendStatus.Pending);
        second.ProviderMessageId.Should().BeNull();

        var callback = await store.ApplyCallbackEventAsync(
            NotificationChannels.Sms,
            new NotificationCallbackEvent
            {
                TenantId = "t-dup",
                ProviderMessageId = dupProviderId,
                DeliveryStatus = NotificationDeliveryStatus.Delivered,
            },
            AbortToken
        );
        callback.Outcome.Should().Be(NotificationCallbackOutcome.Applied);
        callback.SendId.Should().Be(sendId1);
    }

    [Fact]
    public async Task should_delete_only_unclaimed_pending_row_on_try_delete_unclaimed_pending()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();

        var pendingKey = _Key("t-comp", $"evt-{Guid.NewGuid():N}", NotificationChannels.Email, "user", "u-pending");
        var pendingId = (await store.TryInsertAsync(_PendingInsert(pendingKey), null, AbortToken)).SendId!.Value;

        // Unclaimed Pending row is deleted and its natural key is freed.
        (await store.TryDeleteUnclaimedPendingAsync(pendingId, AbortToken)).Should().BeTrue();
        (await inspector.GetByIdAsync(pendingId, AbortToken)).Should().BeNull();
        (await store.TryInsertAsync(_PendingInsert(pendingKey), null, AbortToken)).Inserted.Should().BeTrue();

        // Claimed row (Active lease / AttemptCount > 0) MUST NOT be deleted.
        var claimedKey = _Key("t-comp", $"evt-{Guid.NewGuid():N}", NotificationChannels.Email, "user", "u-claimed");
        var claimedId = (await store.TryInsertAsync(_PendingInsert(claimedKey), null, AbortToken)).SendId!.Value;
        var claim = await store.ClaimForSendAsync(claimedId, TimeSpan.FromMinutes(2), "worker-1", AbortToken);
        claim.Status.Should().Be(NotificationClaimStatus.Claimed);

        (await store.TryDeleteUnclaimedPendingAsync(claimedId, AbortToken)).Should().BeFalse();
        (await inspector.GetByIdAsync(claimedId, AbortToken)).Should().NotBeNull();
    }

    [Fact]
    public async Task should_expire_unclaimed_past_deadline_rows_and_refuse_non_portable_lease_holders()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();

        var eventId = $"evt-exp-{Guid.NewGuid():N}";
        var key = _Key("t-exp", eventId, NotificationChannels.Email, "user", "u-1");
        var inserted = await store.TryInsertAsync(
            new NotificationLedgerInsertRequest
            {
                Id = Guid.CreateVersion7(),
                Key = key,
                NotificationType = "auth.otp",
                TemplateCode = "otp",
                IsCritical = false,
                SendStatus = NotificationSendStatus.Pending,
                ExpiresAt = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
            },
            null,
            AbortToken
        );
        var sendId = inserted.SendId!.Value;

        // Non-portable lease holder must be refused before any statement runs.
        var badHolder = async () =>
            await store.ClaimForSendAsync(sendId, TimeSpan.FromMinutes(2), " worker-padded ", AbortToken);
        await badHolder.Should().ThrowAsync<ArgumentException>();

        // Expired unclaimed row returns ExpiredBeforeSend and transitions to Failed.
        var claim = await store.ClaimForSendAsync(sendId, TimeSpan.FromMinutes(2), "worker-exp", AbortToken);
        claim.Status.Should().Be(NotificationClaimStatus.ExpiredBeforeSend);

        var record = await inspector.GetByIdAsync(sendId, AbortToken);
        record!.SendStatus.Should().Be(NotificationSendStatus.Failed);
        record.FailureKind.Should().Be("Expired");

        // Second expired row swept by SweepAbandonedAsync marks Failed without needing a claim.
        var key2 = _Key("t-exp", eventId, NotificationChannels.Sms, "user", "u-2");
        var inserted2 = await store.TryInsertAsync(
            new NotificationLedgerInsertRequest
            {
                Id = Guid.CreateVersion7(),
                Key = key2,
                NotificationType = "auth.otp",
                TemplateCode = "otp",
                IsCritical = false,
                SendStatus = NotificationSendStatus.Pending,
                ExpiresAt = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
            },
            null,
            AbortToken
        );

        var swept = await store.SweepAbandonedAsync(TimeSpan.FromHours(1), batchSize: 50, AbortToken);
        swept.AbandonedPendingMarkedFailed.Should().BeGreaterThanOrEqualTo(1);
        (await inspector.GetByIdAsync(inserted2.SendId!.Value, AbortToken))!
            .SendStatus.Should()
            .Be(NotificationSendStatus.Failed);
    }

    [Fact]
    public async Task should_rollback_enlisted_inserts_when_unit_of_work_rolls_back()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();
        var uowFactory = provider.GetRequiredService<IUnitOfWorkFactory>();

        var eventId = $"evt-uow-{Guid.NewGuid():N}";
        var key = _Key("", eventId, NotificationChannels.Email, "user", "u-rollback");

        await Fixture.RunEnlistableAsync(
            uowFactory,
            async unit =>
            {
                var inserted = await store.TryInsertAsync(_PendingInsert(key), unit, AbortToken);
                inserted.Inserted.Should().BeTrue();
                await unit.RollbackAsync();
            },
            AbortToken
        );

        var afterRollback = await inspector.GetByKeyAsync(
            null,
            eventId,
            NotificationChannels.Email,
            "user",
            "u-rollback",
            AbortToken
        );
        afterRollback.Should().BeNull();
    }

    [Fact]
    public async Task should_report_how_long_ago_a_claimed_send_was_due()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var key = _Key("t-age", $"evt-{Guid.NewGuid():N}", NotificationChannels.Email, "user", "u-age");
        var inserted = await store.TryInsertAsync(_PendingInsert(key), null, AbortToken);
        await Fixture.ShiftDueAtIntoPastAsync(inserted.SendId!.Value, TimeSpan.FromHours(3), AbortToken);

        var claim = await store.ClaimForSendAsync(
            inserted.SendId.Value,
            TimeSpan.FromMinutes(2),
            "worker-a",
            AbortToken
        );

        claim.Status.Should().Be(NotificationClaimStatus.Claimed);
        claim.SinceDue.Should().BeCloseTo(TimeSpan.FromHours(3), TimeSpan.FromMinutes(5));
        claim.ExpiresIn.Should().BeNull();
    }

    [Fact]
    public async Task should_report_how_long_a_claimed_send_has_left_before_it_expires()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();
        var key = _Key("t-left", $"evt-{Guid.NewGuid():N}", NotificationChannels.Email, "user", "u-left");
        var expiresAt = new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var inserted = await store.TryInsertAsync(_PendingInsert(key) with { ExpiresAt = expiresAt }, null, AbortToken);

        var claim = await store.ClaimForSendAsync(
            inserted.SendId!.Value,
            TimeSpan.FromMinutes(2),
            "worker-a",
            AbortToken
        );

        // The claim stamps the row with the same store clock, so no other clock enters the comparison.
        var record = await inspector.GetByIdAsync(inserted.SendId.Value, AbortToken);
        claim.ExpiresIn.Should().NotBeNull();
        claim.ExpiresIn!.Value.Should().BeCloseTo(expiresAt - record!.UpdatedAt, TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task should_count_only_the_status_a_query_asks_for()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();
        var eventId = $"evt-{Guid.NewGuid():N}";

        foreach (
            var (recipientId, status) in new[]
            {
                ("u-1", NotificationSendStatus.Pending),
                ("u-2", NotificationSendStatus.Denied),
                ("u-3", NotificationSendStatus.Denied),
                ("u-4", NotificationSendStatus.Cancelled),
            }
        )
        {
            var key = _Key("t-count", eventId, NotificationChannels.Email, "user", recipientId);
            await _InsertWithStatusAsync(store, key, status, token: null);
        }

        var query = new NotificationLedgerQuery { Tenant = NotificationTenantFilter.Of("t-count"), EventId = eventId };
        var every = await inspector.CountAsync(query, AbortToken);
        var denied = await inspector.CountAsync(query with { SendStatus = NotificationSendStatus.Denied }, AbortToken);

        every.Pending.Should().Be(new NotificationLedgerCount(1, Capped: false));
        every.Denied.Should().Be(new NotificationLedgerCount(2, Capped: false));
        every.Cancelled.Should().Be(new NotificationLedgerCount(1, Capped: false));
        every.Total.Should().Be(new NotificationLedgerCount(4, Capped: false));
        denied.Denied.Should().Be(new NotificationLedgerCount(2, Capped: false));
        denied.Total.Should().Be(new NotificationLedgerCount(2, Capped: false));

        var cancelledOnly = query with { SendStatus = NotificationSendStatus.Cancelled };
        (await inspector.CountAsync(cancelledOnly, AbortToken))
            .Total.Should()
            .Be(new NotificationLedgerCount(1, Capped: false));
        var listed = await inspector.ListAsync(cancelledOnly, after: null, pageSize: 10, AbortToken);
        listed.Items.Should().ContainSingle().Which.RecipientId.Should().Be("u-4");
    }

    [Fact]
    public async Task should_list_with_keyset_pagination_and_count_by_status()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();

        var eventId = $"evt-page-{Guid.NewGuid():N}";

        for (var i = 0; i < 3; i++)
        {
            var key = _Key("t-page", eventId, NotificationChannels.Email, "user", $"u-{i}");
            await store.TryInsertAsync(_PendingInsert(key), null, AbortToken);
        }

        var deniedKey = _Key("t-page", eventId, NotificationChannels.Sms, "user", "u-denied");
        await store.TryInsertAsync(
            new NotificationLedgerInsertRequest
            {
                Id = Guid.CreateVersion7(),
                Key = deniedKey,
                NotificationType = "orders.shipped",
                TemplateCode = "order_shipped",
                IsCritical = false,
                SendStatus = NotificationSendStatus.Denied,
                DenialReason = "preference_disabled",
            },
            null,
            AbortToken
        );

        var query = new NotificationLedgerQuery { Tenant = NotificationTenantFilter.Of("t-page"), EventId = eventId };
        var page1 = await inspector.ListAsync(query, after: null, pageSize: 2, AbortToken);
        page1.Items.Should().HaveCount(2);
        page1.Next.Should().NotBeNull();

        var page2 = await inspector.ListAsync(query, after: page1.Next, pageSize: 2, AbortToken);
        page2.Items.Should().HaveCount(2);
        page2.Next.Should().BeNull();

        var allIds = page1.Items.Concat(page2.Items).Select(static r => r.Id).Distinct().ToList();
        allIds.Should().HaveCount(4);

        var counts = await inspector.CountAsync(query, AbortToken);
        counts.Pending.Count.Should().Be(3);
        counts.Denied.Count.Should().Be(1);
        counts.Total.Count.Should().Be(4);
    }

    private static NotificationLedgerKey _Key(
        string tenantId,
        string eventId,
        string channel,
        string recipientKind,
        string recipientId
    ) =>
        new()
        {
            TenantId = tenantId,
            EventId = eventId,
            Channel = channel,
            RecipientKind = recipientKind,
            RecipientId = recipientId,
        };

    private static NotificationLedgerInsertRequest _PendingInsert(NotificationLedgerKey key, string? token = null) =>
        new()
        {
            Id = Guid.CreateVersion7(),
            Key = key,
            NotificationType = "orders.shipped",
            TemplateCode = "order_shipped",
            IsCritical = false,
            SendStatus = NotificationSendStatus.Pending,
            CallbackToken = token,
        };
}
