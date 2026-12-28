// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Microsoft.Extensions.Logging;

namespace Headless.Messaging.Processor;

/// <summary>
/// The dispatch stage of persisted consume retries: each consumer runs its retries one at a time, in the order they were
/// handed over, and different consumers run side by side up to <see cref="RetryPolicyOptions.ConsumeRetryConcurrency"/>.
/// A consumer is one identity on one lane, as its circuit is: an identity that consumes on both lanes has two queues.
/// </summary>
/// <remarks>
/// <para>
/// The retry pickup hands a claimed row over and moves on, so one consumer's slow handler never holds the pickup or
/// another consumer's retry while a slot is free. A consumer's queue holds at most what its claims handed over: a
/// pickup puts a consumer's new rows back while its queue is busy (<see cref="IsBusy"/>).
/// </para>
/// <para>
/// A row waits here holding its claim, so its lease is renewed on the policy's cadence until its worker takes it. A slot
/// is taken per row, not per consumer: a consumer with a long queue gives its slot back after each row and waits for one
/// again beside the other consumers.
/// </para>
/// </remarks>
#pragma warning disable CA1001 // Disposing would make the code worse: a worker may still wait on a slot or the stop signal when the host stops, and neither holds a handle unless its wait handle is read.
internal sealed class ConsumerRetryQueues
#pragma warning restore CA1001
{
    private readonly ConcurrentDictionary<(MessageLane Lane, string Identity), ConsumerQueue> _queues = new();
    private readonly Func<RetryQueueWork, Task> _run;
    private readonly WaitingRows _waiting;
    private readonly SemaphoreSlim _slots;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stopping = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _sync = new();
    private int _running;
    private TaskCompletionSource? _idle;
    private volatile bool _stopped;
    private TaskCompletionSource? _stopSettled;
    private bool _stopCompleted;

    /// <summary>Creates the retry queues of one dispatcher start.</summary>
    /// <param name="run">Runs one retry to the end of its dispatch; it never throws.</param>
    /// <param name="defer">Puts off retry pickup of an unleased waiting row; a queued retry always holds a claim.</param>
    /// <param name="renew">Renews the claim of a waiting retry.</param>
    /// <param name="policy">The retry policy that sets the slot count, the lease length, and the renewal cadence.</param>
    /// <param name="clock">The app clock the renewal cadence runs on.</param>
    /// <param name="backoffClock">The clock that bounds each store call.</param>
    /// <param name="logger">The logger.</param>
#pragma warning disable IDE0290 // Fix makes the code worse: a primary constructor would hold parameters the class only passes on to its keeper.
    public ConsumerRetryQueues(
        Func<RetryQueueWork, Task> run,
        Func<MediumMessage, TimeSpan, CancellationToken, ValueTask<bool>> defer,
        Func<MediumMessage, TimeSpan, CancellationToken, ValueTask<bool>> renew,
        RetryPolicyOptions policy,
        TimeProvider clock,
        TimeProvider backoffClock,
        ILogger logger,
        Func<
            IReadOnlyList<MediumMessage>,
            TimeSpan,
            CancellationToken,
            ValueTask<IReadOnlyList<ReceivedRowResult>>
        >? deferMany = null,
        Func<
            IReadOnlyList<MediumMessage>,
            TimeSpan,
            CancellationToken,
            ValueTask<IReadOnlyList<ReceivedRowResult>>
        >? renewMany = null
    )
    {
        _run = run;
        _logger = logger;
        _slots = new SemaphoreSlim(policy.ConsumeRetryConcurrency, policy.ConsumeRetryConcurrency);
        _waiting = new WaitingRows(defer, renew, policy, clock, backoffClock, logger, deferMany, renewMany);
    }
#pragma warning restore IDE0290

    /// <summary>Completes once <see cref="StopAsync"/> ran and every retry that had started has finished.</summary>
    public Task Completion => _drained.Task;

    /// <summary>Completes once no retry runs or waits in any queue.</summary>
    public Task WhenIdleAsync()
    {
        lock (_sync)
        {
            if (_running == 0)
            {
                return Task.CompletedTask;
            }

            _idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _idle.Task;
        }
    }

    /// <summary>Whether <paramref name="consumerIdentity"/> on <paramref name="lane"/> has a retry queued or running on this host.</summary>
    public bool IsBusy(MessageLane lane, string? consumerIdentity)
    {
        if (!_queues.TryGetValue(_Key(lane, consumerIdentity), out var queue))
        {
            return false;
        }

        lock (queue.Sync)
        {
            return queue.HasWorker;
        }
    }

    /// <summary>Queues <paramref name="work"/> behind its consumer's earlier retries.</summary>
    /// <returns>
    /// <see langword="true"/> when the queue took the work and will run it or return it from <see cref="StopAsync"/>;
    /// <see langword="false"/> when the queues already stopped, so the caller still owns it.
    /// </returns>
    public bool Enqueue(RetryQueueWork work)
    {
        if (_stopped)
        {
            return false;
        }

        var queue = _queues.GetOrAdd(_Key(work.Message.Lane, work.ConsumerIdentity), static _ => new ConsumerQueue());
        bool start;
        lock (queue.Sync)
        {
            start = !queue.HasWorker;

            // Check _stopped and count the worker under _sync while still holding queue.Sync so a concurrent StopAsync
            // cannot resolve Completion before the worker is counted or miss a newly added queue. Lock order is always
            // queue.Sync then _sync; neither StopAsync nor _RunAsync ever takes queue.Sync while holding _sync.
            lock (_sync)
            {
                if (_stopped)
                {
                    return false;
                }

                if (start)
                {
                    _running++;
                }
            }

            queue.Pending.Enqueue(work);
            _waiting.Add(work.Waiting);
            queue.HasWorker = true;
        }

        if (start)
        {
            _ = Task.Run(() => _RunAsync(queue));
        }

        return true;
    }

    /// <summary>
    /// Stops taking work and returns every retry that had not started, so the caller can release their claims. Retries
    /// already running finish on their own; <see cref="Completion"/> reports when they have.
    /// </summary>
    public async Task<IReadOnlyList<RetryQueueWork>> StopAsync()
    {
        TaskCompletionSource? ownStop = null;
        Task? waitForStop = null;
        lock (_sync)
        {
            if (_stopSettled is not null)
            {
                waitForStop = _stopSettled.Task;
            }
            else
            {
                _stopped = true;
                ownStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _stopSettled = ownStop;
            }
        }

        if (waitForStop is not null)
        {
            await waitForStop.ConfigureAwait(false);
            return [];
        }

        var unstarted = new List<RetryQueueWork>();
        try
        {
            await _stopping.CancelAsync().ConfigureAwait(false);

            foreach (var queue in _queues.Values)
            {
                lock (queue.Sync)
                {
                    while (queue.Pending.TryDequeue(out var work))
                    {
                        unstarted.Add(work);
                    }
                }
            }

            // Settles the claim a pass in flight is renewing before the caller releases the claims of unstarted retries.
            await _waiting.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                _stopCompleted = true;
                if (_running == 0)
                {
                    _drained.TrySetResult();
                }
            }

            ownStop?.TrySetResult();
        }

        return unstarted;
    }

    private static (MessageLane, string) _Key(MessageLane lane, string? consumerIdentity) =>
        (lane, consumerIdentity ?? string.Empty);

    /// <summary>Runs <paramref name="queue"/>'s retries one at a time, each in a slot, until the queue is empty.</summary>
    private async Task _RunAsync(ConsumerQueue queue)
    {
        try
        {
            while (true)
            {
                try
                {
                    await _slots.WaitAsync(_stopping.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Stopping: what is still queued goes back to the caller through StopAsync.
                    lock (queue.Sync)
                    {
                        queue.HasWorker = false;
                    }

                    return;
                }

                RetryQueueWork? work;
                lock (queue.Sync)
                {
                    if (!queue.Pending.TryDequeue(out work))
                    {
                        // Empty only when a stop drained the queue while this worker waited for its slot.
                        queue.HasWorker = false;
                        _slots.Release();
                        return;
                    }
                }

                try
                {
                    await _waiting.TakeAsync(work.Waiting).ConfigureAwait(false);
                    await _run(work).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // The worker outlives one retry: a fault here must not strand the retries queued behind it.
                catch (Exception exception)
#pragma warning restore CA1031
                {
                    _logger.RetryQueueDispatchFailed(exception, work.Message.StorageId);
                }
                finally
                {
                    _slots.Release();
                }

                lock (queue.Sync)
                {
                    if (queue.Pending.Count == 0)
                    {
                        queue.HasWorker = false;
                        return;
                    }
                }
            }
        }
        finally
        {
            lock (_sync)
            {
                _running--;
                if (_running == 0)
                {
                    _idle?.TrySetResult();
                    _idle = null;

                    if (_stopCompleted)
                    {
                        _drained.TrySetResult();
                    }
                }
            }
        }
    }

    /// <summary>The queued retries of one consumer identity.</summary>
    private sealed class ConsumerQueue
    {
        public Lock Sync { get; } = new();

        public Queue<RetryQueueWork> Pending { get; } = new();

        /// <summary>Whether a worker runs this queue: a retry of it is queued or running. Read and written under <see cref="Sync"/>.</summary>
        public bool HasWorker { get; set; }
    }
}

/// <summary>One claimed retry handed to its consumer's retry queue.</summary>
/// <param name="Message">The claimed message.</param>
/// <param name="ConsumerIdentity">The consumer the row belongs to; with the row's lane, its queue's key.</param>
/// <param name="Attempt">The claim the pickup handed over, queued until the retry starts.</param>
internal sealed record RetryQueueWork(MediumMessage Message, string? ConsumerIdentity, RetryDispatchAttempt Attempt)
{
    /// <summary>How the row's claim is kept while this work waits in its queue.</summary>
    internal WaitingRow Waiting { get; } = new(Message);
}
