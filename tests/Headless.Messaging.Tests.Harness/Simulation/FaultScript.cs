// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Tests.Simulation;

/// <summary>A storage operation a <see cref="FaultScript"/> can fault, one per <c>IDataStorage</c> method family.</summary>
[PublicAPI]
public enum StorageOperation
{
    AdmitReceivedMessage,
    IsInboxMessageAdmitted,
    DeferReceivedInboxOrphan,
    DeferReceivedMissingSubscription,
    ConfirmReceivedInboxRoutable,
    GetReceivedInboxOrphansOfNeedRetry,
    GetInboxHistoryRetentionCutoffs,
    DeleteExpiredInboxAudits,
    DeleteExpiredInboxReceipts,
    ChangePublishStateToDelayed,
    ChangePublishState,
    ChangePublishRetryState,
    ReservePublishAttempt,
    RenewPublishLease,
    RenewPublishLeases,
    LeasePublish,
    LeasePublishAndReserveAttempt,
    ChangeReceiveState,
    ChangeReceiveRetryState,
    ReserveReceiveAttempt,
    RenewReceiveLease,
    DeferReceivedDispatch,
    GetSequenceBlock,
    LeaseReceive,
    LeaseReceiveAndReserveAttempt,
    LeaseReceivesAndReserveAttempts,
    ReserveReceiveAttempts,
    RenewReceiveLeases,
    ChangeReceiveRetryStates,
    DeferReceivedDispatches,
    ReleaseReceiveLeases,
    StoreMessage,
    StoreScheduledMessage,
    StoreCoordinatedMessage,
    StoreReceivedExceptionMessage,
    StoreReceivedMessage,
    DeleteExpires,
    GetPublishedMessagesOfNeedRetry,
    ReclaimDeadPublishedOwners,
    ScheduleMessagesOfDelayed,
    GetReceivedMessagesOfNeedRetry,
    ReclaimDeadReceivedOwners,
    DeleteReceivedMessage,
    DeleteReceivedMessages,
    DeletePublishedMessage,
    DeletePublishedMessages,
    RequeuePublishedMessages,
    ClaimDelayedMessages,
    ReleasePublishedLease,
    ReleaseReceivedLease,
    ReleasePublishedLeases,
    ReleaseReceivedLeases,
    DeferReceivedRetry,
    Revoke,
}

/// <summary>How a <see cref="FaultScript"/> faults one storage call.</summary>
[PublicAPI]
public enum StoreFaultKind
{
    /// <summary>The call throws before it reaches the store, so nothing is written.</summary>
    Fail,

    /// <summary>The store commits the call, then the caller sees a failure, as when the commit reply is lost.</summary>
    LoseReply,

    /// <summary>The call reaches the store only after the simulation clock moves on by the fault's delay.</summary>
    DelayCommit,

    /// <summary>
    /// A conditional write reports that it changed nothing and writes nothing, as when another writer already made the
    /// row terminal. Only an operation that reports whether it took effect can be refused.
    /// </summary>
    Refuse,

    /// <summary>
    /// A bulk received-row write refuses the rows <see cref="StoreFault.Rows"/> names as stale, as when another host
    /// holds them, and passes the rest to the store. Only a bulk received-row operation can refuse some of its rows.
    /// </summary>
    RefuseRows,

    /// <summary>
    /// The store commits the call, then neither it nor any later call of the host returns, as when the process dies right
    /// after the write.
    /// </summary>
    Freeze,
}

/// <summary>How a simulated consumer client closes, set by <see cref="FaultScript.SlowCloses"/> or <see cref="FaultScript.HangCloses"/>.</summary>
[PublicAPI]
public enum CloseFaultKind
{
    None,
    Slow,
    Hung,
}

