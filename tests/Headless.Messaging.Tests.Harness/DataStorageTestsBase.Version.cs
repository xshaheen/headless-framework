// Copyright (c) Mahmoud Shaheen. All rights reserved.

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

        (await _PickUpAsync(storage)).Should().Contain(rows.All);
    }

    public virtual async Task should_leave_rows_of_another_stored_version_until_the_upgrade_statements_run()
    {
        // given: pending rows a host with its own version stored
        var oldVersion = "v" + Guid.NewGuid().ToString("N")[..12];
        var (storage, _) = CreateSchedulingTestStorage(TimeProvider);
        var rows = await _StorePendingRowsAsync(storage);
        var revocable = await _StoreDelayedAsync(storage);

        foreach (var storageId in rows.All.Append(revocable))
        {
            await SetStoredVersionAsync(storageId, oldVersion, AbortToken);
        }

        // then: nothing takes them
        (await _PickUpAsync(storage)).Should().NotIntersectWith(rows.All);
        (await ((IMessageRevocationStorage)storage).RevokeAsync(revocable, AbortToken))
            .Should()
            .Be(MessageRevocationResult.NotFound);

        // when
        await RunVersionUpgradeStatementsAsync(oldVersion, AbortToken);

        // then
        (await ((IMessageRevocationStorage)storage).RevokeAsync(revocable, AbortToken))
            .Should()
            .Be(MessageRevocationResult.Revoked);
        (await _PickUpAsync(storage)).Should().Contain(rows.All);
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

    /// <summary>Takes what every pickup path finds: published retries, received retries, and due delayed rows.</summary>
    private static async Task<IReadOnlyList<Guid>> _PickUpAsync(IDataStorage storage)
    {
        var published = await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken);
        var received = await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken);
        var delayed = new List<MediumMessage>();
        await storage.ScheduleMessagesOfDelayedAsync(
            (_, messages) =>
            {
                delayed.AddRange(messages);
                return ValueTask.CompletedTask;
            },
            AbortToken
        );

        return [.. published.Concat(received).Concat(delayed).Select(message => message.StorageId)];
    }

    private sealed record PendingRows(Guid Published, Guid Received, Guid Delayed)
    {
        public IReadOnlyList<Guid> All => [Published, Received, Delayed];
    }
}
