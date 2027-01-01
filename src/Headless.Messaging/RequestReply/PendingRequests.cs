// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Primitives;

namespace Headless.Messaging.RequestReply;

/// <summary>
/// The calls of this process waiting for a reply, keyed by request id. An ended call stays as a tombstone for one more
/// timeout, so a reply arriving after it can be told apart from a reply nobody here asked for.
/// </summary>
/// <param name="maxPending">
/// The most calls that may wait at once, or <see langword="null"/> for no limit. A call over the limit is refused.
/// </param>
internal sealed class PendingRequests(int? maxPending = null) : IDisposable
{
    private readonly ConcurrentDictionary<string, PendingRequestEntry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private readonly TaskCompletionSource _allEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _closed;

    // Counted rather than scanned so the limit costs nothing per request: incremented when a call registers, and
    // decremented by the one transition that takes the call out of waiting, whichever way it ends.
    private int _pendingCount;

    /// <summary>Gets the most calls that may wait at once, or <see langword="null"/> when there is no limit.</summary>
    public int? MaxPending { get; } = maxPending;

    /// <summary>Gets the number of calls still waiting for their outcome.</summary>
    public int PendingCount => Volatile.Read(ref _pendingCount);

    /// <summary>Gets the number of tracked entries, waiting calls and tombstones alike.</summary>
    public int TrackedCount => _entries.Count;

    /// <summary>Gets whether the requester began to stop, so it accepts no new calls and sends no more requests.</summary>
    public bool IsClosed => _closed;

    /// <summary>
    /// Completes once the requester began to stop and every waiting call ended, so a call can stop waiting for its send.
    /// </summary>
    public Task Closed => _allEnded.Task;

    /// <summary>
    /// Starts tracking <paramref name="request"/> and arms its timeout, or refuses it when the requester is stopping or
    /// <see cref="MaxPending"/> calls already wait.
    /// </summary>
    public PendingRegistration TryRegister(PendingRequest request, TimeSpan dueIn, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_closed)
            {
                return PendingRegistration.Closed;
            }

            // Reserve first and give the slot back on overflow: completions decrement outside the lock, so a read-then-
            // increment could admit a call over the limit.
            if (Interlocked.Increment(ref _pendingCount) > MaxPending)
            {
                Interlocked.Decrement(ref _pendingCount);
                return PendingRegistration.Full;
            }

            // Owned before the entry is visible, so whichever transition ends the call can give the slot back.
            request.Entry.Owner = this;
            _entries[request.RequestId] = request.Entry;

            // Armed under the lock Close takes, so a concurrent Close sees an armed call and ends it; arming after the
            // lock would leave the timer and the token registration of a call Close already ended.
            request.Arm(dueIn, cancellationToken);
        }

        return PendingRegistration.Registered;
    }

    /// <summary>
    /// Records that <paramref name="request"/> is about to leave the process under <paramref name="tenantId"/>, or
    /// refuses it when the requester is stopping.
    /// </summary>
    /// <remarks>
    /// Decided under the lock <see cref="Close"/> takes, so once the requester closed, an unprepared call stays unsent.
    /// </remarks>
    public bool TryPrepare(PendingRequest request, string? tenantId)
    {
        lock (_lock)
        {
            if (_closed)
            {
                return false;
            }

            request.Prepare(tenantId);
            return true;
        }
    }

    public bool TryGet(string requestId, [NotNullWhen(true)] out PendingRequestEntry? entry)
    {
        return _entries.TryGetValue(requestId, out entry);
    }

    /// <summary>Stops tracking a call whose request never left the process, leaving no tombstone or timer behind.</summary>
    public void Discard(PendingRequest request)
    {
        request.Discard();
        Remove(request.Entry);
        request.Entry.StopRetention();
    }

    /// <summary>Removes <paramref name="entry"/> if it is still the entry tracked under its id.</summary>
    public void Remove(PendingRequestEntry entry)
    {
        _entries.TryRemove(new KeyValuePair<string, PendingRequestEntry>(entry.RequestId, entry));
    }

    // Called once per registered call, by the transition that takes it out of waiting.
    internal void OnLeftPending()
    {
        Interlocked.Decrement(ref _pendingCount);
    }

    /// <summary>
    /// Refuses every new call and fails every waiting one with <see cref="RequestAbortedException"/>. Runs once, when
    /// the requesting host begins to stop.
    /// </summary>
    public void Close()
    {
        PendingRequestEntry[] entries;
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            entries = [.. _entries.Values];
        }

        foreach (var entry in entries)
        {
            // An entry without a call is a tombstone, whose call already ended.
            entry.Call?.TryEnd(new RequestAbortedException(entry.RequestId));
        }

        _allEnded.TrySetResult();
    }

    /// <summary>
    /// Closes the tracker, stops every tombstone retention timer, and releases all tracked entries. Safe to call more
    /// than once.
    /// </summary>
    public void Dispose()
    {
        Close();

        PendingRequestEntry[] entries;
        lock (_lock)
        {
            entries = [.. _entries.Values];
            _entries.Clear();
        }

        foreach (var entry in entries)
        {
            entry.Call?.TryEnd(new RequestAbortedException(entry.RequestId));
            entry.StopRetention();
        }
    }
}

