// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Notifications;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public abstract partial class NotificationLedgerConformanceTests<TFixture>
{
    [Fact]
    public async Task should_list_a_send_and_its_resends_by_reference_newest_first()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();
        var reference = new NotificationReference("receipt", $"r-{Guid.NewGuid():N}");

        var ids = new List<Guid>();
        foreach (var eventId in new[] { "original", "resend-1", "resend-2" })
        {
            ids.Add(await insertAsync("t-ref", $"{reference.Id}:{eventId}", reference));
        }

        var otherTenant = await insertAsync("t-ref-other", $"{reference.Id}:original", reference);
        await insertAsync("t-ref", $"{reference.Id}:kind", reference with { Kind = "invoice" });
        await insertAsync("t-ref", $"{reference.Id}:case", reference with { Id = reference.Id.ToUpperInvariant() });
        await insertAsync("t-ref", $"{reference.Id}:none", reference: null);

        var query = new NotificationLedgerQuery
        {
            Tenant = NotificationTenantFilter.Of("t-ref"),
            Reference = reference,
        };
        var first = await inspector.ListAsync(query, after: null, pageSize: 2, AbortToken);
        var second = await inspector.ListAsync(query, first.Next, pageSize: 2, AbortToken);

        var listed = first.Items.Concat(second.Items).ToList();
        listed.Select(static record => record.Id).Should().BeEquivalentTo(ids);
        listed.Should().OnlyContain(record => record.Reference == reference);
        listed
            .Should()
            .BeInDescendingOrder(static record => record.CreatedAt, "the newest resend answers what happened last");
        second.Next.Should().BeNull();
        (await inspector.CountAsync(query, AbortToken)).Total.Count.Should().Be(3);

        var everyTenant = await inspector.ListAsync(
            new NotificationLedgerQuery { Reference = reference },
            after: null,
            pageSize: 10,
            AbortToken
        );
        everyTenant.Items.Select(static record => record.Id).Should().BeEquivalentTo([.. ids, otherTenant]);

        async Task<Guid> insertAsync(string tenantId, string eventId, NotificationReference? reference)
        {
            var key = _Key(tenantId, eventId, NotificationChannels.Email, "user", "u-ref");
            var inserted = await store.TryInsertAsync(
                _PendingInsert(key) with
                {
                    Reference = reference,
                },
                null,
                AbortToken
            );

            return inserted.SendId!.Value;
        }
    }

    [Fact]
    public async Task should_bound_a_query_by_creation_time_with_an_inclusive_start_and_an_exclusive_end()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();
        var eventId = $"evt-range-{Guid.NewGuid():N}";
        var key = _Key("t-range", eventId, NotificationChannels.Email, "user", "u-range");
        var sendId = (await store.TryInsertAsync(_PendingInsert(key), null, AbortToken)).SendId!.Value;
        var createdAt = (await inspector.GetByIdAsync(sendId, AbortToken))!.CreatedAt;

        // An offset other than UTC names the same instant and must bind on every provider.
        var createdAtInCairo = createdAt.ToOffset(TimeSpan.FromHours(2));

        (await countAsync(from: createdAtInCairo, before: null)).Should().Be(1);
        (await countAsync(from: createdAtInCairo.AddSeconds(1), before: null)).Should().Be(0);
        (await countAsync(from: null, before: createdAtInCairo)).Should().Be(0);
        (await countAsync(from: null, before: createdAtInCairo.AddSeconds(1))).Should().Be(1);

        async Task<long> countAsync(DateTimeOffset? from, DateTimeOffset? before)
        {
            var query = new NotificationLedgerQuery
            {
                EventId = eventId,
                CreatedFrom = from,
                CreatedBefore = before,
            };
            var page = await inspector.ListAsync(query, after: null, pageSize: 10, AbortToken);
            var counts = await inspector.CountAsync(query, AbortToken);
            counts.Total.Count.Should().Be(page.Items.Count);

            return counts.Total.Count;
        }
    }

    [Fact]
    public async Task should_keep_the_first_reference_when_a_duplicate_names_another()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();
        var key = _Key("", $"evt-{Guid.NewGuid():N}", NotificationChannels.Email, "user", "u-dup-ref");
        var first = new NotificationReference("receipt", "first");

        var inserted = await store.TryInsertAsync(_PendingInsert(key) with { Reference = first }, null, AbortToken);
        var duplicate = await store.TryInsertAsync(
            _PendingInsert(key) with
            {
                Reference = new NotificationReference("receipt", "second"),
            },
            null,
            AbortToken
        );

        duplicate.Inserted.Should().BeFalse();
        (await inspector.GetByIdAsync(inserted.SendId!.Value, AbortToken))!.Reference.Should().Be(first);
    }

    [Fact]
    public async Task should_store_the_code_of_the_last_failure_and_clear_it_when_the_send_succeeds()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();
        var key = _Key("", $"evt-{Guid.NewGuid():N}", NotificationChannels.Email, "user", "u-code");
        var reference = new NotificationReference("receipt", "42");
        var sendId = (await store.TryInsertAsync(_PendingInsert(key) with { Reference = reference }, null, AbortToken))
            .SendId!
            .Value;

        var failing = await store.ClaimForSendAsync(sendId, TimeSpan.FromMinutes(2), "worker-a", AbortToken);
        failing.Send!.Reference.Should().Be(reference);
        await store.CompleteSendAsync(
            sendId,
            failing.LeaseGeneration,
            NotificationChannelSendResult.Retry("RateLimited", "Limited.", failureCode: "429"),
            canRetry: true,
            AbortToken
        );
        (await inspector.GetByIdAsync(sendId, AbortToken))!.FailureCode.Should().Be("429");

        var succeeding = await store.ClaimForSendAsync(sendId, TimeSpan.FromMinutes(2), "worker-a", AbortToken);
        await store.CompleteSendAsync(
            sendId,
            succeeding.LeaseGeneration,
            NotificationChannelSendResult.Sent($"msg-{Guid.NewGuid():N}"),
            canRetry: false,
            AbortToken
        );
        (await inspector.GetByIdAsync(sendId, AbortToken))!.FailureCode.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_clear_the_code_of_an_earlier_attempt_when_the_sweep_ends_the_send(bool leaseExpired)
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();
        var key = _Key("", $"evt-{Guid.NewGuid():N}", NotificationChannels.Email, "user", "u-sweep-code");
        var sendId = (await store.TryInsertAsync(_PendingInsert(key), null, AbortToken)).SendId!.Value;
        var claim = await store.ClaimForSendAsync(sendId, TimeSpan.FromMinutes(2), "worker-a", AbortToken);
        await store.CompleteSendAsync(
            sendId,
            claim.LeaseGeneration,
            NotificationChannelSendResult.Retry("RateLimited", "Limited.", failureCode: "429"),
            canRetry: true,
            AbortToken
        );

        if (leaseExpired)
        {
            await store.ClaimForSendAsync(sendId, TimeSpan.FromMinutes(2), "worker-a", AbortToken);
            await Fixture.ShiftLeaseIntoPastAsync(sendId, TimeSpan.FromMinutes(5), AbortToken);
        }
        else
        {
            await Fixture.ShiftUpdatedAtIntoPastAsync(sendId, TimeSpan.FromHours(2), AbortToken);
        }

        await store.SweepAbandonedAsync(TimeSpan.FromHours(1), batchSize: 50, AbortToken);

        var record = await inspector.GetByIdAsync(sendId, AbortToken);
        record!.SendStatus.Should().Be(leaseExpired ? NotificationSendStatus.Unknown : NotificationSendStatus.Failed);
        record.FailureCode.Should().BeNull("the code described another failure");
    }

    [Fact]
    public async Task should_hand_an_expired_claim_the_stored_send()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var insert = _PendingInsert(
            _Key("t-exp-ref", $"evt-{Guid.NewGuid():N}", NotificationChannels.Email, "user", "u-exp-ref")
        ) with
        {
            ExpiresAt = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
            Reference = new NotificationReference("receipt", "42"),
        };
        await store.TryInsertAsync(insert, null, AbortToken);

        var claim = await store.ClaimForSendAsync(insert.Id, TimeSpan.FromMinutes(2), "worker-a", AbortToken);

        claim.Status.Should().Be(NotificationClaimStatus.ExpiredBeforeSend);
        claim.AttemptCount.Should().Be(0);
        claim.Send!.Key.Should().Be(insert.Key);
        claim.Send.NotificationType.Should().Be(insert.NotificationType);
        claim.Send.Reference.Should().Be(insert.Reference);
    }

    [Fact]
    public async Task should_keep_the_delivery_failure_code_of_the_status_that_advanced()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();
        var token = $"cb-{Guid.NewGuid():N}";
        var insert = _PendingInsert(
            _Key("t-cb", $"evt-{Guid.NewGuid():N}", NotificationChannels.Email, "user", "u-cb-code"),
            token
        ) with
        {
            Reference = new NotificationReference("receipt", "42"),
        };
        await store.TryInsertAsync(insert, null, AbortToken);

        var bounced = await applyAsync(NotificationDeliveryStatus.Bounced, "General");
        bounced.Key.Should().Be(insert.Key);
        bounced.Reference.Should().Be(insert.Reference);
        bounced.DeliveryFailureCode.Should().Be("General");
        (await storedCodeAsync()).Should().Be("General");

        var late = await applyAsync(NotificationDeliveryStatus.Delivered, "ignored");
        late.Outcome.Should().Be(NotificationCallbackOutcome.AlreadyAtOrBeyond);
        late.DeliveryFailureCode.Should().Be("General");
        (await storedCodeAsync()).Should().Be("General");

        var complained = await applyAsync(NotificationDeliveryStatus.Complained, failureCode: null);
        complained.DeliveryFailureCode.Should().BeNull();
        (await storedCodeAsync()).Should().BeNull("the bounce code does not explain a complaint");

        async Task<NotificationCallbackItemResult> applyAsync(NotificationDeliveryStatus status, string? failureCode)
        {
            return await store.ApplyCallbackEventAsync(
                NotificationChannels.Email,
                new NotificationCallbackEvent
                {
                    CallbackToken = token,
                    DeliveryStatus = status,
                    FailureCode = failureCode,
                },
                AbortToken
            );
        }

        async Task<string?> storedCodeAsync()
        {
            return (await inspector.GetByIdAsync(insert.Id, AbortToken))!.DeliveryFailureCode;
        }
    }
}
