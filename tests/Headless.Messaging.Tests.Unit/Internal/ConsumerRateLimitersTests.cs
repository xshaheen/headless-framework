// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Threading.RateLimiting;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Testing.Tests;

namespace Tests.Internal;

public sealed class ConsumerRateLimitersTests : TestBase
{
    // A window this long never ends during a test, so a delivery over the limit can only wait or be cancelled.
    private static readonly TimeSpan _Hour = TimeSpan.FromHours(1);

    [Fact]
    public async Task should_return_at_once_for_a_consumer_without_a_rate_limit()
    {
        // given
        using var sut = new ConsumerRateLimiters();
        var consumer = _Consumer("orders.audit", "orders.placed", rateLimit: null);

        // when
        var waits = Enumerable.Range(0, 100).Select(_ => sut.WaitAsync(consumer, AbortToken).AsTask()).ToArray();

        // then
        waits.Should().OnlyContain(wait => wait.IsCompletedSuccessfully);
        await Task.WhenAll(waits);
    }

    [Fact]
    public async Task should_hold_a_burst_beyond_the_permit_limit_until_the_window_renews()
    {
        // given
        using var sut = new ConsumerRateLimiters();
        var consumer = _Consumer("orders.audit", "orders.placed", _HandRenewed(2, out var limiter));

        // when
        var first = sut.WaitAsync(consumer, AbortToken).AsTask();
        var second = sut.WaitAsync(consumer, AbortToken).AsTask();
        var third = sut.WaitAsync(consumer, AbortToken).AsTask();

        // then
        first.IsCompletedSuccessfully.Should().BeTrue();
        second.IsCompletedSuccessfully.Should().BeTrue();
        third.IsCompleted.Should().BeFalse("the window has not renewed yet");
        limiter.Renew();
        await Task.WhenAll(first, second);
        await third.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
    }

    [Fact]
    public async Task should_renew_a_fixed_window_on_its_own_by_default()
    {
        // given
        using var sut = new ConsumerRateLimiters();
        var rateLimit = ConsumerRateLimit.FixedWindow(1, TimeSpan.FromMilliseconds(50));
        var consumer = _Consumer("orders.audit", "orders.placed", rateLimit);
        await sut.WaitAsync(consumer, AbortToken);

        // when
        var next = sut.WaitAsync(consumer, AbortToken).AsTask();

        // then: nothing but the limiter's own timer can release it
        await next.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
    }