internal enum PendingRegistration
{
    Registered = 0,

    /// <summary>The requester is stopping and accepts no new calls.</summary>
    Closed = 1,

    /// <summary><see cref="PendingRequests.MaxPending"/> calls already wait.</summary>
    Full = 2,
}

internal enum PendingRequestState
{
    Pending = 0,

    /// <summary>A reply completed the call; a further reply for it is a duplicate.</summary>
    Replied = 1,

    /// <summary>The call ended without a reply; a reply for it is late.</summary>
    Ended = 2,
}

/// <summary>
/// A call's slot in <see cref="PendingRequests"/>. It holds the live call while the call waits; once the call ends it
/// keeps only what classifies a later reply, so the tombstone does not retain the call's outcome or response.
/// </summary>
internal sealed class PendingRequestEntry(string requestId, PendingRequest call)
{
    private readonly Lock _retentionLock = new();
    private int _state;
    private volatile bool _prepared;
    private volatile PendingRequest? _call = call;
    private bool _retentionStopped;
    private ITimer? _retentionTimer;

    public string RequestId { get; } = requestId;

    public PendingRequestState State => (PendingRequestState)Volatile.Read(ref _state);

    /// <summary>Gets whether the request's final envelope exists, so its tenant is known.</summary>
    public bool IsPrepared => _prepared;

    /// <summary>
    /// Gets the call while it waits, or <see langword="null"/> once it ended and only the tombstone is left.
    /// </summary>
    public PendingRequest? Call => _call;

    internal PendingRequests? Owner { get; set; }

    internal void MarkPrepared()
    {
        _prepared = true;
    }

    /// <summary>Moves a waiting call to <paramref name="state"/>. Only the first transition out of waiting wins.</summary>
    /// <remarks>
    /// Every way a call ends passes through here, so the winning transition is the one place that frees the call's
    /// slot in its owner's count.
    /// </remarks>
    internal bool TryLeavePending(PendingRequestState state)
    {
        if (
            Interlocked.CompareExchange(ref _state, (int)state, (int)PendingRequestState.Pending)
            != (int)PendingRequestState.Pending
        )
        {
            return false;
        }

        // A call that never registered has no owner and took no slot.
        Owner?.OnLeftPending();
        return true;
    }

    // Runs once, on the call's winning transition: the entry drops the call and stays as a tombstone for the retention
    // window, so a reply arriving afterwards is classified, then it is removed.
    internal void Retire(TimeProvider timeProvider, TimeSpan retention)
    {
        _call = null;

        lock (_retentionLock)
        {
            if (_retentionStopped)
            {
                return;
            }
        }

        var timer = timeProvider.CreateTimer(
            static state =>
            {
                var entry = (PendingRequestEntry)state!;
                entry.Owner?.Remove(entry);
                entry.StopRetention();
            },
            this,
            retention,
            Timeout.InfiniteTimeSpan
        );

        bool disposeNow;
        lock (_retentionLock)
        {
            if (_retentionStopped)
            {
                disposeNow = true;
            }
            else
            {
                _retentionTimer = timer;
                disposeNow = false;
            }
        }

        if (disposeNow)
        {
            timer.Dispose();
        }
    }

    // A call that ended while its request was still being sent, such as one the shutdown aborted, is discarded with no
    // tombstone, so the retention timer has nothing left to remove.
    internal void StopRetention()
    {
        ITimer? timer;
        lock (_retentionLock)
        {
            _retentionStopped = true;
            timer = _retentionTimer;
            _retentionTimer = null;
        }

        timer?.Dispose();
    }
}

/// <summary>One call waiting for its reply. Exactly one terminal transition wins; every other one is a no-op.</summary>
internal sealed class PendingRequest
{
    private readonly TaskCompletionSource<Result<ReceivedReply>> _outcome = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    private readonly TimeProvider _timeProvider;
    private readonly Lock _cleanupLock = new();
    private bool _cleanedUp;
    private ITimer? _timeoutTimer;
    private CancellationTokenRegistration _cancellation;
    private string? _tenantId;

    /// <summary>Creates a call that is not tracked yet; <see cref="PendingRequests.TryRegister"/> starts tracking it.</summary>
    /// <param name="requestId">The request's framework-owned identifier.</param>
    /// <param name="responseType">The type the reply body is read as.</param>
    /// <param name="expectedMessageName">The response contract name an ok reply must carry.</param>
    /// <param name="expectedContractVersion">The response contract version an ok reply must carry.</param>
    /// <param name="timeout">
    /// The call's timeout. It is reported by <see cref="RequestTimeoutException"/> and is also how long the entry stays as
    /// a tombstone after the call ends: a reply later than that is counted as unknown rather than late.
    /// </param>
    /// <param name="timeProvider">The clock that drives the timeout and the tombstone.</param>
    public PendingRequest(
        string requestId,
        Type responseType,
        string expectedMessageName,
        string expectedContractVersion,
        TimeSpan timeout,
        TimeProvider timeProvider
    )
    {
        RequestId = requestId;
        ResponseType = responseType;
        ExpectedMessageName = expectedMessageName;
        ExpectedContractVersion = expectedContractVersion;
        TimeoutDuration = timeout;
        _timeProvider = timeProvider;
        Entry = new PendingRequestEntry(requestId, this);
    }

