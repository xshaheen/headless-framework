// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Headless.Checks;
using Headless.Primitives.Internal;

namespace Headless.Primitives;

/// <summary>An asynchronous, cancellable event handler.</summary>
/// <typeparam name="TEvent">The type of event arguments.</typeparam>
/// <param name="sender">The source of the event.</param>
/// <param name="eventArgs">The event data.</param>
/// <param name="cancellationToken">A token observed while the handler runs.</param>
public delegate ValueTask AsyncEventHandler<in TEvent>(
    object sender,
    TEvent eventArgs,
    CancellationToken cancellationToken
)
    where TEvent : EventArgs;

/// <summary>Represents an asynchronous event that can have multiple handlers.</summary>
/// <typeparam name="TEvent">The type of event arguments.</typeparam>
/// <remarks>
/// Unlike a delegate <see langword="event"/>, this invokes its handlers asynchronously (each may return a <see cref="ValueTask"/>),
/// optionally in parallel, and supports both asynchronous and synchronous handlers. Subscriptions are identified by the
/// returned <see cref="IDisposable"/> (registration identity), so the same delegate can be added more than once and each
/// registration removed independently. It also implements <see cref="IObservable{T}"/>.
/// </remarks>
public interface IAsyncEvent<TEvent> : IObservable<TEvent>
    where TEvent : EventArgs
{
    /// <summary>Indicates whether handlers are invoked in parallel (see <see cref="InvokeAsync"/>).</summary>
    bool ParallelInvoke { get; }

    /// <summary>Indicates whether the event currently has any handlers. Thread-safe.</summary>
    bool HasHandlers { get; }

    /// <summary>Adds an asynchronous handler that receives the event args and a cancellation token.</summary>
    /// <param name="callback">The handler to add.</param>
    /// <returns>An <see cref="IDisposable"/> that removes this specific registration when disposed.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="callback"/> is <see langword="null"/>.</exception>
    [OverloadResolutionPriority(2)] // A method passed by name can also have a one-parameter form; keep its token.
    IDisposable AddHandler(Func<TEvent, CancellationToken, ValueTask> callback);

    /// <summary>Adds an asynchronous handler that receives the event args.</summary>
    /// <param name="callback">The handler to add.</param>
    /// <returns>An <see cref="IDisposable"/> that removes this specific registration when disposed.</returns>
    /// <remarks>
    /// The event awaits the handler, and its exception reaches the caller as <see cref="InvokeAsync"/> and
    /// <see cref="SafeInvokeAsync"/> describe. An <see langword="async"/> lambda with one parameter and no return value
    /// binds to this overload.
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="callback"/> is <see langword="null"/>.</exception>
    [OverloadResolutionPriority(1)] // An async lambda converts to the Task and the ValueTask overload alike.
    IDisposable AddHandler(Func<TEvent, ValueTask> callback)
    {
        Argument.IsNotNull(callback);

        return AddHandler((args, _) => callback(args));
    }

    /// <summary>Adds an asynchronous handler that receives the event args and returns a <see cref="Task"/>.</summary>
    /// <param name="callback">
    /// The handler to add. A <see langword="null"/> task, as <c>args =&gt; service?.RunAsync(args)</c> returns when the
    /// service is missing, counts as completed.
    /// </param>
    /// <returns>An <see cref="IDisposable"/> that removes this specific registration when disposed.</returns>
    /// <remarks>
    /// The event awaits the handler, and its exception reaches the caller as <see cref="InvokeAsync"/> and
    /// <see cref="SafeInvokeAsync"/> describe. A discard, <c>args =&gt; _ = RunAsync(args)</c>, returns the task and is awaited
    /// too. To start work without awaiting it, use a block body, <c>args =&gt; { _ = RunAsync(args); }</c>, and let
    /// <c>RunAsync</c> handle its own exceptions.
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="callback"/> is <see langword="null"/>.</exception>
    IDisposable AddHandler(Func<TEvent, Task?> callback)
    {
        Argument.IsNotNull(callback);

        return AddHandler((args, _) => callback(args) is { } task ? new ValueTask(task) : default);
    }

    /// <summary>
    /// Adds an asynchronous handler that receives the event args and returns a <see cref="ValueTask{TResult}"/>.
    /// </summary>
    /// <typeparam name="TResult">The type of the result, which the event ignores.</typeparam>
    /// <param name="callback">The handler to add.</param>
    /// <returns>An <see cref="IDisposable"/> that removes this specific registration when disposed.</returns>
    /// <remarks>
    /// The event awaits the handler, and its exception reaches the caller as <see cref="InvokeAsync"/> and
    /// <see cref="SafeInvokeAsync"/> describe. A discard, <c>args =&gt; _ = RunAsync(args)</c>, returns the work and is awaited
    /// too. To start work without awaiting it, use a block body, <c>args =&gt; { _ = RunAsync(args).AsTask(); }</c>, and let
    /// <c>RunAsync</c> handle its own exceptions.
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="callback"/> is <see langword="null"/>.</exception>
    IDisposable AddHandler<TResult>(Func<TEvent, ValueTask<TResult>> callback)
    {
        Argument.IsNotNull(callback);

        return AddHandler(async (args, _) => await callback(args).ConfigureAwait(false));
    }

    /// <summary>Adds a synchronous handler that receives the event args.</summary>
    /// <param name="callback">The handler to add.</param>
    /// <returns>An <see cref="IDisposable"/> that removes this specific registration when disposed.</returns>
    /// <remarks>
    /// Two lambdas that start asynchronous work bind to this overload, so nothing awaits the work and its exception is lost:
    /// <c>args =&gt; service?.RunAsync(args)</c> when the method returns <see cref="ValueTask"/> or
    /// <see cref="ValueTask{TResult}"/>, and a call that ends in <c>.ConfigureAwait(false)</c>. Write such a handler as an
    /// <see langword="async"/> lambda that awaits the call.
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="callback"/> is <see langword="null"/>.</exception>
    IDisposable AddHandler(Action<TEvent> callback);

    /// <summary>Adds an asynchronous handler that also receives the sender.</summary>
    /// <param name="callback">The handler to add.</param>
    /// <returns>An <see cref="IDisposable"/> that removes this specific registration when disposed.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="callback"/> is <see langword="null"/>.</exception>
    [OverloadResolutionPriority(2)] // A method passed by name can also have a one-parameter form; keep its token.
    IDisposable AddHandler(AsyncEventHandler<TEvent> callback);

    /// <summary>
    /// Invokes every handler over an allocation-free snapshot of the current registrations and <b>propagates</b> handler
    /// exceptions to the caller.
    /// </summary>
    /// <remarks>
    /// Sequential (default): handlers run in order and the first exception stops the rest and propagates. Parallel
    /// (<see cref="ParallelInvoke"/>): handlers start together and their exceptions are aggregated. Use
    /// <see cref="SafeInvokeAsync"/> when one handler's failure must not affect the others or the caller.
    /// </remarks>
    ValueTask InvokeAsync(object sender, TEvent eventArgs, CancellationToken cancellationToken = default);

    /// <summary>
    /// Invokes <b>every</b> handler sequentially, isolating each handler's exception through <paramref name="onHandlerError"/>
    /// so one failing handler neither stops the others nor propagates to the caller.
    /// </summary>
    /// <param name="sender">The source of the event.</param>
    /// <param name="eventArgs">The event data.</param>
    /// <param name="onHandlerError">Invoked with each handler exception; must not throw.</param>
    /// <param name="cancellationToken">A token passed to each handler.</param>
    ValueTask SafeInvokeAsync(
        object sender,
        TEvent eventArgs,
        Action<Exception> onHandlerError,
        CancellationToken cancellationToken = default
    );

    /// <summary>Removes all handlers.</summary>
    void ClearHandlers();
}

