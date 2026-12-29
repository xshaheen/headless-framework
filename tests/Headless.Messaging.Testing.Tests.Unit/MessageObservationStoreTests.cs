// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Messaging;
using Headless.Messaging.Testing;
using Headless.Testing;
using Headless.Testing.Tests;

namespace Tests;

public sealed class MessageObservationStoreTests : TestBase
{
    private static RecordedMessage _MakeMessage(
        Type type,
        string id = "msg-1",
        object? payload = null,
        MessageLane lane = MessageLane.Bus
    )
    {
        return new()
        {
            MessageType = type,
            Message = payload ?? Activator.CreateInstance(type)!,
            MessageId = id,
            CorrelationId = null,
            Headers = new Dictionary<string, string?>(StringComparer.Ordinal),
            MessageName = "test-messageName",
            Timestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            Lane = lane,
        };
    }

    // --- Record ---

    [Fact]
    public void record_adds_to_published_collection()
    {
        // given
        var store = new MessageObservationStore();
        var msg = _MakeMessage(typeof(SimpleMessage));

        // when
        store.Record(msg, MessageObservationType.Published);

        // then
        store.Published.Should().ContainSingle().Which.Should().Be(msg);
        store.Consumed.Should().BeEmpty();
        store.Faulted.Should().BeEmpty();
    }

    [Fact]
    public void record_adds_to_consumed_collection()
    {
        // given
        var store = new MessageObservationStore();
        var msg = _MakeMessage(typeof(SimpleMessage));

        // when
        store.Record(msg, MessageObservationType.Consumed);

        // then
        store.Consumed.Should().ContainSingle().Which.Should().Be(msg);
        store.Published.Should().BeEmpty();
        store.Faulted.Should().BeEmpty();
    }

    [Fact]
    public void record_adds_to_faulted_collection()
    {
        // given
        var store = new MessageObservationStore();
        var msg = _MakeMessage(typeof(SimpleMessage), payload: new SimpleMessage { Value = "err" });

        // when
        store.Record(msg, MessageObservationType.Faulted);

        // then
        store.Faulted.Should().ContainSingle().Which.Should().Be(msg);
        store.Published.Should().BeEmpty();
        store.Consumed.Should().BeEmpty();
    }

    [Fact]
    public void record_multiple_messages_preserves_order()
    {
        // given
        var store = new MessageObservationStore();
        var m1 = _MakeMessage(typeof(SimpleMessage), "id-1");
        var m2 = _MakeMessage(typeof(SimpleMessage), "id-2");
        var m3 = _MakeMessage(typeof(SimpleMessage), "id-3");

        // when
        store.Record(m1, MessageObservationType.Published);
        store.Record(m2, MessageObservationType.Published);
        store.Record(m3, MessageObservationType.Published);

        // then
        store.Published.Should().HaveCount(3);
        store.Published.Select(m => m.MessageId).Should().ContainInOrder("id-1", "id-2", "id-3");
    }

    // --- WaitForAsync — already-existing messages ---

    [Fact]
    public async Task wait_for_async_completes_immediately_when_message_already_exists()
    {
        // given
        var store = new MessageObservationStore();
        var msg = _MakeMessage(typeof(SimpleMessage));
        store.Record(msg, MessageObservationType.Published);

        // when
        var result = await store.WaitForAsync(
            typeof(SimpleMessage),
            MessageObservationType.Published,
            lane: null,
            predicate: null,
            timeout: TimeSpan.FromMilliseconds(50),
            cancellationToken: AbortToken
        );

        // then
        result.Should().Be(msg);
    }

    [Fact]
    public async Task wait_for_async_matches_by_assignability()
    {
        // given
        var store = new MessageObservationStore();
        var msg = _MakeMessage(typeof(DerivedMessage));
        store.Record(msg, MessageObservationType.Consumed);

        // when — wait for the base type
        var result = await store.WaitForAsync(
            typeof(SimpleMessage),
            MessageObservationType.Consumed,
            lane: null,
            predicate: null,
            timeout: TimeSpan.FromMilliseconds(50),
            cancellationToken: AbortToken
        );

        // then
        result.Should().Be(msg);
    }

    // --- WaitForAsync — message arrives later ---

