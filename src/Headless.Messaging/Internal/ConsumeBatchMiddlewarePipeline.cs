// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Messaging.Internal;

internal sealed class ConsumeBatchMiddlewarePipeline(IServiceProvider provider) : IConsumeBatchMiddlewarePipeline
{
    private readonly IMiddlewareDescriptorRegistry? _middlewareRegistry =
        provider.GetService<IMiddlewareDescriptorRegistry>();

    public async Task<Result> ExecuteAsync(ConsumeBatchExecution execution, CancellationToken cancellationToken)
    {
        var descriptor = execution.Descriptor;
        var batch = execution.Batch;
        var services = execution.Services;
        var binding = descriptor.MessageBinding
            ?? throw new InvalidOperationException(
                $"Batch consumer {descriptor.ConsumerType.FullName ?? descriptor.ConsumerType.Name} of message "
                    + $"'{descriptor.MessageName}' declares no message type."
            );
        var dispatch = descriptor.BatchDispatch
            ?? throw new InvalidOperationException(
                $"Consumer {descriptor.ConsumerType.FullName ?? descriptor.ConsumerType.Name} does not consume in batches."
            );

        ConsumeNext next = token => _DispatchAsync(dispatch, services, batch, token);
        var middleware = _ResolveBatchMiddleware(services, descriptor, binding);
        for (var i = middleware.Count - 1; i >= 0; i--)
        {
            var current = middleware[i];
            var innerNext = next;
            next = current is IConsumeBatchMiddleware<ConsumeBatchContext> laneWide
                ? token => laneWide.InvokeAsync(batch, innerNext, token)
                : token => binding.InvokeBatchMiddlewareAsync(current, batch, innerNext, token);
        }

        try
        {
            return await next(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // A late Fail must not change an outcome the host is about to settle.
            batch.Seal();
        }
    }

    // Each message's own context names the token the handler got, as it does for a consumer of single messages.
    private static ValueTask<Result> _DispatchAsync(
        MessageConsumerBatchDispatch dispatch,
        IServiceProvider services,
        ConsumeBatchContext batch,
        CancellationToken cancellationToken
    )
    {
        foreach (var message in batch.Messages)
        {
            message.CancellationToken = cancellationToken;
        }

        return dispatch(services, batch, cancellationToken);
    }

    /// <summary>
    /// Lane-wide batch middleware, then the ones registered for the message type, then the ones tuned onto this
    /// consumer, each resolved from the attempt's scope.
    /// </summary>
    private List<object> _ResolveBatchMiddleware(
        IServiceProvider services,
        ConsumerExecutorDescriptor descriptor,
        ConsumeMessageBinding binding
    )
    {
        var middleware =
            _middlewareRegistry is not null
            && _middlewareRegistry.TryGetConsumeBatchDescriptors(
                binding.MessageType,
                descriptor.Lane,
                out var descriptors
            )
                ? MiddlewareDescriptorResolver.Resolve(services, descriptors)
                : [];

        foreach (var tuned in descriptor.BatchMiddleware)
        {
            middleware.Add(services.GetRequiredService(tuned));
        }

        return middleware;
    }
}

/// <summary>Runs the batch middleware and the handler of a batch consumer once over a batch.</summary>
/// <remarks>
/// The batch executor owns everything around the call (leases, transaction, settlement, telemetry); this is only the
/// consumer code, so a decorator sees each handler call and its outcome the way the single-message consume pipeline
/// shows one message's.
/// </remarks>
internal interface IConsumeBatchMiddlewarePipeline
{
    /// <summary>
    /// Runs the lane-wide batch middleware, the ones registered for the message type, the ones tuned onto the consumer,
    /// then the handler, and seals the batch once the handler returned or threw.
    /// </summary>
    /// <param name="execution">The batch to run.</param>
    /// <param name="cancellationToken">The attempt's consume token.</param>
    /// <returns>The outcome of the outermost middleware, or of the handler when there is none.</returns>
    /// <exception cref="Exception">Whatever the middleware or the handler threw, unwrapped.</exception>
    Task<Result> ExecuteAsync(ConsumeBatchExecution execution, CancellationToken cancellationToken);
}
