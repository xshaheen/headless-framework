// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Notifications;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public abstract partial class NotificationLedgerConformanceTests<TFixture>
{
    private static readonly DateTimeOffset _FailedAt = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan _FailureDelay = TimeSpan.FromMinutes(1);

    [Fact]
    public async Task should_raise_a_hard_bounce_once_when_it_follows_a_soft_one()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var (sendId, token) = await _InsertForFailureAsync(store);

        var soft = await _ApplyAsync(store, token, NotificationDeliveryStatus.Bounced, "Transient.Full", failure: null);
        var hard = await _ApplyAsync(store, token, NotificationDeliveryStatus.Bounced, "Permanent.Gone", _HardBounce);
        var again = await _ApplyAsync(store, token, NotificationDeliveryStatus.Bounced, "Permanent.Late", _HardBounce);

        soft.FailureRaised.Should().BeFalse();
        hard.FailureRaised.Should().BeTrue("the status does not move, but the address is now known to be dead");
        hard.Item.Outcome.Should().Be(NotificationCallbackOutcome.AlreadyAtOrBeyond);
        hard.Item.DeliveryFailureCode.Should().Be("Permanent.Gone");
        again.FailureRaised.Should().BeFalse();

        var pending = await _FindPendingAsync(store, sendId);
        pending!.Kinds.Should().Be((int)NotificationDeliveryFailureKind.HardBounce);
        pending.OccurredAt.Should().Be(_FailedAt);
        pending.DeliveryFailureCode.Should().Be("Permanent.Gone");
    }

    [Fact]
    public async Task should_keep_the_other_failure_waiting_when_one_is_queued()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var (sendId, token) = await _InsertForFailureAsync(store);
        var complaint = new NotificationFailureMark(
            NotificationDeliveryFailureKind.Complaint,
            _FailedAt + TimeSpan.FromHours(1)
        );

        await _ApplyAsync(store, token, NotificationDeliveryStatus.Bounced, "Permanent.Gone", _HardBounce);
        var second = await _ApplyAsync(store, token, NotificationDeliveryStatus.Complained, "abuse", complaint);

        second.FailureRaised.Should().BeTrue();
        var both = await _FindPendingAsync(store, sendId);
        both!
            .Kinds.Should()
            .Be((int)NotificationDeliveryFailureKind.HardBounce | (int)NotificationDeliveryFailureKind.Complaint);
        both.OccurredAt.Should().Be(_FailedAt, "the earlier time never hides an address stored after it");
        both.DeliveryStatus.Should().Be(NotificationDeliveryStatus.Complained);
        both.Key.RecipientId.Should().Be("u-1");
        both.Reference.Should().Be(new NotificationReference("receipt", "r-1"));

        await store.ClearPendingFailureAsync(sendId, NotificationDeliveryFailureKind.HardBounce, AbortToken);
        (await _FindPendingAsync(store, sendId))!.Kinds.Should().Be((int)NotificationDeliveryFailureKind.Complaint);

        await store.ClearPendingFailureAsync(sendId, NotificationDeliveryFailureKind.Complaint, AbortToken);
        (await _FindPendingAsync(store, sendId)).Should().BeNull();

        var repeated = await _ApplyAsync(store, token, NotificationDeliveryStatus.Complained, "abuse", complaint);
        repeated.FailureRaised.Should().BeFalse("a queued failure stays raised");
    }

    [Fact]
    public async Task should_take_the_earlier_time_when_the_later_failure_occurred_first()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var (sendId, token) = await _InsertForFailureAsync(store);
        var earlier = new NotificationFailureMark(
            NotificationDeliveryFailureKind.Complaint,
            _FailedAt - TimeSpan.FromHours(1)
        );

        await _ApplyAsync(store, token, NotificationDeliveryStatus.Bounced, "Permanent.Gone", _HardBounce);
        await _ApplyAsync(store, token, NotificationDeliveryStatus.Complained, failureCode: null, earlier);

        (await _FindPendingAsync(store, sendId))!.OccurredAt.Should().Be(earlier.OccurredAt);
    }

    [Fact]
    public async Task should_raise_an_unregistered_token_only_when_the_outcome_write_is_accepted()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var (sendId, _) = await _InsertForFailureAsync(store);
        var claim = await store.ClaimForSendAsync(sendId, TimeSpan.FromMinutes(2), "w1", AbortToken);
        var failed = NotificationChannelSendResult.Fail("Unregistered", "Gone.", failureCode: "UNREGISTERED");
        var mark = new NotificationFailureMark(NotificationDeliveryFailureKind.UnregisteredToken, _FailedAt);

        var refused = await store.CompleteSendAsync(
            sendId,
            claim.LeaseGeneration + 1,
            failed,
            canRetry: false,
            mark,
            AbortToken
        );
        refused.Applied.Should().BeFalse();
        (await _FindPendingAsync(store, sendId)).Should().BeNull();

        var accepted = await store.CompleteSendAsync(
            sendId,
            claim.LeaseGeneration,
            failed,
            canRetry: false,
            mark,
            AbortToken
        );
        accepted.Applied.Should().BeTrue();

        var pending = await _FindPendingAsync(store, sendId);
        pending!.Kinds.Should().Be((int)NotificationDeliveryFailureKind.UnregisteredToken);
        pending.OccurredAt.Should().Be(_FailedAt);
        pending.FailureCode.Should().Be("UNREGISTERED");
    }

    [Fact]
    public async Task should_list_a_waiting_failure_only_after_the_delay()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var (sendId, token) = await _InsertForFailureAsync(store);
        var (quietId, quietToken) = await _InsertForFailureAsync(store);
        await _ApplyAsync(store, token, NotificationDeliveryStatus.Bounced, "Permanent.Gone", _HardBounce);
        await _ApplyAsync(store, quietToken, NotificationDeliveryStatus.Bounced, "Permanent.Gone", failure: null);

        var early = await store.ListPendingFailuresAsync(_FailureDelay, 1000, AbortToken);
        early.Should().NotContain(x => x.SendId == sendId);

        (await _FindPendingAsync(store, sendId)).Should().NotBeNull();
        (await _FindPendingAsync(store, quietId)).Should().BeNull("nothing was raised for it");
    }

    private static NotificationFailureMark _HardBounce => new(NotificationDeliveryFailureKind.HardBounce, _FailedAt);

    private async Task<(Guid SendId, string Token)> _InsertForFailureAsync(INotificationLedgerStore store)
    {
        var token = $"tok-{Guid.NewGuid():N}";
        var key = _Key("tenant-a", $"evt-{Guid.NewGuid():N}", NotificationChannels.Email, "user", "u-1");
        var insert = await store.TryInsertAsync(
            _PendingInsert(key, token) with
            {
                Reference = new NotificationReference("receipt", "r-1"),
            },
            null,
            AbortToken
        );

        return (insert.SendId!.Value, token);
    }

    private static ValueTask<NotificationCallbackWriteResult> _ApplyAsync(
        INotificationLedgerStore store,
        string token,
        NotificationDeliveryStatus status,
        string? failureCode,
        NotificationFailureMark? failure
    ) =>
        store.ApplyCallbackEventAsync(
            NotificationChannels.Email,
            new NotificationCallbackEvent
            {
                CallbackToken = token,
                DeliveryStatus = status,
                FailureCode = failureCode,
            },
            failure,
            AbortToken
        );

    /// <summary>The send's waiting failures as the sweep sees them once the delay is over.</summary>
    private async Task<NotificationPendingFailures?> _FindPendingAsync(INotificationLedgerStore store, Guid sendId)
    {
        await Fixture.ShiftUpdatedAtIntoPastAsync(sendId, _FailureDelay, AbortToken);
        var pending = await store.ListPendingFailuresAsync(_FailureDelay, 1000, AbortToken);

        return pending.SingleOrDefault(x => x.SendId == sendId);
    }
}
