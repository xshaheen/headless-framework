// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Tests.Guarantees;

namespace Tests;

/// <summary>
/// The dispatch lease of a claimed retry row: renewed when its attempt is reserved, slid forward while the attempt
/// runs, and never revived once another node holds it. The lease is a fenced row lease, so every write a holder makes
/// names its generation and a replaced generation writes nothing.
/// </summary>
public abstract partial class DataStorageTestsBase
{
    /// <summary>
    /// Moves the lease expiry and the retry due time of the rows back by <paramref name="elapsed"/> (whole
    /// milliseconds), each from the value the store's clock stamped, which leaves the rows as they would be once that
    /// much time had passed on that clock. Returns <see langword="false"/> when the store's deadlines cannot be moved
    /// from outside it.
    /// </summary>
    protected virtual Task<bool> TryBackdateDeadlinesAsync(
        bool published,
        IReadOnlyCollection<Guid> storageIds,
        TimeSpan elapsed,
        CancellationToken cancellationToken
    ) => Task.FromResult(false);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task should_restamp_the_lease_when_an_attempt_is_reserved_late_in_a_claimed_batch(
        bool published
    )
    {
        // given: one claim leases two rows for a ten-second batch lease. A relational store stamps the lease on its
        // own clock while the wait before the reserve is real time, so the lease is sized for a loaded machine: the
        // slowest recorded run took 6 s longer than a healthy one, and the reserve here keeps 7 s of slack.
        var dispatchTimeout = TimeSpan.FromSeconds(10);
        var lateBy = TimeSpan.FromSeconds(3);
        Assert.SkipUnless(TrySetDispatchTimeout(dispatchTimeout), "Storage does not expose a mutable dispatch timeout");

        var storage = GetStorage();
        NodeMembership.SetIdentity($"batch-claimer-{published}");
        var early = await _StoreRetryDueAsync(storage, published, "late-reserve-early");
        var late = await _StoreRetryDueAsync(storage, published, "late-reserve-late");
        var claimed = (await _PickUpRetriesAsync(storage, published)).ToList();
        claimed.Select(m => m.StorageId).Should().Contain([early.StorageId, late.StorageId]);
        var lateRow = claimed.Single(m => m.StorageId == late.StorageId);
        var batchLease = lateRow.Lease.ExpiresAt!.Value;

        // when: the rows before it use part of the batch lease, then the late row reserves its attempt. This wait is
        // real time: the restamp has to come from a clock that moved, not from a stored deadline that was moved for it.
        await _ElapseAsync(lateBy);
        lateRow.InlineAttempts++;
        var reserved = await _ReserveAttemptAsync(storage, published, lateRow, originalInlineAttempts: 0);

        // then: the attempt starts with a full lease, and the caller holds the stored identity
        reserved.Should().BeTrue();
        var reservedLease = lateRow.Lease.ExpiresAt!.Value;
        reservedLease.Should().BeAfter(batchLease.Add(lateBy - TimeSpan.FromSeconds(1)));
        if (await GetPersistedLeaseIdentityAsync(published, lateRow.StorageId, AbortToken) is { } persisted)
        {
            lateRow.Lease.Generation.Should().Be(persisted.LeaseGeneration);
            lateRow.Lease.ExpiresAt.Should().Be(persisted.LeaseExpiresAt);
            lateRow.Lease.Holder.Should().Be(persisted.LeaseHolder);
        }

        // and: once the batch lease has passed, another node reclaims the untouched row but not the reserved one.
        // The time that passes runs from the store's own reserve stamp, so the next claim lands after the batch lease
        // on the store's clock however long the reserve call took to return. Both rows age together: the reserved
        // row is held only by the lease its reservation stamped.
        var untilBatchLeasePasses = batchLease - (reservedLease - dispatchTimeout);
        reservedLease -= await _ElapseForRowsAsync(
            published,
            (untilBatchLeasePasses > TimeSpan.Zero ? untilBatchLeasePasses : TimeSpan.Zero)
                + TimeSpan.FromMilliseconds(250),
            early.StorageId,
            late.StorageId
        );
        NodeMembership.SetIdentity($"batch-contender-{published}");
        var reclaimed = (await _PickUpRetriesAsync(storage, published)).ToList();
        reclaimed.Select(m => m.StorageId).Should().Contain(early.StorageId);

        // A claim the store stamped after the reserved lease ended may take the reserved row too, and should; only a
        // claim inside the reserved lease is held to leaving it. On a healthy run the claim lands about 2.75 s inside.
        var reclaimedAt =
            reclaimed.Single(m => m.StorageId == early.StorageId).Lease.ExpiresAt!.Value - dispatchTimeout;
        if (reclaimedAt < reservedLease)
        {
            reclaimed.Select(m => m.StorageId).Should().NotContain(late.StorageId);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task should_leave_the_counter_and_the_lease_unchanged_when_a_reservation_is_refused(
        bool published
    )
    {
        // given: a claimed row whose lease is a minute long, so a renewal would move its expiry
        Assert.SkipUnless(
            TrySetDispatchTimeout(TimeSpan.FromMinutes(1)),
            "Storage does not expose a mutable dispatch timeout"
        );

        var storage = GetStorage();
        NodeMembership.SetIdentity($"reserve-refused-{published}");
        var stored = await _StoreRetryDueAsync(storage, published, "reserve-refused");
        var claimed = (await _PickUpRetriesAsync(storage, published)).Single(m => m.StorageId == stored.StorageId);
        var claimedLease = claimed.Lease;
        var persistedBefore = await GetPersistedLeaseIdentityAsync(published, claimed.StorageId, AbortToken);

        // when: the reservation names a counter the row does not hold
        claimed.InlineAttempts++;
        var refused = await _ReserveAttemptAsync(storage, published, claimed, originalInlineAttempts: 5);

        // then: it is refused, and neither the counter nor the lease moved
        refused.Should().BeFalse();
        claimed.Lease.Should().Be(claimedLease);
        if (persistedBefore is not null)
        {
            (await GetPersistedLeaseIdentityAsync(published, claimed.StorageId, AbortToken))
                .Should()
                .Be(persistedBefore, "a refused reservation renews nothing");
        }

        // and: the reservation against the counter the row does hold succeeds
        (await _ReserveAttemptAsync(storage, published, claimed, originalInlineAttempts: 0)).Should().BeTrue();
    }

    [Guarantee("MSG-LEASE-02")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task should_renew_only_the_live_lease_generation_the_caller_holds(bool published)
    {
        // given: an attempt holds a twenty-second lease. The renewal has to reach the store inside the lease and the
        // contender inside the renewed one, so the lease leaves each of them nine seconds or more on a loaded machine.
        var storage = GetStorage();
        NodeMembership.SetIdentity($"renewing-owner-{published}");
        var message = await _StoreRetryDueAsync(storage, published, "renew-live");
        var lease = TimeSpan.FromSeconds(20);
        (await _LeaseAsync(storage, published, message, lease)).Should().BeTrue();
        var staleHolder = _CopyLease(message);
        staleHolder.Lease = staleHolder.Lease with { Generation = staleHolder.Lease.Generation - 1 };
        var leaseBefore = message.Lease.ExpiresAt!.Value;

        // when: the attempt renews halfway through its lease. The holder's copy follows a stored deadline that moved
        // back, so a renewal that slid nothing would still show the lease it started with.
        leaseBefore -= await _ElapseForRowsAsync(published, TimeSpan.FromSeconds(10), message.StorageId);
        message.Lease = message.Lease with { ExpiresAt = leaseBefore };
        var renewed = await _RenewAsync(storage, published, message, lease);

        // then: the lease slides forward and the caller holds the stored identity
        renewed.Should().BeTrue();
        message.Lease.ExpiresAt.Should().BeAfter(leaseBefore.AddSeconds(1));
        if (await GetPersistedLeaseIdentityAsync(published, message.StorageId, AbortToken) is { } persisted)
        {
            message.Lease.ExpiresAt.Should().Be(persisted.LeaseExpiresAt);
            message.Lease.Generation.Should().Be(persisted.LeaseGeneration);
        }

        // and: a holder of an earlier generation cannot renew it
        (await _RenewAsync(storage, published, staleHolder, lease)).Should().BeFalse();

        // and: a second past the original lease, another node cannot take the row
        await _ElapseForRowsAsync(published, TimeSpan.FromSeconds(11), message.StorageId);
        NodeMembership.SetIdentity($"renew-contender-{published}");
        (await _LeaseAsync(storage, published, _CopyLease(message), lease)).Should().BeFalse();
        (await _PickUpRetriesAsync(storage, published)).Should().NotContain(m => m.StorageId == message.StorageId);
    }

    [Guarantee("MSG-LEASE-02")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task should_not_renew_a_lease_that_lapsed_and_another_node_took(bool published)
    {
        // given: an attempt's lease lapsed and another node took the row
        var storage = GetStorage();
        NodeMembership.SetIdentity($"lapsed-owner-{published}");
        var message = await _StoreRetryDueAsync(storage, published, "renew-lapsed");
        (await _LeaseAsync(storage, published, message, TimeSpan.FromMilliseconds(500))).Should().BeTrue();
        var heldLease = message.Lease;
        await _ElapseAsync(TimeSpan.FromMilliseconds(750));
        NodeMembership.SetIdentity($"lapsed-taker-{published}");
        (await _LeaseAsync(storage, published, _CopyLease(message), TimeSpan.FromMinutes(1))).Should().BeTrue();

        // when
        var renewed = await _RenewAsync(storage, published, message, TimeSpan.FromMinutes(1));

        // then: the renewal fails and leaves the caller's identity as it was
        renewed.Should().BeFalse();
        message.Lease.Should().Be(heldLease);
    }

    public virtual async Task should_stamp_reserved_and_renewed_leases_from_the_database_clock(
        bool published,
        bool renew
    )
    {
        // given: a node whose application clock runs an hour ahead of the database
        var skewedStorage = _CreateRelationalClockSkewStorage();
        var lease = TimeSpan.FromSeconds(5);
        Assert.SkipUnless(TrySetDispatchTimeout(lease), "Storage does not expose a mutable dispatch timeout");

        var storage = GetStorage();
        NodeMembership.SetIdentity($"skewed-renewer-{published}-{renew}");
        var message = await _StoreRetryDueAsync(storage, published, "db-clock-renew");
        (await _LeaseAsync(skewedStorage, published, message, lease)).Should().BeTrue();
        var databaseTimeBefore = await GetDatabaseUtcNowOrSkipAsync();

        // when
        bool applied;
        if (renew)
        {
            applied = await _RenewAsync(skewedStorage, published, message, lease);
        }
        else
        {
            message.InlineAttempts++;
            applied = await _ReserveAttemptAsync(skewedStorage, published, message, originalInlineAttempts: 0);
        }

        var databaseTimeAfter = await GetDatabaseUtcNowOrSkipAsync();

        // then: the deadline is one lease past the database's clock, not the node's
        applied.Should().BeTrue();
        message
            .Lease.ExpiresAt.Should()
            .BeOnOrAfter(databaseTimeBefore.Add(lease))
            .And.BeOnOrBefore(databaseTimeAfter.Add(lease));
    }

    [Guarantee("MSG-LEASE-02")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task should_refuse_fenced_retry_state_write_after_the_same_generation_lease_was_released(
        bool published
    )
    {
        // given: a holder leases a row, then releases that generation so it is no longer active
        var storage = GetStorage();
        NodeMembership.SetIdentity($"released-gen-owner-{published}");
        var message = await _StoreRetryDueAsync(storage, published, "released-gen");
        (await _LeaseAsync(storage, published, message, _BatchLease)).Should().BeTrue();
        var staleCopy = _CopyLease(message);

        var releaseIdentity = new MessageLeaseIdentity(
            message.StorageId,
            message.Lease.Generation,
            message.Lane,
            message.InboxAttemptFence
        );
        var released = published
            ? await ((IGracefulLeaseReleaseStorage)storage).ReleasePublishedLeaseAsync(releaseIdentity, AbortToken)
            : await ((IGracefulLeaseReleaseStorage)storage).ReleaseReceivedLeaseAsync(releaseIdentity, AbortToken);
        released.Should().BeTrue();

        // when: a late write arrives carrying that already-released generation
        staleCopy.Retries = 1;
        staleCopy.ExceptionInfo = "late-write";
        var retryUpdated = published
            ? await storage.ChangePublishRetryStateAsync(
                staleCopy,
                StatusName.Failed,
                MessageContentWrite.Preserve,
                RetryDelay.Exactly(TimeSpan.FromHours(1)),
                keepLease: false,
                originalRetries: 0,
                originalInlineAttempts: 0,
                cancellationToken: AbortToken
            )
            : await storage.ChangeReceiveRetryStateAsync(
                staleCopy,
                StatusName.Failed,
                MessageContentWrite.Preserve,
                RetryDelay.Exactly(TimeSpan.FromHours(1)),
                keepLease: false,
                originalRetries: 0,
                originalInlineAttempts: 0,
                cancellationToken: AbortToken
            );

        // then: the late write is refused and leaves the stored row untouched
        retryUpdated.Should().BeFalse();
        var stored = published
            ? await storage.GetMonitoringApi().GetPublishedMessageAsync(message.StorageId, AbortToken)
            : await storage.GetMonitoringApi().GetReceivedMessageAsync(message.StorageId, AbortToken);
        stored!.Retries.Should().Be(0);
        stored.ExceptionInfo.Should().BeNull();

        if (published)
        {
            // and: a late ChangePublishStateToDelayedAsync with the same released generation also writes nothing
            await storage.ChangePublishStateToDelayedAsync([staleCopy], AbortToken);
            var afterDelayed = await storage.GetMonitoringApi().GetPublishedMessageAsync(message.StorageId, AbortToken);
            afterDelayed!.StatusName.Should().NotBe(StatusName.Delayed);
        }
    }

    [Guarantee("MSG-LEASE-02")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task should_refuse_every_write_from_a_holder_whose_lease_was_granted_again(bool published)
    {
        // given: holder A's lease lapsed and holder B leased the row again
        var storage = GetStorage();
        NodeMembership.SetIdentity($"re-leased-stale-{published}");
        var stale = await _StoreRetryDueAsync(storage, published, "re-leased");
        (await _LeaseAsync(storage, published, stale, _ShortLease)).Should().BeTrue();
        await _ElapseAsync(_ShortLease * 5);
        var successor = _CopyLease(stale);
        NodeMembership.SetIdentity($"re-leased-successor-{published}");
        (await _LeaseAsync(storage, published, successor, TimeSpan.FromMinutes(1))).Should().BeTrue();
        successor.Lease.Generation.Should().BeGreaterThan(stale.Lease.Generation);
        var staleIdentity = new MessageLeaseIdentity(
            stale.StorageId,
            stale.Lease.Generation,
            stale.Lane,
            stale.InboxAttemptFence
        );

        // when: A writes its outcome, releases the lease, and (for an inbox row) defers its retry
        var stateWritten = await _WriteFencedOutcomeAsync(storage, published, stale);
        var releaser = storage.Should().BeAssignableTo<IGracefulLeaseReleaseStorage>().Subject;
        var released = published
            ? await releaser.ReleasePublishedLeaseAsync(staleIdentity, AbortToken)
            : await releaser.ReleaseReceivedLeaseAsync(staleIdentity, AbortToken);

        // then: the database refuses every write of the replaced generation
        stateWritten.Should().BeFalse("a replaced lease generation must not write the row's outcome");
        released.Should().BeFalse("a replaced lease generation must not end its successor's lease");
        if (!published && storage is ICircuitRetryDeferralStorage deferrer)
        {
            (
                await deferrer.DeferReceivedRetryAsync(
                    new CircuitRetryDeferral(staleIdentity, TimeSpan.FromMinutes(5)),
                    AbortToken
                )
            )
                .Should()
                .BeFalse("a replaced lease generation must not defer its successor's retry");
        }

        // and: B still holds the row and writes its outcome
        if (await GetPersistedLeaseIdentityAsync(published, successor.StorageId, AbortToken) is { } persisted)
        {
            persisted.LeaseGeneration.Should().Be(successor.Lease.Generation);
            persisted.LeaseState.Should().Be((short)RowLeaseState.Active);
            persisted.LeaseHolder.Should().Be(successor.Lease.Holder);
        }

        var successorWritten = await _WriteFencedOutcomeAsync(storage, published, successor);
        successorWritten.Should().BeTrue();
    }

    /// <summary>
    /// Writes a delivery's outcome the way the dispatcher ends an attempt: through the fenced state write, which only the
    /// lease generation the message carries may apply.
    /// </summary>
    private static async Task<bool> _WriteFencedOutcomeAsync(
        IDataStorage storage,
        bool published,
        MediumMessage message
    ) =>
        published
            ? await storage.ChangePublishRetryStateAsync(
                message,
                StatusName.Succeeded,
                MessageContentWrite.Preserve,
                retryDelay: null,
                keepLease: false,
                message.Retries,
                message.InlineAttempts,
                AbortToken
            )
            : await storage.ChangeReceiveRetryStateAsync(
                message,
                StatusName.Succeeded,
                MessageContentWrite.Preserve,
                retryDelay: null,
                keepLease: false,
                message.Retries,
                message.InlineAttempts,
                AbortToken
            );

    /// <summary>
    /// A received row no attempt holds has its retry pickup put off by a delay on the store's clock, and falls due
    /// again when that delay runs out.
    /// </summary>
    [Fact]
    public async Task should_put_off_the_pickup_of_a_received_row_no_attempt_holds()
    {
        // given: a received row that retry pickup would take now
        var storage = GetStorage();
        var waiting = await _StoreRetryDueAsync(storage, published: false, "defer-dispatch-waiting");

        // when
        var deferred = await storage.DeferReceivedDispatchAsync(waiting, TimeSpan.FromSeconds(2), AbortToken);

        // then: pickup leaves it alone until the delay has passed
        deferred.Should().BeTrue();
        (await _PickUpRetriesAsync(storage, published: false))
            .Should()
            .NotContain(m => m.StorageId == waiting.StorageId);

        await _ElapseForRowsAsync(published: false, TimeSpan.FromSeconds(3), waiting.StorageId);
        (await _PickUpRetriesAsync(storage, published: false)).Should().Contain(m => m.StorageId == waiting.StorageId);
    }

    /// <summary>
    /// The deferral writes nothing to a row an attempt holds, a row that was attempted since the caller read it, or a
    /// row that does not exist, so it can never move a row another node is running.
    /// </summary>
    [Fact]
    public async Task should_not_put_off_the_pickup_of_a_received_row_that_is_held_or_was_attempted()
    {
        // given
        var storage = GetStorage();
        NodeMembership.SetIdentity("defer-dispatch-holder");
        var leased = await _StoreRetryDueAsync(storage, published: false, "defer-dispatch-leased");
        (await _LeaseAsync(storage, published: false, leased, _FutureLease())).Should().BeTrue();
        var attempted = await _StoreRetryDueAsync(storage, published: false, "defer-dispatch-attempted");
        var staleCopy = _CopyLease(attempted);
        staleCopy.Retries = attempted.Retries + 1;
        var missing = _CopyLease(attempted);
        missing.StorageId = Guid.NewGuid();
        var delay = TimeSpan.FromMinutes(5);

        // when
        var heldRow = await storage.DeferReceivedDispatchAsync(_CopyLease(leased), delay, AbortToken);
        var staleRow = await storage.DeferReceivedDispatchAsync(staleCopy, delay, AbortToken);
        var missingRow = await storage.DeferReceivedDispatchAsync(missing, delay, AbortToken);

        // then: each is refused, and the row whose counters did not match is still due
        heldRow.Should().BeFalse("a live lease holds the row");
        staleRow.Should().BeFalse("the row's retry counter is not the one the caller read");
        missingRow.Should().BeFalse();
        (await _PickUpRetriesAsync(storage, published: false))
            .Should()
            .Contain(m => m.StorageId == attempted.StorageId);
    }

    /// <summary>
    /// A deferral that reaches the store after the row's success write, carrying the counters the waiting node read
    /// before the row ran, writes nothing: a finished row stays finished and never falls due for retry pickup again.
    /// </summary>
    [Fact]
    public async Task should_not_put_off_the_pickup_of_a_received_row_that_finished_after_the_caller_read_it()
    {
        // given: a waiting node's copy of a row, and the row's success write landing before that node's deferral
        var storage = GetStorage();
        var finished = await _StoreRetryDueAsync(storage, published: false, "defer-dispatch-finished");
        var waitingCopy = _CopyLease(finished);
        (await storage.ChangeReceiveStateAsync(finished, StatusName.Succeeded, cancellationToken: AbortToken))
            .Should()
            .BeTrue();

        // when
        var deferred = await storage.DeferReceivedDispatchAsync(waitingCopy, TimeSpan.FromMinutes(5), AbortToken);

        // then
        deferred.Should().BeFalse("the row is terminal");
        var stored = await storage.GetMonitoringApi().GetReceivedMessageAsync(finished.StorageId, AbortToken);
        stored!.StatusName.Should().Be(StatusName.Succeeded);
        stored.NextRetryAt.Should().BeNull();
        (await _PickUpRetriesAsync(storage, published: false))
            .Should()
            .NotContain(m => m.StorageId == finished.StorageId);
    }

    /// <summary>
    /// Lets <paramref name="elapsed"/> pass for the rows' lease and retry deadlines, and returns how far the stored
    /// deadlines moved back. A store that compares them with its own clock decides the same from a deadline moved
    /// back as from time that passed, so the rows prove the same without the test depending on how long a wait really
    /// took. A store whose deadlines cannot be moved has the time itself pass, and nothing moves back. Only for a step
    /// in which nothing else runs meanwhile, and never for a node whose clock disagrees with the store's: that
    /// decision has to see real time pass.
    /// </summary>
    private async Task<TimeSpan> _ElapseForRowsAsync(bool published, TimeSpan elapsed, params Guid[] storageIds)
    {
        // Whole milliseconds, rounded up, so every store moves its deadlines by exactly the amount returned.
        var moved = TimeSpan.FromMilliseconds(Math.Ceiling(elapsed.TotalMilliseconds));
        if (await TryBackdateDeadlinesAsync(published, storageIds, moved, AbortToken))
        {
            return moved;
        }

        await _ElapseAsync(elapsed);

        return TimeSpan.Zero;
    }

    private async Task<MediumMessage> _StoreRetryDueAsync(IDataStorage storage, bool published, string name)
    {
        var message = published
            ? await storage.StoreMessageAsync(name, CreateMessage(), cancellationToken: AbortToken)
            : await storage.StoreReceivedMessageAsync(name, $"{name}-group", CreateMessage(), AbortToken);
        var scheduled = published
            ? await storage.ChangePublishStateAsync(
                message,
                StatusName.Failed,
                retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
                cancellationToken: AbortToken
            )
            : await storage.ChangeReceiveStateAsync(
                message,
                StatusName.Failed,
                retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
                cancellationToken: AbortToken
            );
        scheduled.Should().BeTrue();

        return message;
    }

    private static async Task<bool> _LeaseAsync(
        IDataStorage storage,
        bool published,
        MediumMessage message,
        TimeSpan lease
    ) =>
        published
            ? await storage.LeasePublishAsync(message, lease, AbortToken)
            : await storage.LeaseReceiveAsync(message, lease, AbortToken);

    private static async Task<bool> _RenewAsync(
        IDataStorage storage,
        bool published,
        MediumMessage message,
        TimeSpan lease
    ) =>
        published
            ? await storage.RenewPublishLeaseAsync(message, lease, AbortToken)
            : await storage.RenewReceiveLeaseAsync(message, lease, AbortToken);

    /// <summary>Another holder of the same row and lease generation, so a write through it cannot move the original.</summary>
    private static MediumMessage _CopyLease(MediumMessage message) =>
        new()
        {
            StorageId = message.StorageId,
            Origin = message.Origin,
            Content = message.Content,
            Lane = message.Lane,
            Retries = message.Retries,
            InlineAttempts = message.InlineAttempts,
            Lease = message.Lease,
            InboxAttemptFence = message.InboxAttemptFence,
        };
}
