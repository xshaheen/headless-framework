// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public abstract partial class NotificationLedgerConformanceTests<TFixture>
{
    [Fact]
    public async Task should_keep_terminal_sends_when_retention_window_is_null()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var retention = provider.GetRequiredService<INotificationLedgerRetention>();
        var runner = provider.GetRequiredService<IRetentionRunner>();

        var eventId = $"evt-optin-{Guid.NewGuid():N}";
        var key = _Key("t-ret", eventId, NotificationChannels.Email, "user", "u-1");
        var inserted = await store.TryInsertAsync(
            new NotificationLedgerInsertRequest
            {
                Id = Guid.CreateVersion7(),
                Key = key,
                NotificationType = "orders.shipped",
                TemplateCode = "order_shipped",
                IsCritical = false,
                SendStatus = NotificationSendStatus.Denied,
                DenialReason = "opt_out",
            },
            null,
            AbortToken
        );

        await Fixture.ShiftUpdatedAtIntoPastAsync(inserted.SendId!.Value, TimeSpan.FromDays(60), AbortToken);

        var targets = await runner.ListTargetsAsync(AbortToken);
        targets
            .Should()
            .ContainSingle(static t =>
                string.Equals(t.Name, "notifications.sends", StringComparison.Ordinal) && !t.IsEnabled
            );

        var result = await retention.PurgeAsync(AbortToken);
        result.Should().Be(NotificationRetentionResult.Empty);
        (await store.GetByIdAsync(inserted.SendId.Value, AbortToken)).Should().NotBeNull();
    }

    [Fact]
    public async Task should_drain_expired_terminal_sends_in_bounded_batches_and_preserve_active_and_in_window_rows()
    {
        var skewedClock = new FakeTimeProvider(new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var provider = await BuildServicesAsync(setup =>
        {
            setup.ConfigureOptions(o =>
            {
                o.Retention.Window = TimeSpan.FromDays(7);
                o.Retention.BatchSize = 2;
                o.Retention.MaxBatchesPerRun = 2;
            });

            if (Fixture.IsRelational)
            {
                setup.Services.AddSingleton<TimeProvider>(skewedClock);
            }
        });

        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var retention = provider.GetRequiredService<INotificationLedgerRetention>();

        // Clear any aged terminal rows left by sibling tests sharing the relational fixture database.
        while ((await retention.PurgeAsync(AbortToken)).HasMore) { }

        var tenantId = $"t-ret-{Guid.NewGuid():N}";
        var eventId = $"evt-ret-{Guid.NewGuid():N}";

        // Create 5 old terminal sends across every final status.
        var oldIds = new List<(Guid Id, NotificationLedgerKey Key, string Token)>();
        var statuses = new[]
        {
            NotificationSendStatus.Sent,
            NotificationSendStatus.Failed,
            NotificationSendStatus.Unknown,
            NotificationSendStatus.Denied,
            NotificationSendStatus.Cancelled,
        };

        for (var i = 0; i < statuses.Length; i++)
        {
            var token = $"tok-old-{Guid.NewGuid():N}";
            var key = _Key(tenantId, eventId, NotificationChannels.Email, "user", $"old-{i}");
            var id = await _InsertWithStatusAsync(store, key, statuses[i], token);
            oldIds.Add((id, key, token));
        }

        // Create rows that MUST survive: Pending, Retrying, and actively leased Pending (created BEFORE aging so both
        // relational and InMemory fixtures age their UpdatedAt past the 7-day retention window).
        var pendingKey = _Key(tenantId, eventId, NotificationChannels.Email, "user", "pending-1");
        var pendingId = (await store.TryInsertAsync(_PendingInsert(pendingKey), null, AbortToken)).SendId!.Value;

        var retryingKey = _Key(tenantId, eventId, NotificationChannels.Email, "user", "retrying-1");
        var retryingId = await _InsertWithStatusAsync(store, retryingKey, NotificationSendStatus.Retrying, token: null);

        var leasedKey = _Key(tenantId, eventId, NotificationChannels.Email, "user", "leased-1");
        var leasedId = (await store.TryInsertAsync(_PendingInsert(leasedKey), null, AbortToken)).SendId!.Value;
        var claimed = await store.ClaimForSendAsync(leasedId, TimeSpan.FromDays(30), "worker-1", AbortToken);
        claimed.Status.Should().Be(NotificationClaimStatus.Claimed);

        // Age old terminal AND non-terminal/leased rows past the 7-day window.
        if (Fixture.IsRelational)
        {
            foreach (var (id, _, _) in oldIds)
            {
                await Fixture.ShiftUpdatedAtIntoPastAsync(id, TimeSpan.FromDays(10), AbortToken);
            }

            await Fixture.ShiftUpdatedAtIntoPastAsync(pendingId, TimeSpan.FromDays(20), AbortToken);
            await Fixture.ShiftUpdatedAtIntoPastAsync(retryingId, TimeSpan.FromDays(20), AbortToken);
            await Fixture.ShiftUpdatedAtIntoPastAsync(leasedId, TimeSpan.FromDays(20), AbortToken);
        }
        else
        {
            await Fixture.ShiftUpdatedAtIntoPastAsync(oldIds[0].Id, TimeSpan.FromDays(10), AbortToken);
        }

        var freshSentKey = _Key(tenantId, eventId, NotificationChannels.Email, "user", "fresh-sent");
        var freshSentId = await _InsertWithStatusAsync(store, freshSentKey, NotificationSendStatus.Sent, token: null);

        // Pass 1: BatchSize=2, MaxBatchesPerRun=2 -> deletes 4 of 5 old terminal rows.
        var pass1 = await retention.PurgeAsync(AbortToken);
        pass1.DeletedCount.Should().Be(4);
        pass1.BatchesExecuted.Should().Be(2);
        pass1.HasMore.Should().BeTrue();

        // Pass 2: deletes remaining 1 old terminal row.
        var pass2 = await retention.PurgeAsync(AbortToken);
        pass2.DeletedCount.Should().Be(1);
        pass2.BatchesExecuted.Should().Be(1);
        pass2.HasMore.Should().BeFalse();

        foreach (var (id, _, _) in oldIds)
        {
            (await store.GetByIdAsync(id, AbortToken)).Should().BeNull();
        }

        // Survivors intact (proving DB clock authority over +70y skewed FakeTimeProvider on relational).
        (await store.GetByIdAsync(pendingId, AbortToken)).Should().NotBeNull();
        (await store.GetByIdAsync(retryingId, AbortToken)).Should().NotBeNull();
        (await store.GetByIdAsync(leasedId, AbortToken)).Should().NotBeNull();
        (await store.GetByIdAsync(freshSentId, AbortToken)).Should().NotBeNull();

        // Re-dispatching a purged natural key inserts a new row, and late webhooks for purged tokens return NotFound.
        var redispatched = await store.TryInsertAsync(_PendingInsert(oldIds[0].Key), null, AbortToken);
        redispatched.Inserted.Should().BeTrue();

        var lateWebhook = await store.ApplyCallbackEventAsync(
            NotificationChannels.Email,
            new NotificationCallbackEvent
            {
                CallbackToken = oldIds[0].Token,
                TenantId = tenantId,
                DeliveryStatus = NotificationDeliveryStatus.Delivered,
            },
            AbortToken
        );
        lateWebhook.Outcome.Should().Be(NotificationCallbackOutcome.NotFound);
    }

    protected async Task RunConcurrentCallbacksAndPurgeAsync(ServiceProvider provider)
    {
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var retention = provider.GetRequiredService<INotificationLedgerRetention>();

        var tenantId = $"t-rcsi-{Guid.NewGuid():N}";
        var eventId = $"evt-rcsi-{Guid.NewGuid():N}";
        var liveTokens = new List<string>();

        for (var i = 0; i < 20; i++)
        {
            var token = $"tok-live-{Guid.NewGuid():N}";
            var key = _Key(tenantId, eventId, NotificationChannels.Email, "user", $"live-{i}");
            await _InsertWithStatusAsync(store, key, NotificationSendStatus.Sent, token);
            liveTokens.Add(token);
        }

        var agedIds = new List<Guid>(30);
        for (var i = 0; i < 30; i++)
        {
            var key = _Key(tenantId, eventId, NotificationChannels.Email, "user", $"aged-{i}");
            var id = await _InsertWithStatusAsync(store, key, NotificationSendStatus.Denied, token: null);
            await Fixture.ShiftUpdatedAtIntoPastAsync(id, TimeSpan.FromDays(14), AbortToken);
            agedIds.Add(id);
        }

        var callbackTask = Task.Run(
            async () =>
            {
                foreach (var token in liveTokens)
                {
                    var applied = await store.ApplyCallbackEventAsync(
                        NotificationChannels.Email,
                        new NotificationCallbackEvent
                        {
                            CallbackToken = token,
                            TenantId = tenantId,
                            DeliveryStatus = NotificationDeliveryStatus.Delivered,
                        },
                        AbortToken
                    );
                    applied.Outcome.Should().Be(NotificationCallbackOutcome.Applied);
                }
            },
            AbortToken
        );

        var purgeTask = retention.PurgeAsync(AbortToken).AsTask();
        await Task.WhenAll(callbackTask, purgeTask);

        // READPAST intentionally skips rows/pages transiently locked by concurrent callbacks; a follow-up pass after
        // callbacks settle must drain every remaining aged row without deadlocking or blocking callbacks.
        var totalDeleted = (await purgeTask).DeletedCount;
        var followUp = await retention.PurgeAsync(AbortToken);
        totalDeleted += followUp.DeletedCount;

        totalDeleted.Should().BeGreaterThanOrEqualTo(30);
        foreach (var id in agedIds)
        {
            (await store.GetByIdAsync(id, AbortToken)).Should().BeNull();
        }
    }

    private async Task<Guid> _InsertWithStatusAsync(
        INotificationLedgerStore store,
        NotificationLedgerKey key,
        NotificationSendStatus status,
        string? token
    )
    {
        if (status == NotificationSendStatus.Denied)
        {
            var denied = await store.TryInsertAsync(
                new NotificationLedgerInsertRequest
                {
                    Id = Guid.CreateVersion7(),
                    Key = key,
                    NotificationType = "orders.shipped",
                    TemplateCode = "order_shipped",
                    IsCritical = false,
                    SendStatus = NotificationSendStatus.Denied,
                    DenialReason = "policy_denied",
                    CallbackToken = token,
                },
                null,
                AbortToken
            );
            return denied.SendId!.Value;
        }

        var reference = _NewReference();
        var inserted = await store.TryInsertAsync(
            _PendingInsert(key, token) with
            {
                Reference = reference,
            },
            null,
            AbortToken
        );
        var id = inserted.SendId!.Value;

        if (status == NotificationSendStatus.Pending)
        {
            return id;
        }

        if (status == NotificationSendStatus.Cancelled)
        {
            (await store.CancelAsync(key.TenantId, reference, null, AbortToken)).CancelledCount.Should().Be(1);

            return id;
        }

        var claim = await store.ClaimForSendAsync(id, TimeSpan.FromMinutes(5), "worker-ret", AbortToken);
        claim.Status.Should().Be(NotificationClaimStatus.Claimed);

        var outcome = status switch
        {
            NotificationSendStatus.Sent => NotificationChannelSendResult.Sent($"prov-{id:N}"),
            NotificationSendStatus.Retrying => NotificationChannelSendResult.Retry("Transient", "retry"),
            NotificationSendStatus.Failed => NotificationChannelSendResult.Fail("Permanent", "failed"),
            _ => NotificationChannelSendResult.Unknown("Timeout", "unknown"),
        };

        var write = await store.CompleteSendAsync(
            id,
            claim.LeaseGeneration,
            outcome,
            canRetry: status == NotificationSendStatus.Retrying,
            AbortToken
        );
        write.Applied.Should().BeTrue();
        return id;
    }
}
