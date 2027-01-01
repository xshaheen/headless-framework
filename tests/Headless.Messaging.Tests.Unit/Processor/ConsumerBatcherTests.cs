// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Threading.Channels;
using Headless.Fencing;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Processor;
using Headless.Messaging.Retry;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using MessagingHeaders = Headless.Messaging.Headers;

namespace Tests.Processor;

/// <summary>
/// The per-host batcher, on a fake clock: which rows each closed batch hands to the executor, why it closed, the order
/// batches take a slot, and which rows it puts back instead of running.
/// </summary>
public sealed class ConsumerBatcherTests : TestBase
{
    private const string _Identity = "orders.projection";

    // The keeper passes every quarter of the grace, so a buffered row is first put off on the second pass.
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

    private readonly RecordingBatchExecutor _executor = new();
    private readonly ConcurrentQueue<(Guid[] StorageIds, TimeSpan Delay)> _deferrals = new();
    private readonly ConcurrentQueue<Guid[]> _renewals = new();
    private readonly ConcurrentQueue<Guid[]> _releases = new();
    private readonly Channel<bool> _deferred = Channel.CreateUnbounded<bool>();
    private readonly Channel<bool> _renewed = Channel.CreateUnbounded<bool>();
    private readonly Channel<bool> _released = Channel.CreateUnbounded<bool>();
    private ICircuitBreakerStateManager? _circuitBreaker;

    [Fact]
    public async Task should_dispatch_one_batch_when_it_reaches_its_maximum_size()
    {
        // given
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 5);
        var messages = Enumerable.Range(1, 5).Select(i => _Message($"m-{i}")).ToArray();

        // when
        foreach (var message in messages)
        {
            (await sut.EnqueueAsync(message, consumer, AbortToken)).Should().BeTrue();
        }

