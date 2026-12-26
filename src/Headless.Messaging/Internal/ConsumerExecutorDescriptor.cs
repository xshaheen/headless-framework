// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Logging;

namespace Headless.Messaging.Internal;

internal sealed class ConsumerExecutorDescriptorComparer(ILogger logger) : IEqualityComparer<ConsumerExecutorDescriptor>
{
    public bool Equals(ConsumerExecutorDescriptor? x, ConsumerExecutorDescriptor? y)
    {
        if (ReferenceEquals(x, y))
        {
            return true;
        }

        if (x is null || y is null)
        {
            return false;
        }

        // Lane, kind, and transport are part of the identity: a (MessageName, subscription) pair under Bus and the
        // same pair under Queue, competing and every-instance, or on different transports are independent
        // subscriptions and must not collapse. MessageName and TransportName match case-insensitively;
        // SubscriptionName is case-sensitive.
        var ret =
            string.Equals(x.MessageName, y.MessageName, StringComparison.OrdinalIgnoreCase)
            && x.Lane == y.Lane
            && x.EveryInstance == y.EveryInstance
            && string.Equals(x.SubscriptionName, y.SubscriptionName, StringComparison.Ordinal)
            && string.Equals(x.TransportName, y.TransportName, StringComparison.OrdinalIgnoreCase);

        if (
            ret
            && (
                x.ConsumerType != y.ConsumerType || !string.Equals(x.MethodName, y.MethodName, StringComparison.Ordinal)
            )
        )
        {
            logger.ConsumerDuplicates(x.MessageName, x.SubscriptionName);
        }

        return ret;
    }

    public int GetHashCode(ConsumerExecutorDescriptor? obj)
    {
        if (obj is null)
        {
            return 0;
        }

        var hashMessageName = StringComparer.OrdinalIgnoreCase.GetHashCode(obj.MessageName);
        var hashGroup = obj.SubscriptionName is null ? 0 : StringComparer.Ordinal.GetHashCode(obj.SubscriptionName);
        var hashTransport = obj.TransportName is null
            ? 0
            : StringComparer.OrdinalIgnoreCase.GetHashCode(obj.TransportName);

        return HashCode.Combine(hashMessageName, hashGroup, obj.Lane, obj.EveryInstance, hashTransport);
    }
}
