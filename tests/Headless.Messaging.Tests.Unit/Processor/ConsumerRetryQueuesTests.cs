// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Threading.Channels;
using Headless.Fencing;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Processor;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Tests.Helpers;
using MessagingHeaders = Headless.Messaging.Headers;

namespace Tests.Processor;

public sealed class ConsumerRetryQueuesTests : TestBase
{
    private const string _Orders = "orders.projection";
    private const string _Invoices = "invoices.projection";

    // A quarter of the grace is the pass interval; a claim is renewed every three passes, the first after one.
    private static readonly TimeSpan _Tick = TimeSpan.FromSeconds(10);

    private readonly TimerSignalingFakeTimeProvider _clock = new(
        new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero)
    );

    private readonly IDataStorage _storage = Substitute.For<IDataStorage, IGracefulLeaseReleaseStorage>();
    private readonly ConcurrentDictionary<RetryQueueWork, Gate> _gates = new(ReferenceEqualityComparer.Instance);
    private readonly ConcurrentQueue<string> _started = new();
    private readonly ConcurrentQueue<Guid> _renewed = new();
    private readonly Channel<bool> _renewCalled = Channel.CreateUnbounded<bool>();

    [Fact]
    public async Task should_run_one_consumers_retries_one_at_a_time_in_hand_over_order()
    {
        // given
        var sut = _CreateSut(concurrency: 4);
        var first = _Work("o-1", _Orders);
        var second = _Work("o-2", _Orders);
        var third = _Work("o-3", _Orders);

        // when
        foreach (var work in new[] { first, second, third })
        {
            sut.Enqueue(work).Should().BeTrue();
        }

        // then
        await _Gate(first).Started.Task.Bounded();
        _Gate(second).Started.Task.IsCompleted.Should().BeFalse("a consumer runs one retry at a time");
        _Gate(first).Release.TrySetResult();
        await _Gate(second).Started.Task.Bounded();
        _Gate(third).Started.Task.IsCompleted.Should().BeFalse();
        _Gate(second).Release.TrySetResult();
        await _Gate(third).Started.Task.Bounded();
        await _FinishAsync(sut, first, second, third);
        _started.Should().Equal("o-1", "o-2", "o-3");
    }

    [Fact]
    public async Task should_run_different_consumers_side_by_side_while_a_slot_is_free()
    {
        // given: the first consumer's retry never finishes until the test lets it
        var sut = _CreateSut(concurrency: 2);
        var slow = _Work("o-1", _Orders);
        var other = _Work("i-1", _Invoices);

        // when
        sut.Enqueue(slow);
        sut.Enqueue(other);

        // then: the other consumer's retry runs and finishes while the slow one still holds its slot
        await _Gate(slow).Started.Task.Bounded();
        _Gate(other).Release.TrySetResult();
        await _Gate(other).Finished.Task.Bounded();
        _Gate(slow).Finished.Task.IsCompleted.Should().BeFalse();
        await _FinishAsync(sut, slow, other);
    }

    [Fact]
    public async Task should_hold_another_consumers_retry_until_a_slot_frees()
    {
        // given: one slot, held by the first consumer's retry
        var sut = _CreateSut(concurrency: 1);
        var holder = _Work("o-1", _Orders);
        var waiting = _Work("i-1", _Invoices);
        sut.Enqueue(holder);
        await _Gate(holder).Started.Task.Bounded();

        // when
        sut.Enqueue(waiting);

        // then: the other consumer's retry starts only once the slot is given back
        _Gate(waiting).Started.Task.IsCompleted.Should().BeFalse("the only slot is held");
        _Gate(holder).Release.TrySetResult();
        await _Gate(waiting).Started.Task.Bounded();
        _Gate(holder).Finished.Task.IsCompleted.Should().BeTrue();
        await _FinishAsync(sut, holder, waiting);
    }

    [Fact]
    public async Task should_queue_one_identitys_retries_apart_on_each_lane()
    {
        // given: one identity consuming on both lanes, its bus retry held open
        var sut = _CreateSut(concurrency: 2);
        var onBus = _Work("o-bus", _Orders, MessageLane.Bus);
        var onQueue = _Work("o-queue", _Orders, MessageLane.Queue);
        sut.Enqueue(onBus);
        await _Gate(onBus).Started.Task.Bounded();

        // when
        sut.Enqueue(onQueue);

        // then: the queue-lane retry runs beside it, as another consumer's would
        _Gate(onQueue).Release.TrySetResult();
        await _Gate(onQueue).Finished.Task.Bounded();
        _Gate(onBus).Finished.Task.IsCompleted.Should().BeFalse();
        sut.IsBusy(MessageLane.Bus, _Orders).Should().BeTrue();
        await _FinishAsync(sut, onBus, onQueue);
    }

    [Fact]
    public async Task should_report_a_consumer_busy_while_its_retry_is_queued_or_running()
    {
        // given
        var sut = _CreateSut(concurrency: 1);
        var blocker = _Work("i-1", _Invoices);
        var queued = _Work("o-1", _Orders);
        sut.Enqueue(blocker);
        await _Gate(blocker).Started.Task.Bounded();

        // when: queued behind the only slot
        sut.Enqueue(queued);

        // then
        sut.IsBusy(MessageLane.Bus, _Orders).Should().BeTrue("its retry waits in the queue");
        sut.IsBusy(MessageLane.Bus, "unknown.consumer").Should().BeFalse();
        _Gate(blocker).Release.TrySetResult();
        await _Gate(queued).Started.Task.Bounded();
        sut.IsBusy(MessageLane.Bus, _Orders).Should().BeTrue("its retry runs");
        _Gate(queued).Release.TrySetResult();
        await sut.WhenIdleAsync().Bounded();
        sut.IsBusy(MessageLane.Bus, _Orders).Should().BeFalse();
        sut.IsBusy(MessageLane.Bus, _Invoices).Should().BeFalse();
        await _FinishAsync(sut, blocker, queued);
    }

    [Fact]
    public async Task should_key_retries_without_a_consumer_identity_together()
    {
        // given
        var sut = _CreateSut(concurrency: 4);
        var first = _Work("n-1", consumerIdentity: null);
        var second = _Work("n-2", consumerIdentity: null);

        // when
        sut.Enqueue(first);
        sut.Enqueue(second);

        // then
        await _Gate(first).Started.Task.Bounded();
        _Gate(second).Started.Task.IsCompleted.Should().BeFalse();
        sut.IsBusy(MessageLane.Bus, consumerIdentity: null).Should().BeTrue();
        await _FinishAsync(sut, first, second);
    }

    [Fact]
    public async Task should_keep_running_a_consumers_retries_after_one_faults_outside_the_handler()
    {
        // given
        var faulted = _Work("o-1", _Orders);
        var next = _Work("o-2", _Orders);
        var sut = _CreateSut(
            concurrency: 1,
            work =>
                ReferenceEquals(work, faulted) ? throw new InvalidOperationException("dispatch fault") : _RunAsync(work)
        );

        // when
        sut.Enqueue(faulted);
        sut.Enqueue(next);

        // then
        await _Gate(next).Started.Task.Bounded();
        await _FinishAsync(sut, next);
    }

    [Fact]
    public async Task should_return_unstarted_retries_and_refuse_new_ones_once_stopped()
    {
        // given
        var sut = _CreateSut(concurrency: 1);
        var running = _Work("o-1", _Orders);
        var queuedBehindConsumer = _Work("o-2", _Orders);
        var queuedForSlot = _Work("i-1", _Invoices);
        sut.Enqueue(running);
        await _Gate(running).Started.Task.Bounded();
        sut.Enqueue(queuedBehindConsumer);
        sut.Enqueue(queuedForSlot);

        // when
        var unstarted = await sut.StopAsync().Bounded();

        // then
        unstarted.Should().BeEquivalentTo([queuedBehindConsumer, queuedForSlot]);
        sut.Enqueue(_Work("late", _Orders)).Should().BeFalse();
        sut.Completion.IsCompleted.Should().BeFalse("a retry that started is still running");
        _Gate(running).Release.TrySetResult();
        await sut.Completion.Bounded();
        _started.Should().Equal("o-1");
    }

    [Fact]
    public async Task should_complete_at_once_when_stopped_idle()
    {
        // given
        var sut = _CreateSut(concurrency: 1);

        // when
        var unstarted = await sut.StopAsync().Bounded();

        // then
        unstarted.Should().BeEmpty();
        sut.Completion.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task should_renew_the_claim_of_a_queued_retry_until_it_starts()
    {
        // given: the only slot is held, so the second retry waits holding its claim
        var sut = _CreateSut(concurrency: 1);
        var running = _Work("o-1", _Orders);
        var queued = _Work("o-2", _Orders);
        sut.Enqueue(running);
        await _Gate(running).Started.Task.Bounded();
        sut.Enqueue(queued);

        // when: the first renewal of a claim of unknown age comes one pass in
        await _PassAsync(expectedCalls: 1);

        // then
        _renewed.Should().Equal(queued.Message.StorageId);

        // and: once it starts it is no longer renewed, and nothing else waits, so no pass is armed again
        _Gate(running).Release.TrySetResult();
        await _Gate(queued).Started.Task.Bounded();
        _renewed.Should().ContainSingle();
        await _FinishAsync(sut, running, queued);
    }

    private ConsumerRetryQueues _CreateSut(int concurrency, Func<RetryQueueWork, Task>? run = null)
    {
        return new ConsumerRetryQueues(
            run ?? _RunAsync,
            static (_, _, _) => ValueTask.FromResult(true),
            (message, _, _) =>
            {
                _renewed.Enqueue(message.StorageId);
                _renewCalled.Writer.TryWrite(true);
                return ValueTask.FromResult(true);
            },
            new RetryPolicyOptions
            {
                InitialDispatchGrace = TimeSpan.FromSeconds(40),
                DispatchTimeout = TimeSpan.FromSeconds(90),
                LeaseRenewalInterval = TimeSpan.FromSeconds(30),
                ConsumeRetryConcurrency = concurrency,
            },
            _clock,
            TimeProvider.System,
            NullLogger.Instance
        );
    }

    private async Task _RunAsync(RetryQueueWork work)
    {
        var gate = _Gate(work);
        _started.Enqueue(work.Message.Origin.Headers[MessagingHeaders.MessageId]!);
        gate.Started.SetResult();
        await gate.Release.Task;
        gate.Finished.SetResult();
    }

    private Gate _Gate(RetryQueueWork work) => _gates.GetOrAdd(work, static _ => new Gate());

    // One keeper pass: advance once the loop has armed its delay, then wait for this pass's renewals.
    private async Task _PassAsync(int expectedCalls)
    {
        await _clock.AdvanceOnTimerAsync(_Tick, TestContext.Current.CancellationToken);
        for (var call = 0; call < expectedCalls; call++)
        {
            await _renewCalled.Reader.ReadAsync(AbortToken).Bounded();
        }
    }

    // Lets every retry run to its end, then stops: a stop must find nothing left to return.
    private async Task _FinishAsync(ConsumerRetryQueues sut, params RetryQueueWork[] works)
    {
        foreach (var work in works)
        {
            _Gate(work).Release.TrySetResult();
        }

        await Task.WhenAll(works.Select(work => _Gate(work).Finished.Task)).Bounded();
        await sut.WhenIdleAsync().Bounded();
        (await sut.StopAsync().Bounded()).Should().BeEmpty();
        await sut.Completion.Bounded();
    }

    private RetryQueueWork _Work(string id, string? consumerIdentity, MessageLane lane = MessageLane.Bus)
    {
        var message = new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Origin = new Message(
                new Dictionary<string, string?>(StringComparer.Ordinal) { [MessagingHeaders.MessageId] = id },
                null
            ),
            Content = "{}",
            Lane = lane,
            Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, _clock.GetUtcNow().AddSeconds(90), "node-a", 0),
        };
        var attempt = RetryDispatchAttempt.TryCreate(_storage, MessageType.Subscribe, message);
        attempt.Should().NotBeNull();

        return new RetryQueueWork(message, consumerIdentity, attempt!);
    }

    private sealed class Gate
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