    [Fact]
    public async Task should_release_a_waiting_delivery_promptly_when_its_token_is_cancelled()
    {
        // given
        using var sut = new ConsumerRateLimiters();
        var consumer = _Consumer("orders.audit", "orders.placed", ConsumerRateLimit.FixedWindow(1, _Hour));
        await sut.WaitAsync(consumer, AbortToken);
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var waiting = sut.WaitAsync(consumer, shutdown.Token).AsTask();

        // when
        await shutdown.CancelAsync();

        // then
        var act = () => waiting.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_share_one_limiter_across_the_messages_and_lanes_of_one_identity()
    {
        // given
        using var sut = new ConsumerRateLimiters();
        var rateLimit = ConsumerRateLimit.FixedWindow(1, _Hour);
        var placed = _Consumer("orders.audit", "orders.placed", rateLimit);
        var cancelled = _Consumer("orders.audit", "orders.cancelled", rateLimit, MessageLane.Queue);
        await sut.WaitAsync(placed, AbortToken);
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);

        // when
        var waiting = sut.WaitAsync(cancelled, shutdown.Token).AsTask();

        // then
        waiting.IsCompleted.Should().BeFalse();
        await shutdown.CancelAsync();
        var act = () => waiting.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_give_each_identity_its_own_limiter()
    {
        // given
        using var sut = new ConsumerRateLimiters();
        var rateLimit = ConsumerRateLimit.FixedWindow(1, _Hour);
        await sut.WaitAsync(_Consumer("orders.audit", "orders.placed", rateLimit), AbortToken);

        // when
        var other = sut.WaitAsync(_Consumer("orders.billing", "orders.placed", rateLimit), AbortToken).AsTask();

        // then
        other.IsCompletedSuccessfully.Should().BeTrue();
        await other;
    }

    [Fact]
    public async Task should_report_a_disposed_limiter_as_a_cancellation()
    {
        // given
        var sut = new ConsumerRateLimiters();
        var consumer = _Consumer("orders.audit", "orders.placed", ConsumerRateLimit.FixedWindow(1, _Hour));
        await sut.WaitAsync(consumer, AbortToken);
        var waiting = sut.WaitAsync(consumer, AbortToken).AsTask();

        // when
        sut.Dispose();

        // then
        var queued = () => waiting.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await queued.Should().ThrowAsync<OperationCanceledException>();
        var later = async () => await sut.WaitAsync(consumer, AbortToken);
        await later.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_save_up_a_token_bucket_burst_and_then_wait_for_replenishment()
    {
        // given
        using var sut = new ConsumerRateLimiters();
        var consumer = _Consumer("orders.audit", "orders.placed", ConsumerRateLimit.TokenBucket(3, 1, _Hour));
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);

        // when
        var burst = Enumerable.Range(0, 3).Select(_ => sut.WaitAsync(consumer, AbortToken).AsTask()).ToArray();
        var waiting = sut.WaitAsync(consumer, shutdown.Token).AsTask();

        // then
        burst.Should().OnlyContain(wait => wait.IsCompletedSuccessfully);
        waiting.IsCompleted.Should().BeFalse();
        await Task.WhenAll(burst);
        await shutdown.CancelAsync();
        var act = () => waiting.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_report_a_row_as_waiting_only_while_its_delivery_waits_for_a_permit()
    {
        // given
        using var sut = new ConsumerRateLimiters();
        var consumer = _Consumer("orders.audit", "orders.placed", _HandRenewed(1, out var limiter));
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        // when
        await sut.WaitAsync(consumer, first, AbortToken);
        var waiting = sut.WaitAsync(consumer, second, AbortToken).AsTask();

        // then
        sut.IsWaiting(first).Should().BeFalse("a delivery that got its permit at once never waited");
        sut.IsWaiting(second).Should().BeTrue("the window has not renewed yet");
        limiter.Renew();
        await waiting.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        sut.IsWaiting(second).Should().BeFalse();
    }

    [Fact]
    public async Task should_stop_reporting_a_row_as_waiting_when_its_wait_is_cancelled()
    {
        // given
        using var sut = new ConsumerRateLimiters();
        var consumer = _Consumer("orders.audit", "orders.placed", ConsumerRateLimit.FixedWindow(1, _Hour));
        var row = Guid.NewGuid();
        await sut.WaitAsync(consumer, Guid.NewGuid(), AbortToken);
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var waiting = sut.WaitAsync(consumer, row, shutdown.Token).AsTask();

        // when
        await shutdown.CancelAsync();
        var act = () => waiting.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        sut.IsWaiting(row).Should().BeFalse();
    }

    [Fact]
    public async Task should_report_every_row_of_a_batch_as_waiting_only_while_permits_are_missing()
    {
        // given: a window of 2 permits; the first batch of 2 gets permits immediately, the second batch of 3 rows
        // needing 2 permits must wait until the window renews
        using var sut = new ConsumerRateLimiters();
        var consumer = _Consumer("orders.audit", "orders.placed", _HandRenewed(2, out var limiter));
        Guid[] immediate = [Guid.NewGuid(), Guid.NewGuid()];
        Guid[] delayed = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];

        // when
        await sut.WaitAsync(consumer, immediate, immediate.Length, AbortToken);
        var waiting = sut.WaitAsync(consumer, delayed, count: 2, AbortToken).AsTask();

        // then
        immediate.Should().OnlyContain(id => !sut.IsWaiting(id));
        delayed.Should().OnlyContain(id => sut.IsWaiting(id));

        limiter.Renew();
        await waiting.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        delayed.Should().OnlyContain(id => !sut.IsWaiting(id));
    }

    [Fact]
    public async Task should_stop_reporting_batch_rows_as_waiting_when_the_wait_is_cancelled()
    {
        // given
        using var sut = new ConsumerRateLimiters();
        var consumer = _Consumer("orders.audit", "orders.placed", ConsumerRateLimit.FixedWindow(1, _Hour));
        await sut.WaitAsync(consumer, AbortToken);
        Guid[] rows = [Guid.NewGuid(), Guid.NewGuid()];
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var waiting = sut.WaitAsync(consumer, rows, rows.Length, shutdown.Token).AsTask();
        rows.Should().OnlyContain(id => sut.IsWaiting(id));

        // when
        await shutdown.CancelAsync();
        var act = () => waiting.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        rows.Should().OnlyContain(id => !sut.IsWaiting(id));
    }

    [Fact]
    public async Task should_keep_reporting_a_row_as_waiting_until_every_overlapping_wait_for_it_ends()
    {
        // given: two concurrent waits both track the same row id
        using var sut = new ConsumerRateLimiters();
        var consumer = _Consumer("orders.audit", "orders.placed", _HandRenewed(1, out var limiter));
        var shared = Guid.NewGuid();
        var other = Guid.NewGuid();
        await sut.WaitAsync(consumer, AbortToken);

        var first = sut.WaitAsync(consumer, [shared, other], count: 1, AbortToken).AsTask();
        var second = sut.WaitAsync(consumer, [shared], count: 1, AbortToken).AsTask();

        // when: the first wait finishes while the second still waits
        limiter.Renew();
        await first.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then: the shared row stays waiting while the unshared row is cleared
        sut.IsWaiting(other).Should().BeFalse();
        sut.IsWaiting(shared).Should().BeTrue();

        limiter.Renew();
        await second.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        sut.IsWaiting(shared).Should().BeFalse();
    }

    [Fact]
    public void should_take_a_permit_without_waiting_and_refuse_once_the_rate_is_spent()
    {
        // given
        using var sut = new ConsumerRateLimiters();
        var limited = _Consumer("orders.audit", "orders.placed", ConsumerRateLimit.FixedWindow(2, _Hour));
        var unlimited = _Consumer("orders.billing", "orders.placed", rateLimit: null);

        // when / then
        sut.TryAcquire(limited).Should().BeTrue();
        sut.TryAcquire(limited).Should().BeTrue();
        sut.TryAcquire(limited).Should().BeFalse();
        sut.TryAcquire(limited).Should().BeFalse("a queued acquisition is not granted before the rate renews");
        sut.TryAcquire(unlimited).Should().BeTrue();
    }

    [Fact]
    public async Task should_keep_a_place_in_the_queue_for_a_refused_caller_so_waiting_deliveries_cannot_starve_it()
    {
        // given: the permit is spent, and a refused non-waiting call queues ahead of a later waiting delivery
        using var sut = new ConsumerRateLimiters();
        var consumer = _Consumer("orders.audit", "orders.placed", _HandRenewed(1, out var limiter));
        await sut.WaitAsync(consumer, AbortToken);
        sut.TryAcquire(consumer).Should().BeFalse();
        var laterDelivery = sut.WaitAsync(consumer, AbortToken).AsTask();

        // when: the first window renews its one permit
        limiter.Renew();

        // then: it went to the queued acquisition, so the next call takes it and the delivery waits for another window
        sut.TryAcquire(consumer).Should().BeTrue("the refused caller is ahead of the later delivery");
        limiter.Renew();
        await laterDelivery.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
    }

    [Fact]
    public async Task should_hold_a_batch_larger_than_the_window_instead_of_refusing_it()
    {
        // given: a window of 50 that never renews during the test, and a batch of 100
        using var sut = new ConsumerRateLimiters();
        var consumer = _Consumer("orders.audit", "orders.placed", ConsumerRateLimit.FixedWindow(50, _Hour));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);

        // when
        var batch = sut.WaitAsync(consumer, [Guid.NewGuid()], 100, stop.Token).AsTask();

        // then: the batch waits for the permits the window lacks; one acquisition of 100 permits would throw instead
        batch.IsCompleted.Should().BeFalse();
        await stop.CancelAsync();
        var waiting = () => batch.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await waiting.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void should_refuse_a_permit_once_disposed()
    {
        // given
        var sut = new ConsumerRateLimiters();
        var consumer = _Consumer("orders.audit", "orders.placed", ConsumerRateLimit.FixedWindow(1, _Hour));
        var late = _Consumer("orders.billing", "orders.placed", ConsumerRateLimit.FixedWindow(1, _Hour));
        sut.TryAcquire(consumer).Should().BeTrue();
        sut.TryAcquire(consumer).Should().BeFalse();

        // when
        sut.Dispose();

        // then
        sut.TryAcquire(consumer).Should().BeFalse();
        sut.TryAcquire(late).Should().BeFalse();
    }

    [Fact]
    public void should_return_false_without_throwing_when_underlying_rate_limiter_is_disposed_before_try_acquire()
    {
        // given — simulate Dispose disposing the inner RateLimiter after _GetLimiter returned the cached wrapper
        using var inner = new FixedWindowRateLimiter(
            new FixedWindowRateLimiterOptions
            {
                PermitLimit = 1,
                Window = _Hour,
                QueueLimit = int.MaxValue,
                AutoReplenishment = false,
            }
        );
        using var sut = new ConsumerRateLimiters();
        var consumer = _Consumer(
            "orders.audit",
            "orders.placed",
            ConsumerRateLimit.FixedWindowUsing(1, _Hour, () => inner)
        );
        sut.TryAcquire(consumer).Should().BeTrue();
        inner.Dispose();

        // when / then
        sut.TryAcquire(consumer).Should().BeFalse();
        sut.TryAcquire(consumer).Should().BeFalse();
    }

    [Fact]
    public void should_return_false_without_throwing_when_a_queued_acquisition_faults_with_object_disposed()
    {
        // given
        using var sut = new ConsumerRateLimiters();
        var consumer = _Consumer("orders.audit", "orders.placed", _HandRenewed(1, out var limiter));
        sut.TryAcquire(consumer).Should().BeTrue();
        sut.TryAcquire(consumer).Should().BeFalse("queues one pending acquisition");

        // when
        limiter.FailWaitingWithDisposed();

        // then
        sut.TryAcquire(consumer).Should().BeFalse();
    }

    [Fact]
    public async Task should_observe_disposal_faults_from_try_acquire_without_raising_unobserved_task_exception()
    {
        // given: one synchronous AcquireAsync disposal fault and one asynchronous queued disposal fault
        var syncDisposed = new ObjectDisposedException("sync-disposed");
        var asyncDisposed = new ObjectDisposedException("async-disposed");
        var control = new InvalidOperationException("control");
        var unobserved = new ConcurrentQueue<Exception>();

        // The event is process-wide, so other tests may add faults here; only the exceptions above are asserted.
        void collect(object? _, UnobservedTaskExceptionEventArgs e)
        {
            foreach (var exception in e.Exception.InnerExceptions)
            {
                unobserved.Enqueue(exception);
            }
        }

        TaskScheduler.UnobservedTaskException += collect;

        try
        {
            await Task.Run(
                () =>
                {
                    using (var syncSut = new ConsumerRateLimiters())
                    {
                        var syncConsumer = _Consumer(
                            "orders.sync",
                            "orders.placed",
                            _HandRenewed(1, out var syncLimiter)
                        );
                        syncSut.TryAcquire(syncConsumer).Should().BeTrue();
                        syncLimiter.FailNextAcquireAsyncWith(syncDisposed);

                        // AttemptAcquire returns unacquired; AcquireAsync returns a faulted ValueTask.
                        syncSut.TryAcquire(syncConsumer).Should().BeFalse();
                        syncSut.TryAcquire(syncConsumer).Should().BeFalse();
                    }

                    using (var asyncSut = new ConsumerRateLimiters())
                    {
                        var asyncConsumer = _Consumer(
                            "orders.async",
                            "orders.placed",
                            _HandRenewed(1, out var asyncLimiter)
                        );
                        asyncSut.TryAcquire(asyncConsumer).Should().BeTrue();
                        asyncSut.TryAcquire(asyncConsumer).Should().BeFalse("queues one pending acquisition");

                        // Limiter faults the queued task during shutdown and TryAcquire is never called again.
                        asyncLimiter.FailWaitingWithDisposed(asyncDisposed);
                    }

                    // The control is never observed. Its report proves that GC below reached abandoned tasks.
                    _ = Task.FromException(control);
                },
                AbortToken
            );

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= collect;
        }

        unobserved.Should().Contain(control).And.NotContain(syncDisposed).And.NotContain(asyncDisposed);
    }

    private static ConsumerRateLimit _HandRenewed(int permitLimit, out HandRenewedLimiter limiter)
    {
        var handRenewed = new HandRenewedLimiter(permitLimit);
        limiter = handRenewed;

        return ConsumerRateLimit.FixedWindowUsing(permitLimit, _Hour, () => handRenewed);
    }

    private static ConsumerExecutorDescriptor _Consumer(
        string identity,
        string messageName,
        ConsumerRateLimit? rateLimit,
        MessageLane lane = MessageLane.Bus
    ) =>
        new()
        {
            ConsumerType = typeof(ConsumerRateLimitersTests),
            MessageName = messageName,
            SubscriptionName = identity,
            ConsumerIdentity = identity,
            Lane = lane,
            RateLimit = rateLimit,
        };

    /// <summary>
    /// A fixed window that renews only when the test says so. The BCL limiter cannot stand in for it: even with its timer
    /// off, it measures the window in real time and ignores a renewal that comes too early.
    /// </summary>
    private sealed class HandRenewedLimiter(int permitLimit) : RateLimiter
    {
        private readonly Lock _sync = new();
        private readonly Queue<TaskCompletionSource<RateLimitLease>> _waiting = [];
        private readonly int _permitLimit = permitLimit;
        private int _available = permitLimit;
        private Exception? _acquireAsyncFault;

        public override TimeSpan? IdleDuration => null;

        public void Renew()
        {
            lock (_sync)
            {
                _available = _permitLimit;

                while (_available > 0 && _waiting.TryDequeue(out var oldest))
                {
                    _available--;
                    oldest.SetResult(new Lease(isAcquired: true));
                }
            }
        }

        public void FailNextAcquireAsyncWith(Exception exception)
        {
            lock (_sync)
            {
                _acquireAsyncFault = exception;
            }
        }

        public void FailWaitingWithDisposed(ObjectDisposedException? exception = null)
        {
            lock (_sync)
            {
                while (_waiting.TryDequeue(out var oldest))
                {
                    oldest.SetException(exception ?? new ObjectDisposedException(nameof(HandRenewedLimiter)));
                }
            }
        }

        public override RateLimiterStatistics? GetStatistics() => null;

        protected override RateLimitLease AttemptAcquireCore(int permitCount)
        {
            lock (_sync)
            {
                return new Lease(_TryTake());
            }
        }

        protected override ValueTask<RateLimitLease> AcquireAsyncCore(
            int permitCount,
            CancellationToken cancellationToken
        )
        {
            lock (_sync)
            {
                if (_acquireAsyncFault is { } fault)
                {
                    return ValueTask.FromException<RateLimitLease>(fault);
                }

                if (_TryTake())
                {
                    return ValueTask.FromResult<RateLimitLease>(new Lease(isAcquired: true));
                }

                var waiting = new TaskCompletionSource<RateLimitLease>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                _waiting.Enqueue(waiting);

                return new ValueTask<RateLimitLease>(waiting.Task);
            }
        }

        private bool _TryTake()
        {
            if (_available == 0)
            {
                return false;
            }

            _available--;

            return true;
        }

        private sealed class Lease(bool isAcquired) : RateLimitLease
        {
            public override bool IsAcquired => isAcquired;

            public override IEnumerable<string> MetadataNames => [];

            public override bool TryGetMetadata(string metadataName, out object? metadata)
            {
                metadata = null;

                return false;
            }
        }
    }
}
