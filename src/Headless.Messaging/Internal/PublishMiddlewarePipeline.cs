// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Headless.Messaging.Internal;

internal sealed class PublishMiddlewarePipeline(
    IServiceProvider serviceProvider,
    IMiddlewareDescriptorRegistry? descriptorRegistry = null,
    ILogger<PublishMiddlewarePipeline>? logger = null
) : IPublishMiddlewarePipeline
{
    // Cache the tracked-type HashSet per (registry, direction). The registry instance is stable for
    // the application's lifetime, so we never recompute the set on the hot publish path.
    private static readonly ConditionalWeakTable<
        IMiddlewareDescriptorRegistry,
        ConcurrentDictionary<MiddlewareDirection, HashSet<Type>>
    > _TrackedTypesByRegistry = [];

    private readonly IServiceProvider _serviceProvider = Argument.IsNotNull(serviceProvider);

    // Registration existence is fixed once the container is built, so cache per closed context type whether any
    // direct middleware is registered at all and skip the scoped GetServices + array build on the (common)
    // zero-middleware publish path. A null probe (non-conforming container) always takes the slow path.
    private readonly IServiceProviderIsService? _serviceProbe = serviceProvider.GetService<IServiceProviderIsService>();
    private readonly ConcurrentDictionary<Type, bool> _hasDirectMiddleware = new();
    private readonly ConcurrentDictionary<Type, bool> _hasUntrackedDirectMiddleware = new();

    public async Task ExecuteAsync<T>(
        string messageName,
        T? content,
        MessageLane lane,
        MessageOptions? options,
        DeliveryDecision decision,
        Func<MessageOptions?, CancellationToken, Task> innerPublish,
        CancellationToken cancellationToken = default
    )
        where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();

        await _ExecuteAsync(
                _CreateContext(messageName, content, lane, options, decision, cancellationToken),
                innerPublish
            )
            .ConfigureAwait(false);
    }

    public async ValueTask<bool> HasBatchUnsafeMiddlewareAsync<T>(
        string messageName,
        T? content,
        MessageLane lane,
        MessageOptions? options,
        DeliveryDecision decision
    )
        where T : class
    {
        if (_serviceProbe is null)
        {
            return true;
        }

        var context = _CreateContext(messageName, content, lane, options, decision, CancellationToken.None);

        if (
            descriptorRegistry?.TryGetPublishDescriptors(context.MessageType, context.Lane, out var descriptors) == true
        )
        {
            foreach (var descriptor in descriptors)
            {
                if (!descriptor.IsBatchSafe)
                {
                    return true;
                }
            }
        }

        return _HasDirectMiddleware(context) && await _HasUntrackedDirectMiddlewareAsync(context).ConfigureAwait(false);
    }

    private static PublishContext _CreateContext<T>(
        string messageName,
        T? content,
        MessageLane lane,
        MessageOptions? options,
        DeliveryDecision decision,
        CancellationToken cancellationToken
    )
        where T : class
    {
        // A callback response names its declared contract through the options; the handle was captured from
        // SetResponse's type argument, so the declared type's typed context is built without reflection.
        return options?.MessageType is { } declaredMessageType && declaredMessageType.Type != typeof(T)
            ? declaredMessageType.Accept(
                new DeclaredContextFactory(messageName, content, lane, options, decision, cancellationToken)
            )
            : new PublishContext<T>(messageName, content, lane, options, decision, cancellationToken);
    }

    private async Task _ExecuteAsync(
        PublishContext context,
        Func<MessageOptions?, CancellationToken, Task> innerPublish
    )
    {
        // Zero-middleware fast path. The scope below exists solely to resolve middleware — nothing in the
        // inner publish ring reads from it — so when the container proves no middleware is registered for
        // this context there is nothing to scope, chain, or track completion around beyond the inner call.
        if (_HasNoMiddleware(context))
        {
            await innerPublish(context.Options, context.CancellationToken).ConfigureAwait(false);
            _MarkCompleted(context);

            return;
        }

        await using var scope = _serviceProvider.CreateAsyncScope();
        var middleware = _ResolveMiddleware(scope.ServiceProvider, context);

        // Inner-ring completion flag, hoisted into a single StrongBox so the per-middleware wiring below
        // captures one loop-invariant reference instead of allocating a fresh `() => innerRingCompleted`
        // delegate for every middleware in the chain. This flag is intentionally distinct from
        // context.IsCompleted: it tracks whether the innermost publish actually ran, whereas a
        // short-circuiting middleware can mark the context completed without the inner ring executing.
        var innerRingCompleted = new StrongBox<bool>(value: false);

        PublishNext next = async token =>
        {
            await innerPublish(context.Options, token).ConfigureAwait(false);
            innerRingCompleted.Value = true;
            _MarkCompleted(context);
        };

        for (var i = middleware.Length - 1; i >= 0; i--)
        {
            var current = middleware[i];
            var innerNext = next;
            next = token => _InvokeAsync(current, context, innerNext, innerRingCompleted, token);
        }

        await next(context.CancellationToken).ConfigureAwait(false);
    }

    private async ValueTask _InvokeAsync(
        object middleware,
        PublishContext context,
        PublishNext innerNext,
        StrongBox<bool> innerRingCompleted,
        CancellationToken cancellationToken
    )
    {
        // The context always names the token of the code that reads it, so each ring puts back its caller's.
        var callerToken = context.CancellationToken;
        context.CancellationToken = cancellationToken;

        try
        {
            await _InvokeMiddlewareAsync(middleware, context, innerNext, cancellationToken).ConfigureAwait(false);
            _MarkCompleted(context);
        }
        catch (Exception ex) when (innerRingCompleted.Value)
        {
            logger?.PublishPostSuccessMiddlewareFailed(ex, middleware.GetType().FullName ?? middleware.GetType().Name);
            return;
        }
        catch (Exception ex) when (_ShouldRethrowOce(ex, cancellationToken))
        {
            if (ex is OperationCanceledException)
            {
                throw;
            }

            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        finally
        {
            context.CancellationToken = callerToken;
        }

        if (!innerRingCompleted.Value)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private static ValueTask _InvokeMiddlewareAsync(
        object middleware,
        PublishContext context,
        PublishNext next,
        CancellationToken cancellationToken
    )
    {
        return middleware is IPublishMiddleware<PublishContext> busMiddleware
            ? busMiddleware.InvokeAsync(context, next, cancellationToken)
            : context.InvokeTypedMiddlewareAsync(middleware, next, cancellationToken);
    }

    /// <summary>
    /// Proves that <see cref="_ResolveMiddleware"/> would return an empty set without opening a scope.
    /// A null probe (non-conforming container) cannot prove absence, so it always takes the slow path.
    /// </summary>
    private bool _HasNoMiddleware(PublishContext context)
    {
        if (_serviceProbe is null)
        {
            return false;
        }

        if (_HasDirectMiddleware(context))
        {
            return false;
        }

        return descriptorRegistry?.TryGetPublishDescriptors(context.MessageType, context.Lane, out _) != true;
    }

    private object[] _ResolveMiddleware(IServiceProvider provider, PublishContext context)
    {
        var directMiddleware = _ResolveDirectMiddleware(provider, context);

        if (descriptorRegistry is null)
        {
            return directMiddleware;
        }

        if (descriptorRegistry.TryGetPublishDescriptors(context.MessageType, context.Lane, out var descriptors))
        {
            return
            [
                .. MiddlewareDescriptorResolver.Resolve(provider, descriptors),
                .. _GetUntrackedDirectMiddleware(directMiddleware, MiddlewareDirection.Publish),
            ];
        }

        // A lane with no descriptors still runs middleware registered straight into DI, but never middleware the
        // builder registered for the other lane: the registry is the only source of lane membership for those types.
        // Most hosts have nothing registered straight into DI, so skip the filter and its allocation for them.
        return directMiddleware.Length == 0
            ? directMiddleware
            : [.. _GetUntrackedDirectMiddleware(directMiddleware, MiddlewareDirection.Publish)];
    }

    private object[] _ResolveDirectMiddleware(IServiceProvider provider, PublishContext context)
    {
        if (_serviceProbe is not null && !_HasDirectMiddleware(context))
        {
            return [];
        }

        var busMiddleware = provider.GetServices<IPublishMiddleware<PublishContext>>().Cast<object>();
        var typedMiddleware = provider
            .GetServices(context.TypedMiddlewareServiceType)
            .Where(static middleware => middleware is not null)
            .Cast<object>();

        return [.. busMiddleware, .. typedMiddleware];
    }

    // Keyed by the typed middleware service type, which is one per closed context type.
    private bool _HasDirectMiddleware(PublishContext context)
    {
        return _hasDirectMiddleware.GetOrAdd(
            context.TypedMiddlewareServiceType,
            static (serviceType, self) => self._HasAnyDirectMiddleware(serviceType),
            this
        );
    }

    private bool _HasAnyDirectMiddleware(Type typedServiceType)
    {
        return _serviceProbe!.IsService(typeof(IPublishMiddleware<PublishContext>))
            || _serviceProbe.IsService(typedServiceType);
    }

    // The builder registers its middleware straight into DI too, so the probe cannot tell it from middleware an app
    // added there, which never carries the batch-safe marker. Only resolving the services tells them apart; the
    // registrations are fixed once the container is built, so this resolves once per closed context type.
    private async ValueTask<bool> _HasUntrackedDirectMiddlewareAsync(PublishContext context)
    {
        if (_hasUntrackedDirectMiddleware.TryGetValue(context.TypedMiddlewareServiceType, out var cached))
        {
            return cached;
        }

        await using var scope = _serviceProvider.CreateAsyncScope();
        var directMiddleware = _ResolveDirectMiddleware(scope.ServiceProvider, context);
        var hasUntracked = descriptorRegistry is null
            ? directMiddleware.Length > 0
            : _GetUntrackedDirectMiddleware(directMiddleware, MiddlewareDirection.Publish).Any();

        return _hasUntrackedDirectMiddleware.GetOrAdd(context.TypedMiddlewareServiceType, hasUntracked);
    }

    private IEnumerable<object> _GetUntrackedDirectMiddleware(
        IEnumerable<object> middleware,
        MiddlewareDirection direction
    )
    {
        var perDirection = _TrackedTypesByRegistry.GetValue(descriptorRegistry!, static _ => new());
        var trackedTypes = perDirection.GetOrAdd(
            direction,
            (dir, registry) =>
                [
                    .. registry
                        .Descriptors.Where(descriptor => descriptor.Direction == dir)
                        .Select(descriptor => descriptor.MiddlewareType),
                ],
            descriptorRegistry!
        );

        return middleware.Where(current => !trackedTypes.Contains(current.GetType()));
    }

    private static bool _ShouldRethrowOce(Exception exception, CancellationToken cancellationToken)
    {
        if (
            exception is OperationCanceledException operationCanceledException
            && operationCanceledException.CancellationToken == cancellationToken
        )
        {
            return true;
        }

        if (exception is AggregateException aggregateException)
        {
            return aggregateException.InnerExceptions.Any(inner => _ShouldRethrowOce(inner, cancellationToken));
        }

        return false;
    }

    private static void _MarkCompleted(PublishContext context)
    {
        if (context is ICompletablePublishContext completableContext)
        {
            completableContext.MarkCompleted();
        }
    }

    // Builds the publish context of a declared contract that differs from the publish call's type argument. A null
    // payload of a value-type contract cannot reach here: the handle only captures reference types.
    private sealed class DeclaredContextFactory(
        string messageName,
        object? content,
        MessageLane lane,
        MessageOptions? options,
        DeliveryDecision decision,
        CancellationToken cancellationToken
    ) : IMessageTypeVisitor<PublishContext>
    {
        public PublishContext Visit<TMessage>()
            where TMessage : class
        {
            return new PublishContext<TMessage>(
                messageName,
                (TMessage?)content,
                content?.GetType() ?? typeof(TMessage),
                lane,
                options,
                decision,
                deliveryFrozen: true,
                cancellationToken
            );
        }
    }
}

internal interface IPublishMiddlewarePipeline
{
    Task ExecuteAsync<T>(
        string messageName,
        T? content,
        MessageLane lane,
        MessageOptions? options,
        DeliveryDecision decision,
        Func<MessageOptions?, CancellationToken, Task> innerPublish,
        CancellationToken cancellationToken = default
    )
        where T : class;

    /// <summary>
    /// Whether <see cref="ExecuteAsync{T}" /> with these arguments would run publish middleware that may need the
    /// publish's own row stored by the time its next step returns, so an outbox store batch must not hold that row.
    /// Middleware marked <see cref="IBatchSafePublishMiddleware" /> does not count. An implementation that cannot tell
    /// answers <see langword="true" />.
    /// </summary>
    ValueTask<bool> HasBatchUnsafeMiddlewareAsync<T>(
        string messageName,
        T? content,
        MessageLane lane,
        MessageOptions? options,
        DeliveryDecision decision
    )
        where T : class;
}