/// <summary>
/// How a publish to the simulated broker misbehaves, set by <see cref="FaultScript.FailPublishes"/>,
/// <see cref="FaultScript.RejectPublishes"/>, or <see cref="FaultScript.HangPublishes"/>.
/// </summary>
[PublicAPI]
public enum PublishFaultKind
{
    /// <summary>The broker refuses the publish and reports a failed send; the message is not routed.</summary>
    Fail,

    /// <summary>
    /// The broker refuses the publish for good, as for a body over its size limit, and the send reports a permanent
    /// failure; the message is not routed.
    /// </summary>
    Reject,

    /// <summary>The broker never confirms the publish, so the send ends only when the caller cancels it.</summary>
    Hang,
}

/// <summary>One armed storage fault: the call it fires on and what it does there.</summary>
/// <param name="Operation">The operation it faults.</param>
/// <param name="Kind">What it does to the call.</param>
/// <param name="CallNumber">The call of <paramref name="Operation"/>, counted from when the script was created, it fires on.</param>
/// <param name="Exception">The exception the caller sees, or <see langword="null"/> for a <see cref="SimulatedStoreException"/>.</param>
/// <param name="Delay">How far the clock must move before a <see cref="StoreFaultKind.DelayCommit"/> call commits.</param>
/// <param name="Rows">The storage ids a <see cref="StoreFaultKind.RefuseRows"/> fault refuses; otherwise null.</param>
[PublicAPI]
public sealed record StoreFault(
    StorageOperation Operation,
    StoreFaultKind Kind,
    int CallNumber,
    Exception? Exception,
    TimeSpan Delay,
    IReadOnlySet<Guid>? Rows = null
);

/// <summary>
/// A per-step fault plan for one simulation: which broker receive, settlement, or close misbehaves, and which storage
/// call fails, loses its reply, or commits late. Each counted fault fires once, on the step it names.
/// </summary>
/// <remarks>
/// Call numbers count from the moment a fault is armed: <c>onCall: 1</c> is the next call of that operation, so a
/// test can arm a fault after startup without knowing how many calls bootstrap made. Arming a fault wakes the simulated
/// broker, so an idle consumer client takes a receive fault on its next poll rather than on the next message.
/// </remarks>
[PublicAPI]
public sealed class FaultScript
{
    private readonly Lock _gate = new();
    private readonly Dictionary<StorageOperation, int> _calls = [];
    private readonly List<StoreFault> _storeFaults = [];
    private readonly Dictionary<string, (int Remaining, string Reason)> _receiveFaults = [with(StringComparer.Ordinal)];
    private readonly List<Action> _listeners = [];
    private int _settlementFaults;
    private readonly Queue<PublishFaultKind> _publishFaults = new();
#pragma warning disable IDE0032 // Read and written under the gate; an auto property would drop the lock.
    private TimeSpan? _leaseLifetime;
#pragma warning restore IDE0032
    private CloseFaultKind _closeKind;
    private TimeSpan _closeDuration;
    private TaskCompletionSource _hungCloseRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _holdPauses;
    private TaskCompletionSource _heldPauseRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _pauseHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _frozen = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _frozenRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Gets how long a lease the store grants survives, from the moment it is granted, regardless of renewals; null
    /// when leases behave normally.
    /// </summary>
    public TimeSpan? LeaseLifetime
    {
        get
        {
            lock (_gate)
            {
                return _leaseLifetime;
            }
        }
    }

    /// <summary>Makes the next <paramref name="times"/> receive attempts of <paramref name="subscription"/> fail.</summary>
    /// <param name="subscription">The subscription name the core opened the client for.</param>
    /// <param name="times">How many receive attempts fail, one per retry of the client.</param>
    /// <param name="reason">The failure the client reports.</param>
    public FaultScript FailReceives(string subscription, int times, string reason = "simulated receive failure")
    {
        Argument.IsNotNullOrWhiteSpace(subscription);
        Argument.IsPositive(times);

        lock (_gate)
        {
            var remaining = _receiveFaults.TryGetValue(subscription, out var armed) ? armed.Remaining : 0;
            _receiveFaults[subscription] = (remaining + times, reason);
        }

        _Notify();
        return this;
    }