    [Fact]
    public async Task wait_for_async_completes_when_message_arrives_after_registration()
    {
        // given
        var store = new MessageObservationStore();

        // when — start waiting before the message is recorded
        var waitTask = store.WaitForAsync(
            typeof(SimpleMessage),
            MessageObservationType.Consumed,
            lane: null,
            predicate: null,
            timeout: TimeSpan.FromSeconds(5),
            cancellationToken: AbortToken
        );

        // the waiter is registered before WaitForAsync returns its pending task
        waitTask.IsCompleted.Should().BeFalse();
        store.Record(_MakeMessage(typeof(SimpleMessage), "late-msg"), MessageObservationType.Consumed);

        var result = await waitTask.Bounded();

        // then
        result.MessageId.Should().Be("late-msg");
    }

    // --- WaitForAsync — predicate ---

    [Fact]
    public async Task wait_for_async_with_predicate_skips_non_matching_existing_messages()
    {
        // given
        var store = new MessageObservationStore();
        var wrongMsg = _MakeMessage(typeof(SimpleMessage), "wrong", new SimpleMessage { Value = "nope" });
        store.Record(wrongMsg, MessageObservationType.Published);

        // record the correct one after the waiter is registered
        var correctMsg = _MakeMessage(typeof(SimpleMessage), "correct", new SimpleMessage { Value = "yes" });
        var waitTask = store.WaitForAsync(
            typeof(SimpleMessage),
            MessageObservationType.Published,
            lane: null,
            predicate: p => p is SimpleMessage sm && string.Equals(sm.Value, "yes", StringComparison.Ordinal),
            timeout: TimeSpan.FromSeconds(5),
            cancellationToken: AbortToken
        );

        waitTask.IsCompleted.Should().BeFalse("the non-matching message does not satisfy the predicate");
        store.Record(correctMsg, MessageObservationType.Published);

        var result = await waitTask.Bounded();

        // then
        result.Should().Be(correctMsg);
    }

    [Fact]
    public async Task wait_for_async_with_predicate_matches_existing_when_predicate_true()
    {
        // given
        var store = new MessageObservationStore();
        var msg = _MakeMessage(typeof(SimpleMessage), "match", new SimpleMessage { Value = "match-me" });
        store.Record(msg, MessageObservationType.Consumed);

        // when
        var result = await store.WaitForAsync(
            typeof(SimpleMessage),
            MessageObservationType.Consumed,
            lane: null,
            predicate: p => p is SimpleMessage sm && string.Equals(sm.Value, "match-me", StringComparison.Ordinal),
            timeout: TimeSpan.FromMilliseconds(50),
            cancellationToken: AbortToken
        );

        // then
        result.Should().Be(msg);
    }

    [Fact]
    public async Task wait_for_async_with_intent_type_skips_same_payload_under_other_intent()
    {
        // given
        var store = new MessageObservationStore();
        var busMessage = _MakeMessage(
            typeof(SimpleMessage),
            "bus",
            new SimpleMessage { Value = "same" },
            MessageLane.Bus
        );
        var queueMessage = _MakeMessage(
            typeof(SimpleMessage),
            "queue",
            new SimpleMessage { Value = "same" },
            MessageLane.Queue
        );

        store.Record(busMessage, MessageObservationType.Published);
        store.Record(queueMessage, MessageObservationType.Published);

        // when
        var result = await store.WaitForAsync(
            typeof(SimpleMessage),
            MessageObservationType.Published,
            lane: MessageLane.Queue,
            predicate: p => p is SimpleMessage sm && string.Equals(sm.Value, "same", StringComparison.Ordinal),
            timeout: TimeSpan.FromMilliseconds(50),
            cancellationToken: AbortToken
        );

        // then
        result.Should().Be(queueMessage);
    }

    // --- WaitForAsync — timeout ---

    [Fact]
    public async Task wait_for_async_times_out_and_throws_message_observation_timeout_exception()
    {
        // given
        var store = new MessageObservationStore();

        // when
        var act = async () =>
            await store.WaitForAsync(
                typeof(SimpleMessage),
                MessageObservationType.Published,
                lane: null,
                predicate: null,
                timeout: TimeSpan.FromMilliseconds(50),
                cancellationToken: AbortToken
            );

        // then
        await act.Should().ThrowAsync<MessageObservationTimeoutException>();
    }