    public string RequestId { get; }

    public Type ResponseType { get; }

    public string ExpectedMessageName { get; }

    public string ExpectedContractVersion { get; }

    /// <summary>Gets the call's slot in <see cref="PendingRequests"/>, which outlives the call as its tombstone.</summary>
    public PendingRequestEntry Entry { get; }

    public PendingRequestState State => Entry.State;

    /// <summary>Gets whether the request's final envelope exists, so its tenant is known.</summary>
    public bool IsPrepared => Entry.IsPrepared;

    /// <summary>Gets the tenant the request was sent under; a reply must carry exactly this tenant.</summary>
    public string? TenantId => Volatile.Read(ref _tenantId);

    /// <summary>Completes with the received reply, or faults with the call's typed exception.</summary>
    public Task<Result<ReceivedReply>> Outcome => _outcome.Task;

    /// <summary>Records the final envelope's tenant, before the request leaves the process.</summary>
    public void Prepare(string? tenantId)
    {
        Volatile.Write(ref _tenantId, tenantId);
        Entry.MarkPrepared();
    }

    public TimeSpan TimeoutDuration { get; }

    internal void Arm(TimeSpan dueIn, CancellationToken cancellationToken)
    {
        var timer = _timeProvider.CreateTimer(
            static state =>
            {
                var request = (PendingRequest)state!;
                request.TryEnd(new RequestTimeoutException(request.RequestId, request.TimeoutDuration));
            },
            this,
            dueIn,
            Timeout.InfiniteTimeSpan
        );

        bool alreadyCleanedUp;
        lock (_cleanupLock)
        {
            if (_cleanedUp)
            {
                alreadyCleanedUp = true;
            }
            else
            {
                _timeoutTimer = timer;
                alreadyCleanedUp = false;
            }
        }

        if (alreadyCleanedUp)
        {
            timer.Dispose();
            return;
        }

        if (cancellationToken.CanBeCanceled)
        {
            var registration = cancellationToken.UnsafeRegister(
                static (state, token) => ((PendingRequest)state!)._TryCancel(token),
                this
            );

            bool disposeRegistration;
            lock (_cleanupLock)
            {
                if (_cleanedUp)
                {
                    disposeRegistration = true;
                }
                else
                {
                    _cancellation = registration;
                    disposeRegistration = false;
                }
            }

            if (disposeRegistration)
            {
                registration.Dispose();
            }
        }
    }

    /// <summary>Claims the call for a reply. Only the first claim, made while the call is still waiting, wins.</summary>
    public bool TryClaimForReply()
    {
        if (!Entry.TryLeavePending(PendingRequestState.Replied))
        {
            return false;
        }

        _OnFinished();
        return true;
    }

    /// <summary>Completes a call this thread claimed with <see cref="TryClaimForReply"/>.</summary>
    public void CompleteClaimed(Result<ReceivedReply> reply)
    {
        _outcome.TrySetResult(reply);
    }

    /// <summary>Fails a call this thread claimed with <see cref="TryClaimForReply"/>.</summary>
    public void FailClaimed(Exception exception)
    {
        _outcome.TrySetException(exception);
    }

    /// <summary>Ends the call without a reply. Returns <see langword="false"/> when it had already ended.</summary>
    public bool TryEnd(Exception exception)
    {
        if (!_TryEndState())
        {
            return false;
        }

        _outcome.TrySetException(exception);
        _OnFinished();
        return true;
    }

    internal void Discard()
    {
        _TryEndState();
        _CleanupHandles();

        // Nobody awaits a discarded call's outcome. Cancelling first closes the window where a concurrent TryEnd or
        // FailClaimed won the state CAS and has not yet faulted _outcome; if it already faulted _outcome, reading
        // Exception marks it observed so GC does not raise UnobservedTaskException.
        _outcome.TrySetCanceled();
        _ = _outcome.Task.Exception;
    }

    private void _TryCancel(CancellationToken token)
    {
        if (!_TryEndState())
        {
            return;
        }

        _outcome.TrySetCanceled(token);
        _OnFinished();
    }

    private bool _TryEndState()
    {
        return Entry.TryLeavePending(PendingRequestState.Ended);
    }

    // Runs once, on the winning transition: the timeout and cancellation hooks are released, and the entry is left as a
    // tombstone that no longer holds this call.
    private void _OnFinished()
    {
        _CleanupHandles();
        Entry.Retire(_timeProvider, TimeoutDuration);
    }

    private void _CleanupHandles()
    {
        ITimer? timer;
        CancellationTokenRegistration registration;
        lock (_cleanupLock)
        {
            _cleanedUp = true;
            timer = _timeoutTimer;
            _timeoutTimer = null;
            registration = _cancellation;
            _cancellation = default;
        }

        registration.Dispose();
        timer?.Dispose();
    }
}
