// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Notifications;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public abstract partial class NotificationLedgerConformanceTests<TFixture>
{
    private static readonly TimeSpan _Lease = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan _AbandonAfter = TimeSpan.FromHours(1);

    // The relational suites share one table, so a sweep must be able to pass the rows other tests left due.
    private const int _WholeTable = 500;

    [Fact]
    public async Task should_keep_a_send_due_in_three_days_until_it_stayed_due_for_the_abandonment_timeout()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var now = await _StoreNowAsync(store);
        var sendId = await _InsertDueAsync(store, now.AddDays(3));

        await Fixture.ShiftDueAtIntoPastAsync(sendId, TimeSpan.FromDays(1), AbortToken);
        await store.SweepAbandonedAsync(_AbandonAfter, _WholeTable, AbortToken);
        (await store.GetByIdAsync(sendId, AbortToken))!
            .SendStatus.Should()
            .Be(NotificationSendStatus.Pending, "it is due in two days");

        await Fixture.ShiftDueAtIntoPastAsync(sendId, TimeSpan.FromDays(2) + TimeSpan.FromMinutes(30), AbortToken);
        await store.SweepAbandonedAsync(_AbandonAfter, _WholeTable, AbortToken);
        (await store.GetByIdAsync(sendId, AbortToken))!
            .SendStatus.Should()
            .Be(NotificationSendStatus.Pending, "it was due for less than the timeout");

        await Fixture.ShiftDueAtIntoPastAsync(sendId, TimeSpan.FromMinutes(31), AbortToken);
        await store.SweepAbandonedAsync(_AbandonAfter, _WholeTable, AbortToken);

        var record = await store.GetByIdAsync(sendId, AbortToken);
        record!.SendStatus.Should().Be(NotificationSendStatus.Failed);
        record.FailureKind.Should().Be("Abandoned");
    }

    [Fact]
    public async Task should_store_the_later_of_now_and_the_requested_time_as_the_due_time()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var now = await _StoreNowAsync(store);

        var planned = now.AddDays(3);
        var later = await store.GetByIdAsync(await _InsertDueAsync(store, planned), AbortToken);
        var past = await store.GetByIdAsync(await _InsertDueAsync(store, now.AddDays(-3)), AbortToken);
        var unset = await store.GetByIdAsync(await _InsertDueAsync(store, dueAt: null), AbortToken);

        // PostgreSQL stores microseconds.
        later!.DueAt.Should().BeCloseTo(planned, TimeSpan.FromMilliseconds(1));
        past!.DueAt.Should().BeCloseTo(past.CreatedAt, TimeSpan.FromSeconds(1));
        unset!.DueAt.Should().BeCloseTo(unset.CreatedAt, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task should_leave_a_send_that_is_not_due_unclaimed()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var sendId = await _InsertDueAsync(store, (await _StoreNowAsync(store)).AddHours(1));

        var claim = await store.ClaimForSendAsync(sendId, _Lease, "worker-a", AbortToken);

        claim.Status.Should().Be(NotificationClaimStatus.NotDue);
        claim.DueIn.Should().BeCloseTo(TimeSpan.FromHours(1), TimeSpan.FromMinutes(5));
        claim.Send.Should().BeNull();
        var record = await store.GetByIdAsync(sendId, AbortToken);
        record!.SendStatus.Should().Be(NotificationSendStatus.Pending);
        record.AttemptCount.Should().Be(0);
        record.LeaseState.Should().Be(RowLeaseState.Idle);
    }

    [Fact]
    public async Task should_claim_a_send_that_is_due_in_a_few_seconds()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var sendId = await _InsertDueAsync(store, (await _StoreNowAsync(store)).AddSeconds(4));

        var claim = await store.ClaimForSendAsync(sendId, _Lease, "worker-a", AbortToken);

        claim.Status.Should().Be(NotificationClaimStatus.Claimed, "the queue and the store may read different clocks");
    }

    [Fact]
    public async Task should_measure_the_abandonment_of_a_retried_send_from_its_last_release()
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var sendId = await _InsertDueAsync(store, dueAt: null);
        var claim = await store.ClaimForSendAsync(sendId, TimeSpan.FromDays(1), "worker-a", AbortToken);
        await Fixture.ShiftDueAtIntoPastAsync(sendId, TimeSpan.FromHours(3), AbortToken);
        await store.CompleteSendAsync(
            sendId,
            claim.LeaseGeneration,
            NotificationChannelSendResult.Retry("Transient", "Connection refused"),
            canRetry: true,
            AbortToken
        );

        await store.SweepAbandonedAsync(_AbandonAfter, _WholeTable, AbortToken);
        (await store.GetByIdAsync(sendId, AbortToken))!.SendStatus.Should().Be(NotificationSendStatus.Retrying);

        await Fixture.ShiftDueAtIntoPastAsync(sendId, TimeSpan.FromHours(2), AbortToken);
        await store.SweepAbandonedAsync(_AbandonAfter, _WholeTable, AbortToken);
        (await store.GetByIdAsync(sendId, AbortToken))!.SendStatus.Should().Be(NotificationSendStatus.Failed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_give_a_postponed_send_back_without_counting_the_attempt(bool refusedOnce)
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var sendId = await _InsertDueAsync(store, dueAt: null);
        var claim = await store.ClaimForSendAsync(sendId, _Lease, "worker-a", AbortToken);
        var staleGeneration = claim.LeaseGeneration;

        if (refusedOnce)
        {
            await store.CompleteSendAsync(
                sendId,
                claim.LeaseGeneration,
                NotificationChannelSendResult.Retry("RateLimited", "Limited.", failureCode: "429"),
                canRetry: true,
                AbortToken
            );
            claim = await store.ClaimForSendAsync(sendId, _Lease, "worker-a", AbortToken);
            claim.AttemptCount.Should().Be(2);

            var stale = await store.PostponeSendAsync(
                sendId,
                staleGeneration,
                (await _StoreNowAsync(store)).AddDays(9),
                AbortToken
            );
            stale.Applied.Should().BeFalse("a newer attempt holds the send");
        }

        var dueAt = (await _StoreNowAsync(store)).AddHours(8);
        var write = await store.PostponeSendAsync(sendId, claim.LeaseGeneration, dueAt, AbortToken);

        write.Applied.Should().BeTrue();
        write.Cancelled.Should().BeFalse();
        var record = await store.GetByIdAsync(sendId, AbortToken);
        record!.SendStatus.Should().Be(NotificationSendStatus.Pending);
        record.AttemptCount.Should().Be(refusedOnce ? 1 : 0);
        record.DueAt.Should().BeCloseTo(dueAt, TimeSpan.FromMilliseconds(1));
        record.LeaseState.Should().NotBe(RowLeaseState.Active);
        (await store.ClaimForSendAsync(sendId, _Lease, "worker-b", AbortToken))
            .Status.Should()
            .Be(NotificationClaimStatus.NotDue);

        await Fixture.ShiftDueAtIntoPastAsync(sendId, TimeSpan.FromHours(8), AbortToken);
        var next = await store.ClaimForSendAsync(sendId, _Lease, "worker-b", AbortToken);
        next.Status.Should().Be(NotificationClaimStatus.Claimed);
        next.AttemptCount.Should().Be(refusedOnce ? 2 : 1);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task should_report_the_first_write_again_when_a_send_is_given_back_twice(bool postpone, bool cancelled)
    {
        await using var provider = await BuildServicesAsync();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var reference = _NewReference();
        var sendId = await _InsertForAsync(store, reference);
        var claim = await store.ClaimForSendAsync(sendId, _Lease, "worker-a", AbortToken);
        var dueAt = (await _StoreNowAsync(store)).AddHours(8);

        if (cancelled)
        {
            await store.CancelAsync("t-cancel", reference, null, AbortToken);
        }

        var first = await giveBackAsync(dueAt);
        var stored = await store.GetByIdAsync(sendId, AbortToken);
        // A worker writes again when the answer to its first write was lost.
        var again = await giveBackAsync(dueAt.AddHours(1));

        first.Applied.Should().BeTrue();
        first.Cancelled.Should().Be(cancelled);
        again.Should().Be(first);
        (await store.GetByIdAsync(sendId, AbortToken)).Should().Be(stored, "the second write changes nothing");

        ValueTask<NotificationOutcomeWriteResult> giveBackAsync(DateTimeOffset until) =>
            postpone
                ? store.PostponeSendAsync(sendId, claim.LeaseGeneration, until, AbortToken)
                : store.CompleteSendAsync(
                    sendId,
                    claim.LeaseGeneration,
                    NotificationChannelSendResult.Retry("Transient", "Connection refused"),
                    canRetry: true,
                    AbortToken
                );
    }

    [Fact]
    public async Task should_sweep_overdue_sends_while_workers_move_the_due_times_of_others()
    {
        await using var provider = await BuildServicesAsync();

        await RunConcurrentSweepsAndPostponesAsync(provider);
    }

    /// <summary>Races sweeps against writers that move other rows through the index the sweep reads.</summary>
    protected async Task RunConcurrentSweepsAndPostponesAsync(ServiceProvider provider)
    {
        const int workers = 8;
        const int sendsPerWorker = 15;
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var now = await _StoreNowAsync(store);
        var overdue = new List<Guid>();
        for (var i = 0; i < 30; i++)
        {
            var id = await _InsertDueAsync(store, dueAt: null);
            await Fixture.ShiftDueAtIntoPastAsync(id, TimeSpan.FromHours(3), AbortToken);
            overdue.Add(id);
        }

        var writers = Enumerable
            .Range(0, workers)
            .Select(_ =>
                Task.Run(
                    async () =>
                    {
                        for (var i = 0; i < sendsPerWorker; i++)
                        {
                            var id = await _InsertDueAsync(store, dueAt: null);
                            var refused = await store.ClaimForSendAsync(id, _Lease, "worker-a", AbortToken);
                            await store.CompleteSendAsync(
                                id,
                                refused.LeaseGeneration,
                                NotificationChannelSendResult.Retry("Transient", "Connection refused"),
                                canRetry: true,
                                AbortToken
                            );
                            var claim = await store.ClaimForSendAsync(id, _Lease, "worker-a", AbortToken);
                            var write = await store.PostponeSendAsync(
                                id,
                                claim.LeaseGeneration,
                                now.AddHours(8),
                                AbortToken
                            );
                            write.Applied.Should().BeTrue();
                        }
                    },
                    AbortToken
                )
            )
            .ToList();
        var writing = Task.WhenAll(writers);

        while (!writing.IsCompleted)
        {
            await store.SweepAbandonedAsync(_AbandonAfter, 5, AbortToken);
        }

        await writing;
        await store.SweepAbandonedAsync(_AbandonAfter, _WholeTable, AbortToken);
        foreach (var id in overdue)
        {
            (await store.GetByIdAsync(id, AbortToken))!.SendStatus.Should().Be(NotificationSendStatus.Failed);
        }
    }

    /// <summary>The time by the clock the store judges rows with: the database's, or the in-memory fake.</summary>
    private async Task<DateTimeOffset> _StoreNowAsync(INotificationLedgerStore store)
    {
        var probe = _PendingInsert(
            _Key("t-probe", $"evt-{Guid.NewGuid():N}", NotificationChannels.Email, "user", "probe")
        ) with
        {
            SendStatus = NotificationSendStatus.Denied,
            DenialReason = "probe",
        };
        await store.TryInsertAsync(probe, null, AbortToken);

        return (await store.GetByIdAsync(probe.Id, AbortToken))!.CreatedAt;
    }

    private async Task<Guid> _InsertDueAsync(INotificationLedgerStore store, DateTimeOffset? dueAt)
    {
        var insert = _PendingInsert(
            _Key("t-due", $"evt-{Guid.NewGuid():N}", NotificationChannels.Email, "user", "u-due")
        ) with
        {
            DueAt = dueAt,
        };
        (await store.TryInsertAsync(insert, null, AbortToken)).Inserted.Should().BeTrue();

        return insert.Id;
    }
}
