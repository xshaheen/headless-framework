// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Caching;

public sealed partial class HybridCache
{
    private readonly DistributedCacheCircuitBreaker _distributedCircuit = new(
        cacheOptions.DistributedCacheCircuitBreakerDuration,
        timeProvider ?? TimeProvider.System
    );

    private TimeSpan _SelectDistributedReadTimeout(bool hasLocalFallback, bool softCanDegradeToMiss)
    {
        var timeout = Timeout.InfiniteTimeSpan;

        if (
            cacheOptions.DistributedCacheSoftTimeout != Timeout.InfiniteTimeSpan
            && (hasLocalFallback || softCanDegradeToMiss)
        )
        {
            timeout = cacheOptions.DistributedCacheSoftTimeout;
        }

        if (
            cacheOptions.DistributedCacheHardTimeout != Timeout.InfiniteTimeSpan
            && (timeout == Timeout.InfiniteTimeSpan || cacheOptions.DistributedCacheHardTimeout < timeout)
        )
        {
            timeout = cacheOptions.DistributedCacheHardTimeout;
        }

        return timeout;
    }

    private async ValueTask<DistributedCacheReadResult<T>> _ReadFromL2Async<T>(
        string key,
        Func<CancellationToken, ValueTask<T>> operation,
        TimeSpan timeout,
        DistributedCacheTimeoutKind timeoutKind,
        CancellationToken cancellationToken
    )
    {
        if (!_IsDistributedCacheCircuitClosed())
        {
            return DistributedCacheReadResult<T>.SkippedByCircuit();
        }

        if (timeout == Timeout.InfiniteTimeSpan)
        {
            try
            {
                return DistributedCacheReadResult<T>.Success(await operation(cancellationToken).ConfigureAwait(false));
            }
            catch (Exception exception)
                when (!FactoryCacheCoordinator.IsCallerCancellation(exception, cancellationToken))
            {
                _RecordL2ReadFailure(exception, key, cancellationToken);

                if (cacheOptions.ReThrowDistributedCacheExceptions)
                {
                    throw;
                }

                return DistributedCacheReadResult<T>.Failed(exception);
            }
        }

        // Declare before the try so the finally can always dispose them. Both are assigned inside the try so a
        // synchronous throw from operation() is covered by the finally (no CTS leak).
        CancellationTokenSource? operationCts = null;

        try
        {
            // Only link to the caller token when it can actually fire; otherwise a plain source avoids the
            // linked-registration allocation while still supporting the timeout-path CancelAsync below.
            operationCts = cancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : new CancellationTokenSource();

            Task<T> operationTask;

            try
            {
                operationTask = operation(operationCts.Token).AsTask();
            }
            catch (Exception exception)
                when (!FactoryCacheCoordinator.IsCallerCancellation(exception, cancellationToken))
            {
                operationCts.Dispose();
                operationCts = null;
                _RecordL2ReadFailure(exception, key, cancellationToken);

                if (cacheOptions.ReThrowDistributedCacheExceptions)
                {
                    throw;
                }

                return DistributedCacheReadResult<T>.Failed(exception);
            }

            // WaitAsync rather than a Task.Delay raced through Task.WhenAny: one timer and no extra cancellation
            // source or WhenAny task per read, and no timer at all when the read already finished. Pass
            // cancellationToken here as well so caller cancellation wakes immediately even when L2 ignores the
            // token (e.g. StackExchange.Redis). The wait never throws here; the read's own outcome is classified below.
            var waitTask = operationTask.WaitAsync(timeout, _timeProvider, cancellationToken);
            await ((Task)waitTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            if (operationTask.IsCompleted)
            {
                try
                {
                    var value = await operationTask.ConfigureAwait(false);
                    operationCts.Dispose();
                    operationCts = null;

                    return DistributedCacheReadResult<T>.Success(value);
                }
                catch (Exception exception)
                    when (!FactoryCacheCoordinator.IsCallerCancellation(exception, cancellationToken))
                {
                    operationCts?.Dispose();
                    operationCts = null;
                    _RecordL2ReadFailure(exception, key, cancellationToken);

                    if (cacheOptions.ReThrowDistributedCacheExceptions)
                    {
                        throw;
                    }

                    return DistributedCacheReadResult<T>.Failed(exception);
                }
            }

            // Timeout or caller cancellation fired before L2 finished: attach fault observation and deferred CTS
            // disposal before CancelAsync so a throwing cancellation callback cannot leak operationTask or let
            // finally dispose the CTS while the operation still holds its token.
            var abandonedCts = operationCts;
            operationCts = null;
            _ObserveAbandonedL2Read(operationTask, key);
            CacheDetachedTask.DisposeAfter(abandonedCts, operationTask);

            try
            {
                await abandonedCts.CancelAsync().ConfigureAwait(false);
            }
#pragma warning disable CA1031 // A throwing cancellation callback must not break timeout degradation or caller cancellation.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                _logger.LogFailedToReadFromL2Cache(exception, key);
            }

            // Log a timeout only when WaitAsync faulted with TimeoutException (not on caller cancellation alone).
            if (waitTask.IsFaulted)
            {
                _logger.LogDistributedCacheReadTimedOut(key, timeout, timeoutKind.ToString());
            }

            cancellationToken.ThrowIfCancellationRequested();

            return DistributedCacheReadResult<T>.TimedOut();
        }
        finally
        {
            operationCts?.Dispose();
        }
    }

