// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Reliability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Headless.Messaging.Internal;

/// <summary>
/// Default <see cref="IConsumerServiceSelector"/> that discovers <see cref="IConsume{TMessage}"/> registrations
/// and matches incoming message names against them by exact name (case-insensitive).
/// </summary>
internal sealed class ConsumerServiceSelector(IServiceProvider serviceProvider) : IConsumerServiceSelector
{
    private readonly ILogger<ConsumerServiceSelector> _logger = serviceProvider.GetRequiredService<
        ILogger<ConsumerServiceSelector>
    >();

    private readonly IRuntimeConsumerRegistry _runtimeConsumerRegistry =
        serviceProvider.GetService<IRuntimeConsumerRegistry>() ?? EmptyRuntimeConsumerRegistry.Instance;

    public void Invalidate()
    {
        // Exact matching holds no cache; the interface method stays for custom selectors that do.
    }

    public IReadOnlyList<ConsumerExecutorDescriptor> SelectCandidates()
    {
        var executorDescriptorList = new List<ConsumerExecutorDescriptor>();

        executorDescriptorList.AddRange(_FindConsumersFromInterfaceTypes(serviceProvider));
        executorDescriptorList.AddRange(_runtimeConsumerRegistry.GetDescriptors());

        return executorDescriptorList.Distinct(new ConsumerExecutorDescriptorComparer(_logger)).ToList();
    }

    public ConsumerExecutorDescriptor? SelectBestCandidate(
        string key,
        IReadOnlyList<ConsumerExecutorDescriptor> candidates
    )
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        return _MatchUsingName(key, candidates);
    }

    private static List<ConsumerExecutorDescriptor> _FindConsumersFromInterfaceTypes(IServiceProvider provider)
    {
        // Get registered consumers from the ConsumerRegistry
        var registry = provider.GetService<ConsumerRegistry>();

        // If no registry was registered, there are no consumers to select.
        if (registry == null)
        {
            return [];
        }

        var ownership = provider.GetRequiredService<IConsumerHostOwnership>();
        var results = new List<ConsumerExecutorDescriptor>();
        var metadata = registry.GetAll();

        foreach (var consumer in metadata)
        {
            // ConsumeOnly narrows what this host consumes, not what it registers: a filtered-out consumer gets no
            // client here, while its messages stay publishable.
            if (!ownership.Starts(consumer))
            {
                continue;
            }

            var descriptor = new ConsumerExecutorDescriptor
            {
                ConsumerType = consumer.ConsumerType,
                MethodName = consumer.IsResponder ? nameof(IRespond<,>.RespondAsync) : nameof(IConsume<>.ConsumeAsync),
                MessageType = consumer.MessageType,
                MessageBinding = consumer.MessageBinding,
                MessageName = consumer.MessageName,
                SubscriptionName = consumer.SubscriptionName,
                Concurrency = consumer.Concurrency,
                ConsumerIdentity = consumer.ConsumerIdentity,
                MessageContractVersion = consumer.MessageContractVersion,
                InboxRetention = consumer.InboxRetention,
                Lane = consumer.Lane,
                EveryInstance = consumer.EveryInstance,
                Dispatch = consumer.Dispatch,
                BatchDispatch = consumer.BatchDispatch,
                BatchMaxSize = consumer.BatchMaxSize,
                BatchMaxWait = consumer.BatchMaxWait,
                Intake = consumer.Intake,
                OnSubscriptionEstablished = consumer.OnSubscriptionEstablished,
                ResponseType = consumer.ResponseType,
                Middleware = consumer.Middleware,
                BatchMiddleware = consumer.BatchMiddleware,
                RateLimit = consumer.RateLimit,
                Sequential = consumer.Sequential,
                KeyFailure = consumer.KeyFailure,
                Rehearse = consumer.Rehearse,
                TransportName = consumer.TransportName,
                // The registry resolves a policy for every competing consumer; an every-instance one never retries.
                FailurePolicy = consumer.FailurePolicy ?? FailurePolicyDefinition.None,
            };

            results.Add(descriptor);
        }

        return results;
    }

    private static ConsumerExecutorDescriptor? _MatchUsingName(
        string key,
        IReadOnlyList<ConsumerExecutorDescriptor> executeDescriptor
    )
    {
        Argument.IsNotNull(key);

        // Indexed scan instead of FirstOrDefault(closure): same first-match semantics with no per-message
        // closure + iterator allocation (this runs per transport-dispatched message).
        for (var i = 0; i < executeDescriptor.Count; i++)
        {
            var descriptor = executeDescriptor[i];

            if (descriptor.MessageName.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                return descriptor;
            }
        }

        return null;
    }
}