    [Fact]
    public async Task wait_for_async_timeout_exception_carries_diagnostic_info()
    {
        // given
        var store = new MessageObservationStore();

        // record a different message type so ObservedMessages is non-empty
        var unrelatedMsg = _MakeMessage(typeof(SimpleMessage), "unrelated");
        store.Record(unrelatedMsg, MessageObservationType.Published);

        // when — wait for a type that was never published
        MessageObservationTimeoutException? ex = null;

        try
        {
            await store.WaitForAsync(
                typeof(OtherMessage),
                MessageObservationType.Published,
                lane: null,
                predicate: null,
                timeout: TimeSpan.FromMilliseconds(60),
                cancellationToken: AbortToken
            );
        }
        catch (MessageObservationTimeoutException caught)
        {
            ex = caught;
        }

        // then
        ex.Should().NotBeNull();
        ex!.ExpectedType.Should().Be<OtherMessage>();
        ex.ObservationType.Should().Be(MessageObservationType.Published);
        ex.Elapsed.Should().BeGreaterThan(TimeSpan.Zero);
        // ObservedMessages contains what was in the Published bucket
        ex.ObservedMessages.Should().ContainSingle().Which.MessageId.Should().Be("unrelated");
        ex.Message.Should().Contain(nameof(OtherMessage));
    }

    [Fact]
    public async Task wait_for_async_timeout_exception_message_mentions_no_messages_when_bucket_empty()
    {
        // given
        var store = new MessageObservationStore();

        MessageObservationTimeoutException? ex = null;

        try
        {
            await store.WaitForAsync(
                typeof(SimpleMessage),
                MessageObservationType.Faulted,
                lane: null,
                predicate: null,
                timeout: TimeSpan.FromMilliseconds(50),
                cancellationToken: AbortToken
            );
        }
        catch (MessageObservationTimeoutException caught)
        {
            ex = caught;
        }

        // then
        ex.Should().NotBeNull();
        ex!.ObservedMessages.Should().BeEmpty();
        ex.Message.Should().Contain("No messages were");
    }

    // --- External cancellation ---

    [Fact]
    public async Task wait_for_async_propagates_external_cancellation_as_operation_canceled_exception()
    {
        // given
        var store = new MessageObservationStore();
        using var cts = new CancellationTokenSource();

        var waitTask = store.WaitForAsync(
            typeof(SimpleMessage),
            MessageObservationType.Consumed,
            lane: null,
            predicate: null,
            timeout: TimeSpan.FromSeconds(30),
            cancellationToken: cts.Token
        );

        // when
        await cts.CancelAsync();

        // then — must be OperationCanceledException, NOT MessageObservationTimeoutException
        await waitTask.Awaiting(t => t).Should().ThrowAsync<OperationCanceledException>();
    }

    // --- Clear ---

    [Fact]
    public void clear_empties_all_collections()
    {
        // given
        var store = new MessageObservationStore();
        store.Record(_MakeMessage(typeof(SimpleMessage), "p1"), MessageObservationType.Published);
        store.Record(_MakeMessage(typeof(SimpleMessage), "c1"), MessageObservationType.Consumed);
        store.Record(_MakeMessage(typeof(SimpleMessage), "f1"), MessageObservationType.Faulted);

        // when
        store.Clear();

        // then
        store.Published.Should().BeEmpty();
        store.Consumed.Should().BeEmpty();
        store.Faulted.Should().BeEmpty();
    }

    [Fact]
    public void clear_advances_the_generation()
    {
        var store = new MessageObservationStore();
        var before = store.Generation;

        store.Clear();

        store.Generation.Should().Be(before + 1);
    }

    [Fact]
    public async Task clear_releases_a_pending_published_record_wait()
    {
        // given: a consumer waiting for a Published record that will never arrive once the round is cleared
        var store = new MessageObservationStore();
        var wait = store.WaitForPublishedRecordAsync("straggler", TimeSpan.FromSeconds(30), AbortToken);
        wait.IsCompleted.Should().BeFalse();

        // when
        store.Clear();

        // then: the wait ends now instead of after the full timeout
        await wait.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
    }

    // --- Published arrival map growth ---