        // then
        var batch = await _executor.NextAsync();
        batch.Completion.Should().Be(ConsumeBatchCompletion.Size);
        batch.Descriptor.Should().BeSameAs(consumer);
        batch.Messages.Should().Equal(messages);
        await _StopAsync(sut);
        _executor.Batches.Should().ContainSingle();
    }

    [Fact]
    public async Task should_dispatch_a_partial_batch_once_the_wait_from_its_first_message_passes()
    {
        // given
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 5, maxWait: TimeSpan.FromSeconds(2));
        var messages = Enumerable.Range(1, 3).Select(i => _Message($"m-{i}")).ToArray();
        foreach (var message in messages)
        {
            await sut.EnqueueAsync(message, consumer, AbortToken);
        }

        // when
        _clock.Advance(TimeSpan.FromSeconds(2));

        // then
        var batch = await _executor.NextAsync();
        batch.Completion.Should().Be(ConsumeBatchCompletion.Time);
        batch.Messages.Should().Equal(messages);
        await _StopAsync(sut);
        _executor.Batches.Should().ContainSingle();
    }

    [Fact]
    public async Task should_dispatch_every_open_batch_on_a_flush_without_the_clock_moving()
    {
        // given: two open batches of one consumer, one per tenant, neither full nor past its wait
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 5, maxWait: TimeSpan.FromSeconds(2));
        var acme = _Message("m-1", tenantId: "acme");
        var globex = _Message("m-2", tenantId: "globex");
        await sut.EnqueueAsync(acme, consumer, AbortToken);
        await sut.EnqueueAsync(globex, consumer, AbortToken);

        // when
        var flushed = sut.FlushAsync();

        // then: both ran as if their wait had passed, and the flush completed once they finished
        var batches = new[] { await _executor.NextAsync(), await _executor.NextAsync() };
        await flushed.Bounded();
        batches.Should().OnlyContain(static batch => batch.Completion == ConsumeBatchCompletion.Time);
        batches.SelectMany(static batch => batch.Messages).Should().BeEquivalentTo([acme, globex]);
        await _StopAsync(sut);
        _executor.Batches.Should().HaveCount(2);
    }

    [Fact]
    public async Task should_count_the_messages_of_one_consumer_that_wait_in_a_batch()
    {
        // given
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 5, maxWait: TimeSpan.FromSeconds(2));
        sut.BufferedOf(consumer.CircuitBreakerKey).Should().Be(0, "nothing arrived yet");

        // when: two messages gather in batches of two tenants
        await sut.EnqueueAsync(_Message("m-1", tenantId: "acme"), consumer, AbortToken);
        await sut.EnqueueAsync(_Message("m-2", tenantId: "globex"), consumer, AbortToken);

        // then: both count for their consumer only, until their batches start
        sut.BufferedOf(consumer.CircuitBreakerKey).Should().Be(2);
        sut.BufferedOf(CircuitBreakerKeys.For(consumer.Lane, "orders.other")).Should().Be(0);
        _clock.Advance(TimeSpan.FromSeconds(2));
        await _executor.NextAsync();
        await _executor.NextAsync();
        sut.BufferedOf(consumer.CircuitBreakerKey).Should().Be(0);
        await _StopAsync(sut);
    }

    [Fact]
    public async Task should_not_close_before_the_wait_nor_extend_it_for_a_message_arriving_just_before_it_ends()
    {
        // given
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 5, maxWait: TimeSpan.FromSeconds(2));
        var first = _Message("m-1");
        var second = _Message("m-2");
        var late = _Message("m-late");
        await sut.EnqueueAsync(first, consumer, AbortToken);
        await sut.EnqueueAsync(second, consumer, AbortToken);

        // when: a message arrives one millisecond before the window ends, then the window ends
        _clock.Advance(TimeSpan.FromSeconds(2) - TimeSpan.FromMilliseconds(1));
        await sut.EnqueueAsync(late, consumer, AbortToken);
        _clock.Advance(TimeSpan.FromMilliseconds(1));

        // then: one batch with all three, closed by the first message's window; an early close would have left the late
        // message in a batch of its own, and an extended window would not have closed at all
        var batch = await _executor.NextAsync();
        batch.Completion.Should().Be(ConsumeBatchCompletion.Time);
        batch.Messages.Should().Equal(first, second, late);
        await _StopAsync(sut);
        _executor.Batches.Should().ContainSingle();
    }

    [Fact]
    public async Task should_form_one_batch_per_tenant_with_the_null_tenant_as_its_own_group()
    {
        // given
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 2, concurrency: 4);
        var tenants = new[] { "tenant-a", "tenant-b", null, "tenant-a", "tenant-b", null };

        // when
        for (var i = 0; i < tenants.Length; i++)
        {
            await sut.EnqueueAsync(_Message($"m-{i}", tenants[i]), consumer, AbortToken);
        }

        // then
        var batches = new[] { await _executor.NextAsync(), await _executor.NextAsync(), await _executor.NextAsync() };
        batches.Select(static batch => batch.TenantId).Should().BeEquivalentTo(["tenant-a", "tenant-b", null]);
        foreach (var batch in batches)
        {
            batch.Completion.Should().Be(ConsumeBatchCompletion.Size);
            batch.Messages.Should().HaveCount(2);
            batch.Messages.Should().OnlyContain(message => _TenantOf(message) == batch.TenantId);
        }

        await _StopAsync(sut);
        _executor.Batches.Should().HaveCount(3);
    }

    [Fact]
    public async Task should_never_put_two_message_types_of_one_consumer_in_one_batch()
    {
        // given: one identity consuming two message types
        var sut = _CreateSut();
        var placed = _Descriptor(maxSize: 2, concurrency: 4, messageName: "orders.placed");
        var paid = _Descriptor(maxSize: 2, concurrency: 4, messageName: "orders.paid");

        // when
        await sut.EnqueueAsync(_Message("placed-1"), placed, AbortToken);
        await sut.EnqueueAsync(_Message("paid-1"), paid, AbortToken);
        await sut.EnqueueAsync(_Message("placed-2"), placed, AbortToken);
        await sut.EnqueueAsync(_Message("paid-2"), paid, AbortToken);

        // then
        var batches = new[] { await _executor.NextAsync(), await _executor.NextAsync() };
        batches
            .Should()
            .ContainSingle(batch => batch.Descriptor == placed)
            .Which.Messages.Select(_IdOf)
            .Should()
            .Equal("placed-1", "placed-2");
        batches
            .Should()
            .ContainSingle(batch => batch.Descriptor == paid)
            .Which.Messages.Select(_IdOf)
            .Should()
            .Equal("paid-1", "paid-2");
        await _StopAsync(sut);
    }

    [Fact]
    public async Task should_make_a_hand_over_wait_only_while_every_slot_is_busy_and_the_buffer_is_full()
    {
        // given: one slot running a slow batch, and the next batch closed on size with the buffer full
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 3, concurrency: 1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _executor.Behavior = (batch, _) =>
            string.Equals(_IdOf(batch.Messages[0]), "a-1", StringComparison.Ordinal) ? new(release.Task) : default;

        for (var i = 1; i <= 3; i++)
        {
            await sut.EnqueueAsync(_Message($"a-{i}"), consumer, AbortToken);
        }

        await _executor.NextAsync();
        for (var i = 1; i <= 3; i++)
        {
            (await sut.EnqueueAsync(_Message($"b-{i}"), consumer, AbortToken).AsTask().Bounded()).Should().BeTrue();
        }

        // when
        var handOver = sut.EnqueueAsync(_Message("c-1"), consumer, AbortToken).AsTask();

        // then
        handOver.IsCompleted.Should().BeFalse("the slot is busy and the closed batch fills the buffer");
        release.SetResult();
        (await handOver.Bounded()).Should().BeTrue();
        var second = await _executor.NextAsync();
        second.Completion.Should().Be(ConsumeBatchCompletion.Size);
        second.Messages.Select(_IdOf).Should().Equal("b-1", "b-2", "b-3");
        await _StopAsync(sut);
        _executor.Batches[^1].Messages.Select(_IdOf).Should().Equal("c-1");
    }

    [Fact]
    public async Task should_close_the_oldest_open_group_when_tenant_groups_fill_the_buffer_below_their_size()
    {
        // given: one slot, so the buffer holds five rows, and three tenants each below five
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 5, concurrency: 1);

        // when
        await sut.EnqueueAsync(_Message("a-1", "tenant-a"), consumer, AbortToken);
        await sut.EnqueueAsync(_Message("b-1", "tenant-b"), consumer, AbortToken);
        await sut.EnqueueAsync(_Message("c-1", "tenant-c"), consumer, AbortToken);
        await sut.EnqueueAsync(_Message("a-2", "tenant-a"), consumer, AbortToken);
        await sut.EnqueueAsync(_Message("b-2", "tenant-b"), consumer, AbortToken);

        // then: without moving the clock
        var batch = await _executor.NextAsync();
        batch.Completion.Should().Be(ConsumeBatchCompletion.Pressure);
        batch.TenantId.Should().Be("tenant-a");
        batch.Messages.Select(_IdOf).Should().Equal("a-1", "a-2");
        await _StopAsync(sut);
    }

    [Fact]
    public async Task should_dispatch_every_buffered_row_as_one_batch_when_the_host_stops()
    {
        // given
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 10);
        var messages = Enumerable.Range(1, 7).Select(i => _Message($"m-{i}")).ToArray();
        foreach (var message in messages)
        {
            await sut.EnqueueAsync(message, consumer, AbortToken);
        }

        // when
        await sut.StopAsync(TimeSpan.FromSeconds(30)).Bounded();

        // then: dispatched under a token the deadline had not fired yet
        var batch = _executor.Batches.Should().ContainSingle().Subject;
        batch.Completion.Should().Be(ConsumeBatchCompletion.Shutdown);
        batch.Messages.Should().Equal(messages);
        _executor.CanceledAtStart.Should().ContainSingle().Which.Should().BeFalse();
        _deferrals.Should().BeEmpty();
        (await sut.EnqueueAsync(_Message("after-stop"), consumer, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_put_back_due_at_once_the_rows_the_shutdown_deadline_finds_waiting_for_a_slot()
    {
        // given: one slot held by a batch that runs until the deadline, and a second batch waiting behind it
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 2, concurrency: 1, maxWait: TimeSpan.FromSeconds(3));
        _executor.Behavior = static (_, cancellationToken) =>
            new(new TaskCompletionSource().Task.WaitAsync(cancellationToken));
        var running = new[] { _Message("a-1"), _Message("a-2") };
        var waiting = new[] { _Message("b-1"), _Message("b-2") };
        foreach (var message in running)
        {
            await sut.EnqueueAsync(message, consumer, AbortToken);
        }

        await _executor.NextAsync();
        foreach (var message in waiting)
        {
            await sut.EnqueueAsync(message, consumer, AbortToken);
        }

        // when
        var deadline = TimeSpan.FromSeconds(5);
        var deadlineArmed = _clock.WatchForTimer(deadline);
        var stopping = sut.StopAsync(deadline);
        await deadlineArmed.Bounded();
        _clock.Advance(deadline);
        await stopping.Bounded();

        // then: the handler never saw the waiting rows, and they went back due now
        _executor.Batches.Should().ContainSingle().Which.Messages.Should().Equal(running);
        _deferrals
            .Should()
            .ContainSingle(deferral => deferral.StorageIds.SequenceEqual(waiting.Select(m => m.StorageId)))
            .Which.Delay.Should()
            .Be(TimeSpan.Zero);

        // and: the cancelled batch's rows, which the executor never leased, went back due now too
        _deferrals
            .Should()
            .ContainSingle(deferral => deferral.StorageIds.SequenceEqual(running.Select(m => m.StorageId)))
            .Which.Delay.Should()
            .Be(TimeSpan.Zero);
    }

    [Fact]
    public async Task should_end_the_stop_at_its_deadline_when_the_app_clock_is_frozen()
    {
        // given: a batch that runs until it is cancelled, on an app clock nobody advances
        var backoffClock = new TimerSignalingFakeTimeProvider();
        var sut = _CreateSut(backoffClock);
        var consumer = _Descriptor(maxSize: 1);
        _executor.Behavior = static (_, cancellationToken) =>
            new(new TaskCompletionSource().Task.WaitAsync(cancellationToken));
        await sut.EnqueueAsync(_Message("a-1"), consumer, AbortToken);
        await _executor.NextAsync();

        // when
        var deadline = TimeSpan.FromSeconds(5);
        var deadlineArmed = backoffClock.WatchForTimer(deadline);
        var stopping = sut.StopAsync(deadline);
        await deadlineArmed.Bounded();
        var stoppedEarly = stopping.IsCompleted;
        backoffClock.Advance(deadline);

        // then
        await stopping.Bounded();
        stoppedEarly.Should().BeFalse("the batch still runs inside the deadline");
    }

    [Fact]
    public async Task should_put_back_a_batch_that_closes_while_its_circuit_is_open_without_calling_the_handler()
    {
        // given
        var openFor = TimeSpan.FromSeconds(30);
        _circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        _circuitBreaker.GetState(Arg.Any<string>()).Returns(CircuitBreakerState.Open);
        _circuitBreaker
            .GetSnapshot(Arg.Any<string>())
            .Returns(
                new CircuitBreakerSnapshot
                {
                    State = CircuitBreakerState.Open,
                    EscalationLevel = 0,
                    OpenedAt = _clock.GetUtcNow(),
                    EstimatedRemainingOpenDuration = openFor,
                    ConsecutiveFailures = 5,
                    FailureThreshold = 5,
                    EffectiveOpenDuration = openFor,
                }
            );
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 2);
        var messages = new[] { _Message("m-1", probeEpoch: 3), _Message("m-2", probeEpoch: 3) };

        // when
        foreach (var message in messages)
        {
            await sut.EnqueueAsync(message, consumer, AbortToken);
        }

        await _deferred.Reader.ReadAsync(AbortToken).AsTask().Bounded();
        await _StopAsync(sut);

        // then
        _executor.Batches.Should().BeEmpty();
        var (storageIds, delay) = _deferrals.Should().ContainSingle().Subject;
        storageIds.Should().Equal(messages.Select(static m => m.StorageId));
        delay.Should().Be(openFor);
        _circuitBreaker.Received(2).ReleaseHalfOpenProbe(consumer.CircuitBreakerKey, 3);
    }

    [Fact]
    public async Task should_run_a_row_carrying_the_half_open_probe_alone_and_at_once()
    {
        // given
        _circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 5);
        _circuitBreaker.HoldsHalfOpenProbe(consumer.CircuitBreakerKey, 7).Returns(true);
        var probe = _Message("probe", probeEpoch: 7);

        // when
        await sut.EnqueueAsync(probe, consumer, AbortToken);

        // then: without moving the clock
        var batch = await _executor.NextAsync();
        batch.Completion.Should().Be(ConsumeBatchCompletion.HalfOpen);
        batch.Messages.Should().Equal(probe);

        // and: once the circuit closed, rows batch again
        _circuitBreaker.HoldsHalfOpenProbe(consumer.CircuitBreakerKey, 7).Returns(false);
        await sut.EnqueueAsync(_Message("m-1"), consumer, AbortToken);
        await sut.EnqueueAsync(_Message("m-2"), consumer, AbortToken);
        await _StopAsync(sut);
        _executor.Batches.Should().HaveCount(2);
        _executor.Batches[^1].Completion.Should().Be(ConsumeBatchCompletion.Shutdown);
        _executor.Batches[^1].Messages.Select(_IdOf).Should().Equal("m-1", "m-2");
    }

    [Fact]
    public async Task should_batch_ordinary_and_stale_epoch_messages_normally_while_circuit_is_half_open()
    {
        // given: a real circuit breaker in HalfOpen with an active probe epoch held
        var consumer = _Descriptor(maxSize: 5);
        using var meterFactory = Tests.CircuitBreaker.CircuitBreakerTestHelpers.CreateMeterFactory();
        await using var realCircuit = new CircuitBreakerStateManager(
            Microsoft.Extensions.Options.Options.Create(
                new CircuitBreakerOptions { OpenDuration = TimeSpan.FromSeconds(1) }
            ),
            new ConsumerCircuitBreakerRegistry(),
            NullLogger<CircuitBreakerStateManager>.Instance,
            new CircuitBreakerMetrics(meterFactory),
            _clock
        );
        realCircuit.RegisterKnownConsumers([consumer.CircuitBreakerKey]);
        (await realCircuit.ForceOpenAsync(consumer.CircuitBreakerKey, AbortToken)).Should().BeTrue();
        _clock.Advance(TimeSpan.FromSeconds(2));
        realCircuit.GetState(consumer.CircuitBreakerKey).Should().Be(CircuitBreakerState.HalfOpen);
        var activeEpoch = realCircuit.TryAcquireHalfOpenProbe(consumer.CircuitBreakerKey)!.Value;

        _circuitBreaker = realCircuit;
        var sut = _CreateSut();

        var ordinary = _Message("ordinary", probeEpoch: 0);
        var stale = _Message("stale", probeEpoch: activeEpoch - 1);

        // when: non-probe messages arrive while the circuit is HalfOpen
        await sut.EnqueueAsync(ordinary, consumer, AbortToken);
        await sut.EnqueueAsync(stale, consumer, AbortToken);

        // then: neither fast-tracked as HalfOpen; both wait in the open batch
        _executor.Batches.Should().BeEmpty();
        sut.BufferedOf(consumer.CircuitBreakerKey).Should().Be(2);

        // when: the actual probe arrives, it runs alone at once; closing flushes the normal batch of two
        var probe = _Message("probe", probeEpoch: activeEpoch);
        await sut.EnqueueAsync(probe, consumer, AbortToken);
        var probeBatch = await _executor.NextAsync();
        probeBatch.Completion.Should().Be(ConsumeBatchCompletion.HalfOpen);
        probeBatch.Messages.Should().Equal(probe);

        await _StopAsync(sut);
        _executor.Batches.Should().HaveCount(2);
        _executor.Batches[1].Completion.Should().Be(ConsumeBatchCompletion.Shutdown);
        _executor.Batches[1].Messages.Select(_IdOf).Should().Equal("ordinary", "stale");
    }

    [Fact]
    public async Task should_put_off_the_pickup_of_every_buffered_row_in_one_call_on_the_keepers_second_pass()
    {
        // given: rows that stay buffered past two keeper passes
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 10, maxWait: TimeSpan.FromSeconds(35));
        var messages = Enumerable.Range(1, 3).Select(i => _Message($"m-{i}")).ToArray();
        foreach (var message in messages)
        {
            await sut.EnqueueAsync(message, consumer, AbortToken);
        }

        await _clock.WhenTimerCreated(_Tick).Bounded();

        // when: the first pass only sees the rows; the second holds them
        var nextPass = _clock.WatchForTimer(_Tick);
        _clock.Advance(_Tick);
        await nextPass.Bounded();
        _clock.Advance(_Tick);
        await _deferred.Reader.ReadAsync(AbortToken).AsTask().Bounded();

        // then
        var (storageIds, delay) = _deferrals.Should().ContainSingle().Subject;
        storageIds.Should().BeEquivalentTo(messages.Select(static m => m.StorageId));
        delay.Should().Be(_Policy.InitialDispatchGrace);
        await _StopAsync(sut);
        _executor.Batches.Should().ContainSingle().Which.Messages.Should().Equal(messages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_put_off_the_pickup_of_a_row_only_while_it_waits_for_room(bool cancelled)
    {
        // given: one slot running a slow batch, and a closed batch filling the buffer
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 1, concurrency: 1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _executor.Behavior = (_, _) => new(release.Task);
        await sut.EnqueueAsync(_Message("running"), consumer, AbortToken);
        await _executor.NextAsync();
        var buffered = _Message("buffered");
        await sut.EnqueueAsync(buffered, consumer, AbortToken);

        // when: one more row waits for room past two keeper passes, unless its hand-over is cancelled first
        using var handOverCancellation = new CancellationTokenSource();
        var waiting = _Message("waiting");
        var handOver = sut.EnqueueAsync(waiting, consumer, handOverCancellation.Token).AsTask();
        handOver.IsCompleted.Should().BeFalse("the buffer is full");
        if (cancelled)
        {
            await handOverCancellation.CancelAsync();
            await handOver.Awaiting(static task => task).Should().ThrowAsync<OperationCanceledException>();
        }

        await _clock.WhenTimerCreated(_Tick).Bounded();
        var nextPass = _clock.WatchForTimer(_Tick);
        _clock.Advance(_Tick);
        await nextPass.Bounded();
        _clock.Advance(_Tick);
        await _deferred.Reader.ReadAsync(AbortToken).AsTask().Bounded();

        // then
        Guid[] held = cancelled ? [buffered.StorageId] : [buffered.StorageId, waiting.StorageId];
        _deferrals.Should().ContainSingle().Which.StorageIds.Should().BeEquivalentTo(held);
        release.SetResult();
        if (!cancelled)
        {
            (await handOver.Bounded()).Should().BeTrue();
        }

        await _StopAsync(sut);
        _executor.Batches.Should().HaveCount(cancelled ? 2 : 3);
    }

    [Fact]
    public async Task should_let_go_of_a_copy_that_waited_for_room_when_its_row_is_already_buffered()
    {
        // given: one slot running a slow batch, and two tenants' rows filling the buffer
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 2, concurrency: 1, maxWait: TimeSpan.FromSeconds(35));
        var (first, second) = (
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        );
        _executor.Behavior = (_, _) => new(_executor.Batches.Count == 1 ? first.Task : second.Task);
        await sut.EnqueueAsync(_Message("r-1"), consumer, AbortToken);
        await sut.EnqueueAsync(_Message("r-2"), consumer, AbortToken);
        await _executor.NextAsync();
        await sut.EnqueueAsync(_Message("other", "tenant-b"), consumer, AbortToken);
        var buffered = _Message("m-1");
        await sut.EnqueueAsync(buffered, consumer, AbortToken);

        // when: a copy of the buffered row waits for room, and gets it once the other tenant's batch starts
        var copy = _Message("m-1");
        copy.StorageId = buffered.StorageId;
        var handOver = sut.EnqueueAsync(copy, consumer, AbortToken).AsTask();
        handOver.IsCompleted.Should().BeFalse("the buffer is full");
        first.SetResult();
        (await _executor.NextAsync()).TenantId.Should().Be("tenant-b");
        (await handOver.Bounded()).Should().BeTrue();

        // and: the row runs, and an unrelated one is buffered after it
        second.SetResult();
        await sut.FlushAsync().Bounded();
        (await _executor.NextAsync()).Messages.Should().Equal(buffered);
        var last = _Message("last");
        await sut.EnqueueAsync(last, consumer, AbortToken);

        // then: only the unrelated row is held back from the pickup; the copy was let go and not left behind
        await _clock.WhenTimerCreated(_Tick).Bounded();
        var nextPass = _clock.WatchForTimer(_Tick);
        _clock.Advance(_Tick);
        await nextPass.Bounded();
        _clock.Advance(_Tick);
        await _deferred.Reader.ReadAsync(AbortToken).AsTask().Bounded();
        _deferrals.Should().ContainSingle().Which.StorageIds.Should().Equal(last.StorageId);
        await _StopAsync(sut);
    }

    [Fact]
    public async Task should_put_off_more_buffered_rows_than_the_largest_batch_in_batch_sized_calls()
    {
        // given: two tenants' open groups that together buffer one row more than the largest batch
        var sut = _CreateSut();
        var consumer = _Descriptor(
            maxSize: ConsumerTuningBuilder.MaxBatchSize,
            concurrency: 2,
            maxWait: TimeSpan.FromSeconds(35)
        );
        var messages = Enumerable
            .Range(0, ConsumerTuningBuilder.MaxBatchSize + 1)
            .Select(i => _Message($"m-{i}", i % 2 == 0 ? "tenant-a" : "tenant-b"))
            .ToArray();
        foreach (var message in messages)
        {
            await sut.EnqueueAsync(message, consumer, AbortToken);
        }

        await _clock.WhenTimerCreated(_Tick).Bounded();

        // when: the second keeper pass holds every buffered row
        var nextPass = _clock.WatchForTimer(_Tick);
        _clock.Advance(_Tick);
        await nextPass.Bounded();
        _clock.Advance(_Tick);
        await _deferred.Reader.ReadAsync(AbortToken).AsTask().Bounded();
        await _deferred.Reader.ReadAsync(AbortToken).AsTask().Bounded();

        // then: no call carries more rows than one batch, and every row is held once
        _deferrals
            .Select(static d => d.StorageIds.Length)
            .Should()
            .BeEquivalentTo([ConsumerTuningBuilder.MaxBatchSize, 1]);
        _deferrals
            .SelectMany(static d => d.StorageIds)
            .Should()
            .BeEquivalentTo(messages.Select(static m => m.StorageId));
        await _StopAsync(sut);
    }

    [Fact]
    public async Task should_not_let_the_window_of_a_closed_group_close_the_next_group_of_its_key()
    {
        // given: a group that closed on size before its window, and the next group of the same key
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 3, concurrency: 4, maxWait: TimeSpan.FromSeconds(10));
        await sut.EnqueueAsync(_Message("a-1"), consumer, AbortToken);
        await sut.EnqueueAsync(_Message("a-2"), consumer, AbortToken);
        await sut.EnqueueAsync(_Message("a-3"), consumer, AbortToken);
        await _executor.NextAsync();
        _clock.Advance(TimeSpan.FromSeconds(5));
        await sut.EnqueueAsync(_Message("b-1"), consumer, AbortToken);

        // when: the closed group's window passes, then a row joins the open group, then the open group's window passes
        _clock.Advance(TimeSpan.FromSeconds(5));
        _clock.Advance(TimeSpan.FromSeconds(2));
        await sut.EnqueueAsync(_Message("b-2"), consumer, AbortToken);
        _clock.Advance(TimeSpan.FromSeconds(3));

        // then
        var batch = await _executor.NextAsync();
        batch.Completion.Should().Be(ConsumeBatchCompletion.Time);
        batch.Messages.Select(_IdOf).Should().Equal("b-1", "b-2");
        await _StopAsync(sut);
        _executor.Batches.Should().HaveCount(2);
    }

    [Fact]
    public async Task should_return_a_hand_over_on_a_transport_thread_while_the_handler_runs_on_another()
    {
        // given: a handler that blocks, and a transport that raises its deliveries on a thread of its own
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 2);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _executor.Behavior = (_, _) => new(release.Task);
        var callbackThreadId = 0;
        var handedOver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new Thread(() =>
        {
            callbackThreadId = Environment.CurrentManagedThreadId;
#pragma warning disable CA1849, VSTHRD002 // The synchronous wait is the transport callback behavior this double reproduces.
            sut.EnqueueAsync(_Message("m-1"), consumer, AbortToken).AsTask().GetAwaiter().GetResult();
            sut.EnqueueAsync(_Message("m-2"), consumer, AbortToken).AsTask().GetAwaiter().GetResult();
#pragma warning restore CA1849, VSTHRD002
            handedOver.SetResult();
        })
        {
            IsBackground = true,
        };

        // when
        transport.Start();

        // then: the transport thread is free again while the batch it closed is still running elsewhere
        await handedOver.Task.Bounded();
        await _executor.NextAsync();
        release.Task.IsCompleted.Should().BeFalse();
        _executor.ThreadIds.Should().ContainSingle().Which.Should().NotBe(callbackThreadId);
        release.SetResult();
        await _StopAsync(sut);
    }

    [Fact]
    public async Task should_batch_claimed_rows_that_never_ran_with_the_rows_admitted_beside_them()
    {
        // given
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 3);
        var handedOver = 0;
        var fresh = _Message("m-1");
        await sut.EnqueueAsync(fresh, consumer, AbortToken);
        MediumMessage[] claimed = [_Claimed("m-2"), _Claimed("m-3")];

        // when
        var results = claimed
            .Select(message => sut.TryEnqueueClaimed(message, consumer, () =>
                {
                    handedOver++;
                    return true;
                }))
            .ToArray();

        // then: each claim moved to the batcher once, and the rows filled one batch
        results.Should().AllBeEquivalentTo(ClaimedHandOver.Buffered);
        handedOver.Should().Be(2);
        var batch = await _executor.NextAsync();
        batch.Messages.Should().Equal([fresh, .. claimed]);
        batch.Completion.Should().Be(ConsumeBatchCompletion.Size);
        await _StopAsync(sut);
    }

    [Fact]
    public async Task should_decline_a_claimed_row_at_once_and_leave_its_claim_when_the_buffer_is_full()
    {
        // given: one batch running in the only slot and one waiting for it, which fill the buffer
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 2, concurrency: 1);
        var release = new TaskCompletionSource();
        _executor.Behavior = (_, _) => new(release.Task);
        foreach (var id in new[] { "a-1", "a-2" })
        {
            await sut.EnqueueAsync(_Message(id), consumer, AbortToken);
        }

        await _executor.NextAsync();
        foreach (var id in new[] { "b-1", "b-2" })
        {
            await sut.EnqueueAsync(_Message(id), consumer, AbortToken);
        }

        var asked = false;

        // when
        var result = sut.TryEnqueueClaimed(_Claimed("c-1"), consumer, () =>
        {
            asked = true;
            return true;
        });

        // then: declined without waiting for room, and the caller still owns the claim
        result.Should().Be(ClaimedHandOver.Declined);
        asked.Should().BeFalse();
        release.SetResult();
        await _StopAsync(sut);
        _executor.Batches.SelectMany(static batch => batch.Messages).Select(_IdOf).Should().NotContain("c-1");
    }

    [Fact]
    public async Task should_give_the_room_back_when_the_caller_cannot_hand_the_claim_over()
    {
        // given: room for exactly one row
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 1, concurrency: 1);
        var release = new TaskCompletionSource();
        _executor.Behavior = (_, _) => new(release.Task);

        // when: the first caller has lost its claim, and the second still holds one
        var refused = sut.TryEnqueueClaimed(_Claimed("m-1"), consumer, static () => false);
        var accepted = sut.TryEnqueueClaimed(_Claimed("m-2"), consumer, static () => true);

        // then: the refused offer kept no room, so the next claim got it
        refused.Should().Be(ClaimedHandOver.NotTaken);
        accepted.Should().Be(ClaimedHandOver.Buffered);
        (await _executor.NextAsync()).Messages.Select(_IdOf).Should().Equal("m-2");
        release.SetResult();
        await _StopAsync(sut);
    }

    [Fact]
    public async Task should_decline_a_claimed_row_once_the_batcher_stopped()
    {
        // given
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 3);
        await _StopAsync(sut);
        var asked = false;

        // when
        var result = sut.TryEnqueueClaimed(_Claimed("m-1"), consumer, () =>
        {
            asked = true;
            return true;
        });

        // then
        result.Should().Be(ClaimedHandOver.Declined);
        asked.Should().BeFalse();
    }

    [Fact]
    public async Task should_let_go_of_claimed_rows_due_at_once_when_the_shutdown_deadline_finds_them_waiting()
    {
        // given: one slot held by a batch that runs until the deadline, and a batch of claimed rows waiting behind it
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 2, concurrency: 1, maxWait: TimeSpan.FromSeconds(3));
        _executor.Behavior = static (_, cancellationToken) =>
            new(new TaskCompletionSource().Task.WaitAsync(cancellationToken));
        var running = new[] { _Message("a-1"), _Message("a-2") };
        foreach (var message in running)
        {
            await sut.EnqueueAsync(message, consumer, AbortToken);
        }

        await _executor.NextAsync();
        var claimed = new[] { _Claimed("b-1"), _Claimed("b-2") };
        foreach (var message in claimed)
        {
            sut.TryEnqueueClaimed(message, consumer, static () => true).Should().Be(ClaimedHandOver.Buffered);
        }

        // when
        var deadline = TimeSpan.FromSeconds(5);
        var deadlineArmed = _clock.WatchForTimer(deadline);
        var stopping = sut.StopAsync(deadline);
        await deadlineArmed.Bounded();
        _clock.Advance(deadline);
        await stopping.Bounded();

        // then: the claimed rows never ran and were let go, since the store puts off only rows no attempt holds
        _executor.Batches.Should().ContainSingle().Which.Messages.Should().Equal(running);
        _releases.Should().ContainSingle().Which.Should().Equal(claimed.Select(static m => m.StorageId));
        _deferrals
            .Should()
            .NotContain(deferral => deferral.StorageIds.Intersect(claimed.Select(m => m.StorageId)).Any());
    }

    [Fact]
    public async Task should_replace_an_unleased_copy_of_a_row_with_its_claimed_copy_in_one_batch()
    {
        // given: a row still waiting unleased in an open batch, which this host's own pickup then claims
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 2);
        var stale = _Message("m-1");
        await sut.EnqueueAsync(stale, consumer, AbortToken);
        var claimed = _Claimed("m-1", stale.StorageId);

        // when
        sut.TryEnqueueClaimed(claimed, consumer, static () => true).Should().Be(ClaimedHandOver.Buffered);
        var next = _Message("m-2");
        await sut.EnqueueAsync(next, consumer, AbortToken);

        // then: the batch holds the row once, by its claimed copy, and closed full at two rows
        var batch = await _executor.NextAsync();
        batch.Messages.Should().Equal(claimed, next);
        batch.Completion.Should().Be(ConsumeBatchCompletion.Size);
        await _StopAsync(sut);
    }

    [Fact]
    public async Task should_drop_an_unleased_copy_that_arrives_after_a_claimed_copy_and_return_room()
    {
        // given: a consumer with capacity 2 holding a claimed copy of m-1
        _circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 2, concurrency: 1);
        var claimed = _Claimed("m-1");
        sut.TryEnqueueClaimed(claimed, consumer, static () => true).Should().Be(ClaimedHandOver.Buffered);

        // when: an unleased copy of m-1 arrives later (e.g. a delayed first delivery)
        var unleased = _Message("m-1", probeEpoch: 9);
        unleased.StorageId = claimed.StorageId;
        (await sut.EnqueueAsync(unleased, consumer, AbortToken)).Should().BeTrue();

        // then: the unleased copy was dropped, its probe and room were returned, so m-2 still fits without blocking
        _circuitBreaker.Received(1).ReleaseHalfOpenProbe(consumer.CircuitBreakerKey, 9);
        sut.BufferedOf(consumer.CircuitBreakerKey).Should().Be(1);
        var next = _Claimed("m-2");
        sut.TryEnqueueClaimed(next, consumer, static () => true).Should().Be(ClaimedHandOver.Buffered);

        var batch = await _executor.NextAsync();
        batch.Messages.Should().Equal(claimed, next);
        batch.Completion.Should().Be(ConsumeBatchCompletion.Size);
        await _StopAsync(sut);
    }

    [Fact]
    public async Task should_drop_an_older_claim_that_arrives_after_a_newer_claim_and_return_room()
    {
        // given: a consumer with capacity 2 holding generation 2 of m-1
        _circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 2, concurrency: 1);
        var newer = _Claimed("m-1");
        newer.Lease = newer.Lease with { Generation = 2 };
        sut.TryEnqueueClaimed(newer, consumer, static () => true).Should().Be(ClaimedHandOver.Buffered);

        // when: an older generation 1 claim of the same row arrives
        var older = _Claimed("m-1", newer.StorageId);
        older.Lease = older.Lease with { Generation = 1 };
        older.ProbeEpoch = 11;
        sut.TryEnqueueClaimed(older, consumer, static () => true).Should().Be(ClaimedHandOver.Buffered);

        // then: generation 2 is kept, generation 1 is dropped with its room and probe returned, and m-2 fits
        _circuitBreaker.Received(1).ReleaseHalfOpenProbe(consumer.CircuitBreakerKey, 11);
        sut.BufferedOf(consumer.CircuitBreakerKey).Should().Be(1);
        var next = _Claimed("m-2");
        sut.TryEnqueueClaimed(next, consumer, static () => true).Should().Be(ClaimedHandOver.Buffered);

        var batch = await _executor.NextAsync();
        batch.Messages.Should().Equal(newer, next);
        batch.Completion.Should().Be(ConsumeBatchCompletion.Size);
        await _StopAsync(sut);
    }

    [Fact]
    public async Task should_replace_an_older_claim_with_a_newer_claim_and_return_room()
    {
        // given: a consumer with capacity 2 holding generation 1 of m-1
        _circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 2, concurrency: 1);
        var older = _Claimed("m-1");
        older.Lease = older.Lease with { Generation = 1 };
        older.ProbeEpoch = 13;
        sut.TryEnqueueClaimed(older, consumer, static () => true).Should().Be(ClaimedHandOver.Buffered);

        // when: a newer generation 2 claim of the same row arrives
        var newer = _Claimed("m-1", older.StorageId);
        newer.Lease = newer.Lease with { Generation = 2 };
        sut.TryEnqueueClaimed(newer, consumer, static () => true).Should().Be(ClaimedHandOver.Buffered);

        // then: generation 2 replaced generation 1, room and the replaced probe were returned, and m-2 fits
        _circuitBreaker.Received(1).ReleaseHalfOpenProbe(consumer.CircuitBreakerKey, 13);
        sut.BufferedOf(consumer.CircuitBreakerKey).Should().Be(1);
        var next = _Claimed("m-2");
        sut.TryEnqueueClaimed(next, consumer, static () => true).Should().Be(ClaimedHandOver.Buffered);

        var batch = await _executor.NextAsync();
        batch.Messages.Should().Equal(newer, next);
        batch.Completion.Should().Be(ConsumeBatchCompletion.Size);
        await _StopAsync(sut);
    }

    [Fact]
    public async Task should_put_back_one_copy_of_a_row_this_host_claimed_twice_across_waiting_batches()
    {
        // given: both slots busy past the deadline, a waiting batch holding a claim that lapsed, and the newer claim this
        // host's own pickup then took of the same row, in a batch of its own. The running batches ignore the deadline, so
        // no slot frees up and only the stop's one put-back per consumer handles the waiting rows.
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 2, concurrency: 2, maxWait: TimeSpan.FromSeconds(3));
        var finish = new TaskCompletionSource();
        _executor.Behavior = (_, _) => new(finish.Task);
        foreach (var id in new[] { "a-1", "a-2", "b-1", "b-2" })
        {
            await sut.EnqueueAsync(_Message(id), consumer, AbortToken);
        }

        await _executor.NextAsync();
        await _executor.NextAsync();
        var lapsed = _Claimed("x");
        var other = _Claimed("y");
        var renewed = _Claimed("x", lapsed.StorageId);
        renewed.Lease = renewed.Lease with { Generation = 2 };
        foreach (var message in new[] { lapsed, other, renewed })
        {
            sut.TryEnqueueClaimed(message, consumer, static () => true).Should().Be(ClaimedHandOver.Buffered);
        }

        // when
        var deadline = TimeSpan.FromSeconds(5);
        var deadlineArmed = _clock.WatchForTimer(deadline);
        var stopping = sut.StopAsync(deadline);
        await deadlineArmed.Bounded();
        _clock.Advance(deadline);
        await _released.Reader.ReadAsync(AbortToken).AsTask().Bounded();
        finish.SetResult();
        await stopping.Bounded();

        // then: one call lets go of each row once, through its newest claim, since the store refuses a row named twice
        _releases.Should().ContainSingle().Which.Should().BeEquivalentTo([lapsed.StorageId, other.StorageId]);
    }

    [Fact]
    public async Task should_renew_the_claims_of_every_waiting_row_in_one_call()
    {
        // given: claimed rows that stay buffered past a keeper pass
        var sut = _CreateSut();
        var consumer = _Descriptor(maxSize: 10, maxWait: TimeSpan.FromSeconds(35));
        var claimed = Enumerable.Range(1, 3).Select(i => _Claimed($"m-{i}")).ToArray();
        foreach (var message in claimed)
        {
            sut.TryEnqueueClaimed(message, consumer, static () => true).Should().Be(ClaimedHandOver.Buffered);
        }

        await _clock.WhenTimerCreated(_Tick).Bounded();

        // when: a claim of unknown age is renewed on the first pass
        _clock.Advance(_Tick);
        await _renewed.Reader.ReadAsync(AbortToken).AsTask().Bounded();

        // then
        _renewals.Should().ContainSingle().Which.Should().BeEquivalentTo(claimed.Select(static m => m.StorageId));
        _deferrals.Should().BeEmpty();
        await _StopAsync(sut);
    }

    [Theory]
    [InlineData(0, 0, 0, 0, true)]
    [InlineData(1, 0, 0, 0, false)]
    [InlineData(0, 1, 0, 0, false)]
    [InlineData(0, 0, 1, 0, false)]
    [InlineData(0, 0, 0, 7, false)]
    public void should_rebatch_only_a_row_no_attempt_ever_reached(
        int retries,
        int inlineAttempts,
        int preEntryFailures,
        long probeEpoch,
        bool expected
    )
    {
        // given
        var message = _Claimed("m-1");
        message.Retries = retries;
        message.InlineAttempts = inlineAttempts;
        message.PreEntryFailures = preEntryFailures;
        message.ProbeEpoch = probeEpoch;

        // when
        var result = ConsumerBatcher.CanRebatch(message);

        // then
        result.Should().Be(expected);
    }

    private ConsumerBatcher _CreateSut(TimeProvider? backoffClock = null)
    {
        return new ConsumerBatcher(
            _executor,
            _DeferAsync,
            static (_, _, _) => ValueTask.FromResult(true),
            _RenewAsync,
            _ReleaseAsync,
            _Policy,
            _clock,
            backoffClock ?? _clock,
            _circuitBreaker,
            NullLogger.Instance
        );
    }

    private ValueTask<IReadOnlyList<ReceivedRowResult>> _DeferAsync(
        IReadOnlyList<MediumMessage> messages,
        TimeSpan delay,
        CancellationToken cancellationToken
    )
    {
        _deferrals.Enqueue(([.. messages.Select(static m => m.StorageId)], delay));
        _deferred.Writer.TryWrite(true);
        IReadOnlyList<ReceivedRowResult> results =
        [
            .. messages.Select(static m => new ReceivedRowResult
            {
                StorageId = m.StorageId,
                Outcome = ReceivedRowOutcome.Applied,
            }),
        ];
        return ValueTask.FromResult(results);
    }

    private ValueTask<IReadOnlyList<ReceivedRowResult>> _RenewAsync(
        IReadOnlyList<MediumMessage> messages,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken
    )
    {
        _renewals.Enqueue([.. messages.Select(static m => m.StorageId)]);
        _renewed.Writer.TryWrite(true);
        return ValueTask.FromResult(_Applied(messages));
    }

    private ValueTask<IReadOnlyList<ReceivedRowResult>> _ReleaseAsync(
        IReadOnlyList<MediumMessage> messages,
        CancellationToken cancellationToken
    )
    {
        _releases.Enqueue([.. messages.Select(static m => m.StorageId)]);
        _released.Writer.TryWrite(true);
        return ValueTask.FromResult(_Applied(messages));
    }

    private static IReadOnlyList<ReceivedRowResult> _Applied(IReadOnlyList<MediumMessage> messages) =>
        [
            .. messages.Select(static m => new ReceivedRowResult
            {
                StorageId = m.StorageId,
                Outcome = ReceivedRowOutcome.Applied,
            }),
        ];

    // A row the retry pickup claimed: it holds a live lease.
    private static MediumMessage _Claimed(string id, Guid? storageId = null)
    {
        var message = _Message(id);
        message.StorageId = storageId ?? message.StorageId;
        message.Lease = new RowLeaseSnapshot(
            Generation: 1,
            State: RowLeaseState.Active,
            ExpiresAt: new DateTimeOffset(2026, 6, 1, 0, 5, 0, TimeSpan.Zero),
            Holder: "pickup",
            TakeoverCount: 0
        );
        return message;
    }

    // Stops with a deadline the test never reaches, so every closed batch runs.
    private static Task _StopAsync(ConsumerBatcher sut) => sut.StopAsync(TimeSpan.FromMinutes(10)).Bounded();

    private static MediumMessage _Message(string id, string? tenantId = null, long probeEpoch = 0)
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal) { [MessagingHeaders.MessageId] = id };
        if (tenantId is not null)
        {
            headers[MessagingHeaders.TenantId] = tenantId;
        }

        return new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Origin = new Message(headers, null),
            Content = "{}",
            Lane = MessageLane.Queue,
            ProbeEpoch = probeEpoch,
        };
    }

    private static ConsumerExecutorDescriptor _Descriptor(
        int maxSize,
        byte concurrency = 1,
        TimeSpan? maxWait = null,
        string messageName = "orders.placed"
    )
    {
        return new ConsumerExecutorDescriptor
        {
            ConsumerType = typeof(ConsumerBatcherTests),
            MessageName = messageName,
            SubscriptionName = messageName,
            ConsumerIdentity = _Identity,
            Lane = MessageLane.Queue,
            Concurrency = concurrency,
            BatchDispatch = static (_, _, _) => ValueTask.FromResult(Result.Success),
            BatchMaxSize = maxSize,
            BatchMaxWait = maxWait ?? TimeSpan.FromSeconds(30),
        };
    }

    private static string _IdOf(MediumMessage message) => message.Origin.Headers[MessagingHeaders.MessageId]!;

    private static string? _TenantOf(MediumMessage message) =>
        message.Origin.Headers.TryGetValue(MessagingHeaders.TenantId, out var tenantId) ? tenantId : null;

    /// <summary>Records each batch handed to it, then does what the test set.</summary>
    private sealed class RecordingBatchExecutor : IConsumeBatchExecutor
    {
        private readonly Channel<ClosedConsumeBatch> _started = Channel.CreateUnbounded<ClosedConsumeBatch>();
        private readonly ConcurrentQueue<ClosedConsumeBatch> _batches = new();
        private readonly ConcurrentQueue<bool> _canceledAtStart = new();
        private readonly ConcurrentQueue<int> _threadIds = new();

        public Func<ClosedConsumeBatch, CancellationToken, ValueTask> Behavior { get; set; } = static (_, _) => default;

        public IReadOnlyList<ClosedConsumeBatch> Batches => [.. _batches];

        public IReadOnlyList<bool> CanceledAtStart => [.. _canceledAtStart];

        public IReadOnlyList<int> ThreadIds => [.. _threadIds];

        public Task<ClosedConsumeBatch> NextAsync() => _started.Reader.ReadAsync().AsTask().Bounded();

        public async ValueTask ExecuteAsync(ClosedConsumeBatch batch, CancellationToken cancellationToken)
        {
            _batches.Enqueue(batch);
            _canceledAtStart.Enqueue(cancellationToken.IsCancellationRequested);
            _threadIds.Enqueue(Environment.CurrentManagedThreadId);
            _started.Writer.TryWrite(batch);
            await Behavior(batch, cancellationToken).ConfigureAwait(false);
        }

        // The batcher never retries a row; the retry pickup does, through the dispatcher.
        public ValueTask ExecuteRetryAsync(
            MediumMessage message,
            ConsumerExecutorDescriptor descriptor,
            IServiceProvider dispatchServices,
            RetryExecutionState executionState,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException("The batcher never hands a retried row to the executor.");
    }

    [Fact]
    public async Task should_release_half_open_probe_when_batch_executor_throws()
    {
        // given
        var circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        var consumer = _Descriptor(maxSize: 5);
        circuitBreaker.HoldsHalfOpenProbe(consumer.CircuitBreakerKey, 42).Returns(true);
        _circuitBreaker = circuitBreaker;
        _executor.Behavior = (_, _) => ValueTask.FromException(new InvalidOperationException("batch store failure"));

        var sut = _CreateSut();
        var probe = _Message("probe-1", probeEpoch: 42);

        // when
        (await sut.EnqueueAsync(probe, consumer, AbortToken)).Should().BeTrue();
        _ = await _executor.NextAsync();
        await _StopAsync(sut);

        // then
        circuitBreaker.Received(1).ReleaseHalfOpenProbe(consumer.CircuitBreakerKey, 42);
    }
}