    private bool _IsDistributedCacheCircuitClosed()
    {
        var isClosed = _distributedCircuit.IsClosed(out var changed);

        if (isClosed && changed)
        {
            _logger.LogDistributedCacheCircuitClosed();
        }

        return isClosed;
    }

    private void _OpenDistributedCacheCircuit(Exception exception, string key)
    {
        if (_distributedCircuit.TryOpen(out var changed) && changed)
        {
            _logger.LogDistributedCacheCircuitOpened(exception, key, _distributedCircuit.Duration);
        }
    }

    // Opens the circuit whatever became of the caller, because L2 has failed either way. A caller that has cancelled then
    // gets its cancellation and not a degraded result, which the coordinator would answer by running the factory. Nothing
    // downstream logs the failure for such a caller, so it is logged here.
    private void _RecordL2ReadFailure(Exception exception, string key, CancellationToken cancellationToken)
    {
        _OpenDistributedCacheCircuit(exception, key);

        if (cancellationToken.IsCancellationRequested)
        {
            _logger.LogFailedToReadFromL2Cache(exception, key);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    // Observe an abandoned L2 read (the timeout fired and we stopped awaiting it) so its eventual fault is logged
    // rather than surfacing as an unobserved-task exception. The fault opens the circuit too: with a read timeout
    // shorter than the L2 client's own, no read of a failing L2 is still awaited when it fails.
    private void _ObserveAbandonedL2Read(Task task, string key)
    {
        _ = task.ContinueWith(
            faulted =>
            {
                _OpenDistributedCacheCircuit(faulted.Exception!, key);
                _logger.LogFailedToReadFromL2Cache(faulted.Exception!, key);
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default
        );
    }

    private enum DistributedCacheTimeoutKind
    {
        Soft,
        Hard,
    }

    private enum DistributedCacheReadStatus
    {
        Success,
        Failure,
        TimedOut,
        CircuitOpen,
    }

    private readonly record struct DistributedCacheReadResult<T>(
        DistributedCacheReadStatus Status,
        T? Value,
        Exception? Exception
    )
    {
        public bool IsSuccess => Status == DistributedCacheReadStatus.Success;

        public static DistributedCacheReadResult<T> Success(T value)
        {
            return new(DistributedCacheReadStatus.Success, value, Exception: null);
        }

        public static DistributedCacheReadResult<T> Failed(Exception exception)
        {
            return new(DistributedCacheReadStatus.Failure, Value: default, exception);
        }

        public static DistributedCacheReadResult<T> TimedOut()
        {
            return new(DistributedCacheReadStatus.TimedOut, Value: default, Exception: null);
        }

        public static DistributedCacheReadResult<T> SkippedByCircuit()
        {
            return new(DistributedCacheReadStatus.CircuitOpen, Value: default, Exception: null);
        }
    }

    private sealed class DistributedCacheCircuitBreaker(TimeSpan duration, TimeProvider timeProvider)
    {
        private const int _Closed = 0;
        private const int _Open = 1;

        private readonly long _durationTicks = duration.Ticks;
        private long _openUntilTicks = DateTimeOffset.MinValue.Ticks;
        private int _state;

        public TimeSpan Duration { get; } = duration;

        public bool TryOpen(out bool changed)
        {
            if (_durationTicks <= 0)
            {
                changed = false;
                return false;
            }

            var nowTicks = timeProvider.GetUtcNow().UtcTicks;
            var openUntilTicks = _durationTicks > long.MaxValue - nowTicks ? long.MaxValue : nowTicks + _durationTicks;
            Interlocked.Exchange(ref _openUntilTicks, openUntilTicks);
            var oldState = Interlocked.Exchange(ref _state, _Open);
            changed = oldState == _Closed;

            return true;
        }

        public bool IsClosed(out bool changed)
        {
            changed = false;

            if (_durationTicks <= 0)
            {
                return true;
            }

            if (timeProvider.GetUtcNow().UtcTicks < Interlocked.Read(ref _openUntilTicks))
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _state, _Closed, _Open) == _Open)
            {
                changed = true;
            }

            return true;
        }
    }
}