    /// <summary>Makes the next <paramref name="times"/> commits, rejects, or dead-letters of a live delivery throw.</summary>
    public FaultScript FailSettlements(int times)
    {
        Argument.IsPositive(times);

        lock (_gate)
        {
            _settlementFaults += times;
        }

        return this;
    }

    /// <summary>
    /// Makes the next <paramref name="times"/> publishes fail: the broker refuses each one with a failed send result
    /// while its connection stays up, so the message is not routed and the publisher sees an ordinary send failure.
    /// </summary>
    public FaultScript FailPublishes(int times)
    {
        return _ArmPublishes(PublishFaultKind.Fail, times);
    }

    /// <summary>
    /// Makes the next <paramref name="times"/> publishes fail for good: the broker refuses each one with a permanent
    /// send result (<see cref="OperateResult.IsPermanent"/>), as for a body over its size limit, so the message is not
    /// routed and no resend can succeed.
    /// </summary>
    public FaultScript RejectPublishes(int times)
    {
        return _ArmPublishes(PublishFaultKind.Reject, times);
    }

    /// <summary>
    /// Makes the next <paramref name="times"/> publishes hang: the broker never confirms them, however far the clock
    /// moves, so each send ends only when the publisher cancels it, as its publish timeout or host shutdown does.
    /// </summary>
    public FaultScript HangPublishes(int times)
    {
        return _ArmPublishes(PublishFaultKind.Hang, times);
    }

    /// <summary>Makes every consumer client closed from now on take <paramref name="duration"/> of simulated time.</summary>
    public FaultScript SlowCloses(TimeSpan duration)
    {
        Argument.IsPositive(duration);

        lock (_gate)
        {
            _closeKind = CloseFaultKind.Slow;
            _closeDuration = duration;
        }

        return this;
    }

    /// <summary>
    /// Makes every consumer client closed from now on hang until <see cref="ReleaseHungCloses"/>, however far the clock
    /// moves; only the messaging core's own shutdown bound ends the wait.
    /// </summary>
    public FaultScript HangCloses()
    {
        lock (_gate)
        {
            _closeKind = CloseFaultKind.Hung;
        }

        return this;
    }

