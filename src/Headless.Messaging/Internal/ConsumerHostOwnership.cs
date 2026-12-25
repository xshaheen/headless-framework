// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Persistence;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.Internal;

internal sealed class ConsumerHostOwnership(
    ConsumerRegistry registry,
    IRuntimeConsumerRegistry runtimeConsumers,
    IOptions<MessagingOptions> options
) : IConsumerHostOwnership
{
    public bool Starts(ConsumerMetadata consumer) => registry.ConsumeFilter.Allows(consumer);

    public bool Runs(string consumerIdentity) => _GetRunIdentities().Contains(consumerIdentity, StringComparer.Ordinal);

    public ReceivedRetryFilter GetRetryFilter()
    {
        return new ReceivedRetryFilter
        {
            // In ordinal order, so a provider that binds the set as a query parameter sees a stable value.
            ConsumerIdentities =
            [
                .. _GetRunIdentities().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
            ],
            LimitsInboxRows = registry.ConsumeFilter.ConsumedIdentities is not null,
            MissingSubscriptionTimeout = options.Value.MissingSubscriptionTimeout,
        };
    }

    private IEnumerable<string> _GetRunIdentities()
    {
        var registered = registry
            .GetAll()
            .Where(consumer => !consumer.EveryInstance && Starts(consumer))
            .Select(static consumer => consumer.ConsumerIdentity);
        var attached = runtimeConsumers
            .GetDescriptors()
            .Where(static descriptor => !descriptor.EveryInstance)
            .Select(static descriptor => descriptor.ResolvedConsumerIdentity);

        return registered.Concat(attached);
    }
}

/// <summary>
/// Answers which consumers and durable identities this host runs. It is the one place <c>ConsumeOnly</c>, the
/// every-instance exemption, and the runtime subscriptions attached to the host combine, so starting consumer clients,
/// picking up received rows for retry, and putting back a row nobody here can run always agree.
/// </summary>
/// <remarks>
/// Every-instance consumers are never filtered: each process owns a subscription for per-process state such as a local
/// cache, so a host that skipped one would silently keep stale state. They store no rows, so they never add a retried
/// identity. <c>ConsumeOnly</c> never filters a runtime subscription either, and a competing one stores its rows under its
/// resolved identity, which only a host holding its delegate can run.
/// </remarks>
internal interface IConsumerHostOwnership
{
    /// <summary>Whether this host starts a consumer client for the registered <paramref name="consumer"/>.</summary>
    bool Starts(ConsumerMetadata consumer);

    /// <summary>
    /// Whether this host runs a competing consumer under <paramref name="consumerIdentity"/> now, whatever message it
    /// handles, and so claims that identity's rows for retry.
    /// </summary>
    bool Runs(string consumerIdentity);

    /// <summary>Which received rows this host may claim for retry: those of the identities it runs now.</summary>
    /// <remarks>
    /// Read per retry cycle: runtime subscriptions attach and detach while the host runs.
    /// </remarks>
    ReceivedRetryFilter GetRetryFilter();
}
