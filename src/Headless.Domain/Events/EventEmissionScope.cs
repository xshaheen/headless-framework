// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Threading;

namespace Headless.Domain;

/// <summary>Provides nestable asynchronous-flow-local business lineage.</summary>
/// <remarks>
/// Disposing a scope ends it in every task it started, and makes the nearest enclosing scope that is still open current
/// again. Scopes may be disposed in any order: disposing an outer scope first leaves an inner one current.
/// </remarks>
[PublicAPI]
public sealed class EventEmissionScope : IDisposable
{
    private static readonly AmbientValue<EventEmissionContext> _Current = new();
    private readonly IDisposable _frame;

    private EventEmissionScope(EventEmissionContext context)
    {
        _frame = _Current.Push(Argument.IsNotNull(context));
    }

    /// <summary>Gets the current immutable business lineage, or <see langword="null"/> outside an active scope.</summary>
    public static EventEmissionContext? Current => _Current.Current;

    /// <summary>Establishes the parent lineage for newly raised occurrences in this asynchronous flow.</summary>
    /// <param name="context">The event emission context.</param>
    /// <returns>A new <see cref="EventEmissionScope"/> instance.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    public static EventEmissionScope Begin(EventEmissionContext context) => new(context);

    /// <summary>Establishes an existing occurrence as the immediate cause of subsequent emissions.</summary>
    /// <typeparam name="TPayload">The event payload type.</typeparam>
    /// <param name="parent">The parent event context.</param>
    /// <returns>A new <see cref="EventEmissionScope"/> instance.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="parent"/> is <see langword="null"/>.</exception>
    public static EventEmissionScope Begin<TPayload>(EventContext<TPayload> parent)
        where TPayload : class
    {
        Argument.IsNotNull(parent);
        return new(new(parent.CorrelationId, parent.EventId, parent.TenantId));
    }

    /// <summary>Ends the scope. Disposing it again does nothing.</summary>
    public void Dispose() => _frame.Dispose();
}
