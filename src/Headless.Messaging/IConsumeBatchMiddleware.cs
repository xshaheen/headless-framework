// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Messaging;

/// <summary>
/// Defines a middleware component that wraps one call of an <see cref="IConsumeBatch{TMessage}"/> consumer.
/// </summary>
/// <typeparam name="TContext">
/// The batch context type this middleware handles. Use <see cref="ConsumeBatchContext"/> to intercept every batch or
/// <c>ConsumeBatchContext&lt;TMessage&gt;</c> to target a specific message type.
/// </typeparam>
/// <remarks>
/// Batch middleware runs once per batch, in priority order (lower value runs earlier), around the batch handler. Per-message
/// <see cref="IConsumeMiddleware{TContext}"/> never runs for a batch consumer, so a cross-cutting concern that must cover
/// batches too needs a batch middleware of its own. Calling the <c>next</c> delegate continues the pipeline; omitting it
/// short-circuits all subsequent middleware and the batch handler. Register via
/// <c>MessagingBuilder.AddBusConsumeBatchMiddleware&lt;T&gt;</c>, <c>AddQueueConsumeBatchMiddleware&lt;T&gt;</c>, or
/// <c>AddConsumeBatchMiddlewareFor&lt;TMiddleware, TMessage&gt;</c>.
/// </remarks>
public interface IConsumeBatchMiddleware<in TContext>
    where TContext : ConsumeBatchContext
{
    /// <summary>
    /// Invokes this middleware component, optionally advancing to the next middleware or the batch handler.
    /// </summary>
    /// <param name="context">The context of the batch being consumed.</param>
    /// <param name="next">A delegate that invokes the next component in the pipeline. Must be called to continue processing.</param>
    /// <param name="cancellationToken">The token to stop on. Pass it, or one linked to it, to <paramref name="next"/>.</param>
    /// <returns>
    /// The outcome of the batch, normally what <paramref name="next"/> returned. The outermost middleware's outcome decides
    /// how the batch is settled.
    /// </returns>
    ValueTask<Result> InvokeAsync(TContext context, ConsumeNext next, CancellationToken cancellationToken);
}
