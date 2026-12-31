// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Persistence;

namespace Tests;

/// <summary>
/// The sequence lookup a sequential consumer makes before it runs a keyed received row: an earlier unfinished row of
/// the same consumer and key blocks it, in admission order, and a row stops blocking, and stops being blockable, in
/// the write that makes it terminal.
/// </summary>
public abstract partial class DataStorageTestsBase
{
    private static readonly string _SequenceKeyA = new('a', 64);
    private static readonly string _SequenceKeyB = new('b', 64);

    [Fact]
    public async Task should_never_block_a_received_row_admitted_without_a_sequence_key()
    {
        // given: an unfinished keyed row, then a row of the same consumer without a key
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        _ = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);
        var unkeyed = await _AdmitSequencedAsync(storage, consumer, sequenceKey: null);

        // when
        var block = await storage.GetSequenceBlockAsync(unkeyed, AbortToken);

        // then
        block.Should().BeNull();
    }

    [Fact]
    public async Task should_block_a_keyed_row_while_an_earlier_row_of_its_key_is_unfinished()
    {
        // given
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var earlier = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);
        var later = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);

        // when
        var laterBlock = await storage.GetSequenceBlockAsync(later, AbortToken);
        var earlierBlock = await storage.GetSequenceBlockAsync(earlier, AbortToken);

        // then: only admission order blocks, so the earlier row is free to run
        laterBlock.Should().NotBeNull();
        earlierBlock.Should().BeNull();
    }

    [Fact]
    public async Task should_unblock_a_keyed_row_once_the_earlier_row_of_its_key_succeeds()
    {
        // given
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var earlier = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);
        var later = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);

        // when
        await _EndSequencedAttemptAsync(storage, earlier, StatusName.Succeeded, retryDelay: null);

        // then
        (await storage.GetSequenceBlockAsync(later, AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_unblock_a_keyed_row_once_the_earlier_row_of_its_key_fails_for_good()
    {
        // given
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var earlier = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);
        var later = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);

        // when
        await _EndSequencedAttemptAsync(storage, earlier, StatusName.Failed, retryDelay: null);

        // then
        (await storage.GetSequenceBlockAsync(later, AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_keep_a_keyed_row_blocked_while_the_earlier_row_of_its_key_waits_for_a_delayed_retry()
    {
        // given
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var earlier = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);
        var later = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);
        var retryDelay = TimeSpan.FromMinutes(5);

        // when
        var before = await _StorageNowAsync();
        await _EndSequencedAttemptAsync(storage, earlier, StatusName.Failed, RetryDelay.Exactly(retryDelay));
        var block = await storage.GetSequenceBlockAsync(later, AbortToken);
        var after = await _StorageNowAsync();
        var elapsed = after > before ? after - before : TimeSpan.Zero;

        // then: the block reports the remaining wait until the earlier row is due again, on the store's own clock
        block.Should().NotBeNull();
        block!
            .Value.Wait.Should()
            .BeGreaterThanOrEqualTo(retryDelay - elapsed - TimeSpan.FromSeconds(1))
            .And.BeLessThanOrEqualTo(retryDelay);
    }

    [Fact]
    public async Task should_report_zero_wait_when_the_blocking_row_is_already_due()
    {
        // given: an earlier row whose next retry is due now
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var earlier = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);
        var later = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);
        await _EndSequencedAttemptAsync(storage, earlier, StatusName.Failed, RetryDelay.Exactly(TimeSpan.Zero));

        // when
        var block = await storage.GetSequenceBlockAsync(later, AbortToken);

        // then: still blocked, with no remaining wait on the store's clock
        block.Should().NotBeNull();
        block!.Value.Wait.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public async Task should_not_block_a_keyed_row_behind_another_consumer_or_another_key()
    {
        // given: an unfinished row of key A on one consumer
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        _ = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);

        // when: rows of the same key on another consumer, and of another key on the same consumer, arrive after it
        var otherConsumer = await _AdmitSequencedAsync(storage, _SequenceConsumer(), _SequenceKeyA);
        var otherKey = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyB);

        // then
        (await storage.GetSequenceBlockAsync(otherConsumer, AbortToken)).Should().BeNull();
        (await storage.GetSequenceBlockAsync(otherKey, AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_clear_the_sequence_key_of_a_row_in_the_write_that_makes_it_terminal()
    {
        // given: a later row blocked behind an earlier unfinished one
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var earlier = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);
        var later = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);
        (await storage.GetSequenceBlockAsync(later, AbortToken)).Should().NotBeNull();

        // when: the later row ends first, while the earlier one is still unfinished
        await _EndSequencedAttemptAsync(storage, later, StatusName.Succeeded, retryDelay: null);

        // then: the terminal row holds no key, so nothing can block it, and it blocks nothing after it
        (await storage.GetSequenceBlockAsync(later, AbortToken)).Should().BeNull();
        var next = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);
        var nextBlock = await storage.GetSequenceBlockAsync(next, AbortToken);
        nextBlock.Should().NotBeNull("the earlier row is still unfinished");
        await _EndSequencedAttemptAsync(storage, earlier, StatusName.Succeeded, retryDelay: null);
        (await storage.GetSequenceBlockAsync(next, AbortToken)).Should().BeNull();
    }

    /// <summary>
    /// Verifies that keyed admission and <see cref="IDataStorage.GetSequenceBlockAsync"/> serialize per
    /// <c>(version, consumer identity, sequence key)</c>, so an earlier uncommitted admission cannot be overtaken by a
    /// concurrent admission or skipped by a concurrent block check.
    /// </summary>
    protected async Task VerifyKeyedAdmissionSerializesWithBlockReadsAsync(
        Func<CancellationToken, Task> waitForSequenceLockWaiterAsync
    )
    {
        var (storage, _) = CreateSchedulingTestStorage(TimeProvider);
        var relational = storage.Should().BeOfType<RelationalDataStorage>().Subject;
        var consumer = _SequenceConsumer();

        // First commit baseline rows for the target key, an unrelated key, and another stored version so we can
        // verify both lock contention on the same (version, consumer, key) and non-blocking reads on other keys/versions
        // without hitting SQL Server's serializable range lock on an empty inbox-root-key index during concurrent INSERTs.
        var baseline = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);
        var otherKeyRow = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyB);
        var otherVersionRow = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);
        await SetStoredVersionAsync(otherVersionRow.StorageId, "v2", AbortToken);

        var firstInserted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        relational.OnAfterKeyedAdmissionInsertForTest = async ct =>
        {
            firstInserted.TrySetResult();
            await releaseFirstCommit.Task.WaitAsync(ct).ConfigureAwait(false);
        };

        try
        {
            // Start admitting a new keyed row and pause it right after INSERT, before COMMIT.
            var admitFirstTask = _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);
            await firstInserted.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
            relational.OnAfterKeyedAdmissionInsertForTest = null;

            // Unrelated keys and other versions take distinct sequence locks and do not wait on this in-flight admission.
            (await storage.GetSequenceBlockAsync(otherKeyRow, AbortToken)).Should().BeNull();
            (await storage.GetSequenceBlockAsync(otherVersionRow, AbortToken)).Should().BeNull();

            // A concurrent admission of the same (version, consumer, key) must wait on the sequence transaction lock
            // instead of allocating a higher sequence_no and committing ahead of the first admission.
            var admitSecondTask = _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);
            var blockCheckTask = storage.GetSequenceBlockAsync(baseline, AbortToken).AsTask();
            await waitForSequenceLockWaiterAsync(AbortToken);

            admitSecondTask.IsCompleted.Should().BeFalse("concurrent keyed admission must wait for the earlier commit");
            blockCheckTask.IsCompleted.Should().BeFalse("block check must wait out an uncommitted keyed admission");

            // Release the first admission's commit; both waiters finish in admission order.
            releaseFirstCommit.TrySetResult();
            var first = await admitFirstTask;
            var second = await admitSecondTask;
            (await blockCheckTask).Should().BeNull("baseline is the earliest row of the key");

            // Complete baseline so first is now the sole blocker of second.
            await _EndSequencedAttemptAsync(storage, baseline, StatusName.Succeeded, retryDelay: null);
            (await storage.GetSequenceBlockAsync(first, AbortToken)).Should().BeNull();
            (await storage.GetSequenceBlockAsync(second, AbortToken))
                .Should()
                .NotBeNull("second committed strictly after first and must remain blocked behind it");
        }
        finally
        {
            relational.OnAfterKeyedAdmissionInsertForTest = null;
            releaseFirstCommit.TrySetResult();
        }
    }

    private static string _SequenceConsumer() => $"orders.sequential-{Guid.NewGuid():N}";

    private static async Task<MediumMessage> _AdmitSequencedAsync(
        IDataStorage storage,
        string consumerIdentity,
        string? sequenceKey,
        bool parksKey = false,
        string? tenantId = null
    )
    {
        var origin = CreateMessage(messageName: "orders.sequenced");
        if (tenantId is not null)
        {
            origin.Headers[Headers.TenantId] = tenantId;
        }

        var admitted = await storage.AdmitReceivedMessageAsync(
            origin.Name,
            consumerIdentity,
            "v1",
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = origin,
                Content = string.Empty,
                Lane = MessageLane.Bus,
                SequenceKey = sequenceKey,
                ParksKey = parksKey,
            },
            cancellationToken: AbortToken
        );
        admitted.Disposition.Should().Be(InboxAdmissionDisposition.Winner);

        return admitted.Message;
    }

    /// <summary>Runs one attempt of an admitted row and writes its outcome, the way a dispatch ends one.</summary>
    private static async Task _EndSequencedAttemptAsync(
        IDataStorage storage,
        MediumMessage message,
        StatusName state,
        RetryDelay? retryDelay,
        bool isClaimed = false
    )
    {
        var original = message.InlineAttempts;
        message.InlineAttempts++;
        // A row the retry pickup claimed already holds its lease, so its attempt is only reserved.
        var reserved = isClaimed
            ? await storage.ReserveReceiveAttemptAsync(message, original, AbortToken)
            : await storage.LeaseReceiveAndReserveAttemptAsync(message, TimeSpan.FromMinutes(1), original, AbortToken);
        reserved.Should().BeTrue();
        (
            await storage.ChangeReceiveRetryStateAsync(
                message,
                state,
                MessageContentWrite.Preserve,
                retryDelay,
                keepLease: false,
                message.Retries,
                message.InlineAttempts,
                AbortToken
            )
        )
            .Should()
            .BeTrue();
    }
}
