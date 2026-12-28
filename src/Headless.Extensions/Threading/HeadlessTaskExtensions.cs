// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Headless.Checks;

namespace System.Threading.Tasks;

/// <summary>Extensions for fire-and-forget execution, exception aggregation, result probing, and delayed or bounded execution of <see cref="Task"/> instances.</summary>
public static class HeadlessTaskExtensions
{
    #region Forget

    /// <summary>
    /// Observes and discards a task so it runs fire-and-forget without surfacing faults to the caller; any exception
    /// the task produces is caught and ignored to avoid unobserved-task escalation.
    /// </summary>
    /// <param name="task">The task to run without awaiting its result.</param>
    /// <seealso href="https://www.meziantou.net/fire-and-forget-a-task-in-dotnet.htm">Fire and forget a task in .NET</seealso>
    public static void Forget(this Task task)
    {
        // Only care about tasks that may fault or are faulted,
        // so fast-path for SuccessfullyCompleted and Canceled tasks
        if (!task.IsCompleted || task.IsFaulted)
        {
            _ = forgetAwaited(task);
        }

        return;

        static async Task forgetAwaited(Task task)
        {
            try
            {
                // No need to resume on the original SynchronizationContext
                await task.ConfigureAwait(false);
            }
            catch
            {
                // Nothing to do here
#pragma warning disable ERP022 // Justification: Its intended to be used.
            }
#pragma warning restore ERP022
        }
    }

    #endregion

    #region AggregateException

    /// <summary>
    /// Get a single exception if only one has been thrown;
    /// Get an AggregateException if more than one exception has been thrown collectively by one or more tasks;
    /// Propagate the cancellation status properly (Task.IsCanceled), as something like this would not do that:
    /// Task t = Task.WhenAll(...); try { await t; } catch { throw t.Exception; }.
    /// See: <a href="https://stackoverflow.com/a/62607500">Stack Overflow</a>
    /// </summary>
    /// <param name="this">The task whose faults should be flattened into a single aggregated exception when multiple are present.</param>
    /// <returns>A task that mirrors <paramref name="this"/> but surfaces a flattened <see cref="AggregateException"/> when more than one fault occurred.</returns>
    public static Task WithAggregatedExceptions(this Task @this)
    {
        return @this
            .ContinueWith(
                continuationFunction: task =>
                    task.IsFaulted
                    && (task.Exception.InnerExceptions.Count > 1 || task.Exception.InnerException is AggregateException)
                        ? Task.FromException(task.Exception.Flatten())
                        : task,
                cancellationToken: CancellationToken.None,
                continuationOptions: TaskContinuationOptions.NotOnCanceled
                    | TaskContinuationOptions.ExecuteSynchronously,
                scheduler: TaskScheduler.Default
            )
            .Unwrap();
    }

    /// <summary>
    /// Get a single exception if only one has been thrown;
    /// Get an AggregateException if more than one exception has been thrown collectively by one or more tasks;
    /// Propagate the cancellation status properly (Task.IsCanceled), as something like this would not do that:
    /// Task t = Task.WhenAll(...); try { await t; } catch { throw t.Exception; }.
    /// See: <a href="https://stackoverflow.com/a/62607500">Stack Overflow</a>
    /// </summary>
    /// <typeparam name="T">The result type produced by the task.</typeparam>
    /// <param name="this">The task whose faults should be flattened into a single aggregated exception when multiple are present.</param>
    /// <returns>A task that mirrors <paramref name="this"/> but surfaces a flattened <see cref="AggregateException"/> when more than one fault occurred.</returns>
    public static Task<T> WithAggregatedExceptions<T>(this Task<T> @this)
    {
        return @this
            .ContinueWith<Task<T>>(
                continuationFunction: task =>
                    task.IsFaulted
                    && (task.Exception.InnerExceptions.Count > 1 || task.Exception.InnerException is AggregateException)
                        ? Task.FromException<T>(task.Exception.Flatten())
                        : task,
                cancellationToken: CancellationToken.None,
                continuationOptions: TaskContinuationOptions.NotOnCanceled
                    | TaskContinuationOptions.ExecuteSynchronously,
                scheduler: TaskScheduler.Default
            )
            .Unwrap();
    }

    #endregion

    #region Get Result

    /// <summary>
    /// Gets the result of a <see cref="Task{TResult}"/> if available, or <see langword="default"/> otherwise.
    /// </summary>
    /// <typeparam name="T">The type of <see cref="Task{TResult}"/> to get the result for.</typeparam>
    /// <param name="task">The input <see cref="Task{TResult}"/> instance to get the result for.</param>
    /// <returns>The result of <paramref name="task"/> if completed successfully, or <see langword="default"/> otherwise.</returns>
    /// <remarks>This method does not block if <paramref name="task"/> has not completed yet.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T? GetResultOrDefault<T>(this Task<T?> task)
    {
        return task.Status == TaskStatus.RanToCompletion ? task.Result : default;
    }

    // See: https://github.com/CommunityToolkit/dotnet/blob/main/src/CommunityToolkit.Common/Extensions/TaskExtensions.cs

    // Non-generic async state machines and Task.WhenAll promises inherit Task<VoidTaskResult>, which exposes a
    // Result property even though the task logically has no return value.
    private static readonly Type? _VoidTaskResultType = Task.CompletedTask.GetType().IsGenericType
        ? Task.CompletedTask.GetType().GetGenericArguments()[0]
        : null;

