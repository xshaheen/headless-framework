// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Messaging;
using Headless.Messaging.Persistence;

namespace Tests;

/// <summary>
/// The version a relational store keeps with every row. Each release that let an application choose it wrote the same
/// value by default, so new rows keep that value, and rows that carry another one stay out of every operation until the
/// application's own statement changes them.
/// </summary>
public abstract partial class DataStorageTestsBase
{
    /// <summary>Reads the version stored with a published or received row.</summary>
    protected virtual Task<string?> GetStoredVersionAsync(Guid storageId, CancellationToken cancellationToken)
    {
        throw new NotSupportedException("The store keeps no version with a row.");
    }

    /// <summary>Makes a published or received row look like one a host with its own version stored.</summary>
    protected virtual Task SetStoredVersionAsync(Guid storageId, string version, CancellationToken cancellationToken)
    {
        throw new NotSupportedException("The store keeps no version with a row.");
    }

    /// <summary>Runs the statements an application with its own version runs once when it upgrades.</summary>
    protected virtual Task RunVersionUpgradeStatementsAsync(string oldVersion, CancellationToken cancellationToken)
    {
        throw new NotSupportedException("The store keeps no version with a row.");
    }

    public virtual async Task should_store_rows_under_v1_and_pick_them_up()
    {
        // given
        var (storage, _) = CreateSchedulingTestStorage(TimeProvider);

        // when
        var rows = await _StorePendingRowsAsync(storage);

        // then: the literal is what the released hosts store and read by default, so both sides see these rows
        foreach (var storageId in rows.All)
        {
            (await GetStoredVersionAsync(storageId, AbortToken)).Should().Be("v1");
        }

        _ShouldTakeEach(rows, await _PickUpAsync(storage));
    }

    public virtual async Task should_leave_rows_of_another_stored_version_until_the_upgrade_statements_run()
    {
        // given: pending rows a host with its own version stored
        var oldVersion = "v" + Guid.NewGuid().ToString("N")[..12];
        var (storage, _) = CreateSchedulingTestStorage(TimeProvider);
        var rows = await _StorePendingRowsAsync(storage);
        var revocable = await _StoreDelayedAsync(storage);
        var operated = await _StoreDelayedAsync(storage);
        var operations = storage.GetScheduledDeliveryOperationsApi();
        var scheduled = new ScheduledDeliveryQuery { StorageIds = [operated] };
        var expectedDueAt = (await operations.QueryAsync(scheduled, _Operator(), AbortToken))
            .Items.Single()
            .ExpectedDueAt;

        foreach (var storageId in rows.All.Append(revocable).Append(operated))
        {
            await SetStoredVersionAsync(storageId, oldVersion, AbortToken);
        }

        // then: nothing takes them, and an operator neither sees nor dispatches one
        var untouched = await _PickUpAsync(storage);
        untouched.Retried.Should().NotIntersectWith(rows.All);
        untouched.Scheduled.Should().NotIntersectWith(rows.All);
        untouched.Claimed.Should().NotIntersectWith(rows.All);
        (await ((IMessageRevocationStorage)storage).RevokeAsync(revocable, AbortToken))
            .Should()
            .Be(MessageRevocationResult.NotFound);
        (await operations.QueryAsync(scheduled, _Operator(), AbortToken)).Items.Should().BeEmpty();
        (await operations.DispatchNowAsync(_DispatchRequest(operated, expectedDueAt), AbortToken))
            .Outcome.Should()
            .Be(InboxOperationOutcome.NotFound);

        // when
        await RunVersionUpgradeStatementsAsync(oldVersion, AbortToken);

        // then
        (await ((IMessageRevocationStorage)storage).RevokeAsync(revocable, AbortToken))
            .Should()
            .Be(MessageRevocationResult.Revoked);
        (await operations.DispatchNowAsync(_DispatchRequest(operated, expectedDueAt), AbortToken))
            .Outcome.Should()
            .Be(InboxOperationOutcome.Applied);
        _ShouldTakeEach(rows, await _PickUpAsync(storage));
    }

