// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Logging;

namespace Headless.Messaging.Internal;

internal sealed class RuntimeSubscriber(
    IRuntimeConsumerRegistry runtimeRegistry,
    MethodMatcherCache methodMatcherCache,
    IConsumerRegister consumerRegister,
    ILogger<RuntimeSubscriber> logger
) : IRuntimeSubscriber, IDisposable
{
    private readonly SemaphoreSlim _mutationLock = new(1, 1);

    public async ValueTask<RuntimeSubscriptionHandle> SubscribeAsync<TMessage>(
        Topic<TMessage> topic,
        RuntimeConsumeHandler<TMessage> handler,
        RuntimeSubscriptionOptions? options = null,
        CancellationToken cancellationToken = default
    )
        where TMessage : class
    {
        cancellationToken.ThrowIfCancellationRequested();

        await _mutationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The lock can be handed to a waiting call in the moment its token is cancelled.
            cancellationToken.ThrowIfCancellationRequested();

            var result = runtimeRegistry.Register(topic, handler, options);

            if (result.Status == RuntimeConsumerRegistrationStatus.Ignored)
            {
                return RuntimeSubscriptionHandle.Detached(
                    result.MessageName,
                    result.Identity,
                    result.HandlerId,
                    result.SubscriptionId
                );
            }

            methodMatcherCache.Invalidate();
            try
            {
                await consumerRegister.OnTopologyChangedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                runtimeRegistry.Rollback(result.SubscriptionId!, result.ReplacedRegistration);
                methodMatcherCache.Invalidate();

                try
                {
                    await consumerRegister.OnTopologyChangedAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception rollbackException)
                {
                    logger.RuntimeSubscriptionRollbackFailed(
                        rollbackException,
                        result.SubscriptionId,
                        result.MessageName,
                        result.Identity,
                        result.HandlerId
                    );
                }

                throw;
            }

            logger.RuntimeSubscriptionAttached(
                result.SubscriptionId,
                result.MessageName,
                result.Identity,
                result.HandlerId
            );

            return RuntimeSubscriptionHandle.Attached(
                result.SubscriptionId!,
                result.MessageName,
                result.Identity,
                result.HandlerId,
                async () => await UnsubscribeAsync(result.SubscriptionId!, CancellationToken.None).ConfigureAwait(false)
            );
        }
        finally
        {
            _mutationLock.Release();
        }
    }

    public async ValueTask<bool> UnsubscribeAsync(string subscriptionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        await _mutationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var removed = runtimeRegistry.Unregister(subscriptionId);
            if (!removed)
            {
                return false;
            }

            methodMatcherCache.Invalidate();
            // Once the registration is removed, stopping the broker client must complete even if the caller's token
            // cancels, so no client stays open pulling messages without a handler.
            await consumerRegister.OnTopologyChangedAsync(CancellationToken.None).ConfigureAwait(false);

            logger.RuntimeSubscriptionDetached(subscriptionId);
            return true;
        }
        finally
        {
            _mutationLock.Release();
        }
    }

    public void Dispose()
    {
        _mutationLock.Dispose();
    }
}

internal static partial class RuntimeSubscriberLog
{
    [LoggerMessage(
        EventId = 3100,
        Level = LogLevel.Information,
        Message = "Attached runtime subscription {SubscriptionId} for messageName {MessageName}, identity {Identity}, handler {HandlerId}."
    )]
    internal static partial void RuntimeSubscriptionAttached(
        this ILogger logger,
        string? subscriptionId,
        string messageName,
        string identity,
        string handlerId
    );

    [LoggerMessage(
        EventId = 3101,
        Level = LogLevel.Information,
        Message = "Detached runtime subscription {SubscriptionId}."
    )]
    internal static partial void RuntimeSubscriptionDetached(this ILogger logger, string subscriptionId);

    [LoggerMessage(
        EventId = 4163,
        Level = LogLevel.Error,
        Message = "Failed to roll back topology after runtime subscription {SubscriptionId} for messageName {MessageName}, identity {Identity}, handler {HandlerId} failed to attach."
    )]
    internal static partial void RuntimeSubscriptionRollbackFailed(
        this ILogger logger,
        Exception exception,
        string? subscriptionId,
        string messageName,
        string identity,
        string handlerId
    );
}
