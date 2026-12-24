// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Messaging.Transport;

/// <summary>
/// The time one <see cref="IConsumerClient.ShutdownAsync"/> call may take, shared by its handler drain and its broker
/// close, so a broker that does not answer the close cannot hold the shutdown past its timeout.
/// </summary>
/// <remarks>
/// Create it when the shutdown starts, drain the running handlers with <see cref="InFlightHandlerTracker.DrainAsync"/>,
/// then close through <see cref="TryCloseAsync"/>, which waits only for what the drain left.
/// </remarks>
/// <param name="timeout">The timeout passed to <see cref="IConsumerClient.ShutdownAsync"/>.</param>
/// <param name="timeProvider">The clock the budget is measured on; use the one the drain waits on.</param>
[PublicAPI]
public sealed class TransportShutdownBudget(TimeSpan timeout, TimeProvider timeProvider)
{
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly long _startedAt = timeProvider.GetTimestamp();

    /// <summary>
    /// Runs <paramref name="close"/> on the thread pool and waits for it within the time left. A close that needs longer
    /// is not cancelled: it keeps running in the background and still releases what it owns.
    /// </summary>
    /// <param name="close">Closes the broker connection and releases the client's resources. It may block.</param>
    /// <param name="onLateFailure">Receives the failure of a close that outlived the budget, which no caller awaits.</param>
    /// <returns>
    /// <see langword="true"/> when the close finished in time; <see langword="false"/> when it continues in the background.
    /// </returns>
    /// <remarks>A close that fails in time throws its own exception from this call.</remarks>
    public async Task<bool> TryCloseAsync(Func<Task> close, Action<Exception> onLateFailure)
    {
        Argument.IsNotNull(close);
        Argument.IsNotNull(onLateFailure);

        // On the thread pool, because a client library's close can block the calling thread for as long as the broker
        // takes. The caller's cancellation does not apply: a close that never starts would leak the connection.
        var closing = Task.Run(close, CancellationToken.None);
        var remaining = timeout - _timeProvider.GetElapsedTime(_startedAt);

        await closing
            .WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, _timeProvider, CancellationToken.None)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        // Asked of the close itself, because it can finish between the wait giving up and this line.
        if (closing.IsCompleted)
        {
            await closing.ConfigureAwait(false);
            return true;
        }

        _ = _ObserveLateCloseAsync(closing, onLateFailure);

        // The wait resumes on the thread that fired its timer; the caller's remaining work must not run there.
        await Task.Yield();
        return false;
    }

    // Awaited rather than continued on fault only, because a client library that gives up on its own timeout often
    // throws an OperationCanceledException, which cancels the close's task instead of faulting it.
    private static async Task _ObserveLateCloseAsync(Task closing, Action<Exception> onLateFailure)
    {
        try
        {
            await closing.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            onLateFailure(ex);
        }
    }
}