    /// <summary>
    /// Gets the result of a <see cref="Task"/> if available, or <see langword="null"/> otherwise.
    /// </summary>
    /// <param name="task">The input <see cref="Task"/> instance to get the result for.</param>
    /// <returns>The result of <paramref name="task"/> if completed successfully, or <see langword="default"/> otherwise.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="task"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// This method does not block if <paramref name="task"/> has not completed yet. Furthermore, it is not generic
    /// and uses reflection to access the <see cref="Task{TResult}.Result"/> property and boxes the result if it's
    /// a value type, which adds overhead. It should only be used when using generics is not possible.
    /// </remarks>
    [RequiresUnreferencedCode(
        "This method uses reflection to try to access the Task<T>.Result property of the input Task instance."
    )]
    public static object? GetResultOrDefault(this Task task)
    {
        _ = Argument.IsNotNull(task);

        // Check if the instance is a completed Task
        if (task.Status is not TaskStatus.RanToCompletion)
        {
            return null;
        }

        if (task == Task.CompletedTask)
        {
            return null;
        }

        var propertyInfo = task.GetType().GetProperty("Result");

        if (
            propertyInfo is null
            || propertyInfo.PropertyType == _VoidTaskResultType
            || string.Equals(
                propertyInfo.PropertyType.FullName,
                "System.Threading.Tasks.VoidTaskResult",
                StringComparison.Ordinal
            )
        )
        {
            return null;
        }

        return propertyInfo.GetValue(task);
    }

    #endregion

    #region Run Delayed and When All Bounded

    extension(Task)
    {
        /// <summary>Schedules <paramref name="action"/> to run on the thread pool after waiting for <paramref name="delay"/>.</summary>
        /// <param name="delay">The time to wait before invoking <paramref name="action"/>.</param>
        /// <param name="action">The asynchronous work to run after the delay, passed the <paramref name="cancellationToken"/>.</param>
        /// <param name="timeProvider">The time provider used to schedule the delay; defaults to <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
        /// <param name="cancellationToken">A token that cancels both the delay and the scheduled work.</param>
        /// <returns>A task that completes once <paramref name="action"/> has finished running after the delay.</returns>
        /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="delay"/> is not positive.</exception>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="action"/> is <see langword="null"/>.</exception>
        /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled before or during the delay.</exception>
        public static Task DelayedAsync(
            TimeSpan delay,
            Func<CancellationToken, Task> action,
            TimeProvider? timeProvider = null,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsPositive(delay);
            Argument.IsNotNull(action);

            timeProvider ??= TimeProvider.System;

            // Validate/cancel synchronously on the caller (as before Task.Run wrapped this), so an
            // already-cancelled token surfaces a synchronous OperationCanceledException, not a faulted task.
            cancellationToken.ThrowIfCancellationRequested();

            // No Task.Run hop needed: awaiting timeProvider.Delay yields, and ConfigureAwait(false) resumes the
            // action on the thread pool. Argument.IsPositive guarantees delay > 0, so the await always runs.
            return delayedAsync(delay, action, timeProvider, cancellationToken);

            static async Task delayedAsync(
                TimeSpan delay,
                Func<CancellationToken, Task> action,
                TimeProvider timeProvider,
                CancellationToken cancellationToken
            )
            {
                await timeProvider.Delay(delay, cancellationToken).ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();

                await action(cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Starts every operation in <paramref name="operations"/> with at most <paramref name="maxConcurrency"/> in
        /// flight and returns their results in input order. Unlike <see cref="Task.WhenAll(IEnumerable{Task})"/> over
        /// pre-started tasks, a large batch does not put every call on the wire at once.
        /// </summary>
        /// <typeparam name="T">The result type of each operation.</typeparam>
        /// <param name="operations">The operations to start; each is invoked exactly once, in order, as a slot frees.</param>
        /// <param name="maxConcurrency">The maximum number of operations running at the same time.</param>
        /// <returns>
        /// A task whose result holds each operation's result at its input index. Every operation runs to completion
        /// even when another fails, and the first failure surfaces afterwards, as <see cref="Task.WhenAll(Task[])"/> does.
        /// </returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="operations"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="maxConcurrency"/> is not positive.</exception>
        public static async Task<T[]> WhenAllBoundedAsync<T>(
            IReadOnlyList<Func<Task<T>>> operations,
            int maxConcurrency
        )
        {
            Argument.IsNotNull(operations);
            Argument.IsPositive(maxConcurrency);

            if (operations.Count <= maxConcurrency)
            {
                // Nothing to throttle: start them all and skip the semaphore. Capture synchronous factory throws as
                // faulted tasks so every remaining operation still runs and already-started tasks are awaited.
                var all = new Task<T>[operations.Count];

                for (var i = 0; i < all.Length; i++)
                {
                    try
                    {
                        all[i] = operations[i]();
                    }
                    catch (Exception ex)
                    {
                        all[i] = Task.FromException<T>(ex);
                    }
                }

                return await Task.WhenAll(all).ConfigureAwait(false);
            }

            using var gate = new SemaphoreSlim(maxConcurrency);
            var tasks = new Task<T>[operations.Count];

            for (var i = 0; i < tasks.Length; i++)
            {
#pragma warning disable CA2025 // False positive: Task.WhenAll below completes every task before gate is disposed.
                tasks[i] = runAsync(operations[i], gate);
#pragma warning restore CA2025
            }

            return await Task.WhenAll(tasks).ConfigureAwait(false);

            static async Task<T> runAsync(Func<Task<T>> operation, SemaphoreSlim gate)
            {
                await gate.WaitAsync().ConfigureAwait(false);

                try
                {
                    return await operation().ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            }
        }
    }

    #endregion
}
