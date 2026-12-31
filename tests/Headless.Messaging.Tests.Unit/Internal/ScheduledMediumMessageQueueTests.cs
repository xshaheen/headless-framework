// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;
using Tests.Helpers;

namespace Tests.Internal;

public sealed class ScheduledMediumMessageQueueTests : TestBase
{
    [Fact]
    public void should_drop_enqueue_after_disposal_without_throwing()
    {
        var queue = new ScheduledMediumMessageQueue(TimeProvider.System);
        queue.Dispose();

        var act = () =>
            queue.TryEnqueue(_CreateMediumMessage(1), new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).Ticks);

        act.Should().NotThrow().Which.Should().BeFalse();
    }

    [Fact]
    public async Task should_reject_overflow_until_a_due_item_is_consumed()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero));
        using var queue = new ScheduledMediumMessageQueue(timeProvider, capacity: 1);
        var first = _CreateMediumMessage(1);
        var second = _CreateMediumMessage(2);

        queue.TryEnqueue(first, timeProvider.GetUtcNow().Ticks).Should().BeTrue();
        queue.TryEnqueue(second, timeProvider.GetUtcNow().Ticks).Should().BeFalse();

        await using var enumerator = queue.GetConsumingEnumerable(AbortToken).GetAsyncEnumerator(AbortToken);
        (await enumerator.MoveNextAsync()).Should().BeTrue();
        enumerator.Current.Should().BeSameAs(first);

        queue.TryEnqueue(second, timeProvider.GetUtcNow().Ticks).Should().BeTrue();
    }

    [Fact]
    public void should_treat_an_identical_entry_as_already_enqueued_when_at_capacity()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero));
        using var queue = new ScheduledMediumMessageQueue(timeProvider, capacity: 1);
        var message = _CreateMediumMessage(1);
        var sendTime = timeProvider.GetUtcNow().Ticks;

        queue.TryEnqueue(message, sendTime).Should().BeTrue();
        queue.TryEnqueue(_CreateMediumMessage(1), sendTime).Should().BeTrue();

        queue.Count.Should().Be(1);
    }

    [Fact]
    public void should_adopt_the_newest_lease_when_the_same_row_is_enqueued_again()
    {
        // given — the row first arrives as an unleased hand-off, then claimed, then re-claimed.
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero));
        using var queue = new ScheduledMediumMessageQueue(timeProvider);
        var sendTime = timeProvider.GetUtcNow().AddMinutes(5).Ticks;
        var handOff = _CreateMediumMessage(1);
        var firstClaim = _CreateMediumMessage(1);
        firstClaim.Lease = new RowLeaseSnapshot(
            1,
            RowLeaseState.Active,
            timeProvider.GetUtcNow().AddMinutes(10),
            "node-a",
            0
        );
        var secondClaim = _CreateMediumMessage(1);
        secondClaim.Lease = new RowLeaseSnapshot(
            2,
            RowLeaseState.Active,
            timeProvider.GetUtcNow().AddMinutes(20),
            "node-a",
            0
        );

        // when
        queue.TryEnqueue(handOff, sendTime).Should().BeTrue();
        queue.TryEnqueue(firstClaim, sendTime).Should().BeTrue();
        queue.TryEnqueue(secondClaim, sendTime).Should().BeTrue();

        // then — the queued instance carries the lease the store last granted, so its success write is accepted.
        queue.UnorderedItems.Should().ContainSingle().Which.Should().BeSameAs(secondClaim);
    }

    [Fact]
    public void should_keep_the_newer_lease_when_an_older_copy_of_the_row_arrives_late()
    {
        // given
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero));
        using var queue = new ScheduledMediumMessageQueue(timeProvider);
        var sendTime = timeProvider.GetUtcNow().AddMinutes(5).Ticks;
        var claimed = _CreateMediumMessage(1);
        claimed.Lease = new RowLeaseSnapshot(
            2,
            RowLeaseState.Active,
            timeProvider.GetUtcNow().AddMinutes(20),
            "node-a",
            0
        );
        var olderClaim = _CreateMediumMessage(1);
        olderClaim.Lease = new RowLeaseSnapshot(
            1,
            RowLeaseState.Active,
            timeProvider.GetUtcNow().AddMinutes(10),
            "node-a",
            0
        );
        var handOff = _CreateMediumMessage(1);

        // when
        queue.TryEnqueue(claimed, sendTime).Should().BeTrue();
        queue.TryEnqueue(olderClaim, sendTime).Should().BeTrue();
        queue.TryEnqueue(handOff, sendTime).Should().BeTrue();

        // then
        queue.UnorderedItems.Should().ContainSingle().Which.Should().BeSameAs(claimed);
    }

    [Fact]
    public async Task should_upgrade_existing_row_in_place_when_claimed_with_different_send_time_even_at_capacity()
    {
        // given — the row is queued at capacity with sub-microsecond ticks (like a hand-off before PostgreSQL truncation)
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero));
        using var queue = new ScheduledMediumMessageQueue(timeProvider, capacity: 1);
        var originalSendTime = timeProvider.GetUtcNow().AddMinutes(5).AddTicks(7).Ticks;
        var truncatedClaimTime = timeProvider.GetUtcNow().AddMinutes(5).Ticks;

        var handOff = _CreateMediumMessage(1);
        var claimed = _CreateMediumMessage(1);
        claimed.Lease = new RowLeaseSnapshot(
            1,
            RowLeaseState.Active,
            timeProvider.GetUtcNow().AddMinutes(10),
            "node-a",
            0
        );

        queue.TryEnqueue(handOff, originalSendTime).Should().BeTrue();
        queue.IsFull.Should().BeTrue();

        // when — the same row is re-enqueued with a newer lease and a different send time while the queue is full
        queue.TryEnqueue(claimed, truncatedClaimTime).Should().BeTrue();

        // then — it replaces the queued entry in place without taking a second slot and dequeues at the new time
        queue.Count.Should().Be(1);
        queue.UnorderedItems.Should().ContainSingle().Which.Should().BeSameAs(claimed);

        timeProvider.Advance(TimeSpan.FromMinutes(5));
        await using var enumerator = queue.GetConsumingEnumerable(AbortToken).GetAsyncEnumerator(AbortToken);
        (await enumerator.MoveNextAsync()).Should().BeTrue();
        enumerator.Current.Should().BeSameAs(claimed);
        queue.Count.Should().Be(0);
    }

    [Fact]
    public async Task should_wake_consumer_when_existing_row_moves_earlier_by_newer_lease_or_unleased_update()
    {
        // given
        var timeProvider = new TimerSignalingFakeTimeProvider(new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero));
        using var queue = new ScheduledMediumMessageQueue(timeProvider, capacity: 1);
        var now = timeProvider.GetUtcNow().Ticks;
        var handOff = _CreateMediumMessage(1);
        var dispatchedNow = _CreateMediumMessage(1);
        dispatchedNow.Lease = new RowLeaseSnapshot(
            1,
            RowLeaseState.Active,
            timeProvider.GetUtcNow().AddMinutes(10),
            "node-a",
            0
        );

        var enumerator = queue.GetConsumingEnumerable(AbortToken).GetAsyncEnumerator(AbortToken);
        var moveNextTask = enumerator.MoveNextAsync().AsTask();

        queue.TryEnqueue(handOff, now + TimeSpan.FromSeconds(10).Ticks).Should().BeTrue();
        await timeProvider.AdvanceOnTimerAsync(TimeSpan.FromSeconds(1), AbortToken);
        moveNextTask.IsCompleted.Should().BeFalse();

        // when — a newer lease moves the already-queued row forward (for example, dashboard Dispatch Now)
        queue.TryEnqueue(dispatchedNow, now + TimeSpan.FromSeconds(2).Ticks).Should().BeTrue();
        await timeProvider.AdvanceOnTimerAsync(TimeSpan.FromSeconds(1), AbortToken);
        await moveNextTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        enumerator.Current.Should().BeSameAs(dispatchedNow);
        queue.Count.Should().Be(0);

        // when — neither copy holds an active lease: an earlier time wins and wakes the consumer, a later time is ignored
        var unleasedLate = _CreateMediumMessage(2);
        var unleasedEarlier = _CreateMediumMessage(2);
        var unleasedLater = _CreateMediumMessage(2);
        var secondNow = timeProvider.GetUtcNow().Ticks;
        var secondMoveNext = enumerator.MoveNextAsync().AsTask();

        queue.TryEnqueue(unleasedLate, secondNow + TimeSpan.FromSeconds(10).Ticks).Should().BeTrue();
        await timeProvider.WaitForTimerAsync(AbortToken);
        queue.TryEnqueue(unleasedLater, secondNow + TimeSpan.FromSeconds(20).Ticks).Should().BeTrue();
        queue.UnorderedItems.Should().ContainSingle().Which.Should().BeSameAs(unleasedLate);

        queue.TryEnqueue(unleasedEarlier, secondNow + TimeSpan.FromSeconds(2).Ticks).Should().BeTrue();
        await timeProvider.AdvanceOnTimerAsync(TimeSpan.FromSeconds(2), AbortToken);
        await secondMoveNext.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        enumerator.Current.Should().BeSameAs(unleasedEarlier);
        queue.Count.Should().Be(0);

        await enumerator.DisposeAsync();
    }

    [Fact]
    public async Task should_keep_newer_lease_and_send_time_when_older_or_unleased_copy_arrives_with_earlier_time()
    {
        // given
        var timeProvider = new TimerSignalingFakeTimeProvider(new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero));
        using var queue = new ScheduledMediumMessageQueue(timeProvider, capacity: 1);
        var now = timeProvider.GetUtcNow();
        var claimed = _CreateMediumMessage(1);
        claimed.Lease = new RowLeaseSnapshot(2, RowLeaseState.Active, now.AddMinutes(20), "node-a", 0);
        var olderClaim = _CreateMediumMessage(1);
        olderClaim.Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, now.AddMinutes(10), "node-a", 0);
        var handOff = _CreateMediumMessage(1);

        // Start on an empty queue: a change signal left by an earlier enqueue ends the first wait at once, and the
        // re-armed timer then races the clock advance.
        await using var enumerator = queue.GetConsumingEnumerable(AbortToken).GetAsyncEnumerator(AbortToken);
        var moveNextTask = enumerator.MoveNextAsync().AsTask();
        queue.TryEnqueue(claimed, now.AddMinutes(5).Ticks).Should().BeTrue();

        // when
        queue.TryEnqueue(olderClaim, now.AddMinutes(1).Ticks).Should().BeTrue();
        queue.TryEnqueue(handOff, now.AddSeconds(10).Ticks).Should().BeTrue();

        // then — the active higher-generation lease and its send time remain untouched
        queue.Count.Should().Be(1);
        queue.UnorderedItems.Should().ContainSingle().Which.Should().BeSameAs(claimed);

        await timeProvider.AdvanceOnTimerAsync(TimeSpan.FromMinutes(2), AbortToken);
        moveNextTask.IsCompleted.Should().BeFalse();

        timeProvider.Advance(TimeSpan.FromMinutes(3));
        await moveNextTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        enumerator.Current.Should().BeSameAs(claimed);
    }

    [Fact]
    public void should_reflect_all_enqueued_messages_without_removing_them_when_unordered_items()
    {
        // given
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero));
        using var queue = new ScheduledMediumMessageQueue(timeProvider);
        var first = _CreateMediumMessage(1);
        var second = _CreateMediumMessage(2);

        // when
        queue.TryEnqueue(first, timeProvider.GetUtcNow().Ticks).Should().BeTrue();
        queue.TryEnqueue(second, timeProvider.GetUtcNow().Ticks + TimeSpan.FromSeconds(1).Ticks).Should().BeTrue();

        // then
        queue.Count.Should().Be(2);
        queue.UnorderedItems.Should().BeEquivalentTo([first, second]);
        queue.Count.Should().Be(2);
    }

    [Fact]
    public async Task should_yield_due_messages_in_send_time_then_storage_id_order_when_get_consuming_enumerable()
    {
        // given
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero));
        using var queue = new ScheduledMediumMessageQueue(timeProvider);
        var first = _CreateMediumMessage(1);
        var second = _CreateMediumMessage(2);
        var third = _CreateMediumMessage(3);
        var dueAt = timeProvider.GetUtcNow().Ticks;

        queue.TryEnqueue(second, dueAt).Should().BeTrue();
        queue.TryEnqueue(first, dueAt).Should().BeTrue();
        queue.TryEnqueue(third, dueAt + TimeSpan.FromMilliseconds(10).Ticks).Should().BeTrue();

        var enumerator = queue.GetConsumingEnumerable(AbortToken).GetAsyncEnumerator(AbortToken);

        // when
        await enumerator.MoveNextAsync();
        var yieldedFirst = enumerator.Current;
        await enumerator.MoveNextAsync();
        var yieldedSecond = enumerator.Current;

        timeProvider.Advance(TimeSpan.FromMilliseconds(100));
        await enumerator.MoveNextAsync();
        var yieldedThird = enumerator.Current;

        // then
        yieldedFirst.StorageId.Should().Be(_StorageGuid(1));
        yieldedSecond.StorageId.Should().Be(_StorageGuid(2));
        yieldedThird.StorageId.Should().Be(_StorageGuid(3));
        queue.Count.Should().Be(0);

        await enumerator.DisposeAsync();
    }

    [Fact]
    public async Task should_wait_until_future_message_is_due_when_get_consuming_enumerable()
    {
        // given
        var timeProvider = new TimerSignalingFakeTimeProvider(new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero));
        using var queue = new ScheduledMediumMessageQueue(timeProvider);
        var message = _CreateMediumMessage(7);
        var enumerator = queue.GetConsumingEnumerable(AbortToken).GetAsyncEnumerator(AbortToken);

        // Start on an empty queue so the enqueue signal wakes the reader rather than cancelling its first timer.
        var moveNextTask = enumerator.MoveNextAsync().AsTask();
        queue
            .TryEnqueue(message, timeProvider.GetUtcNow().Ticks + TimeSpan.FromMilliseconds(200).Ticks)
            .Should()
            .BeTrue();
        await timeProvider.WaitForTimerAsync(TestContext.Current.CancellationToken);

        // then
        moveNextTask.IsCompleted.Should().BeFalse();

        // when
        timeProvider.Advance(TimeSpan.FromMilliseconds(200));
        await moveNextTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        enumerator.Current.StorageId.Should().Be(_StorageGuid(7));
        queue.Count.Should().Be(0);

        await enumerator.DisposeAsync();
    }

    [Fact]
    public async Task should_reschedule_when_get_consuming_enumerable_earlier_message_is_enqueued()
    {
        // given
        var timeProvider = new TimerSignalingFakeTimeProvider(new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero));
        using var queue = new ScheduledMediumMessageQueue(timeProvider);
        var late = _CreateMediumMessage(8);
        var early = _CreateMediumMessage(9);
        var now = timeProvider.GetUtcNow().Ticks;
        var enumerator = queue.GetConsumingEnumerable(AbortToken).GetAsyncEnumerator(AbortToken);

        // Start on an empty queue so each arm signal belongs to the wait the test is about to advance.
        var moveNextTask = enumerator.MoveNextAsync().AsTask();
        queue.TryEnqueue(late, now + TimeSpan.FromSeconds(10).Ticks).Should().BeTrue();
        await timeProvider.AdvanceOnTimerAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        moveNextTask.IsCompleted.Should().BeFalse();

        queue.TryEnqueue(early, now + TimeSpan.FromSeconds(2).Ticks).Should().BeTrue();
        await timeProvider.AdvanceOnTimerAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        await moveNextTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        enumerator.Current.StorageId.Should().Be(_StorageGuid(9));
        queue.Count.Should().Be(1);

        var lateMoveNextTask = enumerator.MoveNextAsync().AsTask();
        await timeProvider.WaitForTimerAsync(TestContext.Current.CancellationToken);
        lateMoveNextTask.IsCompleted.Should().BeFalse("the later message is not due yet");
        timeProvider.Advance(TimeSpan.FromSeconds(8));
        await lateMoveNextTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        enumerator.Current.StorageId.Should().Be(_StorageGuid(8));
        queue.Count.Should().Be(0);

        await enumerator.DisposeAsync();
    }

    private static MediumMessage _CreateMediumMessage(int storageId)
    {
        var storageGuid = _StorageGuid(storageId);

        return new MediumMessage
        {
            StorageId = storageGuid,
            Origin = new Message(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [Headers.MessageId] = storageGuid.ToString("D"),
                    [Headers.MessageName] = $"message-{storageId}",
                },
                null
            ),
            Content = "{}",
            Lane = MessageLane.Bus,
        };
    }

    private static Guid _StorageGuid(int value)
    {
        return Guid.Parse($"00000000-0000-0000-0000-{value:000000000000}");
    }
}