    /// <summary>Lets every hung close finish and makes later closes behave normally.</summary>
    public void ReleaseHungCloses()
    {
        TaskCompletionSource release;
        lock (_gate)
        {
            _closeKind = CloseFaultKind.None;
            release = _hungCloseRelease;
            _hungCloseRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        release.TrySetResult();
    }

    /// <summary>
    /// Makes every consumer client pause from now on wait, before the pause takes effect, until
    /// <see cref="ReleaseHeldPauses"/>, so a test can run something else between a pause being asked for and applied.
    /// </summary>
    public FaultScript HoldPauses()
    {
        lock (_gate)
        {
            _holdPauses = true;
        }

        return this;
    }

    /// <summary>Completes once the first client pause is held by <see cref="HoldPauses"/>.</summary>
    public Task WhenPauseHeldAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return _pauseHeld.Task.WaitAsync(cancellationToken);
        }
    }

    /// <summary>Lets every held pause take effect and makes later pauses apply at once.</summary>
    public void ReleaseHeldPauses()
    {
        TaskCompletionSource release;
        lock (_gate)
        {
            _holdPauses = false;
            release = _heldPauseRelease;
            _heldPauseRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        release.TrySetResult();
    }

    /// <summary>Makes call <paramref name="onCall"/> of <paramref name="operation"/> throw before it reaches the store.</summary>
    /// <param name="operation">The storage operation to fault.</param>
    /// <param name="onCall">Which call, from now on, fails: 1 is the next one.</param>
    /// <param name="exception">The exception the caller sees; a transient <see cref="SimulatedStoreException"/> when omitted.</param>
    public FaultScript FailStore(StorageOperation operation, int onCall = 1, Exception? exception = null)
    {
        return _ArmStore(operation, StoreFaultKind.Fail, onCall, exception, TimeSpan.Zero);
    }

    /// <summary>Makes call <paramref name="onCall"/> of <paramref name="operation"/> commit, then fail as if its reply was lost.</summary>
    public FaultScript LoseStoreReply(StorageOperation operation, int onCall = 1)
    {
        return _ArmStore(operation, StoreFaultKind.LoseReply, onCall, exception: null, TimeSpan.Zero);
    }

    /// <summary>
    /// Makes call <paramref name="onCall"/> of <paramref name="operation"/> report that it changed nothing, without
    /// reaching the store, as a conditional write does when another writer already made the row terminal.
    /// </summary>
    /// <remarks>Only an operation that returns whether it took effect can be refused; any other throws when it fires.</remarks>
    public FaultScript RefuseStoreWrite(StorageOperation operation, int onCall = 1)
    {
        return _ArmStore(operation, StoreFaultKind.Refuse, onCall, exception: null, TimeSpan.Zero);
    }

    /// <summary>
    /// Makes call <paramref name="onCall"/> of a bulk received-row <paramref name="operation"/> refuse the rows named by
    /// <paramref name="storageIds"/> as stale, without reaching the store for them, and write the rest as usual, as when
    /// another host holds those rows.
    /// </summary>
    /// <remarks>
    /// Only <see cref="StorageOperation.LeaseReceivesAndReserveAttempts"/> and
    /// <see cref="StorageOperation.ChangeReceiveRetryStates"/> can refuse some rows; any other throws when it fires.
    /// </remarks>
    public FaultScript RefuseStoreRows(StorageOperation operation, IEnumerable<Guid> storageIds, int onCall = 1)
    {
        Argument.IsNotNull(storageIds);
        Argument.IsInEnum(operation);
        Argument.IsPositive(onCall);

        lock (_gate)
        {
            var callNumber = _calls.GetValueOrDefault(operation) + onCall;
            _storeFaults.Add(
                new StoreFault(
                    operation,
                    StoreFaultKind.RefuseRows,
                    callNumber,
                    Exception: null,
                    TimeSpan.Zero,
                    storageIds.ToHashSet()
                )
            );
        }

        return this;
    }

    /// <summary>
    /// Makes call <paramref name="onCall"/> of <paramref name="operation"/> reach the store only after the simulation
    /// clock moves <paramref name="until"/> past the call.
    /// </summary>
    public FaultScript DelayStoreCommit(StorageOperation operation, TimeSpan until, int onCall = 1)
    {
        Argument.IsPositive(until);
        return _ArmStore(operation, StoreFaultKind.DelayCommit, onCall, exception: null, until);
    }

    /// <summary>
    /// Makes call <paramref name="onCall"/> of <paramref name="operation"/> commit, and then neither it nor any later call
    /// return until <see cref="ReleaseFrozenCalls"/>. The host goes no further than that write, as a process that died
    /// right after it, and graceful shutdown has no part in what it leaves behind.
    /// </summary>
    public FaultScript FreezeAfterStoreCommit(StorageOperation operation, int onCall = 1)
    {
        return _ArmStore(operation, StoreFaultKind.Freeze, onCall, exception: null, TimeSpan.Zero);
    }

    /// <summary>Completes once the call armed by <see cref="FreezeAfterStoreCommit"/> has committed.</summary>
    public Task WhenFrozenAsync(CancellationToken cancellationToken = default) =>
        _frozen.Task.WaitAsync(cancellationToken);

    /// <summary>
    /// Fails every frozen call, and every later one, so the frozen host can be disposed without ever going on with the
    /// work it held.
    /// </summary>
    public void ReleaseFrozenCalls() => _frozenRelease.TrySetResult();

    /// <summary>
    /// Makes every lease the store grants from now on end <paramref name="lifetime"/> after it was granted, even when it
    /// is renewed, as when the store loses an owner's lease while the attempt still runs.
    /// </summary>
    public FaultScript ExpireLeasesAfter(TimeSpan lifetime)
    {
        Argument.IsPositive(lifetime);

        lock (_gate)
        {
            _leaseLifetime = lifetime;
        }

        return this;
    }

    internal bool IsFrozen => _frozen.Task.IsCompleted;

    /// <summary>Freezes the store and waits until the frozen calls are released.</summary>
    internal Task FreezeAsync(CancellationToken cancellationToken)
    {
        _frozen.TrySetResult();
        return _frozenRelease.Task.WaitAsync(cancellationToken);
    }

    internal void Subscribe(Action onChanged)
    {
        lock (_gate)
        {
            _listeners.Add(onChanged);
        }
    }

    internal bool TryTakeReceiveFault(string subscription, out string reason)
    {
        lock (_gate)
        {
            if (!_receiveFaults.TryGetValue(subscription, out var armed))
            {
                reason = string.Empty;
                return false;
            }

            if (armed.Remaining == 1)
            {
                _receiveFaults.Remove(subscription);
            }
            else
            {
                _receiveFaults[subscription] = (armed.Remaining - 1, armed.Reason);
            }

            reason = armed.Reason;
            return true;
        }
    }

    internal bool TryTakeSettlementFault()
    {
        lock (_gate)
        {
            if (_settlementFaults == 0)
            {
                return false;
            }

            _settlementFaults--;
            return true;
        }
    }

    /// <summary>Takes the fault armed for the next publish, if any, in the order the faults were armed.</summary>
    internal PublishFaultKind? TakePublishFault()
    {
        lock (_gate)
        {
            return _publishFaults.TryDequeue(out var kind) ? kind : null;
        }
    }

    /// <summary>The release a pause waits for, or a completed task when pauses are not held.</summary>
    internal Task TakePauseHold()
    {
        TaskCompletionSource held;
        Task release;
        lock (_gate)
        {
            if (!_holdPauses)
            {
                return Task.CompletedTask;
            }

            held = _pauseHeld;
            release = _heldPauseRelease.Task;
        }

        held.TrySetResult();
        return release;
    }

    internal (CloseFaultKind Kind, TimeSpan Duration, Task Release) TakeCloseFault()
    {
        lock (_gate)
        {
            return (_closeKind, _closeDuration, _hungCloseRelease.Task);
        }
    }

    /// <summary>Counts one call of <paramref name="operation"/> and returns the fault armed for it, if any.</summary>
    internal StoreFault? TakeStoreFault(StorageOperation operation)
    {
        lock (_gate)
        {
            var call = _calls.GetValueOrDefault(operation) + 1;
            _calls[operation] = call;

            var index = _storeFaults.FindIndex(fault => fault.Operation == operation && fault.CallNumber == call);
            if (index < 0)
            {
                return null;
            }

            var fault = _storeFaults[index];
            _storeFaults.RemoveAt(index);
            return fault;
        }
    }

    private FaultScript _ArmStore(
        StorageOperation operation,
        StoreFaultKind kind,
        int onCall,
        Exception? exception,
        TimeSpan delay
    )
    {
        Argument.IsInEnum(operation);
        Argument.IsPositive(onCall);

        lock (_gate)
        {
            var callNumber = _calls.GetValueOrDefault(operation) + onCall;
            _storeFaults.Add(new StoreFault(operation, kind, callNumber, exception, delay));
        }

        return this;
    }

    private FaultScript _ArmPublishes(PublishFaultKind kind, int times)
    {
        Argument.IsPositive(times);

        lock (_gate)
        {
            for (var i = 0; i < times; i++)
            {
                _publishFaults.Enqueue(kind);
            }
        }

        return this;
    }

    private void _Notify()
    {
        Action[] listeners;
        lock (_gate)
        {
            listeners = [.. _listeners];
        }

        foreach (var listener in listeners)
        {
            listener();
        }
    }
}
