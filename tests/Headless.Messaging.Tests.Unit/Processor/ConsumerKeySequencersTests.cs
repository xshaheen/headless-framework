// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Threading.Channels;
using Headless.Fencing;
using Headless.Messaging;
using Headless.Messaging.Processor;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Tests.Helpers;
using MessagingHeaders = Headless.Messaging.Headers;

namespace Tests.Processor;

public sealed class ConsumerKeySequencersTests : TestBase
{
    private const string _Identity = "orders.projection";

    // A quarter of the grace is the pass interval; a claim is renewed every three passes.
    private static readonly TimeSpan _Tick = TimeSpan.FromSeconds(10);

    private static readonly RetryPolicyOptions _Policy = new()
    {
        InitialDispatchGrace = TimeSpan.FromSeconds(40),
        DispatchTimeout = TimeSpan.FromSeconds(90),
        LeaseRenewalInterval = TimeSpan.FromSeconds(30),
    };

    private readonly TimerSignalingFakeTimeProvider _clock = new(
        new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero)
    );

    private readonly ConcurrentDictionary<SequencedWork, Gate> _gates = new(ReferenceEqualityComparer.Instance);
    private readonly ConcurrentQueue<string> _started = new();
    private readonly ConcurrentQueue<(string Call, Guid StorageId)> _holdCalls = new();
    private readonly Channel<bool> _holdCalled = Channel.CreateUnbounded<bool>();
    private Func<MediumMessage, ValueTask<bool>> _defer = _ => ValueTask.FromResult(true);
    private readonly Func<MediumMessage, ValueTask<bool>> _renew = _ => ValueTask.FromResult(true);

    [Fact]
    public async Task should_run_the_messages_of_one_key_one_at_a_time_in_hand_over_order()
    {
        // given
        var sut = _CreateSut();
        var first = _Work("a-1", key: "a", concurrency: 4);
        var second = _Work("a-2", key: "a", concurrency: 4);
        var third = _Work("a-3", key: "a", concurrency: 4);

        // when
        foreach (var work in new[] { first, second, third })
        {
            (await sut.EnqueueAsync(work, AbortToken)).Should().BeTrue();
        }

        // then
        await _Gate(first).Started.Task.Bounded();
        _Gate(second).Started.Task.IsCompleted.Should().BeFalse("a key runs one message at a time");
        _Gate(first).Release.TrySetResult();
        await _Gate(second).Started.Task.Bounded();
        _Gate(third).Started.Task.IsCompleted.Should().BeFalse();
        _Gate(second).Release.TrySetResult();
        await _Gate(third).Started.Task.Bounded();
        _Gate(third).Release.TrySetResult();
        await _FinishAsync(sut, first, second, third);
        _started.Should().Equal("a-1", "a-2", "a-3");
    }

    [Fact]
    public async Task should_run_different_keys_side_by_side_up_to_the_concurrency()
    {
        // given
        var sut = _CreateSut();
        var a = _Work("a-1", key: "a", concurrency: 2);
        var b = _Work("b-1", key: "b", concurrency: 2);
        var c = _Work("c-1", key: "c", concurrency: 2);

        // when
        await sut.EnqueueAsync(a, AbortToken);
        await sut.EnqueueAsync(b, AbortToken);
        await sut.EnqueueAsync(c, AbortToken);

        // then
        await Task.WhenAll(_Gate(a).Started.Task, _Gate(b).Started.Task).Bounded();
        _Gate(c).Started.Task.IsCompleted.Should().BeFalse("both concurrency slots are taken");
        _Gate(a).Release.TrySetResult();
        await _Gate(c).Started.Task.Bounded();
        await _FinishAsync(sut, a, b, c);
    }

    [Fact]
    public async Task should_not_order_unkeyed_messages_against_each_other()
    {
        // given
        var sut = _CreateSut();
        var first = _Work("u-1", key: null, concurrency: 2);
        var second = _Work("u-2", key: null, concurrency: 2);

        // when
        await sut.EnqueueAsync(first, AbortToken);
        await sut.EnqueueAsync(second, AbortToken);

        // then
        await Task.WhenAll(_Gate(first).Started.Task, _Gate(second).Started.Task).Bounded();
        await _FinishAsync(sut, first, second);
    }

    [Fact]
    public async Task should_hold_an_unkeyed_message_to_the_concurrency()
    {
        // given
        var sut = _CreateSut();
        var keyed = _Work("a-1", key: "a", concurrency: 1);
        var unkeyed = _Work("u-1", key: null, concurrency: 1);

        // when
        await sut.EnqueueAsync(keyed, AbortToken);
        await sut.EnqueueAsync(unkeyed, AbortToken);

        // then
        await _Gate(keyed).Started.Task.Bounded();
        _Gate(unkeyed).Started.Task.IsCompleted.Should().BeFalse("the one slot is taken");
        _Gate(keyed).Release.TrySetResult();
        await _Gate(unkeyed).Started.Task.Bounded();
        await _FinishAsync(sut, keyed, unkeyed);
    }

    [Fact]
    public async Task should_give_a_waiting_key_its_turn_before_a_busy_key_continues()
    {
        // given
        var sut = _CreateSut();
        var works = new[]
        {
            _Work("a-1", key: "a", concurrency: 1),
            _Work("a-2", key: "a", concurrency: 1),
            _Work("a-3", key: "a", concurrency: 1),
            _Work("b-1", key: "b", concurrency: 1),
        };

        foreach (var work in works)
        {
            await sut.EnqueueAsync(work, AbortToken);
        }

        // when
        await _Gate(works[0]).Started.Task.Bounded();
        foreach (var work in works)
        {
            _Gate(work).Release.TrySetResult();
        }

        await Task.WhenAll(works.Select(work => _Gate(work).Finished.Task)).Bounded();

        // then
        await _FinishAsync(sut, works);
        _started.Should().Equal("a-1", "b-1", "a-2", "a-3");
    }

    [Fact]
    public async Task should_order_two_identities_apart()
    {
        // given
        var sut = _CreateSut();
        var orders = _Work("orders-1", key: "42", concurrency: 1);
        var billing = _Work("billing-1", key: "42", concurrency: 1, identity: "billing.projection");

        // when
        await sut.EnqueueAsync(orders, AbortToken);
        await sut.EnqueueAsync(billing, AbortToken);

        // then
        await Task.WhenAll(_Gate(orders).Started.Task, _Gate(billing).Started.Task).Bounded();
        await _FinishAsync(sut, orders, billing);
    }

    [Fact]
    public async Task should_make_a_hand_over_wait_while_the_buffer_is_full()
    {
        // given: one slot, so the buffer holds 32 messages, the running one included
        var sut = _CreateSut();
        var buffered = Enumerable.Range(0, 32).Select(i => _Work($"a-{i}", key: "a", concurrency: 1)).ToArray();
        foreach (var work in buffered)
        {
            await sut.EnqueueAsync(work, AbortToken);
        }

        await _Gate(buffered[0]).Started.Task.Bounded();
        var overflow = _Work("a-overflow", key: "a", concurrency: 1);

        // when
        var handOver = sut.EnqueueAsync(overflow, AbortToken).AsTask();

        // then
        handOver.IsCompleted.Should().BeFalse("the buffer is full");
        _Gate(buffered[0]).Release.TrySetResult();
        (await handOver.Bounded()).Should().BeTrue();

        foreach (var work in buffered.Skip(1).Append(overflow))
        {
            _Gate(work).Release.TrySetResult();
        }

        await _FinishAsync(sut, [.. buffered, overflow]);
    }

    [Fact]
    public async Task should_cancel_a_hand_over_that_waits_for_room()
    {
        // given
        var sut = _CreateSut();
        var buffered = Enumerable.Range(0, 32).Select(i => _Work($"a-{i}", key: "a", concurrency: 1)).ToArray();
        foreach (var work in buffered)
        {
            await sut.EnqueueAsync(work, AbortToken);
        }

        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);

        // when: the hand-over waits for room, then its token is cancelled
        var act = async () =>
        {
            var handOver = sut.EnqueueAsync(_Work("late", key: "a", concurrency: 1), stopping.Token);
            handOver.IsCompleted.Should().BeFalse("the buffer is full");
            await stopping.CancelAsync();
            await handOver.AsTask().Bounded();
        };

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        await _FinishAsync(sut, buffered);
    }

    [Fact]
    public async Task should_keep_running_a_key_after_one_of_its_messages_faults_outside_the_handler()
    {
        // given
        var faulted = _Work("a-1", key: "a", concurrency: 1);
        var next = _Work("a-2", key: "a", concurrency: 1);
        var sut = _CreateSut(work =>
            ReferenceEquals(work, faulted) ? throw new InvalidOperationException("dispatch fault") : _RunAsync(work)
        );

        // when
        await sut.EnqueueAsync(faulted, AbortToken);
        await sut.EnqueueAsync(next, AbortToken);

        // then
        await _Gate(next).Started.Task.Bounded();
        await _FinishAsync(sut, next);
    }

    [Fact]
    public async Task should_return_unstarted_messages_and_refuse_new_ones_once_stopped()
    {
        // given
        var sut = _CreateSut();
        var running = _Work("a-1", key: "a", concurrency: 1);
        var queuedBehindKey = _Work("a-2", key: "a", concurrency: 1);
        var queuedForSlot = _Work("b-1", key: "b", concurrency: 1);
        var unkeyed = _Work("u-1", key: null, concurrency: 1);
        foreach (var work in new[] { running, queuedBehindKey, queuedForSlot, unkeyed })
        {
            await sut.EnqueueAsync(work, AbortToken);
        }

        await _Gate(running).Started.Task.Bounded();

        // when
        var unstarted = await sut.StopAsync().Bounded();

        // then
        unstarted.Should().BeEquivalentTo([queuedBehindKey, queuedForSlot, unkeyed]);
        (await sut.EnqueueAsync(_Work("late", key: "a", concurrency: 1), AbortToken)).Should().BeFalse();
        sut.Completion.IsCompleted.Should().BeFalse("a message that started is still running");
        _Gate(running).Release.TrySetResult();
        await sut.Completion.Bounded();
        _started.Should().Equal("a-1");
    }

    [Fact]
    public async Task should_complete_at_once_when_stopped_idle()
    {
        // given
        var sut = _CreateSut();

        // when
        var unstarted = await sut.StopAsync().Bounded();

        // then
        unstarted.Should().BeEmpty();
        sut.Completion.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task should_put_off_the_pickup_of_a_waiting_row_on_the_second_pass_that_finds_it_waiting()
    {
        // given
        var sut = _CreateSut();
        var running = _Work("a-1", key: "a", concurrency: 1);
        var waiting = _Work("a-2", key: "a", concurrency: 1);
        await sut.EnqueueAsync(running, AbortToken);
        await sut.EnqueueAsync(waiting, AbortToken);
        await _Gate(running).Started.Task.Bounded();

        // when
        await _PassAsync(expectedCalls: 0);
        await _PassAsync(expectedCalls: 1);

        // then
        _holdCalls.Should().Equal(("defer", waiting.Message.StorageId));
        await _FinishAsync(sut, running, waiting);
    }

    [Fact]
    public async Task should_put_off_the_pickup_again_every_second_pass()
    {
        // given
        var sut = _CreateSut();
        var running = _Work("a-1", key: "a", concurrency: 1);
        var waiting = _Work("a-2", key: "a", concurrency: 1);
        await sut.EnqueueAsync(running, AbortToken);
        await sut.EnqueueAsync(waiting, AbortToken);
        await _Gate(running).Started.Task.Bounded();
        await _PassAsync(expectedCalls: 0);
        await _PassAsync(expectedCalls: 1);

        // when
        await _PassAsync(expectedCalls: 0);
        await _PassAsync(expectedCalls: 1);
        await _LastPassEndedAsync();

        // then
        _holdCalls.Should().Equal(("defer", waiting.Message.StorageId), ("defer", waiting.Message.StorageId));
        await _FinishAsync(sut, running, waiting);
    }

    [Fact]
    public async Task should_renew_the_claim_of_a_waiting_retry_at_half_the_cadence()
    {
        // given
        var sut = _CreateSut();
        var running = _Work("a-1", key: "a", concurrency: 1);
        var retry = _Work("a-2", key: "a", concurrency: 1);
        retry.Message.Lease = _ActiveLease();
        await sut.EnqueueAsync(running, AbortToken);
        await sut.EnqueueAsync(retry, AbortToken);
        await _Gate(running).Started.Task.Bounded();

        // when: the first renewal comes after one pass, the next after the full three
        await _PassAsync(expectedCalls: 1);
        await _PassAsync(expectedCalls: 0);
        await _PassAsync(expectedCalls: 0);
        await _PassAsync(expectedCalls: 1);
        await _LastPassEndedAsync();

        // then
        _holdCalls.Should().Equal(("renew", retry.Message.StorageId), ("renew", retry.Message.StorageId));
        await _FinishAsync(sut, running, retry);
    }

    [Fact]
    public async Task should_not_hold_a_row_that_started_before_the_pass()
    {
        // given
        var sut = _CreateSut();
        var running = _Work("a-1", key: "a", concurrency: 1);
        var next = _Work("a-2", key: "a", concurrency: 1);
        var waiting = _Work("a-3", key: "a", concurrency: 1);
        foreach (var work in new[] { running, next, waiting })
        {
            await sut.EnqueueAsync(work, AbortToken);
        }

        await _Gate(running).Started.Task.Bounded();
        await _PassAsync(expectedCalls: 0);
        _Gate(running).Release.TrySetResult();
        await _Gate(next).Started.Task.Bounded();

        // when
        await _PassAsync(expectedCalls: 1);

        // then
        _holdCalls.Should().Equal(("defer", waiting.Message.StorageId));
        await _FinishAsync(sut, running, next, waiting);
    }

    [Fact]
    public async Task should_try_again_on_the_next_pass_when_a_store_call_throws()
    {
        // given
        var attempts = 0;
        _defer = _ =>
            Interlocked.Increment(ref attempts) == 1
                ? ValueTask.FromException<bool>(new InvalidOperationException("store blip"))
                : ValueTask.FromResult(true);
        var sut = _CreateSut();
        var running = _Work("a-1", key: "a", concurrency: 1);
        var waiting = _Work("a-2", key: "a", concurrency: 1);
        await sut.EnqueueAsync(running, AbortToken);
        await sut.EnqueueAsync(waiting, AbortToken);
        await _Gate(running).Started.Task.Bounded();
        await _PassAsync(expectedCalls: 0);

        // when
        await _PassAsync(expectedCalls: 1);
        await _PassAsync(expectedCalls: 1);

        // then
        _holdCalls.Should().HaveCount(2).And.OnlyContain(call => call.Call == "defer");
        await _FinishAsync(sut, running, waiting);
    }

    [Fact]
    public async Task should_stop_putting_off_pickups_when_the_store_cannot()
    {
        // given
        _defer = _ => ValueTask.FromException<bool>(new NotSupportedException());
        var sut = _CreateSut();
        var running = _Work("a-1", key: "a", concurrency: 1);
        var waiting = _Work("a-2", key: "a", concurrency: 1);
        var alsoWaiting = _Work("a-3", key: "a", concurrency: 1);
        foreach (var work in new[] { running, waiting, alsoWaiting })
        {
            await sut.EnqueueAsync(work, AbortToken);
        }

        await _Gate(running).Started.Task.Bounded();
        await _PassAsync(expectedCalls: 0);

        // when: the first refused call ends the deferrals, so the second row is never tried
        await _PassAsync(expectedCalls: 1);
        await _PassAsync(expectedCalls: 0);
        await _PassAsync(expectedCalls: 0);
        await _LastPassEndedAsync();

        // then
        _holdCalls.Should().ContainSingle();
        await _FinishAsync(sut, running, waiting, alsoWaiting);
    }

    [Fact]
    public async Task should_stop_holding_a_row_another_attempt_took_and_arm_no_pass_once_none_waits()
    {
        // given
        _defer = _ => ValueTask.FromResult(false);
        var sut = _CreateSut();
        var running = _Work("a-1", key: "a", concurrency: 1);
        var waiting = _Work("a-2", key: "a", concurrency: 1);
        await sut.EnqueueAsync(running, AbortToken);
        await sut.EnqueueAsync(waiting, AbortToken);
        await _Gate(running).Started.Task.Bounded();
        await _PassAsync(expectedCalls: 0);

        // when: the refused hold drops the only waiting row
        await _PassAsync(expectedCalls: 1);
        await _FinishAsync(sut, running, waiting);

        // then: the keeper went idle instead of ticking on an empty set, so a stopping host has no wait left on its clock
        _holdCalls.Should().ContainSingle();
        _clock.TryTakeTimer(out _).Should().BeFalse("no row waits, so no pass is armed");
    }

    [Fact]
    public async Task should_start_passing_again_when_a_row_waits_after_the_keeper_went_idle()
    {
        // given: the only waiting row was dropped, which leaves the keeper idle
        _defer = _ => ValueTask.FromResult(false);
        var sut = _CreateSut();
        var running = _Work("a-1", key: "a", concurrency: 1);
        var dropped = _Work("a-2", key: "a", concurrency: 1);
        var later = _Work("a-3", key: "a", concurrency: 1);
        await sut.EnqueueAsync(running, AbortToken);
        await sut.EnqueueAsync(dropped, AbortToken);
        await _Gate(running).Started.Task.Bounded();
        await _PassAsync(expectedCalls: 0);
        await _PassAsync(expectedCalls: 1);

        // when
        await sut.EnqueueAsync(later, AbortToken);
        await _PassAsync(expectedCalls: 0);
        await _PassAsync(expectedCalls: 1);

        // then: the new row is held on the second pass that finds it waiting, as any first wait is
        _holdCalls.Should().Equal(("defer", dropped.Message.StorageId), ("defer", later.Message.StorageId));
        await _FinishAsync(sut, running, dropped, later);
    }

    [Fact]
    public async Task should_report_the_messages_that_wait_behind_their_key_or_for_a_slot()
    {
        // given: one slot, so a second key waits for it and the running key's next message waits behind it
        var identity = $"orders.waiting.{Guid.NewGuid():N}";
        var sut = _CreateSut();
        var first = _Work("a-1", key: "a", concurrency: 1, identity);
        var second = _Work("a-2", key: "a", concurrency: 1, identity);
        var other = _Work("b-1", key: "b", concurrency: 1, identity);
        await sut.EnqueueAsync(first, AbortToken);
        await _Gate(first).Started.Task.Bounded();

        // when
        await sut.EnqueueAsync(second, AbortToken);
        await sut.EnqueueAsync(other, AbortToken);

        // then: the running message is not counted
        _ReadWaiting(identity).Should().Be(2);

        // and: the waiting key takes the slot, and the busy key's next message still waits
        _Gate(first).Release.TrySetResult();
        await _Gate(other).Started.Task.Bounded();
        _ReadWaiting(identity).Should().Be(1);

        // and: nothing waits once every message ran, and a stopped sequencer reports nothing
        _Gate(other).Release.TrySetResult();
        _Gate(second).Release.TrySetResult();
        await Task.WhenAll(_Gate(first).Finished.Task, _Gate(other).Finished.Task, _Gate(second).Finished.Task)
            .Bounded();
        _ReadWaiting(identity).Should().Be(0);
        (await sut.StopAsync().Bounded()).Should().BeEmpty();
        _ReadWaiting(identity).Should().BeNull();
    }

    [Fact]
    public async Task should_not_complete_before_a_concurrently_enqueued_unkeyed_message_finishes()
    {
        // given: many concurrent races between enqueueing unkeyed messages and StopAsync on an existing sequencer
        const int rounds = 1_500;
        const byte concurrency = 4;
        for (var round = 0; round < rounds; round++)
        {
            var finished = new ConcurrentDictionary<SequencedWork, bool>(ReferenceEqualityComparer.Instance);
            var observedCompletedDuringRun = 0;
            ConsumerKeySequencers? sut = null;
            sut = _CreateSut(async work =>
            {
                await Task.Yield();
                if (sut!.Completion.IsCompleted)
                {
                    Volatile.Write(ref observedCompletedDuringRun, 1);
                }

                finished[work] = true;
            });

            // Warm the sequencer so StopAsync contends on the same sequencer.Sync lock as EnqueueAsync.
            (await sut.EnqueueAsync(_Work("warm", key: null, concurrency), AbortToken)).Should().BeTrue();
            await sut.WhenIdleAsync().Bounded();

            var works = Enumerable
                .Range(0, concurrency)
                .Select(i => _Work($"u-{round}-{i}", key: null, concurrency))
                .ToArray();
            using var gate = new ManualResetEventSlim(initialState: false);

            var enqueueTasks = works
                .Select(work =>
                    Task.Run(async () =>
                    {
                        gate.Wait(AbortToken);
                        return await sut.EnqueueAsync(work, AbortToken);
                    })
                )
                .ToArray();
            var stopTask = Task.Run(async () =>
            {
                gate.Wait(AbortToken);
                return await sut.StopAsync();
            });

            gate.Set();

            var enqueued = await Task.WhenAll(enqueueTasks).Bounded();
            var unstarted = await stopTask.Bounded();
            await sut.Completion.Bounded();

            // then: every message either finished before Completion, was returned unstarted, or was refused
            Volatile
                .Read(ref observedCompletedDuringRun)
                .Should()
                .Be(0, $"round {round}: Completion resolved while a runner was still executing");

            for (var i = 0; i < works.Length; i++)
            {
                var handedBack = unstarted.Contains(works[i]);
                var ran = finished.ContainsKey(works[i]);
                if (!enqueued[i] || handedBack)
                {
                    ran.Should().BeFalse($"round {round}: a refused or returned message must not run");
                }
                else
                {
                    ran.Should()
                        .BeTrue($"round {round}: an accepted unkeyed message must finish before Completion resolves");
                }
            }
        }
    }

    [Fact]
    public async Task should_not_complete_while_an_in_flight_enqueue_races_with_stop_and_an_exiting_runner()
    {
        // given: one consumer has a running message while a second consumer's unkeyed enqueue pauses inside
        // sequencer.Sync; StopAsync flips _stopped while the first runner finishes
        var enteredHeaderRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseHeaderRead = new ManualResetEventSlim(initialState: false);
        var observedCompletedDuringRun = 0;
        ConsumerKeySequencers? sut = null;
        sut = _CreateSut(async work =>
        {
            if (sut!.Completion.IsCompleted)
            {
                Volatile.Write(ref observedCompletedDuringRun, 1);
            }

            await _RunAsync(work);
        });

        var running = _Work("orders-1", key: null, concurrency: 1, identity: _Identity);
        (await sut.EnqueueAsync(running, AbortToken)).Should().BeTrue();
        await _Gate(running).Started.Task.Bounded();

        var interceptingHeaders = new BlockingHeaders(
            new Dictionary<string, string?>(StringComparer.Ordinal) { [MessagingHeaders.MessageId] = "billing-1" },
            MessagingHeaders.RoutingAffinityKey,
            () =>
            {
                enteredHeaderRead.TrySetResult();
                releaseHeaderRead.Wait(AbortToken);
            }
        );
        var racing = new SequencedWork(
            new MediumMessage
            {
                StorageId = Guid.NewGuid(),
                Origin = new Message(interceptingHeaders, null),
                Content = "{}",
                Lane = MessageLane.Bus,
            },
            new ConsumerExecutorDescriptor
            {
                ConsumerType = typeof(ConsumerKeySequencersTests),
                MessageName = "orders.placed",
                SubscriptionName = "billing.projection",
                ConsumerIdentity = "billing.projection",
                Lane = MessageLane.Bus,
                Concurrency = 1,
                Sequential = true,
            },
            RetryAttempt: null
        );
        var probe = _Work("probe", key: null, concurrency: 1, identity: _Identity);

        var enqueueTask = Task.Run(() => sut.EnqueueAsync(racing, AbortToken).AsTask());
        Task<IReadOnlyList<SequencedWork>>? stopTask = null;
        try
        {
            await enteredHeaderRead.Task.Bounded();

            // when: StopAsync marks the sequencers stopped and waits on billing's sequencer lock, then orders finishes
            stopTask = Task.Run(() => sut.StopAsync());
            using var canceled = new CancellationTokenSource();
            await canceled.CancelAsync();
            while (true)
            {
                AbortToken.ThrowIfCancellationRequested();
                try
                {
                    if (!await sut.EnqueueAsync(probe, canceled.Token))
                    {
                        break;
                    }
                }
                catch (OperationCanceledException) when (canceled.IsCancellationRequested)
                {
                    await Task.Yield();
                }
            }

            _Gate(running).Release.TrySetResult();
            await sut.WhenIdleAsync().Bounded();

            // then: Completion must stay pending until StopAsync finishes draining every sequencer
            var completedBeforeStopFinished = sut.Completion.IsCompleted;
            _Gate(racing).Release.TrySetResult();
            releaseHeaderRead.Set();

            var enqueued = await enqueueTask.Bounded();
            var unstarted = await stopTask.Bounded();
            await sut.Completion.Bounded();

            Volatile
                .Read(ref observedCompletedDuringRun)
                .Should()
                .Be(0, "Completion must not resolve while an accepted runner is still executing");
            completedBeforeStopFinished.Should().BeFalse("StopAsync has not finished draining every sequencer");
            enqueued.Should().BeFalse("StopAsync flipped _stopped before EnqueueAsync checked it under _sync");
            unstarted.Should().BeEmpty();
        }
        finally
        {
            _Gate(running).Release.TrySetResult();
            _Gate(racing).Release.TrySetResult();
            releaseHeaderRead.Set();
            await enqueueTask.Bounded();
            if (stopTask is not null)
            {
                await stopTask.Bounded();
            }
        }
    }

    [Fact]
    public async Task should_not_complete_before_stop_finishes_settling_waiting_rows()
    {
        // given: a waiting row whose deferral is in flight when StopAsync begins
        var deferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deferRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _defer = _ =>
        {
            deferStarted.TrySetResult();
            return new ValueTask<bool>(deferRelease.Task);
        };

        var sut = _CreateSut();
        var running = _Work("a-1", key: "a", concurrency: 1);
        var waiting = _Work("a-2", key: "a", concurrency: 1);
        await sut.EnqueueAsync(running, AbortToken);
        await sut.EnqueueAsync(waiting, AbortToken);
        await _Gate(running).Started.Task.Bounded();
        await _PassAsync(expectedCalls: 0);
        await _clock.AdvanceOnTimerAsync(_Tick, AbortToken);
        await deferStarted.Task.Bounded();

        // when: StopAsync drains the waiting row and awaits the in-flight deferral, then the running message finishes
        var stopTask = sut.StopAsync();
        var secondStopTask = sut.StopAsync();
        try
        {
            _Gate(running).Release.TrySetResult();
            await sut.WhenIdleAsync().Bounded();

            // then: Completion and a concurrent StopAsync stay pending until StopAsync settles the waiting-row pass
            sut.Completion.IsCompleted.Should().BeFalse("StopAsync is still settling in-flight waiting-row holds");
            stopTask.IsCompleted.Should().BeFalse();
            secondStopTask.IsCompleted.Should().BeFalse("a concurrent StopAsync waits until the first stop settles");
        }
        finally
        {
            deferRelease.TrySetResult(true);
        }

        var unstarted = await stopTask.Bounded();
        var secondUnstarted = await secondStopTask.Bounded();
        unstarted.Should().ContainSingle().Which.Should().BeSameAs(waiting);
        secondUnstarted.Should().BeEmpty();
        await sut.Completion.Bounded();
    }

    private ConsumerKeySequencers _CreateSut(Func<SequencedWork, Task>? run = null)
    {
        return new ConsumerKeySequencers(
            run ?? _RunAsync,
            (message, _, _) => _Record("defer", message, _defer),
            (message, _, _) => _Record("renew", message, _renew),
            _Policy,
            _clock,
            TimeProvider.System,
            NullLogger.Instance
        );
    }

    private ValueTask<bool> _Record(string call, MediumMessage message, Func<MediumMessage, ValueTask<bool>> inner)
    {
        _holdCalls.Enqueue((call, message.StorageId));
        _holdCalled.Writer.TryWrite(true);
        return inner(message);
    }

    private async Task _RunAsync(SequencedWork work)
    {
        var gate = _Gate(work);
        _started.Enqueue(work.Message.Origin.Headers[MessagingHeaders.MessageId]!);
        gate.Started.SetResult();
        await gate.Release.Task;
        gate.Finished.SetResult();
    }

    private Gate _Gate(SequencedWork work) => _gates.GetOrAdd(work, static _ => new Gate());

    // One keeper pass: advance once the loop has armed its delay, which also shows the pass before it ended, then
    // wait for this pass's store calls.
    private async Task _PassAsync(int expectedCalls)
    {
        await _clock.AdvanceOnTimerAsync(_Tick, TestContext.Current.CancellationToken);
        for (var call = 0; call < expectedCalls; call++)
        {
            await _holdCalled.Reader.ReadAsync(AbortToken).Bounded();
        }
    }

    // The last pass ended once the loop armed its next delay. Nothing may advance the clock after this.
    private Task _LastPassEndedAsync() => _clock.WaitForTimerAsync(TestContext.Current.CancellationToken);

    // Lets every message run to its end, then stops: a stop must find nothing left to return.
    private async Task _FinishAsync(ConsumerKeySequencers sut, params SequencedWork[] works)
    {
        foreach (var work in works)
        {
            _Gate(work).Release.TrySetResult();
        }

        await Task.WhenAll(works.Select(work => _Gate(work).Finished.Task)).Bounded();
        (await sut.StopAsync().Bounded()).Should().BeEmpty();
        await sut.Completion.Bounded();
    }

    private static SequencedWork _Work(string id, string? key, byte concurrency, string identity = _Identity)
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal) { [MessagingHeaders.MessageId] = id };
        if (key is not null)
        {
            headers[MessagingHeaders.RoutingAffinityKey] = key;
        }

        return new SequencedWork(
            new MediumMessage
            {
                StorageId = Guid.NewGuid(),
                Origin = new Message(headers, null),
                Content = "{}",
                Lane = MessageLane.Bus,
            },
            new ConsumerExecutorDescriptor
            {
                ConsumerType = typeof(ConsumerKeySequencersTests),
                MessageName = "orders.placed",
                SubscriptionName = identity,
                ConsumerIdentity = identity,
                Lane = MessageLane.Bus,
                Concurrency = concurrency,
                Sequential = true,
            },
            RetryAttempt: null
        );
    }

    private static RowLeaseSnapshot _ActiveLease() =>
        new(
            1,
            RowLeaseState.Active,
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(90),
            "node-a",
            0
        );

    // Collects the gauge once and keeps only this test's consumer, so sequencers of tests running beside it do not count.
    private static long? _ReadWaiting(string identity)
    {
        long? waiting = null;
        using var listener = new MeterListener
        {
            InstrumentPublished = static (instrument, meterListener) =>
            {
                if (instrument.Name is MessagingMetrics.SequentialWaitingName)
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>(
            (_, measurement, tags, _) =>
            {
                foreach (var tag in tags)
                {
                    if (
                        string.Equals(tag.Key, MessagingMetrics.TagConsumerGroupName, StringComparison.Ordinal)
                        && string.Equals(tag.Value as string, identity, StringComparison.Ordinal)
                    )
                    {
                        waiting = measurement;
                    }
                }
            }
        );
        listener.Start();
        listener.RecordObservableInstruments();

        return waiting;
    }

    private sealed class Gate
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class BlockingHeaders(IDictionary<string, string?> inner, string interceptedKey, Action onIntercept)
        : IDictionary<string, string?>
    {
        private int _intercepted;

        public string? this[string key]
        {
            get => inner[key];
            set => inner[key] = value;
        }

        public ICollection<string> Keys => inner.Keys;

        public ICollection<string?> Values => inner.Values;

        public int Count => inner.Count;

        public bool IsReadOnly => inner.IsReadOnly;

        public void Add(string key, string? value) => inner.Add(key, value);

        public void Add(KeyValuePair<string, string?> item) => inner.Add(item);

        public void Clear() => inner.Clear();

        public bool Contains(KeyValuePair<string, string?> item) => inner.Contains(item);

        public bool ContainsKey(string key) => inner.ContainsKey(key);

        public void CopyTo(KeyValuePair<string, string?>[] array, int arrayIndex) => inner.CopyTo(array, arrayIndex);

        public IEnumerator<KeyValuePair<string, string?>> GetEnumerator() => inner.GetEnumerator();

        public bool Remove(string key) => inner.Remove(key);

        public bool Remove(KeyValuePair<string, string?> item) => inner.Remove(item);

        public bool TryGetValue(string key, out string? value)
        {
            if (
                string.Equals(key, interceptedKey, StringComparison.Ordinal)
                && Interlocked.Exchange(ref _intercepted, 1) == 0
            )
            {
                onIntercept();
            }

            return inner.TryGetValue(key, out value);
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => inner.GetEnumerator();
    }
}
