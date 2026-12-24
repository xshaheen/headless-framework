// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Messaging.ClaimCheck.Internal;
using Headless.Messaging.Transport;

namespace Headless.Messaging;

/// <summary>Opts a message route into the blob claim check.</summary>
[PublicAPI]
public static class ClaimCheckMessageBuilderExtensions
{
    /// <summary>
    /// Stores the serialized body of each Bus publish of <typeparamref name="TMessage"/> that is longer than
    /// <paramref name="thresholdBytes"/> in the claim check, and sends only a reference to it.
    /// </summary>
    /// <typeparam name="TMessage">The message type being registered.</typeparam>
    /// <param name="builder">The Bus route of the message contract.</param>
    /// <param name="thresholdBytes">The longest body, in bytes, that still travels inline.</param>
    /// <returns>The same <paramref name="builder"/> for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="thresholdBytes"/> is not positive.</exception>
    /// <remarks>
    /// Register the claim check with <c>UseClaimCheck</c> on every host that publishes or consumes the message.
    /// Startup fails on a host that declares the route without it, or on a route that also takes raw payloads.
    /// </remarks>
    public static IBusContractBuilder<TMessage> ClaimCheck<TMessage>(
        this IBusContractBuilder<TMessage> builder,
        int thresholdBytes
    )
        where TMessage : class
    {
        _SetConfig((IMessageProviderConfigBuilder<TMessage>)builder, thresholdBytes);
        return builder;
    }

    /// <summary>
    /// Stores the serialized body of each Queue send of <typeparamref name="TMessage"/> that is longer than
    /// <paramref name="thresholdBytes"/> in the claim check, and sends only a reference to it.
    /// </summary>
    /// <typeparam name="TMessage">The message type being registered.</typeparam>
    /// <param name="builder">The Queue route of the message contract.</param>
    /// <param name="thresholdBytes">The longest body, in bytes, that still travels inline.</param>
    /// <returns>The same <paramref name="builder"/> for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="thresholdBytes"/> is not positive.</exception>
    /// <remarks>
    /// Register the claim check with <c>UseClaimCheck</c> on every host that publishes or consumes the message.
    /// Startup fails on a host that declares the route without it, or on a route that also takes raw payloads.
    /// </remarks>
    public static IQueueContractBuilder<TMessage> ClaimCheck<TMessage>(
        this IQueueContractBuilder<TMessage> builder,
        int thresholdBytes
    )
        where TMessage : class
    {
        _SetConfig((IMessageProviderConfigBuilder<TMessage>)builder, thresholdBytes);
        return builder;
    }

    private static void _SetConfig<TMessage>(IMessageProviderConfigBuilder<TMessage> builder, int thresholdBytes)
        where TMessage : class
    {
        Argument.IsNotNull(builder);
        Argument.IsPositive(thresholdBytes);
        builder.SetMessageProviderConfig(new ClaimCheckLaneConfig(thresholdBytes));
    }
}
