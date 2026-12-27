// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Headless.Checks;
using Headless.Fencing;

namespace Headless.Messaging.Internal;

internal sealed class ScheduledMediumMessageQueue(TimeProvider timeProvider, int capacity = 1000) : IDisposable
{
    private readonly int _capacity = Argument.IsPositive(capacity);

    private readonly SortedSet<QueueEntry> _queue =
    [
        with(
            Comparer<QueueEntry>.Create(
                static (a, b) =>
                {
                    var result = a.SendTime.CompareTo(b.SendTime);
                    return result != 0 ? result : a.StorageId.CompareTo(b.StorageId);
                }
            )
        ),
    ];

    private readonly Dictionary<Guid, QueueEntry> _byStorageId = [];
    private readonly SemaphoreSlim _changedSignal = new(0);
    private readonly Lock _lock = new();
    private bool _isDisposed;

    public bool TryEnqueue(MediumMessage message, long sendTime)
    {
        lock (_lock)
        {
            if (_isDisposed)
            {
                return false;
            }

            var storageId = message.StorageId;
            if (_byStorageId.TryGetValue(storageId, out var queued))
            {
                // The sender's success write is fenced on the lease the queued instance carries, so a row re-claimed
                // since it was queued must carry the newer lease (and its updated send time); otherwise every send is
                // rejected as stale and the row goes out again each lease cycle. When neither copy holds an active
                // lease, the earlier time wins so a storage without lease claims can move a row forward.
                var replace =
                    _HoldsNewerLease(message, queued.Message)
                    || (
                        message.Lease.State is not RowLeaseState.Active
                        && queued.Message.Lease.State is not RowLeaseState.Active
                        && sendTime < queued.SendTime
                    );

                if (replace)
                {
                    var previousEarliest = _queue.Min.SendTime;
                    var updated = new QueueEntry(sendTime, storageId, message);
                    _queue.Remove(queued);
                    _queue.Add(updated);
                    _byStorageId[storageId] = updated;

                    if (_queue.Min.SendTime < previousEarliest)
                    {
                        _changedSignal.Release();
                    }
                }

                return true;
            }

            if (_queue.Count >= _capacity)
            {
                return false;
            }

            var earliestBeforeAdd = _queue.Count > 0 ? _queue.Min.SendTime : (long?)null;
            var entry = new QueueEntry(sendTime, storageId, message);

            if (!_queue.Add(entry))
            {
                return false;
            }

            _byStorageId.Add(storageId, entry);

            if (earliestBeforeAdd is null || sendTime < earliestBeforeAdd.Value)
            {
                // Keep signal release under the same lock as disposal. A committed acceleration can
                // race shutdown, and releasing a disposed SemaphoreSlim must remain a benign drop.
                _changedSignal.Release();
            }
        }

        return true;
    }

    public bool IsFull
    {
        get
        {
            lock (_lock)
            {
                return _queue.Count >= _capacity;
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _queue.Count;
            }
        }
    }

    public IEnumerable<MediumMessage> UnorderedItems
    {
        get
        {
            lock (_lock)
            {
                return _queue.Select(static x => x.Message).ToList();
            }
        }
    }

    public async IAsyncEnumerable<MediumMessage> GetConsumingEnumerable(
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var nextItem = _TryDequeueDueMessage(out var delay);

            if (nextItem is not null)
            {
                yield return nextItem;
            }
            else if (delay is not null)
            {
                await _WaitUntilDueOrChangedAsync(delay.Value, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _changedSignal.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        _Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private void _Dispose(bool disposing)
    {
        lock (_lock)
        {
            if (_isDisposed)
            {
                return;
            }

            _isDisposed = true;

            if (disposing)
            {
                _changedSignal.Dispose();
            }
        }
    }

#pragma warning disable MA0055 // Dispose methods should call SuppressFinalize
    ~ScheduledMediumMessageQueue()
#pragma warning restore MA0055
    {
        if (!_isDisposed)
        {
            System.Diagnostics.Debug.Fail(
                "ScheduledMediumMessageQueue was not disposed. Call Dispose() to release SemaphoreSlim."
            );
        }
    }

    private static bool _HoldsNewerLease(MediumMessage incoming, MediumMessage queued)
    {
        // A row's lease generation only grows, so the copy with the higher active generation holds the current lease.
        return incoming.Lease.State is RowLeaseState.Active
            && (queued.Lease.State is not RowLeaseState.Active || incoming.Lease.Generation > queued.Lease.Generation);
    }

    private MediumMessage? _TryDequeueDueMessage(out TimeSpan? delay)
    {
        lock (_lock)
        {
            if (_queue.Count == 0)
            {
                delay = null;
                return null;
            }

            var topEntry = _queue.Min;
            var ticksUntilDue = topEntry.SendTime - timeProvider.GetUtcNow().UtcDateTime.Ticks;

            if (ticksUntilDue > 0)
            {
                delay = TimeSpan.FromTicks(ticksUntilDue);
                return null;
            }

            _queue.Remove(topEntry);
            _byStorageId.Remove(topEntry.StorageId);

            delay = null;

            return topEntry.Message;
        }
    }

    private readonly record struct QueueEntry(long SendTime, Guid StorageId, MediumMessage Message);

    private async Task _WaitUntilDueOrChangedAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var delayTask = timeProvider.Delay(delay, waitCts.Token);
        var signalTask = _changedSignal.WaitAsync(waitCts.Token);
        var completedTask = await Task.WhenAny(delayTask, signalTask).ConfigureAwait(false);
        await waitCts.CancelAsync().ConfigureAwait(false);

        // Wait for a cancelled SemaphoreSlim.WaitAsync to finish removing its waiter node before returning; otherwise
        // a racing Release() can hand its permit to that dying node and strand the next wait.
        if (!ReferenceEquals(completedTask, signalTask))
        {
            try
            {
                await signalTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Expected when the delay won and waitCts cancelled signalTask.
            }
        }

        await completedTask.ConfigureAwait(false);
    }
}