/// <summary>The default <see cref="IAsyncEvent{TEvent}"/> implementation, backed by a copy-on-write registration array.</summary>
/// <typeparam name="TEvent">The type of event arguments.</typeparam>
/// <param name="parallelInvoke">Indicates whether <see cref="InvokeAsync"/> invokes handlers in parallel.</param>
public sealed class AsyncEvent<TEvent>(bool parallelInvoke = false) : IAsyncEvent<TEvent>
    where TEvent : EventArgs
{
    // Copy-on-write registration array: subscriptions are rare (mutations take the lock and swap a new array), while
    // invocation is a lock-free, allocation-free read of the current snapshot. `volatile` publishes the swap safely.
    private volatile Subscription[] _handlers = [];
    private readonly Lock _lock = new();

    /// <inheritdoc />
    public bool ParallelInvoke { get; } = parallelInvoke;

    /// <inheritdoc />
    public bool HasHandlers => _handlers.Length > 0;

    // CacheEventsHub uses this internal seam to bind a signal to the exact copy-on-write registration array visible at
    // emission time. Returning the array as an opaque object avoids both copying and boxing while letting its bounded
    // dispatcher store heterogeneous event types in one FIFO.
    internal object CaptureHandlerSnapshot() => _handlers;

    internal static bool IsEmptyHandlerSnapshot(object handlerSnapshot) =>
        ((Subscription[])handlerSnapshot).Length == 0;

    internal static ValueTask SafeInvokeHandlerSnapshotAsync(
        object handlerSnapshot,
        object sender,
        TEvent eventArgs,
        Action<Exception> onHandlerError,
        CancellationToken cancellationToken = default
    ) =>
        _SafeInvokeHandlerSnapshotAsync(
            (Subscription[])handlerSnapshot,
            sender,
            eventArgs,
            onHandlerError,
            cancellationToken
        );

    /// <inheritdoc />
    [OverloadResolutionPriority(2)] // The compiler reads the priority from the type the call goes through.
    public IDisposable AddHandler(AsyncEventHandler<TEvent> callback)
    {
        Argument.IsNotNull(callback);

        var subscription = new Subscription(this, callback);

        lock (_lock)
        {
            var current = _handlers;
            var updated = new Subscription[current.Length + 1];
            Array.Copy(current, updated, current.Length);
            updated[^1] = subscription;
            _handlers = updated;
        }

        return subscription;
    }

    /// <inheritdoc />
    [OverloadResolutionPriority(2)] // The compiler reads the priority from the type the call goes through.
    public IDisposable AddHandler(Func<TEvent, CancellationToken, ValueTask> callback)
    {
        Argument.IsNotNull(callback);

        return AddHandler((_, args, cancellationToken) => callback(args, cancellationToken));
    }

    /// <inheritdoc />
    [OverloadResolutionPriority(1)] // The compiler reads the priority from the type the call goes through.
    public IDisposable AddHandler(Func<TEvent, ValueTask> callback)
    {
        Argument.IsNotNull(callback);

        return AddHandler((_, args, _) => callback(args));
    }

    /// <inheritdoc />
    public IDisposable AddHandler(Func<TEvent, Task?> callback)
    {
        Argument.IsNotNull(callback);

        return AddHandler((_, args, _) => callback(args) is { } task ? new ValueTask(task) : default);
    }

    /// <inheritdoc />
    public IDisposable AddHandler<TResult>(Func<TEvent, ValueTask<TResult>> callback)
    {
        Argument.IsNotNull(callback);

        return AddHandler(async (_, args, _) => await callback(args).ConfigureAwait(false));
    }

    /// <inheritdoc />
    public IDisposable AddHandler(Action<TEvent> callback)
    {
        Argument.IsNotNull(callback);

        return AddHandler(
            (_, args, _) =>
            {
                callback(args);
                return default;
            }
        );
    }

    /// <inheritdoc />
    public ValueTask InvokeAsync(object sender, TEvent eventArgs, CancellationToken cancellationToken = default)
    {
        var handlers = _handlers;

        if (handlers.Length == 0)
        {
            return default;
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (handlers.Length == 1)
        {
            return handlers[0].Callback(sender, eventArgs, cancellationToken);
        }

        return ParallelInvoke
            ? _InvokeParallelAsync(handlers, sender, eventArgs, cancellationToken)
            : _InvokeSequentialAsync(handlers, sender, eventArgs, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask SafeInvokeAsync(
        object sender,
        TEvent eventArgs,
        Action<Exception> onHandlerError,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(onHandlerError);

        var handlers = _handlers;

        return handlers.Length == 0
            ? default
            : _SafeInvokeAsync(handlers, sender, eventArgs, onHandlerError, cancellationToken);
    }

    /// <inheritdoc />
    public IDisposable Subscribe(IObserver<TEvent> observer)
    {
        Argument.IsNotNull(observer);

        return AddHandler(
            (_, args, _) =>
            {
                observer.OnNext(args);
                return default;
            }
        );
    }

    /// <inheritdoc />
    public void ClearHandlers()
    {
        lock (_lock)
        {
            _handlers = [];
        }
    }

    private static async ValueTask _InvokeSequentialAsync(
        Subscription[] handlers,
        object sender,
        TEvent eventArgs,
        CancellationToken cancellationToken
    )
    {
        foreach (var handler in handlers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await handler.Callback(sender, eventArgs, cancellationToken).ConfigureAwait(false);
        }
    }

    private static ValueTask _InvokeParallelAsync(
        Subscription[] handlers,
        object sender,
        TEvent eventArgs,
        CancellationToken cancellationToken
    )
    {
        // Start every handler; collect only the ones that did not complete synchronously (or completed faulted). When
        // all completed successfully in-line there is nothing to await — no Task.WhenAll, no allocation.
        List<Task>? pending = null;

        foreach (var handler in handlers)
        {
            ValueTask task;

            try
            {
                task = handler.Callback(sender, eventArgs, cancellationToken);
            }
            catch (Exception exception)
            {
                (pending ??= []).Add(Task.FromException(exception));
                continue;
            }

            if (task.IsCompletedSuccessfully)
            {
                try
                {
                    // Consume synchronously completed ValueTasks so pooled IValueTaskSource instances reset/return.
#pragma warning disable CA1849 // False positive: guarded by IsCompletedSuccessfully so GetResult does not block.
                    task.GetAwaiter().GetResult();
#pragma warning restore CA1849
                }
                catch (Exception exception)
                {
                    (pending ??= []).Add(Task.FromException(exception));
                }

                continue;
            }

            (pending ??= []).Add(task.AsTask());
        }

        return pending is null ? default : new ValueTask(Task.WhenAll(pending).WithAggregatedExceptions());
    }

    private static async ValueTask _SafeInvokeHandlerSnapshotAsync(
        Subscription[] handlers,
        object sender,
        TEvent eventArgs,
        Action<Exception> onHandlerError,
        CancellationToken cancellationToken
    )
    {
        foreach (var handler in handlers)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await handler.Callback(sender, eventArgs, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                onHandlerError(exception);
            }
        }
    }

    private static async ValueTask _SafeInvokeAsync(
        Subscription[] handlers,
        object sender,
        TEvent eventArgs,
        Action<Exception> onHandlerError,
        CancellationToken cancellationToken
    )
    {
        foreach (var handler in handlers)
        {
            try
            {
                await handler.Callback(sender, eventArgs, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                onHandlerError(exception);
            }
        }
    }

    private void _Remove(Subscription subscription)
    {
        lock (_lock)
        {
            var current = _handlers;
            var index = Array.IndexOf(current, subscription);

            if (index < 0)
            {
                return;
            }

            if (current.Length == 1)
            {
                _handlers = [];
                return;
            }

            var updated = new Subscription[current.Length - 1];
            Array.Copy(current, 0, updated, 0, index);
            Array.Copy(current, index + 1, updated, index, current.Length - index - 1);
            _handlers = updated;
        }
    }

    // A single subscription is both the invocation-list entry (its identity distinguishes duplicate delegates) and the
    // IDisposable returned to the subscriber. Disposal is idempotent and thread-safe.
    private sealed class Subscription(AsyncEvent<TEvent> owner, AsyncEventHandler<TEvent> callback) : IDisposable
    {
        private AsyncEvent<TEvent>? _owner = owner;

        public AsyncEventHandler<TEvent> Callback { get; } = callback;

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, value: null)?._Remove(this);
        }
    }
}