    public virtual async Task should_not_block_a_keyed_row_behind_an_earlier_row_of_another_version()
    {
        // given: two stored versions in one table, with an unfinished row of the same consumer and key in v1
        var (storage, _) = CreateSchedulingTestStorage(TimeProvider);
        var consumer = _SequenceConsumer();
        _ = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);

        // when: a row of the same consumer and key carries v2, and another arrives under v1
        var otherVersion = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);
        await SetStoredVersionAsync(otherVersion.StorageId, "v2", AbortToken);
        var sameVersionLater = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);

        // then: v2 is unaffected by v1's row, while v1 remains serialized behind its own earlier row
        (await storage.GetSequenceBlockAsync(otherVersion, AbortToken)).Should().BeNull();
        (await storage.GetSequenceBlockAsync(sameVersionLater, AbortToken)).Should().NotBeNull();
    }

    /// <summary>Stores one published and one received row due for a retry, and one delayed row due to be claimed.</summary>
    private async Task<PendingRows> _StorePendingRowsAsync(IDataStorage storage)
    {
        var published = await storage.StoreMessageAsync(
            "stored-version-published",
            CreateMessage(),
            cancellationToken: AbortToken
        );
        var received = await storage.StoreReceivedMessageAsync(
            "stored-version-received",
            $"stored-version-{Guid.NewGuid():N}",
            CreateMessage(),
            AbortToken
        );
        var delayed = await _StoreDelayedAsync(storage);

        await storage.ChangePublishStateAsync(
            published,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            cancellationToken: AbortToken
        );
        await storage.ChangeReceiveStateAsync(
            received,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            cancellationToken: AbortToken
        );

        return new PendingRows(published.StorageId, received.StorageId, delayed);
    }

    // The scheduler claims a delayed row up to two minutes before it is due, so this one is claimable at once.
    private async Task<Guid> _StoreDelayedAsync(IDataStorage storage)
    {
        var stored = await storage.StoreScheduledMessageAsync(
            "stored-version-delayed",
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = CreateMessage(),
                Content = string.Empty,
                Lane = MessageLane.Bus,
            },
            _Now().AddSeconds(90),
            cancellationToken: AbortToken
        );

        return stored.StorageId;
    }

    private static OperatorAuthorizationContext _Operator() =>
        new(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "upgrade-operator")], "test")));

    private static ScheduledDeliveryOperationRequest _DispatchRequest(Guid storageId, DateTimeOffset expectedDueAt) =>
        new(Guid.NewGuid(), storageId, expectedDueAt, "upgrade", _Operator());

    private static void _ShouldTakeEach(PendingRows rows, PickedUpRows taken)
    {
        taken.Retried.Should().Contain([rows.Published, rows.Received]);
        taken.Scheduled.Should().Contain(rows.Delayed);
        taken.Claimed.Should().Contain(rows.Delayed);
    }

    /// <summary>
    /// Takes what every pickup path finds. The callback path for delayed rows runs before the claim, because it leaves
    /// a row delayed while a claim leases it, so each path shows on its own whether it finds the row.
    /// </summary>
    private static async Task<PickedUpRows> _PickUpAsync(IDataStorage storage)
    {
        var published = await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken);
        var received = await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken);
        var scheduled = new List<Guid>();
        await storage.ScheduleMessagesOfDelayedAsync(
            (_, messages) =>
            {
                scheduled.AddRange(messages.Select(message => message.StorageId));
                return ValueTask.CompletedTask;
            },
            AbortToken
        );
        var claimed = await ((IDelayedMessageClaimStorage)storage).ClaimDelayedMessagesAsync(AbortToken);

        return new PickedUpRows(
            [.. published.Concat(received).Select(message => message.StorageId)],
            scheduled,
            [.. claimed.Select(message => message.StorageId)]
        );
    }

    private sealed record PickedUpRows(
        IReadOnlyList<Guid> Retried,
        IReadOnlyList<Guid> Scheduled,
        IReadOnlyList<Guid> Claimed
    );

    private sealed record PendingRows(Guid Published, Guid Received, Guid Delayed)
    {
        public IReadOnlyList<Guid> All => [Published, Received, Delayed];
    }
}