    [Fact]
    public async Task published_arrival_map_stays_bounded_across_records_and_timed_out_waits()
    {
        // given: records memoize one completed arrival per distinct id (a late waiter for an already-recorded
        // message returns instantly instead of burning its budget), so the map holds exactly the distinct ids
        var store = new MessageObservationStore();

        for (var i = 0; i < 5; i++)
        {
            store.Record(_MakeMessage(typeof(SimpleMessage), $"published-{i}"), MessageObservationType.Published);
            // A duplicate record for the same id must not grow the map further.
            store.Record(_MakeMessage(typeof(SimpleMessage), $"published-{i}"), MessageObservationType.Published);
        }

        _PublishedArrivalCount(store).Should().Be(5);

        // when: waits on ids whose records never arrive each run out their budget and are swallowed
        for (var i = 0; i < 3; i++)
        {
            await store.WaitForPublishedRecordAsync($"unknown-{i}", TimeSpan.FromMilliseconds(20), AbortToken);
        }

        // then: each wait reclaimed its own entry in the finally, so timed-out waits left nothing behind
        _PublishedArrivalCount(store).Should().Be(5);
    }

    [Fact]
    public async Task wait_for_published_record_completes_immediately_for_repeated_and_concurrent_waiters()
    {
        // given: a Published record already recorded before any consumer waits
        var store = new MessageObservationStore();
        store.Record(_MakeMessage(typeof(SimpleMessage), "msg-1"), MessageObservationType.Published);

        // when: two fan-out consumers (or a consumer retry) wait sequentially for the same id
        await store.WaitForPublishedRecordAsync("msg-1", TimeSpan.FromSeconds(5), AbortToken);
        var secondWait = store.WaitForPublishedRecordAsync("msg-1", TimeSpan.FromSeconds(5), AbortToken);

        // then: the completed arrival stays signaled for the round, so the second wait completes immediately
        secondWait.IsCompleted.Should().BeTrue();
        await secondWait;

        // when: two consumers start waiting concurrently before Published is recorded, then a third arrives after
        var concurrentA = store.WaitForPublishedRecordAsync("msg-2", TimeSpan.FromSeconds(30), AbortToken);
        var concurrentB = store.WaitForPublishedRecordAsync("msg-2", TimeSpan.FromSeconds(30), AbortToken);
        concurrentA.IsCompleted.Should().BeFalse();
        concurrentB.IsCompleted.Should().BeFalse();

        store.Record(_MakeMessage(typeof(SimpleMessage), "msg-2"), MessageObservationType.Published);

        await Task.WhenAll(concurrentA, concurrentB).WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        var laterWait = store.WaitForPublishedRecordAsync("msg-2", TimeSpan.FromSeconds(30), AbortToken);
        laterWait.IsCompleted.Should().BeTrue();
        await laterWait;

        // Clear() drops completed arrivals so a subsequent round starts clean
        store.Clear();
        _PublishedArrivalCount(store).Should().Be(0);
    }

    [Fact]
    public async Task wait_for_published_record_does_not_strand_concurrent_waiter_when_earlier_waiter_times_out()
    {
        // given: two consumers wait on the same unpublished id with different timeouts
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var store = new MessageObservationStore(timeProvider);

        var shortWait = store.WaitForPublishedRecordAsync("msg-3", TimeSpan.FromMilliseconds(50), AbortToken);
        var longWait = store.WaitForPublishedRecordAsync("msg-3", TimeSpan.FromSeconds(30), AbortToken);

        await timeProvider.WhenTimersCreated(2).WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // when: the shorter wait times out and exits while the longer wait is still pending
        timeProvider.Advance(TimeSpan.FromMilliseconds(50));
        await shortWait.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        longWait.IsCompleted.Should().BeFalse();

        // then: recording Published still wakes the remaining waiter instead of leaving it stranded
        store.Record(_MakeMessage(typeof(SimpleMessage), "msg-3"), MessageObservationType.Published);
        await longWait.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
    }

