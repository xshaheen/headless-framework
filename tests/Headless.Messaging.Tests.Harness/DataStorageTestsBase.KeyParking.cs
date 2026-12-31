// Copyright (c) Mahmoud Shaheen. All rights reserved.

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
        storage.SupportsKeyParking.Should().BeTrue();
        (await storage.GetSequenceBlockAsync(second, AbortToken))
            .Should()
            .Be(new SequenceBlock(TimeSpan.Zero, IsParked: true));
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

        (await storage.ParkReceivedMessageAsync(later, _ParkedKeyRecheck, AbortToken)).Should().BeFalse();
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
        var putOff = await storage.ParkReceivedMessageAsync(parked, _ParkedKeyRecheck, AbortToken);
        var freePutOff = await storage.ParkReceivedMessageAsync(free, _ParkedKeyRecheck, AbortToken);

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
        var putOff = await storage.ParkReceivedMessageAsync(waiting, _ParkedKeyRecheck, AbortToken);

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
}
