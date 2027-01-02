// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Notifications;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public abstract partial class NotificationLedgerConformanceTests<TFixture>
{
    [Fact]
    public async Task should_cancel_the_waiting_sends_of_a_reference_and_let_the_held_one_finish()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var reference = _NewReference();
        var planned = await _InsertForAsync(store, reference, dueAt: (await _StoreNowAsync(store)).AddDays(3));
        var retrying = await _InsertForAsync(store, reference);
        var refused = await store.ClaimForSendAsync(retrying, _Lease, "worker-a", AbortToken);
        await store.CompleteSendAsync(
            retrying,
            refused.LeaseGeneration,
            NotificationChannelSendResult.Retry("Transient", "Connection refused"),
            canRetry: true,
            AbortToken
        );
        var held = await _InsertForAsync(store, reference);
        var claim = await store.ClaimForSendAsync(held, _Lease, "worker-a", AbortToken);

        var result = await store.CancelAsync("t-cancel", reference, null, AbortToken);

        result.Should().Be(new NotificationCancelResult { CancelledCount = 2, InFlightCount = 1 });
        foreach (var id in new[] { planned, retrying })
        {
            var cancelled = await store.GetByIdAsync(id, AbortToken);
            cancelled!.SendStatus.Should().Be(NotificationSendStatus.Cancelled);
            var late = await store.ClaimForSendAsync(id, _Lease, "worker-b", AbortToken);
            late.Status.Should().Be(NotificationClaimStatus.AlreadyTerminal);
            late.CurrentSendStatus.Should().Be(NotificationSendStatus.Cancelled);
        }

        (await store.GetByIdAsync(held, AbortToken))!.SendStatus.Should().Be(NotificationSendStatus.Pending);
        var sent = await store.CompleteSendAsync(
            held,
            claim.LeaseGeneration,
            NotificationChannelSendResult.Sent($"msg-{held:N}"),
            canRetry: false,
            AbortToken
        );
        sent.Applied.Should().BeTrue();
        sent.Cancelled.Should().BeFalse();
        (await store.GetByIdAsync(held, AbortToken))!.SendStatus.Should().Be(NotificationSendStatus.Sent);
    }

    [Theory]
    [InlineData("postpone", NotificationSendStatus.Cancelled)]
    [InlineData("retry", NotificationSendStatus.Cancelled)]
    [InlineData("sent", NotificationSendStatus.Sent)]
    [InlineData("failed", NotificationSendStatus.Failed)]
    [InlineData("denied", NotificationSendStatus.Denied)]
    [InlineData("unknown", NotificationSendStatus.Unknown)]
    public async Task should_end_a_held_send_as_cancelled_only_when_its_attempt_gives_it_back_unsent(
        string outcome,
        NotificationSendStatus expected
    )
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var reference = _NewReference();
        var sendId = await _InsertForAsync(store, reference);
        var claim = await store.ClaimForSendAsync(sendId, _Lease, "worker-a", AbortToken);
        (await store.CancelAsync("t-cancel", reference, null, AbortToken)).InFlightCount.Should().Be(1);

        var write = outcome switch
        {
            "postpone" => await store.PostponeSendAsync(
                sendId,
                claim.LeaseGeneration,
                (await _StoreNowAsync(store)).AddHours(8),
                AbortToken
            ),
            "retry" => await completeAsync(NotificationChannelSendResult.Retry("Transient", "refused"), canRetry: true),
            "sent" => await completeAsync(NotificationChannelSendResult.Sent($"msg-{sendId:N}")),
            "failed" => await completeAsync(NotificationChannelSendResult.Fail("Permanent", "failed")),
            "denied" => await completeAsync(NotificationChannelSendResult.Deny("recipient_not_found")),
            _ => await completeAsync(NotificationChannelSendResult.Unknown("Timeout", "unknown")),
        };

        write.Applied.Should().BeTrue();
        write.Cancelled.Should().Be(expected == NotificationSendStatus.Cancelled);
        var record = await store.GetByIdAsync(sendId, AbortToken);
        record!.SendStatus.Should().Be(expected);
        record.LeaseState.Should().NotBe(RowLeaseState.Active);
        (await store.ClaimForSendAsync(sendId, _Lease, "worker-b", AbortToken))
            .Status.Should()
            .Be(NotificationClaimStatus.AlreadyTerminal);

        ValueTask<NotificationOutcomeWriteResult> completeAsync(
            NotificationChannelSendResult result,
            bool canRetry = false
        ) => store.CompleteSendAsync(sendId, claim.LeaseGeneration, result, canRetry, AbortToken);
    }

    [Fact]
    public async Task should_leave_other_tenants_references_and_finished_sends_when_cancelling()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var reference = _NewReference();
        var mine = await _InsertForAsync(store, reference);
        var untouched = new List<Guid>
        {
            await _InsertForAsync(store, reference, tenantId: "t-cancel-other"),
            await _InsertForAsync(store, reference with { Kind = "invoice" }),
            await _InsertForAsync(store, reference with { Id = reference.Id.ToUpperInvariant() }),
            await _InsertForAsync(store, reference: null),
        };
        var finished = await _InsertForAsync(store, reference);
        var claim = await store.ClaimForSendAsync(finished, _Lease, "worker-a", AbortToken);
        await store.CompleteSendAsync(
            finished,
            claim.LeaseGeneration,
            NotificationChannelSendResult.Sent($"msg-{finished:N}"),
            canRetry: false,
            AbortToken
        );

        var first = await store.CancelAsync("t-cancel", reference, null, AbortToken);
        var again = await store.CancelAsync("t-cancel", reference, null, AbortToken);
        var unknown = await store.CancelAsync("t-cancel", _NewReference(), null, AbortToken);

        first.Should().Be(new NotificationCancelResult { CancelledCount = 1, InFlightCount = 0 });
        again.Should().Be(new NotificationCancelResult { CancelledCount = 0, InFlightCount = 0 });
        unknown.Should().Be(new NotificationCancelResult { CancelledCount = 0, InFlightCount = 0 });
        (await store.GetByIdAsync(mine, AbortToken))!.SendStatus.Should().Be(NotificationSendStatus.Cancelled);
        (await store.GetByIdAsync(finished, AbortToken))!.SendStatus.Should().Be(NotificationSendStatus.Sent);
        foreach (var id in untouched)
        {
            (await store.GetByIdAsync(id, AbortToken))!.SendStatus.Should().Be(NotificationSendStatus.Pending);
        }
    }

    [Fact]
    public async Task should_not_accept_the_same_event_again_when_its_send_was_cancelled()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var reference = _NewReference();
        var insert = _PendingInsert(
            _Key("t-cancel", $"evt-{Guid.NewGuid():N}", NotificationChannels.Email, "user", "u-again")
        ) with
        {
            Reference = reference,
        };
        await store.TryInsertAsync(insert, null, AbortToken);
        await store.CancelAsync("t-cancel", reference, null, AbortToken);

        var again = await store.TryInsertAsync(insert with { Id = Guid.CreateVersion7() }, null, AbortToken);

        again.Inserted.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_cancel_with_the_callers_unit_of_work(bool commit)
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var reference = _NewReference();
        var sendId = await _InsertForAsync(store, reference);
        Task<NotificationClaimResult>? racing = null;

        await Fixture.RunEnlistableAsync(
            provider.GetRequiredService<IUnitOfWorkFactory>(),
            async unit =>
            {
                var result = await store.CancelAsync("t-cancel", reference, unit, AbortToken);
                result.CancelledCount.Should().Be(1);

                // A worker that reaches the send now must wait for the unit's outcome, not act on an uncommitted one.
                racing = store.ClaimForSendAsync(sendId, _Lease, "worker-a", AbortToken).AsTask();

                if (!commit)
                {
                    await unit.RollbackAsync();
                }
            },
            AbortToken
        );

        var claim = await racing!;
        claim.Status.Should().Be(commit ? NotificationClaimStatus.AlreadyTerminal : NotificationClaimStatus.Claimed);
        (await store.GetByIdAsync(sendId, AbortToken))!
            .SendStatus.Should()
            .Be(commit ? NotificationSendStatus.Cancelled : NotificationSendStatus.Pending);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_make_a_given_back_send_wait_for_the_unit_that_cancels_it(bool commit)
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var reference = _NewReference();
        var retrying = await _InsertForAsync(store, reference);
        var refused = await store.ClaimForSendAsync(retrying, _Lease, "worker-a", AbortToken);
        await store.CompleteSendAsync(
            retrying,
            refused.LeaseGeneration,
            NotificationChannelSendResult.Retry("Transient", "Connection refused"),
            canRetry: true,
            AbortToken
        );
        var held = await _InsertForAsync(store, reference);
        var claim = await store.ClaimForSendAsync(held, _Lease, "worker-a", AbortToken);
        var dueAt = (await _StoreNowAsync(store)).AddHours(8);
        Task<NotificationOutcomeWriteResult>? givenBack = null;

        await Fixture.RunEnlistableAsync(
            provider.GetRequiredService<IUnitOfWorkFactory>(),
            async unit =>
            {
                var result = await store.CancelAsync("t-cancel", reference, unit, AbortToken);
                result.Should().Be(new NotificationCancelResult { CancelledCount = 1, InFlightCount = 1 });
                givenBack = store.PostponeSendAsync(held, claim.LeaseGeneration, dueAt, AbortToken).AsTask();

                if (!commit)
                {
                    await unit.RollbackAsync();
                }
            },
            AbortToken
        );

        var write = await givenBack!;
        write.Applied.Should().BeTrue();
        write.Cancelled.Should().Be(commit);
        (await store.GetByIdAsync(held, AbortToken))!
            .SendStatus.Should()
            .Be(commit ? NotificationSendStatus.Cancelled : NotificationSendStatus.Pending);
        (await store.GetByIdAsync(retrying, AbortToken))!
            .SendStatus.Should()
            .Be(commit ? NotificationSendStatus.Cancelled : NotificationSendStatus.Retrying);
    }

    [Fact]
    public async Task should_not_hold_the_finished_sends_of_a_reference_when_a_unit_cancels()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var reference = _NewReference();
        await _InsertForAsync(store, reference);
        var finished = await _InsertForAsync(store, reference);
        var messageId = $"msg-{finished:N}";
        var claim = await store.ClaimForSendAsync(finished, _Lease, "worker-a", AbortToken);
        await store.CompleteSendAsync(
            finished,
            claim.LeaseGeneration,
            NotificationChannelSendResult.Sent(messageId),
            canRetry: false,
            AbortToken
        );

        await Fixture.RunEnlistableAsync(
            provider.GetRequiredService<IUnitOfWorkFactory>(),
            async unit =>
            {
                await store.CancelAsync("t-cancel", reference, unit, AbortToken);

                // The unit is still open. A provider's callback for the send it did not change must get through.
                var callback = await store
                    .ApplyCallbackEventAsync(
                        NotificationChannels.Email,
                        new NotificationCallbackEvent
                        {
                            TenantId = "t-cancel",
                            ProviderMessageId = messageId,
                            DeliveryStatus = NotificationDeliveryStatus.Delivered,
                        },
                        AbortToken
                    )
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(30), AbortToken);
                callback.Outcome.Should().Be(NotificationCallbackOutcome.Applied);
            },
            AbortToken
        );
    }

    [Fact]
    public async Task should_count_each_send_once_when_workers_claim_while_it_cancels()
    {
        const int sends = 20;
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var reference = _NewReference();
        var ids = new List<Guid>();
        for (var i = 0; i < sends; i++)
        {
            ids.Add(await _InsertForAsync(store, reference));
        }

        var claims = ids.Select(id =>
                Task.Run(() => store.ClaimForSendAsync(id, _Lease, "worker-a", AbortToken).AsTask(), AbortToken)
            )
            .ToList();
        var cancel = Task.Run(() => store.CancelAsync("t-cancel", reference, null, AbortToken).AsTask(), AbortToken);
        await Task.WhenAll(claims);
        var result = await cancel;

        (result.CancelledCount + result.InFlightCount).Should().Be(sends);
        var claimed = 0;
        for (var i = 0; i < sends; i++)
        {
            var claim = await claims[i];
            var record = await store.GetByIdAsync(ids[i], AbortToken);

            if (claim.Status == NotificationClaimStatus.Claimed)
            {
                claimed++;
                record!.SendStatus.Should().Be(NotificationSendStatus.Pending);
            }
            else
            {
                claim.Status.Should().Be(NotificationClaimStatus.AlreadyTerminal);
                record!.SendStatus.Should().Be(NotificationSendStatus.Cancelled);
            }
        }

        result.InFlightCount.Should().Be(claimed);
    }

    private static NotificationReference _NewReference() => new("order", $"o-{Guid.NewGuid():N}");

    private async Task<Guid> _InsertForAsync(
        INotificationLedgerStore store,
        NotificationReference? reference,
        string tenantId = "t-cancel",
        DateTimeOffset? dueAt = null
    )
    {
        var insert = _PendingInsert(
            _Key(tenantId, $"evt-{Guid.NewGuid():N}", NotificationChannels.Email, "user", "u-cancel")
        ) with
        {
            Reference = reference,
            DueAt = dueAt,
        };
        (await store.TryInsertAsync(insert, null, AbortToken)).Inserted.Should().BeTrue();

        return insert.Id;
    }
}
