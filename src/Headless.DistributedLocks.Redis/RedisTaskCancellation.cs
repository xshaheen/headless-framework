// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.DistributedLocks.Redis;

/// <summary>
/// Preempts non-cancellable StackExchange.Redis tasks when the caller's token fires and attaches a fault-observing
/// continuation so late failures on the abandoned Redis request never surface as
/// <see cref="TaskScheduler.UnobservedTaskException"/>.
/// </summary>
internal static class RedisTaskCancellation
{
    public static async Task<T> WaitWithCancellationAsync<T>(Task<T> task, CancellationToken cancellationToken)
    {
        try
        {
            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ObserveAbandonedTask(task);
            throw;
        }
    }

    public static async Task WaitWithCancellationAsync(Task task, CancellationToken cancellationToken)
    {
        try
        {
            await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ObserveAbandonedTask(task);
            throw;
        }
    }

    private static void _ObserveAbandonedTask(Task task)
    {
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }
}
