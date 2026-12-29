// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;

namespace Headless.Jobs;

/// <summary>
/// Per-host registry of execution-owned cancellation sources. The execution path remains the sole source disposer;
/// observers may only signal or remove the exact opaque registration returned for that execution.
/// </summary>
internal sealed class JobsExecutionCancellationRegistry
{
    private readonly Lock _mutationLock = new();
    private readonly ConcurrentDictionary<Guid, JobsExecutionCancellationRegistration> _registrations = new();

    public JobsExecutionCancellationRegistration Register(
        CancellationTokenSource cancellationSource,
        JobExecutionState context
    )
    {
        var registration = new JobsExecutionCancellationRegistration(context.JobId, cancellationSource);
        JobsExecutionCancellationRegistration? toCancel = null;

        lock (_mutationLock)
        {
            if (_registrations.TryGetValue(context.JobId, out var replaced))
            {
                if (replaced.IsCompleting)
                {
                    if (
                        registration.TryBeginSignal(JobsExecutionCancellationCause.LeaseLost, out var shouldCancel)
                        && shouldCancel
                    )
                    {
                        toCancel = registration;
                    }
                }
                else
                {
                    if (
                        replaced.TryBeginSignal(JobsExecutionCancellationCause.LeaseLost, out var shouldCancel)
                        && shouldCancel
                    )
                    {
                        toCancel = replaced;
                    }

                    _registrations[context.JobId] = registration;
                }
            }
            else
            {
                _registrations.TryAdd(context.JobId, registration);
            }
        }

        toCancel?.InvokeCancel();
        return registration;
    }

    public bool TrySignalDurableCancellation(JobsExecutionCancellationRegistration registration) =>
        _TrySignal(registration, JobsExecutionCancellationCause.DurableCancellation);

    public bool TrySignalHostShutdown(JobsExecutionCancellationRegistration registration) =>
        _TrySignal(registration, JobsExecutionCancellationCause.HostShutdown);

    public bool TrySignalLeaseLoss(JobsExecutionCancellationRegistration registration) =>
        _TrySignal(registration, JobsExecutionCancellationCause.LeaseLost);

    public bool TrySignalLeaseLossByJobId(Guid jobId)
    {
        JobsExecutionCancellationRegistration? toCancel = null;
        bool signaled;

        lock (_mutationLock)
        {
            if (_registrations.TryGetValue(jobId, out var registration))
            {
                signaled = registration.TryBeginSignal(JobsExecutionCancellationCause.LeaseLost, out var shouldCancel);
                if (shouldCancel)
                {
                    toCancel = registration;
                }
            }
            else
            {
                signaled = false;
            }
        }

        toCancel?.InvokeCancel();
        return signaled;
    }

    private bool _TrySignal(JobsExecutionCancellationRegistration registration, JobsExecutionCancellationCause cause)
    {
        var shouldCancel = false;
        bool signaled;

        lock (_mutationLock)
        {
            signaled = _IsCurrent(registration) && registration.TryBeginSignal(cause, out shouldCancel);
        }

        if (shouldCancel)
        {
            registration.InvokeCancel();
        }

        return signaled;
    }

    public bool IsCurrent(JobsExecutionCancellationRegistration registration)
    {
        lock (_mutationLock)
        {
            return _IsCurrent(registration);
        }
    }

    public bool TryBeginCompletion(JobsExecutionCancellationRegistration registration)
    {
        lock (_mutationLock)
        {
            return _IsCurrent(registration) && registration.TryBeginCompletion();
        }
    }

    public bool TryRemove(JobsExecutionCancellationRegistration registration)
    {
        bool removed;
        lock (_mutationLock)
        {
            if (!_IsCurrent(registration) || !registration.TryMarkRemoved())
            {
                removed = false;
            }
            else
            {
                _registrations.TryRemove(registration.JobId, out _);
                removed = true;
            }
        }

        // Wait outside _mutationLock for any in-flight Cancel() on this registration to finish before the execution
        // disposes its CancellationTokenSource, without blocking unrelated jobs on the host.
        registration.WaitForInFlightCancel();
        return removed;
    }

    private bool _IsCurrent(JobsExecutionCancellationRegistration registration) =>
        _registrations.TryGetValue(registration.JobId, out var current) && ReferenceEquals(current, registration);
}

/// <summary>Opaque identity for one execution-owned cancellation registration.</summary>
internal sealed class JobsExecutionCancellationRegistration(Guid jobId, CancellationTokenSource cancellationSource)
{
    private int _cause;
    private int _state;
    private bool _cancelInFlight;
    private int _cancellingThreadId;
    private readonly object _stateLock = new();

    public Guid JobId { get; } = jobId;
    public JobsExecutionCancellationCause Cause => (JobsExecutionCancellationCause)Volatile.Read(ref _cause);
    private CancellationTokenSource CancellationSource { get; } = cancellationSource;
    internal bool IsCompleting => Volatile.Read(ref _state) == (int)RegistrationState.Completing;

    internal bool TryBeginSignal(JobsExecutionCancellationCause cause, out bool shouldCancel)
    {
        lock (_stateLock)
        {
            shouldCancel = false;
            if (Volatile.Read(ref _state) != (int)RegistrationState.Executing)
            {
                return false;
            }

            var previousCause = Cause;
            if (cause == JobsExecutionCancellationCause.LeaseLost)
            {
                if (previousCause == JobsExecutionCancellationCause.LeaseLost)
                {
                    return false;
                }
            }
            else if (previousCause != JobsExecutionCancellationCause.None)
            {
                return false;
            }

            Volatile.Write(ref _cause, (int)cause);

            if (previousCause == JobsExecutionCancellationCause.None)
            {
                _cancelInFlight = true;
                shouldCancel = true;
            }

            return true;
        }
    }

    internal void InvokeCancel()
    {
        lock (_stateLock)
        {
            _cancellingThreadId = Environment.CurrentManagedThreadId;
        }

        try
        {
            CancellationSource.Cancel();
        }
#pragma warning disable ERP022 // Cancellation stays observable even when a consumer callback fails or the owner already disposed the source after exiting.
        catch (AggregateException)
        {
            // Callback failures must not turn durable cancellation into an observer failure.
        }
        catch (ObjectDisposedException)
        {
            // The execution already finished and disposed its source before this post-lock cancel ran.
        }
#pragma warning restore ERP022
        finally
        {
            lock (_stateLock)
            {
                _cancelInFlight = false;
                _cancellingThreadId = 0;
                Monitor.PulseAll(_stateLock);
            }
        }
    }

    internal bool TryMarkRemoved()
    {
        lock (_stateLock)
        {
            if (Volatile.Read(ref _state) == (int)RegistrationState.Removed)
            {
                return false;
            }

            Volatile.Write(ref _state, (int)RegistrationState.Removed);
            return true;
        }
    }

    internal void WaitForInFlightCancel()
    {
        lock (_stateLock)
        {
            while (_cancelInFlight && _cancellingThreadId != Environment.CurrentManagedThreadId)
            {
                Monitor.Wait(_stateLock);
            }
        }
    }

    internal bool TryBeginCompletion()
    {
        lock (_stateLock)
        {
            if (Volatile.Read(ref _state) != (int)RegistrationState.Executing)
            {
                return false;
            }

            Volatile.Write(ref _state, (int)RegistrationState.Completing);
            return true;
        }
    }

    private enum RegistrationState
    {
        Executing,
        Completing,
        Removed,
    }
}

internal enum JobsExecutionCancellationCause
{
    None,
    DurableCancellation,
    HostShutdown,
    LeaseLost,
}
