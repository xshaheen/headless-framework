// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using Headless.Messaging;

namespace Headless.EntityFramework;

/// <summary>
/// Caches per-runtime-type compiled invokers that bridge a runtime-typed integration payload to the generic publish of a
/// store batch. Each concrete event type must be dispatched through its own closed generic method; compiling the call
/// once per type avoids per-publish reflection cost (prior art: the messaging consume pipeline).
/// </summary>
internal sealed class IntegrationEventPublishInvokerCache
{
    private static readonly MethodInfo _GenericPublishAsync = typeof(IOutboxStoreBatch).GetMethod(
        nameof(IOutboxStoreBatch.PublishAsync),
        BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
    )!;

    private readonly ConcurrentDictionary<
        Type,
        Func<IOutboxStoreBatch, object, OutboxOptions, CancellationToken, Task>
    > _invokers = new();

    /// <exception cref="InvalidOperationException">The event is a struct, which no topic can carry.</exception>
    public Func<IOutboxStoreBatch, object, OutboxOptions, CancellationToken, Task> GetInvoker(Type eventType)
    {
        return _invokers.GetOrAdd(eventType, static type => _CreateInvoker(type));
    }

    private static Func<IOutboxStoreBatch, object, OutboxOptions, CancellationToken, Task> _CreateInvoker(
        Type eventType
    )
    {
        if (eventType.IsValueType)
        {
            throw new InvalidOperationException(
                $"{eventType.FullName ?? eventType.Name} was raised as an integration event, but it is a struct, and a "
                    + "topic carries a class. Declare the event as a class or a record."
            );
        }

        var batch = Expression.Parameter(typeof(IOutboxStoreBatch), "batch");
        var integrationEvent = Expression.Parameter(typeof(object), "integrationEvent");
        var options = Expression.Parameter(typeof(OutboxOptions), "options");
        var cancellationToken = Expression.Parameter(typeof(CancellationToken), "cancellationToken");

        // Keep concrete contract resolution while supplying the emission snapshot for each individual publish.
        var call = Expression.Call(
            batch,
            _GenericPublishAsync.MakeGenericMethod(eventType),
            Expression.Convert(integrationEvent, eventType),
            options,
            cancellationToken
        );

        return Expression
            .Lambda<Func<IOutboxStoreBatch, object, OutboxOptions, CancellationToken, Task>>(
                call,
                batch,
                integrationEvent,
                options,
                cancellationToken
            )
            .Compile();
    }
}
