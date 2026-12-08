// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Coordination;

/// <summary>
/// Observes and triggers membership heartbeat cycles on a host that runs the membership heartbeat service.
/// </summary>
/// <remarks>
/// Each cycle performs the local heartbeat write (when registered) followed by the liveness snapshot read and
/// membership event diff. Use this service in tests and diagnostics to wait for a heartbeat cycle to finish or to
/// run one deterministically without sleeping on wall-clock time.
/// </remarks>
[PublicAPI]
public interface IMembershipHeartbeat
{
    /// <summary>
    /// Gets the number of heartbeat cycles completed by this host since startup.
    /// </summary>
    long CompletedCycles { get; }

    /// <summary>
    /// Waits until a heartbeat cycle completes after this call begins, returning the new
    /// <see cref="CompletedCycles"/> count.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the wait.</param>
    /// <returns>The <see cref="CompletedCycles"/> count observed when the wait completed.</returns>
    Task<long> WaitForNextCycleAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Waits until <see cref="CompletedCycles"/> reaches at least <paramref name="targetCycle"/>, returning
    /// immediately if that cycle has already completed.
    /// </summary>
    /// <param name="targetCycle">The minimum completed cycle count to wait for. Must be positive.</param>
    /// <param name="cancellationToken">A token to cancel the wait.</param>
    /// <returns>The <see cref="CompletedCycles"/> count observed when the wait completed.</returns>
    Task<long> WaitForCycleAsync(long targetCycle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs a single heartbeat and liveness-snapshot cycle immediately, serialized with the background loop,
    /// and returns the resulting <see cref="CompletedCycles"/> count once the cycle finishes.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the triggered cycle.</param>
    /// <returns>The <see cref="CompletedCycles"/> count after the cycle completes.</returns>
    Task<long> TriggerAsync(CancellationToken cancellationToken = default);
}
