// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Messaging;
using Headless.Messaging.Persistence;

namespace Tests;

/// <summary>
/// A sequential consumer that parks its keys: a row admitted to park its key keeps the key when it fails for good, so
/// the later rows of the key stay blocked, stay out of retry pickup, and outlive every delete until an operator acts.
/// </summary>
public abstract partial class DataStorageTestsBase
{
    private static readonly TimeSpan _ParkedKeyRecheck = TimeSpan.FromDays(1);

    [Fact]
    public async Task should_hold_later_rows_of_a_key_after_a_row_that_parks_it_fails_for_good()
    {
        // given: three rows of one key, and a row of another key
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var failed = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);
        var second = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);
        var third = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);
        var otherKey = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyB, parksKey: true);
        (await storage.GetSequenceBlockAsync(second, AbortToken))!.Value.IsParked.Should().BeFalse("it still runs");

        // when
        await _EndSequencedAttemptAsync(storage, failed, StatusName.Failed, retryDelay: null);

        // then: both later rows wait for the operator, and the other key runs
        (await storage.GetSequenceBlockAsync(second, AbortToken))
            .Should()
            .Be(new SequenceBlock(TimeSpan.Zero) { IsParked = true });
        (await storage.GetSequenceBlockAsync(third, AbortToken))!.Value.IsParked.Should().BeTrue();
        (await storage.GetSequenceBlockAsync(otherKey, AbortToken)).Should().BeNull();

        // then: a row admitted while the key is parked waits too
        var admittedLater = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);
        (await storage.GetSequenceBlockAsync(admittedLater, AbortToken))!.Value.IsParked.Should().BeTrue();
    }

    [Theory]
    [InlineData(StatusName.Succeeded, false)]
    [InlineData(StatusName.Failed, true)]
    public async Task should_not_park_a_key_when_its_row_succeeds_or_still_has_a_retry(StatusName state, bool retries)
    {
        // given
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var earlier = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);
        var later = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);

        // when
        await _EndSequencedAttemptAsync(
            storage,
            earlier,
            state,
            retries ? RetryDelay.Exactly(TimeSpan.FromMinutes(5)) : null
        );

        // then: success frees the key, and a pending retry blocks it as it does without parking
        var block = await storage.GetSequenceBlockAsync(later, AbortToken);
        if (retries)
        {
            block!.Value.IsParked.Should().BeFalse();
        }
        else
        {
            block.Should().BeNull();
        }

        (await storage.Parking().ParkReceivedMessageAsync(later, _ParkedKeyRecheck, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_keep_a_parked_row_out_of_retry_pickup_until_its_recheck()
    {
        // given: a parked key with one waiting row, and a free key, both due now
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var failed = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);
        var parked = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);
        var free = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyB, parksKey: true);
        await _EndSequencedAttemptAsync(storage, failed, StatusName.Failed, retryDelay: null);
        (await storage.DeferReceivedDispatchAsync(parked, TimeSpan.Zero, AbortToken)).Should().BeTrue();
        (await storage.DeferReceivedDispatchAsync(free, TimeSpan.Zero, AbortToken)).Should().BeTrue();

        // when
        var putOff = await storage.Parking().ParkReceivedMessageAsync(parked, _ParkedKeyRecheck, AbortToken);
        var freePutOff = await storage.Parking().ParkReceivedMessageAsync(free, _ParkedKeyRecheck, AbortToken);

        // then: only the row of the parked key left the pickup
        putOff.Should().BeTrue();
        freePutOff.Should().BeFalse();
        var claimed = (await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken))
            .Select(static message => message.StorageId)
            .ToList();
        claimed.Should().Contain(free.StorageId).And.NotContain(parked.StorageId);
    }

    [Fact]
    public async Task should_not_put_off_a_parked_row_that_an_attempt_holds()
    {
        // given: a waiting row of a parked key that a claim leased since its block was read
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var failed = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);
        var waiting = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);
        await _EndSequencedAttemptAsync(storage, failed, StatusName.Failed, retryDelay: null);
        (await storage.LeaseReceiveAsync(waiting, TimeSpan.FromMinutes(1), AbortToken)).Should().BeTrue();

        // when
        var putOff = await storage.Parking().ParkReceivedMessageAsync(waiting, _ParkedKeyRecheck, AbortToken);

        // then
        putOff.Should().BeFalse();
    }

    [Fact]
    public async Task should_never_delete_the_row_that_parks_a_key()
    {
        // given: a row that parks its key, admitted with the shortest retention, and an ordinary row
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var failed = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);
        var waiting = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);
        var ordinary = await _AdmitSequencedAsync(storage, consumer, sequenceKey: null);
        await _EndSequencedAttemptAsync(storage, failed, StatusName.Failed, retryDelay: null);
        await _EndSequencedAttemptAsync(storage, ordinary, StatusName.Failed, retryDelay: null);

        // when
        var single = await storage.DeleteReceivedMessageAsync(failed.StorageId, AbortToken);
        var many = await storage.DeleteReceivedMessagesAsync([failed.StorageId, ordinary.StorageId], AbortToken);

        // then: the ordinary row went, and the key is still parked
        single.Should().Be(0);
        many.Should().Be(1);
        (await storage.GetSequenceBlockAsync(waiting, AbortToken))!.Value.IsParked.Should().BeTrue();

        // then: the row has no expiry at all, so no purge selects it however late it runs
        var generations = await storage
            .GetInboxOperationsApi()
            .QueryAsync(new InboxGenerationQuery { ConsumerIdentity = consumer }, _Operator(), AbortToken);
        generations
            .Items.Single(generation => generation.StorageId == failed.StorageId)
            .EffectiveExpiresAt.Should()
            .BeNull();
    }

    [Fact]
    public async Task should_release_the_key_of_a_failed_row_whose_attempt_gives_it_up()
    {
        // given: a row that parks its key, and a later row of the key
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var expired = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);
        var later = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);

        // when: its attempt ends it the way an expired request ends
        expired.ReleasesKey = true;
        await _EndSequencedAttemptAsync(storage, expired, StatusName.Failed, retryDelay: null);

        // then: nothing waits for an operator, and the row's retention runs
        (await storage.GetSequenceBlockAsync(later, AbortToken)).Should().BeNull();
        (await _ReadParkedKeysAsync(storage, consumer)).TotalItems.Should().Be(0);
        (await _ReadGenerationAsync(storage, expired.StorageId)).EffectiveExpiresAt.Should().NotBeNull();
    }

    [Fact]
    public async Task should_leave_a_leased_row_and_a_row_about_to_fall_due_alone_when_a_key_is_released()
    {
        // given: behind a parked key, one row put off for a day, one an attempt holds, and one that falls due by itself
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var (failed, putOff, leased) = await _ParkKeyAsync(storage, consumer);
        var fresh = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);
        (await storage.LeaseReceiveAsync(leased, TimeSpan.FromMinutes(1), AbortToken)).Should().BeTrue();

        // when
        await storage.GetInboxOperationsApi().DiscardAsync(_ResolveRequest(failed), AbortToken);

        // then: only the row that nothing else would have woken is due now
        var claimed = (await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken))
            .Select(static message => message.StorageId)
            .ToList();
        claimed.Should().Contain(putOff.StorageId).And.NotContain([leased.StorageId, fresh.StorageId]);
    }

    [Fact]
    public async Task should_refuse_a_parked_key_read_and_a_discard_without_an_authenticated_operator()
    {
        // given
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var (failed, second, _) = await _ParkKeyAsync(storage, consumer);
        var operations = storage.GetInboxOperationsApi();
        var nobody = new OperatorAuthorizationContext(new ClaimsPrincipal(new ClaimsIdentity()));

        // when
        var read = async () => await operations.QueryParkedKeysAsync(new ParkedKeyQuery(), nobody, AbortToken);
        var discard = async () =>
            await operations.DiscardAsync(_ResolveRequest(failed) with { Authorization = nobody }, AbortToken);

        // then
        await read.Should().ThrowAsync<UnauthorizedAccessException>();
        await discard.Should().ThrowAsync<UnauthorizedAccessException>();
        (await storage.GetSequenceBlockAsync(second, AbortToken))!.Value.IsParked.Should().BeTrue();
    }

    /// <summary>
    /// Verifies that a release of a key and a put-off behind it take the key's lock, so whichever comes first, no row stays
    /// put off after the release. An admission that has not committed holds the lock while both start.
    /// </summary>
    protected async Task VerifyKeyReleaseSerializesWithParkingAsync(
        Func<CancellationToken, Task> waitForSequenceLockWaitersAsync
    )
    {
        var (storage, _) = CreateSchedulingTestStorage(TimeProvider);
        var relational = storage.Should().BeOfType<RelationalDataStorage>().Subject;
        var consumer = _SequenceConsumer();
        var (failed, second, third) = await _ParkKeyAsync(storage, consumer);
        var inserted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        relational.OnAfterKeyedAdmissionInsertForTest = async ct =>
        {
            inserted.TrySetResult();
            await commit.Task.WaitAsync(ct).ConfigureAwait(false);
        };

        try
        {
            // given
            var admission = _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);
            await inserted.Task.Bounded();
            relational.OnAfterKeyedAdmissionInsertForTest = null;

            // when
            var discard = storage.GetInboxOperationsApi().DiscardAsync(_ResolveRequest(failed), AbortToken).AsTask();
            var putOff = storage.Parking().ParkReceivedMessageAsync(second, _ParkedKeyRecheck, AbortToken).AsTask();
            await waitForSequenceLockWaitersAsync(AbortToken);

            // then: both wait for the lock, and both rows are due once they are through
            discard.IsCompleted.Should().BeFalse();
            putOff.IsCompleted.Should().BeFalse();
            commit.TrySetResult();
            await admission;
            (await discard).Outcome.Should().Be(InboxOperationOutcome.Applied);
            await putOff;
            (await _ClaimAllAsync(storage, second.StorageId, third.StorageId)).Should().HaveCount(2);
        }
        finally
        {
            relational.OnAfterKeyedAdmissionInsertForTest = null;
            commit.TrySetResult();
        }
    }

    /// <summary>
    /// Verifies that a row the retry pickup cannot read, which it ends as failed without knowing the consumer, parks its
    /// key when it was admitted to. Only a provider that deserializes stored envelopes can hold such a row.
    /// </summary>
    protected async Task VerifyPoisonRowParksItsKeyAsync()
    {
        // given: an unreadable row admitted to park its key, and a later row of the key
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var poison = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);
        var later = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);
        await PreparePoisonInboxRecoveryAsync(poison.StorageId, AbortToken);

        // when
        _ = await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken);

        // then
        var state = await ReadInboxPoisonStateAsync(poison.StorageId, AbortToken);
        state.StatusName.Should().Be(nameof(StatusName.Failed));
        state.NextRetryAt.Should().BeNull();
        state.EffectiveExpiresAt.Should().BeNull("its retention starts when the key is released");
        (await storage.GetSequenceBlockAsync(later, AbortToken))!.Value.IsParked.Should().BeTrue();
    }

    [Fact]
    public async Task should_run_a_replayed_row_in_its_own_place_before_the_rows_that_waited_behind_it()
    {
        // given: a parked key with two rows put off for a day
        var storage = GetStorage();
        var (failed, second, third) = await _ParkKeyAsync(storage, _SequenceConsumer());

        // when
        var replayed = await storage.GetInboxOperationsApi().ForceReprocessAsync(_ResolveRequest(failed), AbortToken);

        // then: the replay stands before both, and each row runs once the one before it finished
        replayed.Outcome.Should().Be(InboxOperationOutcome.Applied);
        var claimed = await _ClaimAllAsync(storage, replayed.ChildStorageId!.Value, second.StorageId, third.StorageId);
        var child = claimed[0];
        second = claimed[1];
        (await storage.GetSequenceBlockAsync(child, AbortToken)).Should().BeNull();
        (await storage.GetSequenceBlockAsync(second, AbortToken))!.Value.IsParked.Should().BeFalse("the replay runs");
        await _EndSequencedAttemptAsync(storage, child, StatusName.Succeeded, retryDelay: null, isClaimed: true);

        (await storage.GetSequenceBlockAsync(second, AbortToken)).Should().BeNull();
        (await storage.GetSequenceBlockAsync(third, AbortToken)).Should().NotBeNull("the second row runs first");
        await _EndSequencedAttemptAsync(storage, second, StatusName.Succeeded, retryDelay: null, isClaimed: true);
        (await storage.GetSequenceBlockAsync(third, AbortToken)).Should().BeNull();

        // then: the replayed row started its retention when it gave the key up
        (await _ReadGenerationAsync(storage, failed.StorageId)).EffectiveExpiresAt.Should().NotBeNull();
    }

    [Fact]
    public async Task should_park_the_key_again_when_its_replay_fails_for_good()
    {
        // given
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var (failed, second, _) = await _ParkKeyAsync(storage, consumer);
        var operations = storage.GetInboxOperationsApi();
        var replayed = await operations.ForceReprocessAsync(_ResolveRequest(failed), AbortToken);
        var child = await _ClaimAsync(storage, replayed.ChildStorageId!.Value);

        // when
        await _EndSequencedAttemptAsync(storage, child, StatusName.Failed, retryDelay: null, isClaimed: true);

        // then: the replay, not the row it replayed, now holds the key
        (await storage.GetSequenceBlockAsync(second, AbortToken))!.Value.IsParked.Should().BeTrue();
        var parked = await _ReadParkedKeysAsync(storage, consumer);
        parked.TotalItems.Should().Be(1);
        parked.Items.Single().StorageId.Should().Be(child.StorageId);
        parked.Items.Single().IncarnationId.Should().Be(replayed.ChildIncarnationId!.Value);

        // then: it takes a second replay, which still stands before the waiting rows
        var again = await operations.ForceReprocessAsync(
            _ResolveRequest(failed) with
            {
                ExpectedIncarnationId = replayed.ChildIncarnationId.Value,
            },
            AbortToken
        );
        again.Outcome.Should().Be(InboxOperationOutcome.Applied);
        var grandchild = await _ClaimAsync(storage, again.ChildStorageId!.Value);
        (await storage.GetSequenceBlockAsync(grandchild, AbortToken)).Should().BeNull();
        (await storage.GetSequenceBlockAsync(second, AbortToken)).Should().NotBeNull();
    }

    [Fact]
    public async Task should_run_the_waiting_rows_in_order_after_a_discard_and_keep_the_failed_row()
    {
        // given
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var (failed, second, third) = await _ParkKeyAsync(storage, consumer);
        var operations = storage.GetInboxOperationsApi();
        var request = _ResolveRequest(failed);

        // when
        var discarded = await operations.DiscardAsync(request, AbortToken);
        var repeated = await operations.DiscardAsync(request, AbortToken);
        var secondDiscard = await operations.DiscardAsync(request with { OperationId = Guid.NewGuid() }, AbortToken);

        // then: one discard applies, its repeat returns the first receipt, and a later one finds no key to release
        discarded.Outcome.Should().Be(InboxOperationOutcome.Applied);
        discarded.IsReplay.Should().BeFalse();
        repeated.Outcome.Should().Be(InboxOperationOutcome.Applied);
        repeated.IsReplay.Should().BeTrue();
        secondDiscard.Outcome.Should().Be(InboxOperationOutcome.StateConflict);

        // then: the waiting rows are due now and run in order
        await _ClaimAsync(storage, second.StorageId);
        (await storage.GetSequenceBlockAsync(second, AbortToken)).Should().BeNull();
        (await storage.GetSequenceBlockAsync(third, AbortToken)).Should().NotBeNull();

        // then: the failed row stays as history, under ordinary retention
        var history = await _ReadGenerationAsync(storage, failed.StorageId);
        history.Status.Should().Be(StatusName.Failed);
        history.EffectiveExpiresAt.Should().NotBeNull();
        (await _ReadParkedKeysAsync(storage, consumer)).TotalItems.Should().Be(0);
        (await operations.PurgeAsync(request with { OperationId = Guid.NewGuid() }, AbortToken))
            .Outcome.Should()
            .Be(InboxOperationOutcome.Applied);
    }

    [Fact]
    public async Task should_wake_every_waiting_row_when_there_are_more_than_one_batch_wakes()
    {
        // given: five parked rows, and a store that wakes two at a time
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var (failed, second, third) = await _ParkKeyAsync(storage, consumer);
        List<Guid> waiting = [second.StorageId, third.StorageId];
        for (var i = 0; i < 3; i++)
        {
            var row = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);
            (await storage.Parking().ParkReceivedMessageAsync(row, _ParkedKeyRecheck, AbortToken)).Should().BeTrue();
            waiting.Add(row.StorageId);
        }

        var relational = storage as RelationalDataStorage;
        var batchSize = relational?.WakeBatchSizeForTest;
        relational?.WakeBatchSizeForTest = 2;

        try
        {
            // when
            await storage.GetInboxOperationsApi().DiscardAsync(_ResolveRequest(failed), AbortToken);

            // then
            (await _ClaimAllAsync(storage, [.. waiting])).Should().HaveCount(5);
        }
        finally
        {
            relational?.WakeBatchSizeForTest = batchSize!.Value;
        }
    }

    [Fact]
    public async Task should_refuse_to_purge_the_row_that_parks_a_key_and_skip_it_in_a_purge_over_a_filter()
    {
        // given: a parked key, and an ordinary failed row of the same consumer
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var (failed, second, _) = await _ParkKeyAsync(storage, consumer);
        var ordinary = await _AdmitSequencedAsync(storage, consumer, sequenceKey: null);
        await _EndSequencedAttemptAsync(storage, ordinary, StatusName.Failed, retryDelay: null);
        var operations = storage.GetInboxOperationsApi();

        // when
        var purged = await operations.PurgeAsync(_ResolveRequest(failed), AbortToken);
        var deletable = await _ReadWholeScopeAsync(
            operations,
            _InboxScope(MessageOperationKind.Delete, consumer, _Now().AddMinutes(1)),
            chunkSize: 100
        );
        var replayable = await _ReadWholeScopeAsync(
            operations,
            _InboxScope(MessageOperationKind.ReExecute, consumer, _Now().AddMinutes(1)),
            chunkSize: 100
        );

        // then
        purged.Outcome.Should().Be(InboxOperationOutcome.KeyParked);
        (await storage.GetSequenceBlockAsync(second, AbortToken))!.Value.IsParked.Should().BeTrue();
        deletable.Select(static target => target.StorageId).Should().Equal(ordinary.StorageId);
        replayable
            .Select(static target => target.StorageId)
            .Should()
            .BeEquivalentTo([failed.StorageId, ordinary.StorageId]);
    }

    [Fact]
    public async Task should_let_a_discard_end_the_replay_of_a_parked_row_whose_consumer_is_gone()
    {
        // given: a replay that a host without the consumer put aside
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var (failed, second, _) = await _ParkKeyAsync(storage, consumer);
        var operations = storage.GetInboxOperationsApi();
        var replayed = await operations.ForceReprocessAsync(_ResolveRequest(failed), AbortToken);
        var child = await _ClaimAsync(storage, replayed.ChildStorageId!.Value);
        (await _ReadParkedKeysAsync(storage, consumer)).TotalItems.Should().Be(0, "a replay that can run needs no one");
        (await _ReadKeyHoldersAsync(storage, consumer)).Should().BeEmpty();
        (await storage.DeferReceivedInboxOrphanAsync(child, AbortToken)).Should().BeTrue();
        var request = _ResolveRequest(failed) with
        {
            ExpectedIncarnationId = replayed.ChildIncarnationId!.Value,
            ExpectedStatus = StatusName.Scheduled,
        };

        // when
        var listed = (await _ReadParkedKeysAsync(storage, consumer)).Items.Single();
        var holders = await _ReadKeyHoldersAsync(storage, consumer);
        var purged = await operations.PurgeAsync(request with { OperationId = Guid.NewGuid() }, AbortToken);
        var deleted = await storage.DeleteReceivedMessageAsync(child.StorageId, AbortToken);
        var stillBlocked = await storage.GetSequenceBlockAsync(second, AbortToken);
        var discarded = await operations.DiscardAsync(request, AbortToken);

        // then
        listed.StorageId.Should().Be(child.StorageId);
        holders.Should().Equal(child.StorageId);
        listed.Status.Should().Be(StatusName.Scheduled);
        listed.FailedAt.Should().BeNull();
        purged.Outcome.Should().Be(InboxOperationOutcome.KeyParked);
        deleted.Should().Be(0);
        stillBlocked.Should().NotBeNull();
        discarded.Outcome.Should().Be(InboxOperationOutcome.Applied);
        (await storage.GetSequenceBlockAsync(second, AbortToken)).Should().BeNull();
        var ended = await _ReadGenerationAsync(storage, child.StorageId);
        ended.Status.Should().Be(StatusName.Failed);
        ended.TerminalAt.Should().NotBeNull();
        ended.EffectiveExpiresAt.Should().NotBeNull();
    }

    [Fact]
    public async Task should_make_a_replayed_row_wait_for_an_earlier_unfinished_row_of_its_key()
    {
        // given: the second row of a key fails for good while the first still has a retry pending
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var first = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);
        var second = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);
        await _EndSequencedAttemptAsync(storage, second, StatusName.Failed, retryDelay: null);
        await _EndSequencedAttemptAsync(
            storage,
            first,
            StatusName.Failed,
            RetryDelay.Exactly(TimeSpan.FromMinutes(30))
        );

        // when
        var replayed = await storage.GetInboxOperationsApi().ForceReprocessAsync(_ResolveRequest(second), AbortToken);

        // then: the replay waits, and the first row keeps its retry delay
        var child = await _ClaimAsync(storage, replayed.ChildStorageId!.Value);
        var block = await storage.GetSequenceBlockAsync(child, AbortToken);
        block!.Value.IsParked.Should().BeFalse();
        block.Value.Wait.Should().BeGreaterThan(TimeSpan.FromMinutes(20));
    }

    [Fact]
    public async Task should_replay_outside_the_key_order_when_the_consumer_releases_its_keys()
    {
        // given: a failed row that released its key, and a later row of the key
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var failed = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);
        var later = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA);
        await _EndSequencedAttemptAsync(storage, failed, StatusName.Failed, retryDelay: null);
        var before = await _ReadGenerationAsync(storage, failed.StorageId);

        // when
        var replayed = await storage.GetInboxOperationsApi().ForceReprocessAsync(_ResolveRequest(failed), AbortToken);

        // then: neither row waits for the other, and the failed row's retention is untouched
        var child = await _ClaimAsync(storage, replayed.ChildStorageId!.Value);
        (await storage.GetSequenceBlockAsync(child, AbortToken)).Should().BeNull();
        (await storage.GetSequenceBlockAsync(later, AbortToken)).Should().BeNull();
        (await _ReadGenerationAsync(storage, failed.StorageId))
            .EffectiveExpiresAt.Should()
            .Be(before.EffectiveExpiresAt);
    }

    [Fact]
    public async Task should_list_parked_keys_by_page_with_the_number_of_messages_behind_each()
    {
        // given: two parked keys of one consumer, with two rows and one row waiting, and another consumer's key
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var (first, _, _) = await _ParkKeyAsync(storage, consumer);
        var second = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyB, parksKey: true);
        _ = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyB, parksKey: true);
        await _EndSequencedAttemptAsync(storage, second, StatusName.Failed, retryDelay: null);
        _ = await _ParkKeyAsync(storage, _SequenceConsumer());

        // when
        var firstPage = await _ReadParkedKeysAsync(storage, consumer, page: 0, pageSize: 1);
        var secondPage = await _ReadParkedKeysAsync(storage, consumer, page: 1, pageSize: 1);
        var everyConsumer = await _ReadParkedKeysAsync(storage, consumer: null, pageSize: 200);

        // then: each key is on one page, the longest parked first; a store with a frozen clock parks both at once
        firstPage.TotalItems.Should().Be(2);
        var views = new[] { firstPage.Items.Single(), secondPage.Items.Single() };
        views.Select(static entry => entry.FailedAt).Should().BeInAscendingOrder();
        var view = views.Single(entry => entry.StorageId == first.StorageId);
        view.IncarnationId.Should().Be(first.InboxGeneration!.IncarnationId);
        view.Status.Should().Be(StatusName.Failed);
        view.ConsumerIdentity.Should().Be(consumer);
        view.Lane.Should().Be(MessageLane.Bus);
        view.MessageName.Should().Be("orders.sequenced");
        view.MessageId.Should().Be(first.Origin.Id);
        view.FailedAt.Should().NotBeNull();
        view.ParkedMessages.Should().Be(2);
        views.Single(entry => entry.StorageId == second.StorageId).ParkedMessages.Should().Be(1);
        everyConsumer.TotalItems.Should().BeGreaterThanOrEqualTo(3);
    }

    [Fact]
    public async Task should_park_a_key_for_every_tenant_that_uses_it_and_name_the_tenant_of_the_failed_message()
    {
        // given: two tenants publish under one routing affinity key, which is all the stored key is made of
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var failed = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true, tenantId: "tenant-a");
        var other = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true, tenantId: "tenant-b");

        // when
        await _EndSequencedAttemptAsync(storage, failed, StatusName.Failed, retryDelay: null);

        // then
        (await storage.GetSequenceBlockAsync(other, AbortToken))!.Value.IsParked.Should().BeTrue();
        (await _ReadParkedKeysAsync(storage, consumer))
            .Items.Should()
            .ContainSingle()
            .Which.TenantId.Should()
            .Be("tenant-a");
    }

    [Fact]
    public async Task should_mark_only_the_row_that_parks_a_key_in_the_message_list()
    {
        // given: a parked key with two rows waiting, and a row that failed for good without parking its key
        var storage = GetStorage();
        var consumer = _SequenceConsumer();
        var (failed, _, _) = await _ParkKeyAsync(storage, consumer);
        var ordinary = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyB);
        await _EndSequencedAttemptAsync(storage, ordinary, StatusName.Failed, retryDelay: null);

        // when
        var parked = await _ReadKeyHoldersAsync(storage, consumer);
        await storage.GetInboxOperationsApi().DiscardAsync(_ResolveRequest(failed), AbortToken);
        var released = await _ReadKeyHoldersAsync(storage, consumer);

        // then
        parked.Should().Equal(failed.StorageId);
        released.Should().BeEmpty();
    }

    [Fact]
    public async Task should_count_parked_keys_and_the_messages_behind_them_in_the_backlog()
    {
        // given: one consumer with two parked keys and three waiting messages, and a key that fails without parking
        var storage = GetStorage();
        var monitoring = storage.GetMonitoringApi();
        var consumer = _SequenceConsumer();
        var releasing = _SequenceConsumer();
        var (first, _, _) = await _ParkKeyAsync(storage, consumer);
        var second = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyB, parksKey: true);
        _ = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyB, parksKey: true);
        await _EndSequencedAttemptAsync(storage, second, StatusName.Failed, retryDelay: null);
        var ordinary = await _AdmitSequencedAsync(storage, releasing, _SequenceKeyA);
        await _EndSequencedAttemptAsync(storage, ordinary, StatusName.Failed, retryDelay: null);

        // when
        var parked = (await monitoring.GetBacklogAsync(AbortToken)).ParkedKeys;

        // then
        parked
            .Where(entry => new[] { consumer, releasing }.Contains(entry.ConsumerIdentity, StringComparer.Ordinal))
            .Should()
            .Equal(_Parked(consumer, keys: 2, messages: 3));

        // when: an operator releases one key
        await storage.GetInboxOperationsApi().DiscardAsync(_ResolveRequest(first), AbortToken);

        // then
        (await monitoring.GetBacklogAsync(AbortToken))
            .ParkedKeys.Single(entry => string.Equals(entry.ConsumerIdentity, consumer, StringComparison.Ordinal))
            .Should()
            .Be(_Parked(consumer, keys: 1, messages: 1));
    }

    private static ParkedKeyBacklog _Parked(string consumer, long keys, long messages) =>
        new()
        {
            ConsumerIdentity = consumer,
            Keys = keys,
            Messages = messages,
        };

    /// <summary>Parks key A of <paramref name="consumer"/> with two rows waiting, both put off for a day.</summary>
    private static async Task<(MediumMessage Failed, MediumMessage Second, MediumMessage Third)> _ParkKeyAsync(
        IDataStorage storage,
        string consumer
    )
    {
        var failed = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);
        var second = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);
        var third = await _AdmitSequencedAsync(storage, consumer, _SequenceKeyA, parksKey: true);
        await _EndSequencedAttemptAsync(storage, failed, StatusName.Failed, retryDelay: null);
        (await storage.Parking().ParkReceivedMessageAsync(second, _ParkedKeyRecheck, AbortToken)).Should().BeTrue();
        (await storage.Parking().ParkReceivedMessageAsync(third, _ParkedKeyRecheck, AbortToken)).Should().BeTrue();

        return (failed, second, third);
    }

    /// <summary>Reads the rows of <paramref name="consumer"/> the message list marks as parking their key.</summary>
    private static async Task<List<Guid>> _ReadKeyHoldersAsync(IDataStorage storage, string consumer)
    {
        var page = await storage
            .GetMonitoringApi()
            .ListMessagesAsync(
                new MessageListQuery { MessageType = MessageType.Subscribe, ConsumerIdentity = consumer },
                after: null,
                pageSize: 50,
                AbortToken
            );
        page.Items.Should().NotBeEmpty();

        return [.. page.Items.Where(static row => row.HoldsParkedKey).Select(static row => row.StorageId)];
    }

    /// <summary>Claims the due row <paramref name="storageId"/> the way the retry pickup does, which proves it is due.</summary>
    private static async Task<MediumMessage> _ClaimAsync(IDataStorage storage, Guid storageId)
    {
        var claimed = await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken);
        return claimed.Single(message => message.StorageId == storageId);
    }

    /// <summary>Claims several due rows in one pickup, returned in the order asked for.</summary>
    private static async Task<List<MediumMessage>> _ClaimAllAsync(IDataStorage storage, params Guid[] storageIds)
    {
        var claimed = (
            await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken)
        ).ToDictionary(static message => message.StorageId);
        return [.. storageIds.Select(id => claimed[id])];
    }

    private static InboxOperationRequest _ResolveRequest(MediumMessage message) =>
        new(
            Guid.NewGuid(),
            message.InboxGeneration!.IncarnationId,
            StatusName.Failed,
            "resolve a parked key",
            _Operator("operator-a")
        );

    private static async Task<InboxGenerationView> _ReadGenerationAsync(IDataStorage storage, Guid storageId)
    {
        var detail = await storage.GetMonitoringApi().GetReceivedMessageAsync(storageId, AbortToken);
        var page = await storage
            .GetInboxOperationsApi()
            .QueryAsync(
                new InboxGenerationQuery { MessageId = detail!.Origin.Id },
                _Operator("operator-a"),
                AbortToken
            );
        return page.Items.Single(generation => generation.StorageId == storageId);
    }

    private static async Task<Headless.Primitives.IndexPage<ParkedKeyView>> _ReadParkedKeysAsync(
        IDataStorage storage,
        string? consumer,
        int page = 0,
        int pageSize = 20
    ) =>
        await storage
            .GetInboxOperationsApi()
            .QueryParkedKeysAsync(
                new ParkedKeyQuery
                {
                    ConsumerIdentity = consumer,
                    CurrentPage = page,
                    PageSize = pageSize,
                },
                _Operator("operator-a"),
                AbortToken
            );
}

file static class KeyParkingStorageExtensions
{
    extension(IDataStorage storage)
    {
        public IKeyParkingStorage Parking() => storage.Should().BeAssignableTo<IKeyParkingStorage>().Subject;
    }
}