    [Fact]
    public async Task record_and_record_storage_transition_isolate_throwing_waiter_predicates()
    {
        // given: one waiter whose predicate throws and a sibling waiter that matches
        var store = new MessageObservationStore();
        var predicateError = new InvalidOperationException("predicate boom");

        var throwingWait = store.WaitForAsync(
            typeof(SimpleMessage),
            MessageObservationType.Published,
            lane: null,
            predicate: _ => throw predicateError,
            timeout: TimeSpan.FromSeconds(5),
            cancellationToken: AbortToken
        );
        var healthyWait = store.WaitForAsync(
            typeof(SimpleMessage),
            MessageObservationType.Published,
            lane: null,
            predicate: static msg => msg is SimpleMessage { Value: "ok" },
            timeout: TimeSpan.FromSeconds(5),
            cancellationToken: AbortToken
        );

        // when: Record runs on the delivery thread
        var message = _MakeMessage(typeof(SimpleMessage), "msg-pred", new SimpleMessage { Value = "ok" });
        var recordAct = () => store.Record(message, MessageObservationType.Published);

        // then: Record does not throw, the throwing waiter receives its exception, and the healthy waiter completes
        recordAct.Should().NotThrow();
        (await FluentActions.Awaiting(() => throwingWait).Should().ThrowAsync<InvalidOperationException>())
            .Which.Should()
            .BeSameAs(predicateError);
        (await healthyWait).Should().Be(message);

        // and: the same holds for RecordStorageTransition
        var throwingStorageWait = store.WaitForStorageTransitionAsync(
            typeof(SimpleMessage),
            MessageType.Publish,
            StatusName.Succeeded,
            lane: null,
            predicate: _ => throw predicateError,
            timeout: TimeSpan.FromSeconds(5),
            cancellationToken: AbortToken
        );
        var healthyStorageWait = store.WaitForStorageTransitionAsync(
            typeof(SimpleMessage),
            MessageType.Publish,
            StatusName.Succeeded,
            lane: null,
            predicate: static _ => true,
            timeout: TimeSpan.FromSeconds(5),
            cancellationToken: AbortToken
        );

        var transition = new RecordedStorageTransition
        {
            StorageId = Guid.NewGuid(),
            Direction = MessageType.Publish,
            Status = StatusName.Succeeded,
            IsTerminal = true,
            Message = new SimpleMessage { Value = "ok" },
            MessageType = typeof(SimpleMessage),
            MessageId = "msg-pred",
            MessageName = "simple",
            CorrelationId = null,
            Retries = 0,
            InlineAttempts = 0,
            Headers = new Dictionary<string, string?>(StringComparer.Ordinal),
            Timestamp = DateTimeOffset.UnixEpoch,
            Lane = MessageLane.Bus,
        };

        var recordTransitionAct = () => store.RecordStorageTransition(transition);

        recordTransitionAct.Should().NotThrow();
        (await FluentActions.Awaiting(() => throwingStorageWait).Should().ThrowAsync<InvalidOperationException>())
            .Which.Should()
            .BeSameAs(predicateError);
        (await healthyStorageWait).Should().Be(transition);
    }

    [Fact]
    public async Task wait_for_async_and_storage_transition_use_injected_time_provider_and_monotonic_elapsed()
    {
        // given: a fake time provider whose wall clock steps backward while monotonic time advances
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var store = new MessageObservationStore(clock);

        // when: both wait methods arm 10-second timeouts on the injected time provider
        var messageWait = store.WaitForAsync(
            typeof(SimpleMessage),
            MessageObservationType.Published,
            lane: null,
            predicate: null,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: AbortToken
        );
        var storageWait = store.WaitForStorageTransitionAsync(
            typeof(SimpleMessage),
            MessageType.Publish,
            StatusName.Succeeded,
            lane: null,
            predicate: null,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: AbortToken
        );

        await clock.WhenTimersCreated(2).WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        clock.Advance(TimeSpan.FromSeconds(10));

        // then: both timeouts fire via the fake clock and report monotonic elapsed >= 10s
        var msgEx = (
            await FluentActions.Awaiting(() => messageWait).Should().ThrowAsync<MessageObservationTimeoutException>()
        ).Which;
        var storageEx = (
            await FluentActions.Awaiting(() => storageWait).Should().ThrowAsync<MessageObservationTimeoutException>()
        ).Which;

        msgEx.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(10));
        storageEx.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(10));
    }

    // --- Helpers ---

    private static int _PublishedArrivalCount(MessageObservationStore store)
    {
        var field = typeof(MessageObservationStore).GetField(
            "_publishedArrivals",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
        );

        field.Should().NotBeNull("the store is expected to keep a private _publishedArrivals map");

        return ((System.Collections.ICollection)field!.GetValue(store)!).Count;
    }

    private class SimpleMessage
    {
        public string? Value { get; set; }
    }

    private sealed class DerivedMessage : SimpleMessage;

    private sealed class OtherMessage;
}
